// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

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
[Category("Shard5")]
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
