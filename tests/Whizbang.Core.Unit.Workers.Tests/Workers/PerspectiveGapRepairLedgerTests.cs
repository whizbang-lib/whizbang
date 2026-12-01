// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2719: the coverage audit's in-process memory of the gaps it rebuilt. An unchanged gap is skipped on 1, 2, 4 ... of its
/// next appearances, never more than the cap, and a gap a whole pass over the store did not see again is forgotten.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveGapRepairLedger.cs</code-under-test>
public class PerspectiveGapRepairLedgerTests {
  [Test]
  public async Task AnUnchangedGap_IsSkippedOnTwiceAsManyAppearancesAfterEachRebuild_UpToTheCapAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var gap = _gap();
    var skippedBetweenRebuilds = new List<int>();
    var skipped = 0;
    for (var appearance = 0; appearance < 200 && skippedBetweenRebuilds.Count < 8; appearance++) {
      var decision = ledger.Plan([gap], cap: 10, budget: 1, _ => false).Single();
      if (decision == CoverageGapDecision.Rebuild) {
        skippedBetweenRebuilds.Add(skipped);
        skipped = 0;
      } else {
        await Assert.That(decision).IsEqualTo(CoverageGapDecision.UnchangedAfterRebuild);
        skipped++;
      }
    }

    await Assert.That(skippedBetweenRebuilds).IsEquivalentTo(
      [0, 1, 2, 4, 8, 16, 32, PerspectiveGapRepairLedger.MAX_SKIPPED_APPEARANCES], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each rebuild that left the gap as it was doubles the wait before the next, which never exceeds the cap");
  }

  [Test]
  public async Task ATriedGap_IsForgottenOnlyOnceAWholePassMissedItAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var gap = _gap();

    _ = ledger.Plan([gap], cap: 1, budget: 1, _ => false);
    await Assert.That(ledger.ResumeAfter).IsEqualTo(gap)
      .Because("a full page resumes after its last gap");
    _ = ledger.Plan([], cap: 1, budget: 1, _ => false);
    await Assert.That(ledger.TrackedCount).IsEqualTo(1)
      .Because("the pass that saw the gap is ending: the gap was seen in it, so it is still a gap");
    _ = ledger.Plan([], cap: 1, budget: 1, _ => false);

    await Assert.That(ledger.TrackedCount).IsEqualTo(0)
      .Because("a whole pass over the store did not find the gap again: it was repaired");
    await Assert.That(ledger.ResumeAfter).IsNull();
  }

  [Test]
  public async Task AStateBasedGap_IsNeverRebuilt_AndSpendsNoBudgetAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var refused = _gap();
    var next = _gap();

    var decisions = ledger.Plan([refused, next], cap: 10, budget: 1, g => g == refused);

    await Assert.That(decisions).IsEquivalentTo(
      [CoverageGapDecision.StateBased, CoverageGapDecision.Rebuild], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  private static PerspectiveCoverageGap _gap() =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 2 };
}
