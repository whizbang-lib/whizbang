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
      // Twice between two audits: a rewrite of the earliest history, and one of the middle.
      await pair.Harness.RewriteOriginHistoryAsync(0);
      await pair.Harness.RewriteOriginHistoryAsync(settled.Census.SealableHead / 2);
      _ = await ConvergenceRunner.CycleAsync(pair, ++cycle);
      var census = await ConvergenceCensus.TakeAsync(pair);
      timeline.AppendLine(CultureInfo.InvariantCulture,
        $"day {day}: rewritten from 0 and {settled.Census.SealableHead / 2}; after the day's audit the seal is {census.Seal} of {census.SealableHead}");
      if (!census.Sealed) {
        behind.Add(day);
      }
    }

    await Assert.That(behind.Count).IsEqualTo(0)
      .Because("between rewrites the consumer's seal must reach the origin's head again. It did not on day(s) "
               + string.Join(", ", behind) + ": one audit re-verifies at most MaxAuditWindowsPerAudit x MaxAuditWindowSequences "
               + "positions, so a history longer than that never reaches the head while the origin rewrites from its start at "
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
    // Measured: the first audit after a rewrite learns of it and drops the seal, and re-verifies nothing; re-verification
    // starts with the next audit. Whether that audit should also re-verify is the owner's to decide (reported on #3010).
    await Assert.That(recoveredAfter).IsLessThanOrEqualTo(needed + 1)
      .Because($"a history of {settled.Census.SealableHead} positions needs {needed} audit(s) of {perAudit} positions each, "
               + $"after the audit that learns of the rewrite\n{timeline}");
  }
}
