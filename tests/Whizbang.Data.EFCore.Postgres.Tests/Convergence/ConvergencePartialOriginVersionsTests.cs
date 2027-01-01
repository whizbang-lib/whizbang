// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3250, beside the era <see cref="IntegrityEra.ReceivedStreamsOutOfOriginOrder"/>: an origin sent its stream versions for
/// only part of a stream's history, and the stream's commit sequences run against its versions (stamps inverted as before
/// migration 197). The consumer holds the older half without versions, and the origin-position fill gives them their
/// versions one batch at a time, in the origin's commit order, so the stream gains versions over several cycles with no new
/// received event. Each batch can change the stream's order under rule 2. The whole engine runs to its fixed point with no
/// stream held by the re-sequence's convergence guard (#3133), the stream stored in its origin's version order, and a
/// second re-sequence pass marking nothing.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-era-matrix</docs>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergencePartialOriginVersionsTests : EFCoreTestBase {
  [Test]
  public async Task AStreamWhoseVersionsArriveInBatches_OutOfCommitOrder_ReachesItsVersionOrder_WithNoStreamHeldAsync() {
    await using var pair = await IntegrityEraFixtureTests.EraPairAsync(IntegrityEra.ReceivedStreamsOutOfOriginOrder, ConnectionString, DbContextOptions);
    var h = pair.Harness;
    // One version a batch and one batch a cycle: the fill gives the stream's history its versions over four cycles, as a
    // fill whose walk crosses a long history does over many.
    h.Options.OriginPositionFill.BatchSize = 1;
    h.Options.OriginPositionFill.StreamVersionBatchesPerCycle = 1;
    await EraFixtures.UseEpochWidthAsync(h, 10);
    var stream = TrackedGuid.New().Value;
    var e = await h.EmitAsync([.. Enumerable.Range(1, 8).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    var fillers = TrackedGuid.New().Value;
    var filled = new List<Guid>();
    await EraFixtures.FillToAsync(h, 16, n => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n)), filled);
    // The older half received without versions, out of order; the newer half with them; then the fillers.
    _ = await EraFixtures.DeliverWithoutOriginStreamVersionAsync(h, [e[1], e[0], e[2], e[3]]);
    _ = await h.DeliverAsync([e[4], e[5], e[6], e[7], .. filled], withStreamVersion: true);
    // The origin's stamps of the first and fourth, and of the fifth and eighth, run against their versions, on both sides.
    await EraFixtures.InvertStampsAsBeforeMigration197Async(h, e[0], e[3]);
    await EraFixtures.InvertStampsAsBeforeMigration197Async(h, e[4], e[7]);
    await pair.UpgradeTheFleetAsync();

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"])
      .Because("the run is under stream order rule 2 on both sides");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _consumerCountAsync(pair,
      $"SELECT count(*) FROM wh_event_store WHERE stream_id = '{stream}' AND origin_stream_version IS NULL")).IsEqualTo(0L)
      .Because("precondition: the fill gave every event of the stream its version");
    await Assert.That(await _consumerCountAsync(pair,
      $"SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = '{stream}' AND resequenced_at IS NOT NULL")).IsEqualTo(1L)
      .Because("precondition: the guard kept its record on the stream's ledger row, so it could have held the stream");
    await Assert.That(await _consumerCountAsync(pair, "SELECT count(*) FROM wh_stream_lifecycle WHERE resequence_held_at IS NOT NULL"))
      .IsEqualTo(0L).Because("versions filled between passes are new evidence: the re-sequence held no stream");
    await Assert.That(await _consumerCountAsync(pair,
      "SELECT count(*) FROM wh_received_stream_order_window('00000000-0000-0000-0000-000000000000'::uuid, 100000) WHERE out_of_order"))
      .IsEqualTo(0L).Because("at the fixed point a second re-sequence pass marks no stream");
    await Assert.That(await _storedOrderAsync(pair, stream)).IsEquivalentTo(e, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the consumer holds the stream in its origin's version order, whatever its commit sequences say");
  }

  private static Task<long> _consumerCountAsync(ConvergencePair pair, string sql) => TwoServiceHarness.CountAsync(pair.Harness.Consumer, sql);

  private static async Task<List<Guid>> _storedOrderAsync(ConvergencePair pair, Guid stream) {
    var order = new List<Guid>();
    await using var conn = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      order.Add(reader.GetGuid(0));
    }
    return order;
  }
}
