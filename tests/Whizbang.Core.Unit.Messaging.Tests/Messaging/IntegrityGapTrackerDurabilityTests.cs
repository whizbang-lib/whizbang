// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2104: the gap tracker's known origins and pending gaps survive a restart. A new process loads what the store kept
/// (<see cref="IWorkCoordinator.IntegrityLoadGapTrackerStateAsync"/>) once, before it is read, so the audit knows its
/// origins, liveness keeps its last-seen times, and a gap seen before the restart is confirmed by the next checkpoint.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityGapTracker.cs</code-under-test>
[Category("Messaging")]
public class IntegrityGapTrackerDurabilityTests {
  private static readonly DateTimeOffset _t0 = new(2026, 11, 6, 9, 0, 0, TimeSpan.Zero);

  private static IntegrityGapTracker.PendingGap _gap(Guid origin, string type = "Contracts.TypeX") => new() {
    OriginServiceId = origin,
    OriginServiceName = "origin-svc",
    TenantScope = "tenant-a",
    EventType = type,
    FromCommitSequence = 10,
    ToCommitSequence = 20,
    ExpectedCount = 3,
  };

  private sealed class StoreCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public IntegrityGapTrackerState? State { get; set; }
    public int Loads { get; private set; }
    public Exception? FailFirst { get; set; }

    public Task<IntegrityGapTrackerState?> IntegrityLoadGapTrackerStateAsync(CancellationToken cancellationToken = default) {
      Loads++;
      if (FailFirst is { } failure) {
        FailFirst = null;
        throw failure;
      }
      return Task.FromResult(State);
    }
  }

  [Test]
  public async Task Hydrate_LoadsTheKeptOriginsAndPendingGaps_OnceAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new StoreCoordinator {
      State = new IntegrityGapTrackerState(
        [new IntegrityKnownOrigin(origin, "origin-svc", "origin.requests", _t0)],
        [_gap(origin)]),
    };
    var tracker = new IntegrityGapTracker();

    await tracker.EnsureHydratedAsync(coordinator);
    await tracker.EnsureHydratedAsync(coordinator);

    await Assert.That(coordinator.Loads).IsEqualTo(1).Because("one read per service at startup");
    await Assert.That(tracker.GetOrigins()).IsEquivalentTo([(origin, "origin-svc", (string?)"origin.requests")])
      .Because("the audit knows its origins before any new checkpoint arrives");
    await Assert.That(tracker.GetStaleOrigins(TimeSpan.FromMinutes(3), _t0.AddMinutes(10)).Single().LastSeen).IsEqualTo(_t0)
      .Because("liveness keeps the last-seen time from before the restart");
    await Assert.That(tracker.TakePending(origin).Single()).IsEqualTo(_gap(origin))
      .Because("a gap seen before the restart waits for the next checkpoint to confirm it");
  }

  [Test]
  public async Task Hydrate_NeverOverwritesWhatThisProcessAlreadyLearnedAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new StoreCoordinator {
      State = new IntegrityGapTrackerState(
        [new IntegrityKnownOrigin(origin, "old-name", "old.topic", _t0)],
        [_gap(origin)]),
    };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _t0.AddMinutes(5), "origin.requests");
    tracker.AddPending(_gap(origin));

    await tracker.EnsureHydratedAsync(coordinator);

    await Assert.That(tracker.GetRequestTopic(origin)).IsEqualTo("origin.requests").Because("the live checkpoint is newer");
    await Assert.That(tracker.TakePending(origin).Count).IsEqualTo(1).Because("a pending gap is not added twice");
  }

  [Test]
  public async Task Hydrate_AFailedLoad_IsRetriedByTheNextCaller_NotLatchedAsync() {
    var origin = TrackedGuid.New().Value;
    var coordinator = new StoreCoordinator {
      FailFirst = new InvalidOperationException("store unavailable"),
      State = new IntegrityGapTrackerState([new IntegrityKnownOrigin(origin, "origin-svc", null, _t0)], []),
    };
    var tracker = new IntegrityGapTracker();

    await Assert.That(async () => await tracker.EnsureHydratedAsync(coordinator)).Throws<InvalidOperationException>();
    await tracker.EnsureHydratedAsync(coordinator);

    await Assert.That(tracker.GetOrigins().Single().OriginServiceId).IsEqualTo(origin)
      .Because("a failed load must not mark the tracker loaded, or every later read trusts an empty state");
  }

  [Test]
  public async Task Hydrate_AStoreThatKeepsNothing_LeavesTheTrackerAsItIsAsync() {
    var tracker = new IntegrityGapTracker();

    await tracker.EnsureHydratedAsync(new StoreCoordinator { State = null });

    await Assert.That(tracker.GetOrigins()).IsEmpty();
  }

  [Test]
  public async Task PeekPending_ReturnsAnOriginsPendingGaps_WithoutTakingThemAsync() {
    var origin = TrackedGuid.New().Value;
    var tracker = new IntegrityGapTracker();
    tracker.AddPending(_gap(origin));
    tracker.AddPending(_gap(TrackedGuid.New().Value));

    await Assert.That(tracker.PeekPending(origin).Single()).IsEqualTo(_gap(origin));
    await Assert.That(tracker.TakePending(origin).Count).IsEqualTo(1).Because("peeking takes nothing");
  }

  [Test]
  public async Task EnsureHydrated_RefusesANullCoordinatorAsync() {
    await Assert.That(async () => await new IntegrityGapTracker().EnsureHydratedAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Hydrate_KeepsAtMostTheBoundOfPendingGapsAsync() {
    var origin = TrackedGuid.New().Value;
    var kept = Enumerable.Range(0, 1_001).Select(i => _gap(origin) with { FromCommitSequence = i }).ToList();
    var tracker = new IntegrityGapTracker();

    await tracker.EnsureHydratedAsync(new StoreCoordinator { State = new IntegrityGapTrackerState([], kept) });

    await Assert.That(tracker.TakePending(origin).Count).IsEqualTo(1_000)
      .Because("the kept set loads within the same bound the live tracker keeps");
  }

  // ── #3497: the maintainer duty changes hands ──

  [Test]
  public async Task ANewTenure_ReloadsThePendingGaps_AndTakesTheNewerCheckpointTimesAsync() {
    var (origin, known) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var coordinator = new StoreCoordinator {
      State = new IntegrityGapTrackerState([new IntegrityKnownOrigin(origin, "origin-svc", "old.topic", _t0)], [_gap(origin, "Contracts.Settled")]),
    };
    var tracker = new IntegrityGapTracker();
    tracker.NoteTenure(1);
    await tracker.EnsureHydratedAsync(coordinator);
    tracker.RecordCheckpoint(known, "known-svc", _t0.AddMinutes(9), "known.requests");
    tracker.NoteTenure(1);
    await tracker.EnsureHydratedAsync(coordinator);
    var loadsWithinTheTenure = coordinator.Loads;

    // Another instance held the duty: it settled the one gap, found another, and heard from the origins since.
    coordinator.State = new IntegrityGapTrackerState(
      [new IntegrityKnownOrigin(origin, "origin-svc", null, _t0.AddMinutes(30)), new IntegrityKnownOrigin(known, "known-svc", "older.requests", _t0)],
      [_gap(origin, "Contracts.Found")]);
    tracker.NoteTenure(2);
    await tracker.EnsureHydratedAsync(coordinator);

    await Assert.That(loadsWithinTheTenure).IsEqualTo(1);
    await Assert.That(tracker.PeekPending(origin).Select(g => g.EventType)).IsEquivalentTo(["Contracts.Found"]);
    var stale = tracker.GetStaleOrigins(TimeSpan.FromMinutes(1), _t0.AddHours(1)).ToDictionary(o => o.OriginServiceId, o => o.LastSeen);
    await Assert.That(stale[origin]).IsEqualTo(_t0.AddMinutes(30)).Because("the other instance heard from it later than this one did");
    await Assert.That(stale[known]).IsEqualTo(_t0.AddMinutes(9)).Because("what is known here from a later checkpoint stays");
    await Assert.That(tracker.GetRequestTopic(origin)).IsEqualTo("old.topic").Because("a row with no address does not erase the known one");
    await Assert.That(tracker.GetRequestTopic(known)).IsEqualTo("known.requests");
  }

  [Test]
  public async Task TheFirstTenureOfAProcess_ForgetsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var tracker = new IntegrityGapTracker();
    tracker.AddPending(_gap(origin));

    tracker.NoteTenure(1);

    await Assert.That(tracker.PeekPending(origin).Count).IsEqualTo(1);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]   // asked for before the process knew any tenure
  public async Task ALoadStartedInAnEarlierTenure_IsReadAgain_NotAppliedAsync(bool beforeAnyTenure) {
    var origin = TrackedGuid.New().Value;
    var coordinator = new HeldStoreCoordinator();
    var tracker = new IntegrityGapTracker();
    if (!beforeAnyTenure) {
      tracker.NoteTenure(1);
    }
    var loading = tracker.EnsureHydratedAsync(coordinator);

    tracker.NoteTenure(2);
    coordinator.Answers[0].SetResult(new IntegrityGapTrackerState([], [_gap(origin, "Contracts.Settled")]));
    await coordinator.SecondAsked.Task;
    coordinator.Answers[1].SetResult(new IntegrityGapTrackerState([], [_gap(origin, "Contracts.Found")]));
    await loading;

    await Assert.That(tracker.PeekPending(origin).Select(g => g.EventType)).IsEquivalentTo(["Contracts.Found"])
      .Because("an answer asked for before the duty changed hands may be from before the other instance's work");
  }

  /// <summary>A store whose first two loads are answered by the test.</summary>
  private sealed class HeldStoreCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    private int _asked;
    // Continuations run inline on purpose: the test answers each load itself, so every step happens on the test's own
    // thread, in the order the test writes it.
    public TaskCompletionSource<IntegrityGapTrackerState?>[] Answers { get; } = [new(), new()];
    public TaskCompletionSource SecondAsked { get; } = new();

    public Task<IntegrityGapTrackerState?> IntegrityLoadGapTrackerStateAsync(CancellationToken cancellationToken = default) {
      var n = Interlocked.Increment(ref _asked);
      if (n == 2) {
        SecondAsked.SetResult();
      }
      return Answers[n - 1].Task;
    }
  }

  [Test]
  public async Task UnkeptChanges_AreWhatTheStoreDoesNotKnow_UntilMarkedKeptAsync() {
    var (origin, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var tracker = new IntegrityGapTracker();
    await tracker.EnsureHydratedAsync(new StoreCoordinator {
      State = new IntegrityGapTrackerState([], [_gap(origin, "Contracts.Kept"), _gap(origin, "Contracts.Settled"), _gap(other)]),
    });
    await Assert.That(_unkept(tracker, origin)).IsEqualTo((0, 0)).Because("what was loaded is kept");
    _ = tracker.TakePending(origin);
    tracker.AddPending(_gap(origin, "Contracts.Kept"));
    tracker.AddPending(_gap(origin, "Contracts.Found"));
    tracker.AddPending(_gap(origin, "Contracts.Found"));   // a delivery handled twice sees the deficit twice

    var (settled, found) = tracker.GetUnkeptChanges(origin);
    var again = _unkept(tracker, origin);
    tracker.MarkKept(settled, found);

    await Assert.That(settled.Select(g => g.EventType)).IsEquivalentTo(["Contracts.Settled"]);
    await Assert.That(found.Select(g => g.EventType)).IsEquivalentTo(["Contracts.Found"]);
    await Assert.That(again).IsEqualTo((1, 1)).Because("a write that failed is made good by the next");
    await Assert.That(_unkept(tracker, origin)).IsEqualTo((0, 0));
    await Assert.That(_unkept(tracker, other)).IsEqualTo((0, 0));
  }

  private static (int Settled, int Found) _unkept(IntegrityGapTracker tracker, Guid origin) {
    var (settled, found) = tracker.GetUnkeptChanges(origin);
    return (settled.Count, found.Count);
  }
}
