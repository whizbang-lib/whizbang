// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// An origin that rewrites its history repeatedly (#3010): a deployed origin's history generation changed twice in four
/// hours. A rewrite drops a consumer's seal to the lowest position it rewrote (#2262), and the consumer re-verifies from
/// there, one audit a day, each audit at most <c>MaxAuditWindowsPerAudit</c> windows of <c>MaxAuditWindowSequences</c>
/// positions. The pair here is scaled so one audit re-verifies 50 positions of a 130-position history, as a deployed audit
/// re-verifies 2,500,000 at the defaults; the timeline each test prints says how far each rewrite drops the seal and how
/// long it takes to come back.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#an-origin-that-rewrites-its-history</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceRewriteTests : EFCoreTestBase {
  private const int DAYS = 6;

  [Test]
  public async Task AnOriginRewritingItsHistoryTwiceADay_LeavesTheConsumersSealAtTheHeadAfterEveryAuditAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: the pair seals before any rewrite\n{settled.Report}");

    var timeline = new StringBuilder();
    var behind = new List<int>();
    var cycle = 100;
    for (var day = 1; day <= DAYS; day++) {
      // Twice between two audits: a refold of the sealed epoch holding the earliest history, and of one in the middle, each
      // finding the epoch's fold of the consumed type changed. #3024: each rewrite is one epoch, far less than one audit's
      // reach, so the audit re-verifies the two epochs and nothing else.
      await pair.Harness.RefoldOriginEpochAsync(0);
      await pair.Harness.RefoldOriginEpochAsync(settled.Census.SealableHead / 2);
      _ = await ConvergenceRunner.CycleAsync(pair, ++cycle);
      var census = await ConvergenceCensus.TakeAsync(pair);
      timeline.AppendLine(CultureInfo.InvariantCulture,
        $"day {day}: the epochs at 0 and {settled.Census.SealableHead / 2} rewritten; after the day's audit the seal is {census.Seal} of {census.SealableHead}");
      if (!census.Sealed) {
        behind.Add(day);
      }
    }

    await Assert.That(behind.Count).IsEqualTo(0)
      .Because("between rewrites the consumer's seal must reach the origin's head again. It did not on day(s) "
               + string.Join(", ", behind) + ": one audit re-verifies at most MaxAuditWindowsPerAudit x MaxAuditWindowSequences "
               + "positions, so a rewrite that makes it re-verify everything above the rewrite's lowest position, rather than the "
               + "range the rewrite reached, never lets a history longer than that reach the head while the origin rewrites at "
               + "least once per audit interval\n" + timeline);
  }

  /// <summary>
  /// #3046: the origin retires a type the consumer does not consume, through the engine's purge. The purge reaches the whole
  /// history (a step every third position), so a rewrite recorded for every type lowers the consumer's seal to the first
  /// step and leaves it re-verifying history of a type nothing of which changed.
  /// </summary>
  [Test]
  public async Task RetiringATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithATypeTheConsumerDoesNotConsumeAsync(ConnectionString, DbContextOptions);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: the pair seals before the purge\n{settled.Report}");

    await TwoServiceHarness.ExecuteAsync(pair.Harness.Origin, "SELECT * FROM wh_retire_event_types(@n, 500)",
      ("n", new[] { RuleTypeName.Of(ConvergenceEmit.TypeOf<StepRecorded>()) }));
    _ = await ConvergenceRunner.CycleAsync(pair, 101);
    var census = await ConvergenceCensus.TakeAsync(pair);

    await Assert.That(census.Seal).IsGreaterThanOrEqualTo(settled.Census.Seal)
      .Because($"the purge changed only steps, which this consumer does not consume: its seal was {settled.Census.Seal} and is "
               + $"{census.Seal} after the audit that learned of the purge");
  }

  /// <summary>#3046: as <see cref="RetiringATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync"/>, for the
  /// reclassification of the type's history as ephemeral.</summary>
  [Test]
  public async Task ReclassifyingATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithATypeTheConsumerDoesNotConsumeAsync(ConnectionString, DbContextOptions);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: the pair seals before the reclassification\n{settled.Report}");

    await TwoServiceHarness.ExecuteAsync(pair.Harness.Origin, "SELECT * FROM reclassify_events_ephemeral(@n)",
      ("n", new[] { ConvergenceEmit.TypeOf<StepRecorded>() }));
    _ = await ConvergenceRunner.CycleAsync(pair, 101);
    var census = await ConvergenceCensus.TakeAsync(pair);

    await Assert.That(census.Seal).IsGreaterThanOrEqualTo(settled.Census.Seal)
      .Because("the reclassification changed only steps, which this consumer does not consume: its seal was "
               + $"{settled.Census.Seal} and is {census.Seal} after the audit that learned of it");
  }

  /// <summary>
  /// #3046: the origin restores a stream of the type the consumer does not consume, one archived before cuts carried
  /// their digest, while the consumer is sealed high on the type it consumes. The restore folds the stream's events back
  /// in and rewrote the part above the origin's sealed epochs as a range of unknown types, so the consumer's seal fell to
  /// the stream's first event above them, though nothing it verified changed.
  /// </summary>
  [Test]
  public async Task RestoringAnArchivedStreamOfATypeTheConsumerDoesNotConsume_LeavesItsSealWhereItWasAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithATypeTheConsumerDoesNotConsumeAsync(ConnectionString, DbContextOptions);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: the pair seals before the archive\n{settled.Report}");
    // The stream holding the latest step, its events stamped with their positions, archived and audited past.
    var stream = await TwoServiceHarness.ArchiveAsAnEarlierReleaseDidAsync(pair.Harness.Origin, ConvergenceEmit.TypeOf<StepRecorded>());
    _ = await ConvergenceRunner.CycleAsync(pair, 101);
    var archived = await ConvergenceCensus.TakeAsync(pair);
    await Assert.That(archived.Sealed).IsTrue().Because("precondition: the pair is sealed again before the restore");

    await TwoServiceHarness.ExecuteAsync(pair.Harness.Origin, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", stream));
    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Origin,
        "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s AND commit_sequence IS NOT NULL", ("s", stream))).IsGreaterThan(0L)
      .Because("precondition: the restore put the stream back at its positions");
    _ = await ConvergenceRunner.CycleAsync(pair, 102);
    var census = await ConvergenceCensus.TakeAsync(pair);

    // The audit re-verifies from a lowered seal in the same cycle (#3024), so a lowering over a short range is gone by the
    // census; the guard's own account (event 61, the seal fell for a rewrite) says whether it lowered at all.
    var lowered = pair.Logs.Entries.Where(e => e.Cycle == 102 && e.EventId == 61).Select(e => e.Message).ToList();
    await Assert.That(lowered).IsEmpty()
      .Because("the restore changed only steps, which this consumer does not consume, so its guard must not lower its seal ("
               + $"{archived.Seal}, the origin sealed through {archived.SealableHead}): " + string.Join(" | ", lowered));
    await Assert.That(census.Seal).IsGreaterThanOrEqualTo(archived.Seal)
      .Because($"its seal was {archived.Seal} and is {census.Seal} after the audit that learned of the restore");
  }

  [Test]
  public async Task OnceTheOriginStopsRewriting_TheSealReturnsToTheHead_InTheAuditsItsHistoryNeedsAsync() {
    await using var pair = await ConvergenceScenarios.OriginWithHistoryLongerThanOneAuditAsync(ConnectionString, DbContextOptions);
    var settled = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(settled.Census.Sealed).IsTrue().Because($"precondition: the pair seals before any rewrite\n{settled.Report}");
    var options = pair.Harness.Options;
    var perAudit = (long)options.MaxAuditWindowsPerAudit * options.MaxAuditWindowSequences;
    var needed = (int)((settled.Census.SealableHead + perAudit - 1) / perAudit);

    await pair.Harness.RewriteOriginHistoryAsync(0);
    var timeline = new StringBuilder();
    var cycle = 100;
    var recoveredAfter = 0;
    for (var day = 1; day <= needed + 3 && recoveredAfter == 0; day++) {
      _ = await ConvergenceRunner.CycleAsync(pair, ++cycle);
      var census = await ConvergenceCensus.TakeAsync(pair);
      timeline.AppendLine(CultureInfo.InvariantCulture, $"day {day} after one rewrite from 0: the seal is {census.Seal} of {census.SealableHead}");
      recoveredAfter = census.Sealed ? day : 0;
    }

    await Assert.That(recoveredAfter).IsGreaterThan(0).Because("the seal comes back once the origin stops rewriting\n" + timeline);
    // #3024 (owner's decision, 2026-12-10): the audit that learns of a rewrite starts re-verifying in the same cycle, so no
    // audit is spent only learning of it.
    await Assert.That(recoveredAfter).IsLessThanOrEqualTo(needed)
      .Because($"a history of {settled.Census.SealableHead} positions needs {needed} audit(s) of {perAudit} positions each, "
               + $"the first of them the audit that learns of the rewrite\n{timeline}");
  }
}
