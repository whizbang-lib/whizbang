// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A stream whose origin cannot place its own archived history (#3054): the origin truncated the stream's prefix with
/// archive before migration 1277, which kept nothing of each archived event's place, so the origin's stream-level window
/// cannot count those events, while the consumer holds copies of them at their positions. The consumer also never
/// received the stream's third event. No stream-level comparison of that stream can be right. The pair must stop there and
/// never seal over it, record the stream once where an operator sees it, and stop asking: no drill-down repeated every
/// audit, and no warning repeated every cycle.
/// </summary>
/// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceUncomparableStreamTests : EFCoreTestBase {
  [Test]
  public async Task AStreamTheOriginCannotPlaceItsArchivedHistoryOf_IsRecordedOnce_AndNotDrilledIntoEveryCycleAsync() {
    var (pair, stream) = await OriginTruncatedWithArchiveBeforePlacesWereKeptAsync(ConnectionString, DbContextOptions);
    await using var _ = pair;

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict.SealedOverDifference).IsFalse()
      .Because($"the seal must stop before the stream nobody can compare\n{result.Report}");
    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND unhealable_at IS NOT NULL AND lost_at IS NOT NULL",
      ("s", stream))).IsGreaterThan(0L)
      .Because($"the stream is recorded where an operator sees it, as one no repair changes\n{result.Report}");
    await Assert.That(result.Verdict.Liveness).IsEqualTo(LivenessFinding.None)
      .Because($"once recorded, the stream is not drilled into again every audit\n{result.Report}");
    var lastCycle = pair.Logs.Entries.Count == 0 ? 0 : pair.Logs.Entries.Max(e => e.Cycle);
    await Assert.That(pair.Logs.Entries.Count(e => e.Cycle == lastCycle && e.Level >= LogLevel.Warning)).IsEqualTo(0)
      .Because($"a stream recorded once is not warned about again every cycle\n{result.Report}");
  }

  /// <summary>
  /// An origin's stream of five entries the consumer holds all but the third of, whose first two the origin then truncated
  /// with archive through the engine's prefix truncate, in the shape a release before migration 1277 left: each archived
  /// event's identity, body and version, nothing of its place.
  /// </summary>
  internal static async Task<(ConvergencePair Pair, Guid Stream)> OriginTruncatedWithArchiveBeforePlacesWereKeptAsync(
      string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) {
    var pair = await ConvergenceScenarios.StreamWhosePrefixWasTruncatedWithItsArchiveAsync(connectionString, options, onOrigin: true);
    var stream = (await TwoServiceHarness.CountAsync(pair.Harness.Origin, "SELECT count(DISTINCT stream_id) FROM wh_event_archive")) == 1
      ? await _archivedStreamAsync(pair.Harness.Origin)
      : throw new InvalidOperationException("the origin's archive holds more than the one truncated stream");
    await TwoServiceHarness.ExecuteAsync(pair.Harness.Origin, """
      UPDATE wh_event_archive SET flags = NULL, commit_sequence = NULL, origin_service_id = NULL, origin_commit_sequence = NULL,
        insert_order = NULL, origin_stream_version = NULL, derivation_fingerprint = NULL
      WHERE stream_id = @s
      """, ("s", stream));
    return (pair, stream);
  }

  private static async Task<Guid> _archivedStreamAsync(TwoServiceStore store) {
    await using var conn = new Npgsql.NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_event_archive LIMIT 1";
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }
}
