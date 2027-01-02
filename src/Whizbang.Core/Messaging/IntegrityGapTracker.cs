// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Stream-integrity Phase B: the consumer-side gap state — per-origin PENDING deficits awaiting
/// two-cycle confirmation, and per-origin checkpoint liveness. Held in memory and kept by the store (#2104): the
/// checkpoint receptor writes each origin's checkpoint and its pending set, and a new process loads both once
/// (<see cref="EnsureHydratedAsync"/>), so a restart neither forgets its origins nor delays a confirmation. A pending
/// deficit that heals in flight simply never confirms. Bounded: pending entries are capped; overflow drops the OLDEST pending
/// (it re-detects on a later cycle if still real).
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "The only disposable field is a SemaphoreSlim used as an async lock; it allocates nothing to release unless AvailableWaitHandle is read, which this type never does.")]
public sealed class IntegrityGapTracker {
  /// <summary>One deficit awaiting confirmation: on its origin's next checkpoint, or by the recheck an interval later (#3497).</summary>
  public sealed record PendingGap {
    /// <summary>The origin the deficit is against.</summary>
    public required Guid OriginServiceId { get; init; }
    /// <summary>The origin's logical name (the repair Target).</summary>
    public required string OriginServiceName { get; init; }
    /// <summary>Tenant scope of the deficit bucket (null = unscoped).</summary>
    public string? TenantScope { get; init; }
    /// <summary>Event type of the deficit bucket.</summary>
    public required string EventType { get; init; }
    /// <summary>Exclusive window floor.</summary>
    public required long FromCommitSequence { get; init; }
    /// <summary>Inclusive window watermark.</summary>
    public required long ToCommitSequence { get; init; }
    /// <summary>The origin's emission count for the bucket.</summary>
    public required int ExpectedCount { get; init; }
  }

  private const int MAX_PENDING = 1_000;
  private const int MAX_CONFIRMED_KEYS = 10_000;
  private readonly Lock _lock = new();
  // Each pending gap with when it was last timed (#3497); null until the recheck first sees it.
  private readonly List<(PendingGap Gap, DateTimeOffset? TimedAt)> _pending = [];
  private readonly HashSet<string> _confirmedWindows = [];
  private readonly ConcurrentDictionary<Guid, (string Name, DateTimeOffset LastSeen, string? RequestTopic)> _origins = new();
  private readonly Dictionary<Guid, ConfirmationBudget> _budgets = [];
  private readonly System.Threading.SemaphoreSlim _turn = new(1, 1);
  private System.Threading.Tasks.Task? _hydrating;
  private bool _hydrated;
  // #3497: what the store is known to hold, as this instance loaded or wrote it.
  private readonly HashSet<PendingGap> _kept = [];
  private long? _tenure;

  /// <summary>Records a checkpoint arrival for liveness accounting. <paramref name="requestTopic"/>
  /// is the origin-carried address directed integrity requests publish to (newest wins; null keeps
  /// the last known address so an older-version origin doesn't erase it).</summary>
  public void RecordCheckpoint(Guid originServiceId, string originServiceName, DateTimeOffset now, string? requestTopic = null) =>
    _origins.AddOrUpdate(
      originServiceId,
      _ => (originServiceName, now, requestTopic),
      (_, prior) => (originServiceName, now, requestTopic ?? prior.RequestTopic));

  /// <summary>The origin-carried request address, or null when the origin never announced one.</summary>
  public string? GetRequestTopic(Guid originServiceId) =>
    _origins.TryGetValue(originServiceId, out var entry) ? entry.RequestTopic : null;

  /// <summary>Adds a deficit awaiting confirmation: on the origin's NEXT checkpoint, or, when none comes, by the recheck one
  /// checkpoint interval after it is timed (<see cref="StampPending"/>, #3497).</summary>
  public void AddPending(PendingGap gap) {
    ArgumentNullException.ThrowIfNull(gap);
    lock (_lock) {
      if (_pending.Count >= MAX_PENDING) {
        _pending.RemoveAt(0);
      }
      _pending.Add((gap, null));
    }
  }

  /// <summary>
  /// Marks a window as confirmed and reports whether this is its FIRST confirmation — the
  /// once-per-window warning gate (#667). Re-confirmations of the same window return false
  /// so the operator log carries one line per condition, not one per checkpoint cycle.
  /// Bounded: at the cap the set resets (worst case a long-lived gap re-warns once).
  /// </summary>
  public bool MarkConfirmed(PendingGap gap) {
    ArgumentNullException.ThrowIfNull(gap);
    lock (_lock) {
      if (_confirmedWindows.Count >= MAX_CONFIRMED_KEYS) {
        _confirmedWindows.Clear();
      }
      return _confirmedWindows.Add(_windowKey(gap));
    }
  }

  /// <summary>Clears a window's confirmation memory when it heals, so a genuine regression
  /// of the same window warns again.</summary>
  public void ClearConfirmed(PendingGap gap) {
    ArgumentNullException.ThrowIfNull(gap);
    lock (_lock) {
      _confirmedWindows.Remove(_windowKey(gap));
    }
  }

  private static string _windowKey(PendingGap gap) =>
    $"{gap.OriginServiceId:N}|{gap.TenantScope}|{gap.EventType}|{gap.FromCommitSequence}|{gap.ToCommitSequence}";

  /// <summary>Removes and returns every pending deficit against the given origin.</summary>
  public IReadOnlyList<PendingGap> TakePending(Guid originServiceId) => _take(p => p.Gap.OriginServiceId == originServiceId);

  private List<PendingGap> _take(Predicate<(PendingGap Gap, DateTimeOffset? TimedAt)> wanted) {
    lock (_lock) {
      List<PendingGap> taken = [.. _pending.Where(p => wanted(p)).Select(p => p.Gap)];
      _ = _pending.RemoveAll(wanted);
      return taken;
    }
  }

  // A gap never timed is not due: its interval has not started.
  private static bool _isDue(DateTimeOffset? timedAt, DateTimeOffset now, TimeSpan interval) => timedAt is { } at && now - at >= interval;

  /// <summary>
  /// #3497: waits until no other confirmation runs over this tracker, then holds that turn until the returned hold is
  /// disposed. A received checkpoint and the recheck (<see cref="IIntegrityGapRecheck"/>) each take the turn from reading
  /// the pending gaps to keeping what is left of them, so neither works on a gap the other holds or keeps a set the other
  /// has changed.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The hold on the turn.</returns>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:BeginConfirmation_ASecondCaller_WaitsForTheFirstToEndAsync</tests>
  public async System.Threading.Tasks.Task<IDisposable> BeginConfirmationAsync(System.Threading.CancellationToken cancellationToken = default) {
    await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
    return new ConfirmationTurn(_turn);
  }

  /// <summary>
  /// #3497: the origins with a pending gap that is due: one <paramref name="interval"/> or more has passed since it was
  /// timed (<see cref="StampPending"/>). A gap never timed is not due. Takes nothing.
  /// </summary>
  /// <param name="now">The current time, on the clock the gaps were timed by.</param>
  /// <param name="interval">How long a gap waits between two looks.</param>
  /// <returns>Each origin once, with its name.</returns>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:DuePending_IsAGapTimedAnIntervalAgo_AndNeverOneNotTimedAsync</tests>
  public IReadOnlyList<(Guid OriginServiceId, string OriginServiceName)> GetOriginsWithDuePending(DateTimeOffset now, TimeSpan interval) {
    lock (_lock) {
      return [.. _pending.Where(p => _isDue(p.TimedAt, now, interval)).DistinctBy(p => p.Gap.OriginServiceId)
        .Select(p => (p.Gap.OriginServiceId, p.Gap.OriginServiceName))];
    }
  }

  /// <summary>#3497: removes and returns the origin's pending gaps that are due, leaving the ones that are not.</summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="now">The current time, on the clock the gaps were timed by.</param>
  /// <param name="interval">How long a gap waits between two looks.</param>
  /// <returns>The gaps taken.</returns>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:TakeDuePending_TakesOnlyTheOriginsDueGapsAsync</tests>
  public IReadOnlyList<PendingGap> TakeDuePending(Guid originServiceId, DateTimeOffset now, TimeSpan interval) =>
    _take(p => p.Gap.OriginServiceId == originServiceId && _isDue(p.TimedAt, now, interval));

  /// <summary>
  /// #3497: times every pending gap not timed yet (first seen, deferred, or loaded after a restart) at
  /// <paramref name="now"/>; the recheck looks at it one interval later.
  /// </summary>
  /// <param name="now">The current time.</param>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:StampPending_KeepsTheTimeOfAGapAlreadyTimedAsync</tests>
  public void StampPending(DateTimeOffset now) {
    lock (_lock) {
      for (var i = 0; i < _pending.Count; i++) {
        _pending[i] = (_pending[i].Gap, _pending[i].TimedAt ?? now);
      }
    }
  }

  /// <summary>
  /// #3497: what the origin's confirmations may still spend of the per-checkpoint caps
  /// (<see cref="StreamIntegrityOptions.MaxAutoRepairRequestsPerCheckpoint"/>,
  /// <see cref="StreamIntegrityOptions.MaxGapReportsPerCheckpoint"/>). A checkpoint starts a new budget and a recheck
  /// draws on the current one, so the recheck adds no second budget to an interval: a recheck starts one only when the
  /// current is an interval old, and a checkpoint that follows within that interval draws on it too.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <param name="now">The current time.</param>
  /// <param name="interval">The checkpoint interval a budget covers.</param>
  /// <param name="fromCheckpoint">True when a received checkpoint confirms; false for the recheck.</param>
  /// <returns>The budget to spend from.</returns>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:ConfirmationBudget_ARecheckAddsNoSecondBudgetToAnIntervalAsync</tests>
  public ConfirmationBudget GetConfirmationBudget(Guid originServiceId, DateTimeOffset now, TimeSpan interval, bool fromCheckpoint) {
    lock (_lock) {
      if (_budgets.TryGetValue(originServiceId, out var current) && now - current.StartedAt < interval
          && !(fromCheckpoint && current.StartedByCheckpoint)) {
        return current;
      }
      var started = new ConfirmationBudget(now, fromCheckpoint);
      _budgets[originServiceId] = started;
      return started;
    }
  }

  /// <summary>#3497: what one origin's confirmations have spent in the current budget (<see cref="GetConfirmationBudget"/>).</summary>
  /// <param name="startedAt">When the budget started.</param>
  /// <param name="startedByCheckpoint">Whether a received checkpoint started it.</param>
  /// <docs>resilience/stream-integrity#a-pending-gap-is-rechecked-without-a-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerTests.cs:ConfirmationBudget_ARecheckAddsNoSecondBudgetToAnIntervalAsync</tests>
  public sealed class ConfirmationBudget(DateTimeOffset startedAt, bool startedByCheckpoint) {
    /// <summary>When the budget started.</summary>
    public DateTimeOffset StartedAt { get; } = startedAt;

    /// <summary>Whether a received checkpoint started it; the recheck started it otherwise.</summary>
    public bool StartedByCheckpoint { get; } = startedByCheckpoint;

    /// <summary>Repair requests sent from it.</summary>
    public int RepairsRequested { get; set; }

    /// <summary>Gap reports published from it.</summary>
    public int ReportsPublished { get; set; }
  }

  // Disposing the hold passes the turn on.
  private sealed class ConfirmationTurn(System.Threading.SemaphoreSlim turn) : IDisposable {
    public void Dispose() => turn.Release();
  }

  /// <summary>Every origin this consumer has seen a checkpoint from — the deep audit's origin set
  /// (an origin that never checkpoints is already a liveness alarm, not an audit target).</summary>
  public IReadOnlyList<(Guid OriginServiceId, string OriginServiceName, string? RequestTopic)> GetOrigins() =>
    [.. _origins.Select(kv => (kv.Key, kv.Value.Name, kv.Value.RequestTopic))];

  /// <summary>
  /// Origins whose last checkpoint is older than <paramref name="staleAfter"/> — the liveness
  /// alarm surface ("the origin stopped checkpointing", 3× interval by convention).
  /// </summary>
  public IReadOnlyList<(Guid OriginServiceId, string OriginServiceName, DateTimeOffset LastSeen)> GetStaleOrigins(
      TimeSpan staleAfter, DateTimeOffset now) =>
    [.. _origins
      .Where(kv => now - kv.Value.LastSeen > staleAfter)
      .Select(kv => (kv.Key, kv.Value.Name, kv.Value.LastSeen))];

  /// <summary>#2104: the origin's pending gaps, without taking them; what the store keeps after a checkpoint.</summary>
  /// <param name="originServiceId">The origin.</param>
  /// <returns>Its pending gaps.</returns>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-restart</docs>
  public IReadOnlyList<PendingGap> PeekPending(Guid originServiceId) {
    lock (_lock) {
      return [.. _pending.Where(p => p.Gap.OriginServiceId == originServiceId).Select(p => p.Gap)];
    }
  }

  /// <summary>
  /// #3497: says which tenure of the maintainer duty this instance works in. A tenure other than the one before means
  /// another instance may have held the duty in between, so the pending gaps held here are forgotten and the next
  /// <see cref="EnsureHydratedAsync"/> reads what the store keeps. The first tenure of a process forgets nothing.
  /// <see cref="Whizbang.Core.Startup.MaintainerDuty"/> says it each time a worker asks whose turn it is.
  /// </summary>
  /// <param name="tenure">The tenure (<see cref="Whizbang.Core.Startup.DutyHolderWorker.TenureOf"/>).</param>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-handover</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerDurabilityTests.cs:ANewTenure_ReloadsThePendingGaps_AndTakesTheNewerCheckpointTimesAsync</tests>
  public void NoteTenure(long tenure) {
    lock (_lock) {
      if (_tenure == tenure) {
        return;
      }
      if (_tenure is not null) {
        _pending.Clear();
        _kept.Clear();
        _hydrated = false;
      }
      _hydrating = null;   // a load asked for before this is not applied, so nobody waits for it again
      _tenure = tenure;
    }
  }

  /// <summary>
  /// #3497: how the origin's pending gaps differ from what this tracker last knew the store to hold: the rows to remove and
  /// the rows to add. Only these are written, so a row another instance wrote is never touched, and a write that failed is
  /// made good by the next.
  /// </summary>
  /// <param name="originServiceId">The origin.</param>
  /// <returns>The gaps no longer pending and the gaps newly pending, each once.</returns>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-handover</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerDurabilityTests.cs:UnkeptChanges_AreWhatTheStoreDoesNotKnow_UntilMarkedKeptAsync</tests>
  public (IReadOnlyList<PendingGap> Settled, IReadOnlyList<PendingGap> Found) GetUnkeptChanges(Guid originServiceId) {
    lock (_lock) {
      HashSet<PendingGap> pending = [.. _pending.Where(p => p.Gap.OriginServiceId == originServiceId).Select(p => p.Gap)];
      return ([.. _kept.Where(k => k.OriginServiceId == originServiceId && !pending.Contains(k))], [.. pending.Where(p => !_kept.Contains(p))]);
    }
  }

  /// <summary>#3497: the store now holds these changes (<see cref="GetUnkeptChanges"/>).</summary>
  /// <param name="settled">The gaps removed.</param>
  /// <param name="found">The gaps added.</param>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-handover</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerDurabilityTests.cs:UnkeptChanges_AreWhatTheStoreDoesNotKnow_UntilMarkedKeptAsync</tests>
  public void MarkKept(IReadOnlyList<PendingGap> settled, IReadOnlyList<PendingGap> found) {
    ArgumentNullException.ThrowIfNull(settled);
    ArgumentNullException.ThrowIfNull(found);
    lock (_lock) {
      _kept.ExceptWith(settled);
      _kept.UnionWith(found);
    }
  }

  /// <summary>
  /// #2104: loads what the store kept of this tracker (<see cref="IWorkCoordinator.IntegrityLoadGapTrackerStateAsync"/>)
  /// once per process, and again in each new tenure of the maintainer duty (<see cref="NoteTenure"/>, #3497), before the
  /// first read that needs it: the known origins with their last checkpoint times, and the pending gaps. Of an origin known
  /// both here and there, the later checkpoint wins. A load that throws
  /// leaves the tracker unloaded, so the next caller tries again; a store that keeps nothing (null) counts as loaded.
  /// </summary>
  /// <param name="coordinator">The store.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <docs>resilience/stream-integrity#the-gap-tracker-survives-a-restart</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityGapTrackerDurabilityTests.cs</tests>
  public async System.Threading.Tasks.Task EnsureHydratedAsync(
      IWorkCoordinator coordinator, System.Threading.CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(coordinator);
    while (_loading(coordinator, cancellationToken) is { } loading) {
      try {
        await loading.ConfigureAwait(false);
      } catch {
        lock (_lock) {
          _hydrating = null;   // a failed load is not a load: the next caller tries again
        }
        throw;
      }
    }
  }

  // The load to wait for, shared by concurrent readers; null once what the store keeps is loaded.
  private System.Threading.Tasks.Task? _loading(IWorkCoordinator coordinator, System.Threading.CancellationToken cancellationToken) {
    lock (_lock) {
      return _hydrated ? null : _hydrating ??= _loadAsync(coordinator, _tenure, cancellationToken);
    }
  }

  private async System.Threading.Tasks.Task _loadAsync(
      IWorkCoordinator coordinator, long? tenure, System.Threading.CancellationToken cancellationToken) {
    var state = await coordinator.IntegrityLoadGapTrackerStateAsync(cancellationToken).ConfigureAwait(false);
    lock (_lock) {
      if (_tenure != tenure) {
        return;   // #3497: asked for before the duty changed hands, so it may predate the other instance's work
      }
      if (state is not null) {
        _hydrate(state);
      }
      _hydrated = true;
    }
  }

  private void _hydrate(IntegrityGapTrackerState state) {
    foreach (var origin in state.Origins) {
      _ = _origins.AddOrUpdate(
        origin.OriginServiceId,
        _ => (origin.OriginServiceName, origin.LastCheckpointAt, origin.RequestTopic),
        (_, known) => origin.LastCheckpointAt > known.LastSeen
          ? (origin.OriginServiceName, origin.LastCheckpointAt, origin.RequestTopic ?? known.RequestTopic)
          : known);
    }
    foreach (var gap in state.Pending) {
      if (!_pending.Exists(p => p.Gap == gap)) {
        if (_pending.Count >= MAX_PENDING) {
          break;
        }
        _pending.Add((gap, null));
      }
      _ = _kept.Add(gap);
    }
  }
}
