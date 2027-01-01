// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Stream-integrity Phase B: the consumer-side gap state — pending deficits are per-origin and
/// taken exactly once (two-cycle confirmation), and checkpoint liveness surfaces origins that
/// stopped checkpointing.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityGapTracker.cs</code-under-test>
[Category("Messaging")]
public class IntegrityGapTrackerTests {

  [Test]
  public async Task TakePending_ReturnsAndRemovesOnlyThatOriginAsync() {
    var tracker = new IntegrityGapTracker();
    var originA = TrackedGuid.New().Value;
    var originB = TrackedGuid.New().Value;
    tracker.AddPending(_gap(originA, "Contracts.TypeX"));
    tracker.AddPending(_gap(originA, "Contracts.TypeY"));
    tracker.AddPending(_gap(originB, "Contracts.TypeX"));

    var taken = tracker.TakePending(originA);

    await Assert.That(taken.Count).IsEqualTo(2);
    await Assert.That(tracker.TakePending(originA)).IsEmpty()
      .Because("pendings are taken exactly once — the next checkpoint either confirms or clears them.");
    await Assert.That(tracker.TakePending(originB).Count).IsEqualTo(1)
      .Because("another origin's pendings are untouched.");
  }

  [Test]
  public async Task GetStaleOrigins_SurfacesOnlyOriginsPastTheThresholdAsync() {
    var tracker = new IntegrityGapTracker();
    var fresh = TrackedGuid.New().Value;
    var stale = TrackedGuid.New().Value;
    var now = DateTimeOffset.UtcNow;
    tracker.RecordCheckpoint(fresh, "fresh-svc", now - TimeSpan.FromSeconds(30));
    tracker.RecordCheckpoint(stale, "stale-svc", now - TimeSpan.FromMinutes(10));

    var staleOrigins = tracker.GetStaleOrigins(TimeSpan.FromMinutes(3), now);

    await Assert.That(staleOrigins.Count).IsEqualTo(1);
    await Assert.That(staleOrigins[0].OriginServiceId).IsEqualTo(stale)
      .Because("an origin silent past 3x the interval can no longer be verified — the liveness alarm.");
    await Assert.That(staleOrigins[0].OriginServiceName).IsEqualTo("stale-svc");
  }

  private static IntegrityGapTracker.PendingGap _gap(Guid origin, string eventType) => new() {
    OriginServiceId = origin,
    OriginServiceName = "origin-svc",
    TenantScope = "tenant-a",
    EventType = eventType,
    FromCommitSequence = 0,
    ToCommitSequence = 10,
    ExpectedCount = 3,
  };
  [Test]
  public async Task RecordCheckpoint_StoresOriginRequestTopic_LatestWinsAsync() {
    // Directed integrity requests (manifest / redelivery / drill-down) must publish to a topic
    // the ORIGIN actually consumes — the origin carries that address on its checkpoint, and the
    // tracker is where the audit looks it up. Guessing with the REQUESTER's own destination sent
    // requests to topics the origin never subscribed to (observed live: six requests, zero
    // origin receipts).
    var tracker = new IntegrityGapTracker();
    var origin = Guid.NewGuid();

    tracker.RecordCheckpoint(origin, "origin-svc", DateTimeOffset.UtcNow, "origin.requests.v1");
    tracker.RecordCheckpoint(origin, "origin-svc", DateTimeOffset.UtcNow, "origin.requests.v2");

    var origins = tracker.GetOrigins();
    await Assert.That(origins.Count).IsEqualTo(1);
    await Assert.That(origins[0].RequestTopic).IsEqualTo("origin.requests.v2")
      .Because("the newest checkpoint's address wins — origins may re-home across deploys.");
    await Assert.That(tracker.GetRequestTopic(origin)).IsEqualTo("origin.requests.v2");
    await Assert.That(tracker.GetRequestTopic(Guid.NewGuid())).IsNull()
      .Because("an unknown origin has no address — callers fall back.");
  }

  [Test]
  public async Task MarkConfirmed_FirstTimeTrue_RepeatFalse_ClearRearmsAsync() {
    var tracker = new IntegrityGapTracker();
    var gap = new IntegrityGapTracker.PendingGap {
      OriginServiceId = Guid.NewGuid(),
      OriginServiceName = "origin",
      TenantScope = "t",
      EventType = "E",
      FromCommitSequence = 10,
      ToCommitSequence = 20,
      ExpectedCount = 4,
    };

    await Assert.That(tracker.MarkConfirmed(gap)).IsTrue()
      .Because("the first confirmation of a window earns the operator warning");
    await Assert.That(tracker.MarkConfirmed(gap)).IsFalse()
      .Because("re-confirmations of the SAME window must not re-warn — one condition, one line");

    tracker.ClearConfirmed(gap);
    await Assert.That(tracker.MarkConfirmed(gap)).IsTrue()
      .Because("a window that healed and then genuinely regressed is a NEW condition — it warns again");
  }

  [Test]
  public async Task MarkConfirmed_DistinguishesWindowsAndTypesAsync() {
    var tracker = new IntegrityGapTracker();
    var origin = Guid.NewGuid();
    IntegrityGapTracker.PendingGap gap(string type, long to) => new() {
      OriginServiceId = origin,
      OriginServiceName = "origin",
      TenantScope = "t",
      EventType = type,
      FromCommitSequence = 0,
      ToCommitSequence = to,
      ExpectedCount = 1,
    };

    await Assert.That(tracker.MarkConfirmed(gap("A", 5))).IsTrue();
    await Assert.That(tracker.MarkConfirmed(gap("B", 5))).IsTrue()
      .Because("a different event type in the same window is its own condition");
    await Assert.That(tracker.MarkConfirmed(gap("A", 9))).IsTrue()
      .Because("the same type in a different window is its own condition");
  }

  // ── #3497: pending gaps rechecked without their origin's next checkpoint ──

  private static readonly DateTimeOffset _t0 = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _interval = TimeSpan.FromSeconds(60);

  [Test]
  public async Task DuePending_IsAGapTimedAnIntervalAgo_AndNeverOneNotTimedAsync() {
    var tracker = new IntegrityGapTracker();
    var origin = TrackedGuid.New().Value;
    tracker.AddPending(_gap(origin, "Contracts.TypeX"));
    tracker.AddPending(_gap(origin, "Contracts.TypeY"));

    await Assert.That(tracker.GetOriginsWithDuePending(_t0.AddYears(1), _interval)).IsEmpty()
      .Because("a gap nobody timed has no first sight to measure an interval from");

    tracker.StampPending(_t0);
    await Assert.That(tracker.GetOriginsWithDuePending(_t0.AddSeconds(59), _interval)).IsEmpty();
    await Assert.That(tracker.GetOriginsWithDuePending(_t0.AddSeconds(60), _interval)).IsEquivalentTo([(origin, "origin-svc")])
      .Because("two due gaps of one origin are one origin to recheck");
  }

  [Test]
  public async Task TakeDuePending_TakesOnlyTheOriginsDueGapsAsync() {
    var tracker = new IntegrityGapTracker();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    tracker.AddPending(_gap(origin, "Contracts.Early"));
    tracker.AddPending(_gap(other, "Contracts.Early"));
    tracker.StampPending(_t0);
    tracker.AddPending(_gap(origin, "Contracts.Late"));
    tracker.StampPending(_t0.AddSeconds(30));
    tracker.AddPending(_gap(origin, "Contracts.NotTimed"));

    var taken = tracker.TakeDuePending(origin, _t0.AddSeconds(60), _interval);

    await Assert.That(taken.Select(g => g.EventType)).IsEquivalentTo(["Contracts.Early"]);
    await Assert.That(tracker.PeekPending(origin).Select(g => g.EventType)).IsEquivalentTo(["Contracts.Late", "Contracts.NotTimed"])
      .Because("a gap first seen later waits for its own interval");
    await Assert.That(tracker.PeekPending(other).Count).IsEqualTo(1);
  }

  [Test]
  public async Task StampPending_KeepsTheTimeOfAGapAlreadyTimedAsync() {
    var tracker = new IntegrityGapTracker();
    var origin = TrackedGuid.New().Value;
    tracker.AddPending(_gap(origin, "Contracts.TypeX"));
    tracker.StampPending(_t0);

    tracker.StampPending(_t0.AddSeconds(45));   // the drain passes every 15 seconds and times what is new

    await Assert.That(tracker.TakeDuePending(origin, _t0.AddSeconds(60), _interval).Count).IsEqualTo(1)
      .Because("a later pass must not start the wait over, or the gap is never due");
  }

  [Test]
  public async Task BeginConfirmation_ASecondCaller_WaitsForTheFirstToEndAsync() {
    var tracker = new IntegrityGapTracker();
    var first = await tracker.BeginConfirmationAsync();

    var second = tracker.BeginConfirmationAsync();
    await Assert.That(second.IsCompleted).IsFalse().Because("a checkpoint and the recheck never work on the pending gaps together");

    first.Dispose();
    (await second).Dispose();
    using var canceled = new CancellationTokenSource();
    using var held = await tracker.BeginConfirmationAsync();
    var waiting = tracker.BeginConfirmationAsync(canceled.Token);
    await canceled.CancelAsync();
    await Assert.That(async () => await waiting).Throws<OperationCanceledException>().Because("a stopping host does not wait for its turn");
  }

  [Test]
  public async Task ConfirmationBudget_ARecheckAddsNoSecondBudgetToAnIntervalAsync() {
    var tracker = new IntegrityGapTracker();
    var origin = TrackedGuid.New().Value;

    var checkpoint = tracker.GetConfirmationBudget(origin, _t0, _interval, fromCheckpoint: true);
    checkpoint.RepairsRequested = 3;
    await Assert.That(tracker.GetConfirmationBudget(origin, _t0.AddSeconds(59), _interval, fromCheckpoint: false).RepairsRequested).IsEqualTo(3)
      .Because("a recheck inside the interval spends what the checkpoint left");

    var recheck = tracker.GetConfirmationBudget(origin, _t0.AddSeconds(60), _interval, fromCheckpoint: false);
    await Assert.That(recheck.RepairsRequested).IsEqualTo(0).Because("an interval later the origin has a budget again");
    recheck.RepairsRequested = 2;
    recheck.ReportsPublished = 4;
    var following = tracker.GetConfirmationBudget(origin, _t0.AddSeconds(90), _interval, fromCheckpoint: true);
    await Assert.That((following.RepairsRequested, following.ReportsPublished)).IsEqualTo((2, 4))
      .Because("a checkpoint right after a recheck does not double the interval's repairs");

    var next = tracker.GetConfirmationBudget(origin, _t0.AddSeconds(120), _interval, fromCheckpoint: true);
    await Assert.That(next.RepairsRequested).IsEqualTo(0);
    next.RepairsRequested = 1;
    await Assert.That(tracker.GetConfirmationBudget(origin, _t0.AddSeconds(121), _interval, fromCheckpoint: true).RepairsRequested).IsEqualTo(0)
      .Because("each received checkpoint has its own budget, as before");
    await Assert.That(tracker.GetConfirmationBudget(TrackedGuid.New().Value, _t0.AddSeconds(121), _interval, fromCheckpoint: false).StartedByCheckpoint)
      .IsFalse().Because("another origin's budget is its own");
  }
}
