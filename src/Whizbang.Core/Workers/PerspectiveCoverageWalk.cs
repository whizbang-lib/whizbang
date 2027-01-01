// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>
/// The coverage walk (#3349): runs its statements one after another until the report cap fills or the store ends, and
/// holds no connection while it waits. Every caller walks through it: the integrity audit, a bulk catch-up, and the
/// PostgreSQL coordinator's own gap query.
/// </summary>
/// <remarks>
/// <para>
/// A service runs at most <see cref="CoverageWalkLimits.MaxConcurrent"/> statements of the walk at once, across its
/// instances: the statement itself takes a slot for as long as it runs and answers "refused", having read nothing, when
/// none is free. A refused walk releases its heavy work lease, waits about <see cref="CoverageWalkLimits.TurnWait"/> and
/// asks again. A walk rests the same way after <see cref="CoverageWalkLimits.QueriesPerTurn"/> statements, so a walk that
/// waits gets a turn long before the one ahead of it has read the store.
/// </para>
/// <para>
/// With an admission, the walk is heavy work (#2913) and runs on the lease's own connection when it has one, so a walk
/// takes one connection of the service's pool and never two. The lease a walk ended with is held until the instance is
/// disposed, so what the caller does with the gaps is admitted with it. A server too busy to admit the walk again after a
/// wait ends it early, with the gaps found so far and the position to go on from.
/// </para>
/// <para>
/// A walk with a <see cref="CoverageWalkLimits.Budget"/> ends the same way once it is spent (#3382), waits and admissions
/// counted. It is checked after each statement, never before the first, so a walk that gets a turn always reads a page.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageWalkBoundedWorkTests.cs</tests>
public sealed class PerspectiveCoverageWalk : IAsyncDisposable {
  private readonly IWorkCoordinator _coordinator;
  private readonly CoverageWalkLimits _limits;
  private readonly IHeavyWorkAdmission? _admission;
  private readonly string _kind;
  private readonly TimeProvider _time;
  private IAsyncDisposable? _lease;

  /// <summary>Creates a walk.</summary>
  /// <param name="coordinator">Runs the walk's statements.</param>
  /// <param name="limits">What bounds the walk.</param>
  /// <param name="kind">The heavy work kind the walk is admitted under.</param>
  /// <param name="admission">Admits the walk as heavy work; null walks unadmitted.</param>
  /// <param name="timeProvider">The clock the walk's waits are kept by; the system clock when null.</param>
  public PerspectiveCoverageWalk(
      IWorkCoordinator coordinator, CoverageWalkLimits limits, string kind, IHeavyWorkAdmission? admission,
      TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(coordinator);
    ArgumentNullException.ThrowIfNull(limits);
    ArgumentException.ThrowIfNullOrWhiteSpace(kind);
    _coordinator = coordinator;
    _limits = limits;
    _kind = kind;
    _admission = admission;
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <summary>
  /// Walks until <paramref name="maxGaps"/> gaps are found, the store ends, the budget is spent, or the server is too busy.
  /// </summary>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="maxGaps">The most gaps returned; below one is read as one.</param>
  /// <param name="after">The gap to start after, or null to start from the beginning.</param>
  /// <param name="from">The position an earlier walk stopped at, which <paramref name="after"/> gives way to.</param>
  /// <param name="cancellationToken">Stops the walk.</param>
  /// <returns>What the walk found.</returns>
  public async Task<CoverageWalkResult> RunAsync(
      TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after = null, CoverageWalkPosition? from = null,
      CancellationToken cancellationToken = default) {
    var max = Math.Max(1, maxGaps);
    var gaps = new List<PerspectiveCoverageGap>();
    var started = _time.GetTimestamp();
    if (!await _admitAsync(cancellationToken).ConfigureAwait(false)) {
      return new CoverageWalkResult(gaps, from, Deferred: true);
    }
    var queries = 0;
    var turn = 0;
    while (true) {
      cancellationToken.ThrowIfCancellationRequested();
      var page = await _readAsync(new CoverageWalkQuery(settleWindow, max - gaps.Count, after, from, _limits), cancellationToken)
        .ConfigureAwait(false);
      if (!page.Refused) {
        queries++;
        turn++;
        gaps.AddRange(page.Gaps);
        if (gaps.Count >= max || page.Next is null) {
          return new CoverageWalkResult(gaps, StoppedAt: null, Deferred: false) { Queries = queries };
        }
        from = page.Next;
      }
      if (_time.GetElapsedTime(started) >= _limits.Budget) {
        return new CoverageWalkResult(gaps, from, Deferred: false) { BudgetSpent = true, Queries = queries };
      }
      if (!page.Refused && turn < _limits.QueriesPerTurn) {
        continue;
      }
      // Its turn is over, or another walk of the service has the slot: give way, holding nothing, and ask again.
      turn = 0;
      await DisposeAsync().ConfigureAwait(false);
      await Task.Delay(_limits.TurnWait * (0.5 + Random.Shared.NextDouble()), _time, cancellationToken).ConfigureAwait(false);
      if (!await _admitAsync(cancellationToken).ConfigureAwait(false)) {
        return new CoverageWalkResult(gaps, from, Deferred: true) { Queries = queries };
      }
    }
  }

  /// <summary>Releases the walk's heavy work lease, if it holds one.</summary>
  public async ValueTask DisposeAsync() {
    if (Interlocked.Exchange(ref _lease, null) is { } lease) {
      await lease.DisposeAsync().ConfigureAwait(false);
    }
  }

  private async Task<bool> _admitAsync(CancellationToken cancellationToken) {
    if (_admission is null || _lease is not null) {
      return true;
    }
    _lease = await _admission.TryAdmitAsync(_kind, cancellationToken).ConfigureAwait(false);
    return _lease is not null;
  }

  private async Task<CoverageWalkPage> _readAsync(CoverageWalkQuery query, CancellationToken cancellationToken) {
    // A lease that opened a connection lends it to the statement, so an admitted walk takes one connection and not two.
    using var pinned = PinnedConnectionContext.Push((_lease as IHeavyWorkLease)?.Connection ?? PinnedConnectionContext.Current);
    return await _coordinator.ReadCoverageWalkPageAsync(query, cancellationToken).ConfigureAwait(false);
  }
}

/// <summary>What a coverage walk found (#3349).</summary>
/// <param name="Gaps">The gaps, ordered by stream then perspective.</param>
/// <param name="StoppedAt">Where a walk that was deferred or spent its budget goes on from; null when it had not started, and
/// for a walk that filled its report cap or reached the end of the store.</param>
/// <param name="Deferred">True when the server was too busy for the walk to start or go on: the store was not read to its
/// end, however few the gaps are.</param>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs</tests>
public sealed record CoverageWalkResult(IReadOnlyList<PerspectiveCoverageGap> Gaps, CoverageWalkPosition? StoppedAt, bool Deferred) {
  /// <summary>True when the walk ended because <see cref="CoverageWalkLimits.Budget"/> was spent (#3382): the store was not
  /// read to its end, and <see cref="StoppedAt"/> is where the next walk goes on from.</summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  public bool BudgetSpent { get; init; }

  /// <summary>The statements that read a page of the store; a refused one is not counted.</summary>
  public int Queries { get; init; }
}
