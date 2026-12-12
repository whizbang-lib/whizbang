// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3044: a consumer stream held from a version above 1 with no recorded cut is settled in three tiers, each run through the
/// whole engine to its fixed point: the upgrade's classification from local evidence, the origin's answer to the question
/// the audit carries, and an operator's decision for what neither side can settle. Each must converge, and each must
/// leave the stream's start recorded as the tier that settled it decided.
/// </summary>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceStreamStartTests : EFCoreTestBase {
  private const string CANNOT_BE_SETTLED = "cannot be settled";

  [Test]
  public async Task ALostFirstEvent_TheOriginHolds_IsSettledNotTruncated_AndRepairedAsync() {
    await using var pair = await ConvergenceScenarios.StreamStartAsync(ConnectionString, DbContextOptions, StreamStartShape.LostTheOriginHoldsIt);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("settled:origin:0:")
      .Because("the origin still holds versions 1 and 2, so they were lost here, not cut");
    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_event_store es JOIN wh_stream_starts s ON s.stream_id = es.stream_id"))
      .IsEqualTo(5L).Because("repair resent the two lost events once the start was settled, so the stream is whole again");
  }

  [Test]
  public async Task ACutThatLeftItsArchive_StaysTruncated_FromLocalEvidenceAsync() {
    await using var pair = await ConvergenceScenarios.StreamStartAsync(ConnectionString, DbContextOptions, StreamStartShape.CutWithItsArchive);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("settled:local_evidence:2:")
      .Because("the archive the cut left says how far it reached");
    await Assert.That(await _questionsAskedAsync(pair)).IsEqualTo(0L).Because("a start settled at the upgrade is never asked about");
  }

  [Test]
  public async Task ACutTheOriginMadeToo_IsSettledByTheOriginsFloorAsync() {
    await using var pair = await ConvergenceScenarios.StreamStartAsync(ConnectionString, DbContextOptions, StreamStartShape.CutTheOriginCutToo);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("settled:origin:2:").Because("the origin answered its own floor");
    await Assert.That(_reports(pair)).IsEqualTo(0);
  }

  [Test]
  public async Task ACutNeitherSideRecorded_IsReportedOnce_AndSettledByTheOperatorAsync() {
    await using var pair = await ConvergenceScenarios.StreamStartAsync(ConnectionString, DbContextOptions, StreamStartShape.NeitherSideRecordedIt);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("open:::origin_lacks_it_too").Because("neither side can settle it");
    await Assert.That(_reports(pair)).IsEqualTo(1).Because("reported once, however often the audit runs");

    var stream = await _streamAsync(pair);
    await using (var conn = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer)) {
      await Whizbang.Data.Postgres.PostgresStreamStartSettler.SettleAsync(conn, null, stream, 2, "both sides cut it before 460");
    }
    var after = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(after.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(after.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("settled:operator:2:origin_lacks_it_too");
  }

  [Test]
  public async Task AnOriginThatPredatesTheQuestion_LeavesTheStartUnknown_AndReportedOnceAsync() {
    await using var pair = await ConvergenceScenarios.StreamStartAsync(ConnectionString, DbContextOptions, StreamStartShape.TheOriginPredatesTheQuestion);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(result.Report);
    await Assert.That(await _startAsync(pair)).IsEqualTo("open:::origin_cannot_answer").Because("an older origin is never guessed for");
    await Assert.That(_reports(pair)).IsEqualTo(1);
  }

  /// <summary>The consumer's one stream start record: settled or open, by whom, the floor, and why it is still open.</summary>
  private static async Task<string> _startAsync(ConvergencePair pair) {
    await using var conn = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT CASE WHEN settled_at IS NULL THEN 'open' ELSE 'settled' END || ':' || COALESCE(settled_by, '') || ':'
             || COALESCE(settled_through::text, '') || ':' || COALESCE(unsettled_reason, '')
      FROM wh_stream_starts
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid> _streamAsync(ConvergencePair pair) {
    await using var conn = await IntegrityServiceNode.OpenAsync(pair.Harness.Consumer);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_stream_starts";
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _questionsAskedAsync(ConvergencePair pair) =>
    await TwoServiceHarness.CountAsync(pair.Harness.Consumer, "SELECT count(*) FROM wh_stream_starts WHERE asked_at IS NOT NULL");

  /// <summary>The warnings the consumer logged for a start it cannot settle.</summary>
  private static int _reports(ConvergencePair pair) =>
    pair.Logs.Entries.Count(e => e.Message.Contains(CANNOT_BE_SETTLED, StringComparison.Ordinal));
}
