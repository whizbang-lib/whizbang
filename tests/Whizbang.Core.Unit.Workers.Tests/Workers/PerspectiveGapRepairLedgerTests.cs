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
/// next appearances, never more than the cap, and a gap a whole pass over the store did not see again is forgotten. #3294:
/// it counts each lap of the walk, and decides when a perspective's backlog is caught up in bulk.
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
      var decision = ledger.Plan([gap], cap: 10, budget: 1, _ => false).Decisions.Single();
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

    var decisions = ledger.Plan([refused, next], cap: 10, budget: 1, g => g == refused).Decisions;

    await Assert.That(decisions).IsEquivalentTo(
      [CoverageGapDecision.StateBased, CoverageGapDecision.Rebuild], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task ALap_CountsEachStreamOnce_ThoughItsGapsSpanTwoPages_AndEndsOnAShortPageAsync() {
    // #3294: the walk resumes after a (stream, perspective) pair, so one stream's gaps can end one page and start the next.
    var ledger = new PerspectiveGapRepairLedger();
    var stream = TrackedGuid.New().Value;
    var first = new PerspectiveCoverageGap { StreamId = stream, PerspectiveName = "A", EventCount = 1 };
    var second = new PerspectiveCoverageGap { StreamId = stream, PerspectiveName = "B", EventCount = 1 };
    var other = _gap();

    var page1 = ledger.Plan([first], cap: 1, budget: 0, _ => false).Lap;
    var page2 = ledger.Plan([second], cap: 1, budget: 0, _ => false).Lap;
    var page3 = ledger.Plan([other], cap: 2, budget: 0, _ => false).Lap;
    var nextLap = ledger.Plan([], cap: 2, budget: 0, _ => false).Lap;

    await Assert.That((page1.Streams, page1.Completed, page1.Record)).IsEqualTo((1L, false, true));
    await Assert.That((page2.Streams, page2.Completed)).IsEqualTo((1L, false))
      .Because("the stream the previous page ended on is the same stream, counted once");
    await Assert.That((page3.Streams, page3.Completed, page3.Record)).IsEqualTo((2L, true, true));
    await Assert.That(page3.GapsByPerspective.Select(p => (p.Key, p.Value)).ToList())
      .IsEquivalentTo([("A", 1L), ("B", 1L), ("OrdersPerspective", 1L)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((nextLap.Streams, nextLap.Completed)).IsEqualTo((0L, true)).Because("a new lap counts from zero");
  }

  [Test]
  public async Task MidLap_TheCountIsRecordedOnlyOnceItPassesTheLastCompletedLapsTotalAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    _ = ledger.Plan([_gap(), _gap()], cap: 3, budget: 0, _ => false);   // a lap of 2 streams, completed

    var below = ledger.Plan([_gap()], cap: 1, budget: 0, _ => false).Lap;
    var equal = ledger.Plan([_gap()], cap: 1, budget: 0, _ => false).Lap;
    var past = ledger.Plan([_gap()], cap: 1, budget: 0, _ => false).Lap;

    await Assert.That((below.Streams, below.Record)).IsEqualTo((1L, false));
    await Assert.That((equal.Streams, equal.Record)).IsEqualTo((2L, false));
    await Assert.That((past.Streams, past.Record)).IsEqualTo((3L, true))
      .Because("a floor larger than the last lap's total says more than that total does");
  }

  [Test]
  public async Task APerspectivePastTheThreshold_IsDueOneCatchUp_AndItsGapsSpendNoBudgetAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var orders = Enumerable.Range(0, 3).Select(_ => _gap()).ToList();
    var item = _gap() with { PerspectiveName = "ItemsPerspective" };

    var plan = ledger.Plan([.. orders, item], cap: 10, budget: 5, _ => false, catchUpThreshold: 2);

    await Assert.That(plan.CatchUpsDue).IsEquivalentTo([new CoverageCatchUpDue("OrdersPerspective", 3)]);
    await Assert.That(plan.Decisions).IsEquivalentTo(
      [CoverageGapDecision.CatchingUp, CoverageGapDecision.CatchingUp, CoverageGapDecision.CatchingUp, CoverageGapDecision.Rebuild],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the perspective below the threshold keeps the per-stream path");
  }

  [Test]
  public async Task AStateBasedOrBackedOffGap_DoesNotCountTowardTheThresholdAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var stuck = _gap();
    _ = ledger.Plan([stuck], cap: 10, budget: 1, _ => false);   // rebuilt once; unchanged, it backs off next time

    var plan = ledger.Plan([stuck, _gap(), _gap()], cap: 10, budget: 0, _ => false, catchUpThreshold: 2);
    var refused = ledger.Plan([_gap(), _gap(), _gap()], cap: 10, budget: 0, _ => true, catchUpThreshold: 2);

    await Assert.That(plan.CatchUpsDue).IsEmpty().Because("the backed-off gap is no work for a catch-up, so two are not past two");
    await Assert.That(refused.CatchUpsDue).IsEmpty().Because("a rebuild refuses a state-based stream, catch-up or not");
  }

  [Test]
  public async Task ACatchUpInFlight_HoldsItsPerspectivesGaps_AndAFinishedOneWaitsLongerEachTimeItLeftThemAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    List<PerspectiveCoverageGap> backlog() => [.. Enumerable.Range(0, 3).Select(_ => _gap())];
    var requestId = TrackedGuid.New().Value;

    var first = ledger.Plan(backlog(), cap: 10, budget: 5, _ => false, catchUpThreshold: 2);
    ledger.CatchUpQueued("OrdersPerspective", requestId);
    var running = ledger.Plan(backlog(), cap: 10, budget: 5, _ => false, catchUpThreshold: 2);
    await Assert.That(ledger.CatchUpsInFlight()).IsEquivalentTo([KeyValuePair.Create("OrdersPerspective", requestId)]);

    ledger.CatchUpFinished("OrdersPerspective");
    var dueAgain = new List<int>();
    for (var lap = 0; lap < 12; lap++) {
      var plan = ledger.Plan(backlog(), cap: 10, budget: 5, _ => false, catchUpThreshold: 2);
      if (plan.CatchUpsDue.Count > 0) {
        dueAgain.Add(lap);
        ledger.CatchUpQueued("OrdersPerspective", TrackedGuid.New().Value);
        ledger.CatchUpFinished("OrdersPerspective");
      }
    }

    await Assert.That(first.CatchUpsDue.Count).IsEqualTo(1);
    await Assert.That(running.CatchUpsDue).IsEmpty().Because("one catch-up per perspective at a time");
    await Assert.That(running.Decisions.All(d => d == CoverageGapDecision.CatchingUp)).IsTrue()
      .Because("the gaps a running catch-up covers spend no per-stream budget");
    await Assert.That(dueAgain).IsEquivalentTo([1, 4, 9], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a catch-up that left the perspective past the threshold waits 1, 2, 4 ... laps before the next");
    await Assert.That(ledger.CatchUpsInFlight()).IsEmpty();
  }

  [Test]
  public async Task ALapAtOrBelowTheThreshold_StartsTheWaitOver_AndAnUnknownFinishIsIgnoredAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    ledger.CatchUpFinished("NeverQueued");
    List<PerspectiveCoverageGap> backlog() => [.. Enumerable.Range(0, 3).Select(_ => _gap())];
    void catchUp() {
      ledger.CatchUpQueued("OrdersPerspective", TrackedGuid.New().Value);
      ledger.CatchUpQueued("OrdersPerspective", TrackedGuid.New().Value);   // a second queue replaces the request it waits on
      ledger.CatchUpFinished("OrdersPerspective");
    }
    _ = ledger.Plan(backlog(), cap: 10, budget: 0, _ => false, catchUpThreshold: 2);   // due: caught up, waits a lap
    catchUp();
    _ = ledger.Plan(backlog(), cap: 10, budget: 0, _ => false, catchUpThreshold: 2);   // the lap it waits
    _ = ledger.Plan(backlog(), cap: 10, budget: 0, _ => false, catchUpThreshold: 2);   // due again: now waits two laps
    catchUp();
    _ = ledger.Plan([_gap()], cap: 10, budget: 0, _ => false, catchUpThreshold: 2);   // a lap with one gap: below

    var plan = ledger.Plan([_gap(), _gap(), _gap()], cap: 10, budget: 0, _ => false, catchUpThreshold: 2);

    await Assert.That(plan.CatchUpsDue.Count).IsEqualTo(1)
      .Because("a lap that found the perspective at or below the threshold forgot its wait");
  }

  [Test]
  public async Task AWalkCutShort_KeepsTheLapOpen_AndIsGoneOnWithFromItsPositionAsync() {
    // #3349: a busy server ends a walk before its cap and before the store's end, so a short page is not the lap's end.
    var ledger = new PerspectiveGapRepairLedger();
    var position = new CoverageWalkPosition(TrackedGuid.New().Value, 4, string.Empty, []);
    _ = ledger.Plan([_gap()], cap: 1, budget: 0, _ => false);
    var resumedAfterAGap = ledger.ResumeAfter;

    var cut = ledger.Plan([], cap: 10, budget: 0, _ => false, stoppedAt: position).Lap;
    var (from, after) = (ledger.ResumeFrom, ledger.ResumeAfter);
    var end = ledger.Plan([_gap()], cap: 10, budget: 0, _ => false).Lap;

    await Assert.That(resumedAfterAGap).IsNotNull();
    await Assert.That((cut.Streams, cut.Completed)).IsEqualTo((1L, false));
    await Assert.That((from, after)).IsEqualTo((position, (PerspectiveCoverageGap?)null)).Because("the position is where the next walk starts");
    await Assert.That((end.Streams, end.Completed)).IsEqualTo((2L, true)).Because("the lap counts both parts of the walk");
    await Assert.That(ledger.ResumeFrom).IsNull();
  }

  [Test]
  public async Task ALapSpreadOverAudits_CountsThemAndTheirQueries_FromItsFirstWalkAsync() {
    var ledger = new PerspectiveGapRepairLedger();
    var nine = new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
    var position = new CoverageWalkPosition(TrackedGuid.New().Value, null, string.Empty, []);

    ledger.Walked(nine, 40);
    var first = ledger.Plan([_gap()], cap: 10, budget: 0, _ => false, stoppedAt: position).Lap;
    ledger.Walked(nine.AddHours(1), 30);
    var second = ledger.Plan([], cap: 10, budget: 0, _ => false).Lap;
    ledger.Walked(nine.AddHours(2), 5);
    var nextLap = ledger.Plan([], cap: 10, budget: 0, _ => false).Lap;

    await Assert.That((first.Completed, first.Audits, first.Queries, first.StartedAt)).IsEqualTo((false, 1, 40L, nine));
    await Assert.That((second.Completed, second.Audits, second.Queries, second.StartedAt)).IsEqualTo((true, 2, 70L, nine))
      .Because("a lap is every walk since the one that started at the beginning of the store (#3382)");
    await Assert.That((nextLap.Audits, nextLap.Queries, nextLap.StartedAt)).IsEqualTo((1, 5L, nine.AddHours(2)));
  }

  [Test]
  public async Task AFirstLapStillUnderWay_WithNoGapFound_RecordsNothingAsync() {
    // #3382: a floor of zero says nothing, and its "lap in progress" flag beside a zero count would read as a fact above
    // zero, so a service with no gap at all would report itself unhealthy until its first lap ended.
    var ledger = new PerspectiveGapRepairLedger();
    var position = new CoverageWalkPosition(TrackedGuid.New().Value, null, string.Empty, []);

    var empty = ledger.Plan([], cap: 10, budget: 0, _ => false, stoppedAt: position).Lap;
    var found = ledger.Plan([_gap()], cap: 10, budget: 0, _ => false, stoppedAt: position).Lap;

    await Assert.That((empty.Streams, empty.Completed, empty.Record)).IsEqualTo((0L, false, false));
    await Assert.That((found.Streams, found.Completed, found.Record)).IsEqualTo((1L, false, true));
  }

  [Test]
  public async Task WithoutAThreshold_NoCatchUpIsEverDueAsync() {
    var ledger = new PerspectiveGapRepairLedger();

    var plan = ledger.Plan([.. Enumerable.Range(0, 50).Select(_ => _gap())], cap: 100, budget: 0, _ => false, catchUpThreshold: 0);

    await Assert.That(plan.CatchUpsDue).IsEmpty();
  }

  private static PerspectiveCoverageGap _gap() =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 2 };
}
