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
  public Task<CoverageWalkResult> RunAsync(
      TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after = null, CoverageWalkPosition? from = null,
      CancellationToken cancellationToken = default) =>
    RunAsync(new CoverageWalkQuery(settleWindow, Math.Max(1, maxGaps), after, from, _limits), _limits.Budget, cancellationToken);

  /// <summary>Walks what <paramref name="query"/> names, the store or a page of the open list (#3496), for at most <paramref name="budget"/>.</summary>
  /// <param name="query">What the walk's first statement asks; the next ones go on from where it ended.</param>
  /// <param name="budget">How long the walk may go on; null for as long as it takes.</param>
  /// <param name="cancellationToken">Stops the walk.</param>
  /// <returns>What the walk found.</returns>
  internal async Task<CoverageWalkResult> RunAsync(CoverageWalkQuery query, TimeSpan? budget, CancellationToken cancellationToken) {
    var gaps = new List<PerspectiveCoverageGap>();
    var waiting = new List<CoverageWaitingPair>();
    var from = query.From;
    var turns = await RunTurnsAsync(async token => {
      var page = await _coordinator.ReadCoverageWalkPageAsync(query with { MaxGaps = query.MaxGaps - gaps.Count, From = from }, token)
        .ConfigureAwait(false);
      if (page.Refused) {
        return CoverageTurnStep.Refused;
      }
      gaps.AddRange(page.Gaps);
      waiting.AddRange(page.Waiting);
      if (gaps.Count >= query.MaxGaps || page.Next is null) {
        return CoverageTurnStep.End;
      }
      from = page.Next;
      return CoverageTurnStep.GoOn;
    }, budget, cancellationToken).ConfigureAwait(false);
    return new CoverageWalkResult(gaps, turns.Ended ? null : from, turns.Deferred) {
      BudgetSpent = turns.BudgetSpent,
      Queries = turns.Statements,
      Waiting = waiting,
    };
  }

  /// <summary>
  /// Runs <paramref name="statement"/> again and again in the service's turn (#3349) until it ends, the budget is spent or
  /// the server is too busy: admitted as heavy work, on the lease's connection, resting after each turn.
  /// </summary>
  /// <param name="statement">One statement, or a few that belong together.</param>
  /// <param name="budget">How long to go on; null for as long as it takes. Checked after each statement, never before the first.</param>
  /// <param name="cancellationToken">Stops the turns.</param>
  /// <returns>How they ended.</returns>
  internal async Task<CoverageTurns> RunTurnsAsync(
      Func<CancellationToken, Task<CoverageTurnStep>> statement, TimeSpan? budget, CancellationToken cancellationToken) {
    var started = _time.GetTimestamp();
    if (!await _admitAsync(cancellationToken).ConfigureAwait(false)) {
      return new CoverageTurns(Ended: false, BudgetSpent: false, Deferred: true, Statements: 0);
    }
    var statements = 0;
    var turn = 0;
    while (true) {
      cancellationToken.ThrowIfCancellationRequested();
      var step = await _runPinnedAsync(statement, cancellationToken).ConfigureAwait(false);
      if (step != CoverageTurnStep.Refused) {
        statements++;
        turn++;
      }
      if (step == CoverageTurnStep.End) {
        return new CoverageTurns(Ended: true, BudgetSpent: false, Deferred: false, statements);
      }
      if (_time.GetElapsedTime(started) >= budget) {
        return new CoverageTurns(Ended: false, BudgetSpent: true, Deferred: false, statements);
      }
      if (step == CoverageTurnStep.GoOn && turn < _limits.QueriesPerTurn) {
        continue;
      }
      // Its turn is over, or another walk of the service has the slot: give way, holding nothing, and ask again.
      turn = 0;
      await DisposeAsync().ConfigureAwait(false);
      await Task.Delay(_limits.TurnWait * (0.5 + Random.Shared.NextDouble()), _time, cancellationToken).ConfigureAwait(false);
      if (!await _admitAsync(cancellationToken).ConfigureAwait(false)) {
        return new CoverageTurns(Ended: false, BudgetSpent: false, Deferred: true, statements);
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

  private async Task<CoverageTurnStep> _runPinnedAsync(
      Func<CancellationToken, Task<CoverageTurnStep>> statement, CancellationToken cancellationToken) {
    // A lease that opened a connection lends it to the statement, so an admitted walk takes one connection and not two.
    using var pinned = PinnedConnectionContext.Push((_lease as IHeavyWorkLease)?.Connection ?? PinnedConnectionContext.Current);
    return await statement(cancellationToken).ConfigureAwait(false);
  }
}

/// <summary>What one statement of a coverage walk came to (#3496).</summary>
internal enum CoverageTurnStep {
  /// <summary>It read, and there is more.</summary>
  GoOn,

  /// <summary>It read, and it was the last.</summary>
  End,

  /// <summary>It read nothing because it could not: the walk waits and asks again.</summary>
  Refused,
}

/// <summary>How the turns of a coverage walk ended (#3496).</summary>
/// <param name="Ended">True when the last statement said it was the last.</param>
/// <param name="BudgetSpent">True when the budget ended them.</param>
/// <param name="Deferred">True when the server was too busy to start or go on.</param>
/// <param name="Statements">The statements that read; a refused one is not counted.</param>
internal readonly record struct CoverageTurns(bool Ended, bool BudgetSpent, bool Deferred, int Statements);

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

  /// <summary>The pairs that wait for an event at or below the coverage mark (#3496); empty for a walk without one.</summary>
  /// <docs>resilience/stream-integrity#the-open-list-of-coverage-gaps</docs>
  public IReadOnlyList<CoverageWaitingPair> Waiting { get; init; } = [];
}
