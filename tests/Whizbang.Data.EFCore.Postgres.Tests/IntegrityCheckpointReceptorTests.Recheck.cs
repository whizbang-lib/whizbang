// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Priority;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3497: an origin whose last window carried a deficit and that then goes quiet sends its next checkpoint only as a
/// heartbeat. The consumer rechecks its own pending gaps one checkpoint interval after it last looked at each, by the
/// confirmation a received checkpoint runs, under the same gates.
/// </summary>
/// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
public partial class IntegrityCheckpointReceptorTests {
  private static readonly DateTimeOffset _seenAt = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

  private static StreamIntegrityOptions _reporting() =>
    new() { RepairMode = IntegrityRepairMode.ReportOnly, PublishReportEvents = true };

  private static Task _recheckAsync(FixtureState fx, FakeTimeProvider clock) =>
    fx.Receptor.RecheckPendingGapsAsync(fx.Services, clock.GetUtcNow());

  /// <summary>A checkpoint carrying a deficit, and the recheck at the end of the drain pass that handled it.</summary>
  private static async Task _deficitSeenAsync(FixtureState fx, FakeTimeProvider clock, string? requestTopic = null) {
    await fx.Receptor.HandleAsync(_checkpoint(fx, from: 0, to: 5, count: 3, requestTopic: requestTopic));
    await _recheckAsync(fx, clock);
  }

  private static IntegrityGapTracker.PendingGap _pendingOf(FixtureState fx, string tenant, long from = 0) => new() {
    OriginServiceId = fx.OriginId,
    OriginServiceName = "origin-svc",
    TenantScope = tenant,
    EventType = _verifiedType,
    FromCommitSequence = from,
    ToCommitSequence = from + 5,
    ExpectedCount = 3,
  };

  [Test]
  public async Task Recheck_ADeficitOfAnOriginGoneQuiet_IsConfirmedOneIntervalAfterItsFirstSight_NotSoonerAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    fx.Coordinator.Counts = _ => [new CheckpointBucket { TenantScope = "tenant-a", EventType = _verifiedType, Count = 1 }];
    await _deficitSeenAsync(fx, clock);

    clock.Advance(TimeSpan.FromSeconds(59));
    await _recheckAsync(fx, clock);
    var sooner = fx.Dispatcher.Published.Count;
    clock.Advance(TimeSpan.FromSeconds(1));
    await _recheckAsync(fx, clock);

    await Assert.That(sooner).IsEqualTo(0).Because("a straggler has a whole interval to arrive, as between two checkpoints");
    var report = (IntegrityGapDetected)fx.Dispatcher.Published.Single();
    await Assert.That((report.FromCommitSequence, report.ToCommitSequence, report.ExpectedCount, report.ActualCount)).IsEqualTo((0L, 5L, 3, 1))
      .Because("the gap is confirmed from the recount, with no checkpoint after the one that carried it");
    await Assert.That(fx.Coordinator.KeptPending[fx.OriginId]).IsEmpty().Because("a confirmed gap leaves the kept pending set");

    clock.Advance(TimeSpan.FromMinutes(5));
    await _recheckAsync(fx, clock);
    await Assert.That(fx.Dispatcher.Published.Count).IsEqualTo(1).Because("a gap is confirmed once, not at every interval");
  }

  [Test]
  public async Task Recheck_AStragglerThatArrivedInBetween_HealsTheGapSilentlyAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(fx, clock);

    fx.Coordinator.Counts = _ => [new CheckpointBucket { TenantScope = "tenant-a", EventType = _verifiedType, Count = 3 }];
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);

    await Assert.That(fx.Dispatcher.Published).IsEmpty();
    await Assert.That(fx.Tracker.PeekPending(fx.OriginId)).IsEmpty();
    await Assert.That(fx.Coordinator.KeptPending[fx.OriginId]).IsEmpty();
  }

  [Test]
  public async Task Recheck_AConsumerThatIsBehind_Defers_AndConfirmsOnceItCaughtUp_WithoutAnotherCheckpointAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    fx.Coordinator.Backlog = new ServiceBacklog { UnprocessedInboxRows = 500, ActiveLeasedRows = 12 };
    await _deficitSeenAsync(fx, clock);

    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);
    var whileBehind = fx.Dispatcher.Published.Count;
    var countsBefore = fx.Coordinator.Reads.Count(r => r == "received");
    clock.Advance(TimeSpan.FromSeconds(15));
    await _recheckAsync(fx, clock);
    var countsAfterTheNextPass = fx.Coordinator.Reads.Count(r => r == "received");
    fx.Coordinator.Backlog = new ServiceBacklog();
    clock.Advance(TimeSpan.FromSeconds(45));
    await _recheckAsync(fx, clock);

    await Assert.That(whileBehind).IsEqualTo(0).Because("the events may be queued here, not lost");
    await Assert.That(countsAfterTheNextPass).IsEqualTo(countsBefore).Because("a deferred gap is looked at once per interval, not at every drain pass");
    await Assert.That(fx.Dispatcher.Published.OfType<IntegrityGapDetected>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task Recheck_AfterARestart_ConfirmsAGapSeenBeforeIt_WithoutACheckpointAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var before = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(before, clock);

    // A new process: a fresh tracker over the same store, and an origin that says nothing.
    var after = _fixture(_reporting(), coordinator: before.Coordinator, clock: clock);
    await _recheckAsync(after, clock);
    var atStart = after.Dispatcher.Published.Count;
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(after, clock);

    await Assert.That(atStart).IsEqualTo(0).Because("the kept gap does not say when it was seen, so the new process gives it a whole interval");
    var report = (IntegrityGapDetected)after.Dispatcher.Published.Single();
    await Assert.That(report.OriginServiceId).IsEqualTo(before.OriginId);
    await Assert.That(before.Coordinator.KeptPending[before.OriginId]).IsEmpty();
  }

  [Test]
  public async Task Recheck_WithNoPendingGap_ReadsNothingAfterTheOneLoadOfAProcessAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);

    for (var pass = 0; pass < 10; pass++) {
      await _recheckAsync(fx, clock);
      clock.Advance(TimeSpan.FromSeconds(60));
    }

    await Assert.That(fx.Coordinator.Reads).IsEquivalentTo(["tracker state"])
      .Because("an idle service pays for the recheck only what a new process pays to learn what the last one kept");
    await Assert.That(fx.Coordinator.PendingWrites).IsEqualTo(0);
  }

  [Test]
  public async Task Recheck_AHaltedPair_KeepsItsGaps_ReadsNothing_AndConfirmsOnceThePairAgreesAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(fx, clock);
    await fx.Receptor.HandleAsync(_checkpoint(fx, from: 5, to: 5, count: 0, emptyBuckets: true, withRules: false));   // halts the pair
    var guard = fx.Services.GetRequiredService<IntegrityPairGuard>();
    var readsWhenHalted = fx.Coordinator.Reads.Count;

    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);
    var whileHalted = (Published: fx.Dispatcher.Published.Count, Pending: fx.Tracker.PeekPending(fx.OriginId).Count, Reads: fx.Coordinator.Reads.Count);
    _ = await guard.AdmitAsync(fx.Coordinator, "origin-svc", IntegrityPairSide.Consumer,
      RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)));
    await _recheckAsync(fx, clock);

    await Assert.That(whileHalted).IsEqualTo((0, 1, readsWhenHalted))
      .Because("two services with different rules count differently, so nothing is verified between them until they agree");
    await Assert.That(fx.Dispatcher.Published.OfType<IntegrityGapDetected>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task Recheck_AGapOfATypeLearnedToBeAnothersOwn_IsDroppedAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(fx, clock);
    fx.Coordinator.Claims = [new IntegrityDomainClaim {
      Domain = VERIFIED_DOMAIN,
      OwnerServiceId = Guid.Parse("0f000000-0000-0000-0000-00000000000f"),
      OwnerServiceName = "owner-svc",
    }];

    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);

    await Assert.That(fx.Dispatcher.Published).IsEmpty().Because("this origin's count of another service's type does not stand");
    await Assert.That(fx.Tracker.PeekPending(fx.OriginId)).IsEmpty();
  }

  [Test]
  public async Task Recheck_AWindowInItsRecountCooldown_IsNotScannedAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var policy = new IntegrityRepairPolicy(new IntegrityRepairPolicy.Settings {
      RecountBackoffAfterUnchanged = 1,
      UnchangedRecountCooldown = TimeSpan.FromHours(1),
    });
    var fx = _fixture(_reporting(), policy: policy, clock: clock);
    await _deficitSeenAsync(fx, clock);
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);   // confirmed: the unchanged answer arms the cooldown
    await _deficitSeenAsync(fx, clock);   // the same window again
    var counts = fx.Coordinator.Reads.Count(r => r == "received");

    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);

    await Assert.That(fx.Coordinator.Reads.Count(r => r == "received")).IsEqualTo(counts)
      .Because("the recount governor bounds the recheck as it bounds the checkpoint");
  }

  [Test]
  public async Task Recheck_AcrossRepeatedRechecksInAnInterval_SpendsOneCheckpointsRepairAndReportBudgetAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      PublishReportEvents = true,
      MaxAutoRepairRequestsPerCheckpoint = 2,
      MaxGapReportsPerCheckpoint = 3,
    }, clock: clock);
    await fx.Receptor.HandleAsync(_checkpoint(fx, from: 0, to: 0, count: 0, emptyBuckets: true, requestTopic: "origin.requests"));
    // Four batches of gaps, first looked at 15 seconds apart, so they come due on four drain passes in one interval.
    for (var batch = 0; batch < 4; batch++) {
      for (var n = 0; n < 5; n++) {
        fx.Tracker.AddPending(_pendingOf(fx, $"tenant-{batch}-{n}"));
      }
      await _recheckAsync(fx, clock);
      clock.Advance(TimeSpan.FromSeconds(15));
    }

    for (var pass = 0; pass < 4; pass++) {
      using (PriorityContext.Enter(WorkPriority.INTERACTIVE)) {
        await _recheckAsync(fx, clock);
      }
      clock.Advance(TimeSpan.FromSeconds(15));
    }
    var (repairs, reports) = (fx.Transport.Published.Count, fx.Dispatcher.Published.Count);
    fx.Tracker.AddPending(_pendingOf(fx, "tenant-later"));
    await _recheckAsync(fx, clock);
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);

    await Assert.That(fx.Tracker.PeekPending(fx.OriginId)).IsEmpty().Because("precondition: every batch was rechecked");
    await Assert.That(repairs).IsEqualTo(2).Because("the cap is per interval, whatever number of rechecks fall in it");
    await Assert.That(reports).IsEqualTo(3);
    await Assert.That(fx.Transport.Published.Count).IsEqualTo(3).Because("the next interval has a budget of its own");
    await Assert.That(fx.Transport.Published.All(p => p.Envelope.Target == "origin-svc" && p.Envelope.Priority == WorkPriority.BACKGROUND)).IsTrue()
      .Because("a repair the recheck asks for is directed at the origin and never urgent, as the checkpoint's is");
  }

  [Test]
  public async Task Recheck_ThatFails_KeepsEveryGapItHadNotSettled_AndTriesAgainAnIntervalLaterAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await fx.Receptor.HandleAsync(_checkpoint(fx, from: 0, to: 5, count: 3, tenantScopes: ["tenant-a", "tenant-b"]));
    await _recheckAsync(fx, clock);
    fx.Coordinator.FailCounts = new InvalidOperationException("the store is away");

    clock.Advance(TimeSpan.FromSeconds(60));
    await Assert.That(async () => await _recheckAsync(fx, clock)).Throws<InvalidOperationException>();
    var kept = fx.Tracker.PeekPending(fx.OriginId).Count;
    fx.Coordinator.FailCounts = null;
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(fx, clock);

    await Assert.That(kept).IsEqualTo(2).Because("a gap taken for a look that failed is still pending; no checkpoint would find it again");
    await Assert.That(fx.Dispatcher.Published.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Recheck_AndACheckpoint_NeverWorkOnTheSameGapTogetherAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(fx, clock);
    var hold = new TaskCompletionSource();
    fx.Coordinator.HoldCounts = hold.Task;
    clock.Advance(TimeSpan.FromSeconds(60));

    var recheck = _recheckAsync(fx, clock);   // holds the gap, in the middle of its recount
    var checkpoint = fx.Receptor.HandleAsync(_checkpoint(fx, from: 5, to: 5, count: 0, emptyBuckets: true)).AsTask();
    var checkpointWaited = !checkpoint.IsCompleted;
    hold.SetResult();
    await recheck;
    await checkpoint;

    await Assert.That(checkpointWaited).IsTrue().Because("the checkpoint waits for the recheck to finish with the pending gaps");
    await Assert.That(fx.Dispatcher.Published.Count).IsEqualTo(1).Because("one gap is confirmed once");
    await Assert.That(fx.Coordinator.KeptPending[fx.OriginId]).IsEmpty();
  }

  [Test]
  public async Task Recheck_AnotherOriginsGapNotYetDue_IsLeftForItsOwnIntervalAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    var other = TrackedGuid.New().Value;
    await _deficitSeenAsync(fx, clock);
    clock.Advance(TimeSpan.FromSeconds(30));
    fx.Tracker.AddPending(_pendingOf(fx, "tenant-a") with { OriginServiceId = other, OriginServiceName = "other-svc" });
    await _recheckAsync(fx, clock);

    clock.Advance(TimeSpan.FromSeconds(30));
    await _recheckAsync(fx, clock);

    await Assert.That(((IntegrityGapDetected)fx.Dispatcher.Published.Single()).OriginServiceId).IsEqualTo(fx.OriginId);
    await Assert.That(fx.Tracker.PeekPending(other).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Recheck_WithGapDetectionOff_OrWithoutItsServices_DoesNothingAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var off = _fixture(new StreamIntegrityOptions { GapDetectionEnabled = false }, clock: clock);
    off.Tracker.AddPending(_pendingOf(off, "tenant-a"));
    off.Tracker.StampPending(_seenAt.AddHours(-1));

    await _recheckAsync(off, clock);
    await using var bare = new ServiceCollection().BuildServiceProvider();
    await off.Receptor.RecheckPendingGapsAsync(bare, clock.GetUtcNow());

    await Assert.That(off.Coordinator.Reads).IsEmpty().Because("an operator who turned gap detection off gets none of it");
    await Assert.That(off.Tracker.PeekPending(off.OriginId).Count).IsEqualTo(1);
    await Assert.That(async () => await off.Receptor.RecheckPendingGapsAsync(null!, clock.GetUtcNow())).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #3497: A holds the maintainer duty, B takes it over, settles one gap and finds another, and A takes it back. A works from
  /// what the store keeps, not from what it remembers.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-handover</docs>
  [Test]
  public async Task TheDutyTakenBack_ConfirmsNoGapSettledMeanwhile_AndLosesNoneFoundMeanwhileAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var a = _fixture(_reporting(), clock: clock);
    a.Tracker.NoteTenure(1);
    await _deficitSeenAsync(a, clock);   // both instances would read the same store: A pends the window (0, 5]

    var b = _fixture(_reporting(), coordinator: a.Coordinator, clock: clock);
    b.Tracker.NoteTenure(1);
    await _recheckAsync(b, clock);
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(b, clock);
    await b.Receptor.HandleAsync(_checkpoint(a, from: 5, to: 9, count: 2));
    var settledByB = b.Dispatcher.Published.Count;

    a.Tracker.NoteTenure(2);
    await _recheckAsync(a, clock);
    var onReturn = (Published: a.Dispatcher.Published.Count, Kept: a.Coordinator.KeptPending[a.OriginId].Single().FromCommitSequence);
    clock.Advance(TimeSpan.FromSeconds(60));
    await _recheckAsync(a, clock);

    await Assert.That(settledByB).IsEqualTo(1).Because("precondition: B confirmed the first gap");
    await Assert.That(onReturn).IsEqualTo((0, 5L)).Because("the gap B settled is B's news; the gap B found is still kept");
    await Assert.That(((IntegrityGapDetected)a.Dispatcher.Published.Single()).FromCommitSequence).IsEqualTo(5L)
      .Because("A confirms the gap B found, an interval after A first looked at it");
  }

  [Test]
  public async Task Recheck_ThatCouldNotKeepItsResult_KeepsItAtTheNextChangeAsync() {
    var clock = new FakeTimeProvider(_seenAt);
    var fx = _fixture(_reporting(), clock: clock);
    await _deficitSeenAsync(fx, clock);
    fx.Coordinator.FailKeeping = new InvalidOperationException("the store is away");
    clock.Advance(TimeSpan.FromSeconds(60));
    await Assert.That(async () => await _recheckAsync(fx, clock)).Throws<InvalidOperationException>();
    fx.Coordinator.FailKeeping = null;

    await fx.Receptor.HandleAsync(_checkpoint(fx, from: 5, to: 5, count: 0, emptyBuckets: true));

    await Assert.That(fx.Coordinator.KeptPending[fx.OriginId]).IsEmpty()
      .Because("a gap confirmed here and still kept would be confirmed again after a restart");
  }
}
