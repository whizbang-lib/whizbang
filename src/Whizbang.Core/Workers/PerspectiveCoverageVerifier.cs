// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>What one audit's coverage half did (#3496).</summary>
/// <param name="Listed">What the open list's pairs were judged to be; null when the audit did not get to the list.</param>
/// <param name="Queries">The statements that read events.</param>
internal sealed record CoverageVerificationRun(CoverageWalkResult? Listed, int Queries) {
  /// <summary>The new events judged.</summary>
  public long NewEvents { get; init; }

  /// <summary>When the full pass that this audit completed began; null when it completed none.</summary>
  public DateTimeOffset? PassCompletedFrom { get; init; }

  /// <summary>The gaps the completed pass found.</summary>
  public long PassPairsFound { get; init; }

  /// <summary>True when the server was too busy for the audit to go on.</summary>
  public bool Deferred { get; init; }
}

/// <summary>
/// The coverage half of one integrity audit over a store that keeps what it verified (#3496,
/// <see cref="IPerspectiveCoverageVerification"/>). In this order:
/// <list type="number">
/// <item>a part of the full pass over the store, as large as the configured period asks for, all of it that the budget
/// allows for the first pass or one asked for;</item>
/// <item>the events above the mark;</item>
/// <item>the open list, whose gaps are the audit's report.</item>
/// </list>
/// The first two only put pairs on the list, and the mark and the pass move in the statement that lists what they found. So
/// the report cap, the budget, a busy server or a stop can leave pairs for the next audit, and can never lose one.
/// </summary>
/// <remarks>Why an audit follows the change and a full pass still runs: <c>ai-docs/quiet-when-idle.md</c>, rules 5 and 6.</remarks>
/// <docs>resilience/stream-integrity#the-coverage-mark</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageVerifierTests.cs</tests>
internal sealed class PerspectiveCoverageVerifier(
    IPerspectiveCoverageVerification store, PerspectiveCoverageWalk walk, IWorkCoordinator coordinator, StreamIntegrityOptions options,
    TimeProvider clock) {
  // The first audit waits for a transaction in progress; the wait is short, and the next audit asks again.
  private const double SHARE_TO_OPEN = 0.25;
  // The full pass leaves the rest of the audit's time to the new events and the open list, which are judged at every audit.
  private const double SHARE_OF_FULL_PASS = 0.75;

  private readonly CoverageWalkLimits _limits = CoverageWalkLimits.From(options);
  private readonly TimeSpan _budget = options.CoverageWalkBudgetPerAudit;
  private readonly long _started = clock.GetTimestamp();
  private int _queries;

  /// <summary>Runs the coverage half of one audit.</summary>
  /// <param name="settleWindow">Only events older than this count.</param>
  /// <param name="maxGaps">The most gaps to report.</param>
  /// <param name="after">The listed gap the last audit's report ended at, or null to start the list over.</param>
  /// <param name="from">Where the last audit stopped on the list, which <paramref name="after"/> gives way to.</param>
  /// <param name="fullPassNow">True to start a full pass now.</param>
  /// <param name="cancellationToken">Stops the audit.</param>
  /// <returns>What it did.</returns>
  internal async Task<CoverageVerificationRun> RunAsync(
      TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after, CoverageWalkPosition? from, bool fullPassNow,
      CancellationToken cancellationToken) {
    CoverageVerificationState? state = null;
    var request = new CoverageVerificationRequest(clock.GetUtcNow(), options.CoverageFullPassPeriod, _auditInterval() / 2, fullPassNow);
    var opened = await walk.RunTurnsAsync(async token => {
      state = await store.OpenAsync(request, token).ConfigureAwait(false);
      return state is null ? CoverageTurnStep.Refused : CoverageTurnStep.End;
    }, _budget * SHARE_TO_OPEN, cancellationToken).ConfigureAwait(false);
    if (state is null) {
      return new CoverageVerificationRun(null, 0) { Deferred = opened.Deferred };
    }

    var run = new CoverageVerificationRun(null, 0);
    if (state.Pass is { } pass) {
      run = await _passAsync(state.JudgedThrough, pass, settleWindow, cancellationToken).ConfigureAwait(false);
      if (run.Deferred) {
        return run;
      }
    }
    var (judgedThrough, newEvents, deferred) = await _takeNewEventsAsync(state.JudgedThrough, settleWindow, cancellationToken).ConfigureAwait(false);
    run = run with { NewEvents = newEvents, Queries = _queries, Deferred = deferred };
    if (deferred) {
      return run;
    }
    var listed = await _judgeListedAsync(
      new CoverageWalkQuery(settleWindow, maxGaps, after, from, _limits) { JudgedThrough = judgedThrough }, cancellationToken).ConfigureAwait(false);
    return run with { Listed = listed, Queries = _queries, Deferred = listed.Deferred };
  }

  /// <summary>
  /// The events the audit owes the full pass: what the period asks of the store by the time of the next audit, less what the
  /// pass has read. No bound for the first pass and one asked for, for a store the database has no estimate of, and once the
  /// period ends before the next audit, whatever the estimate said. The pass never goes away: it finds the gaps opened in a
  /// way nobody listed (<c>ai-docs/quiet-when-idle.md</c>, "Why a full pass still exists").
  /// </summary>
  internal static long EventsDue(CoveragePass pass, TimeSpan period, TimeSpan auditInterval, DateTimeOffset now) {
    var share = (now - pass.StartedAt + auditInterval) / period;
    return pass.Urgent || pass.EstimatedEvents <= 0 || share >= 1
      ? long.MaxValue
      : Math.Max(1, (long)Math.Ceiling(pass.EstimatedEvents * share) - pass.EventsRead);
  }

  private async Task<CoverageVerificationRun> _passAsync(
      long judgedThrough, CoveragePass pass, TimeSpan settleWindow, CancellationToken cancellationToken) {
    var due = EventsDue(pass, options.CoverageFullPassPeriod, _auditInterval(), clock.GetUtcNow());
    var step = pass.Step;
    var position = pass.Position;
    CoveragePassStep? last = null;
    var turns = await walk.RunTurnsAsync(async token => {
      var page = await coordinator.ReadCoverageWalkPageAsync(
        new CoverageWalkQuery(settleWindow, int.MaxValue, null, position, _limits) { JudgedThrough = judgedThrough }, token).ConfigureAwait(false);
      if (page.Refused) {
        return CoverageTurnStep.Refused;
      }
      last = await store.RecordPassPageAsync(step, page, clock.GetUtcNow(), token).ConfigureAwait(false);
      (step, position) = (last.Step, last.Position);
      due -= page.EventsRead;
      return last is { Recorded: true, Completed: false } && due > 0 ? CoverageTurnStep.GoOn : CoverageTurnStep.End;
    }, (_budget * SHARE_OF_FULL_PASS) - _elapsed(), cancellationToken).ConfigureAwait(false);
    _queries += turns.Statements;
    return new CoverageVerificationRun(null, _queries) {
      Deferred = turns.Deferred,
      PassCompletedFrom = last is { Completed: true } ? pass.StartedAt : null,
      PassPairsFound = last?.PairsFound ?? 0,
    };
  }

  private async Task<(long JudgedThrough, long Events, bool Deferred)> _takeNewEventsAsync(
      long judgedThrough, TimeSpan settleWindow, CancellationToken cancellationToken) {
    var events = 0L;
    var turns = await walk.RunTurnsAsync(async token => {
      var intake = await store.TakeNewEventsAsync(settleWindow, _limits.EventsPerQuery, token).ConfigureAwait(false);
      events += intake.EventsRead;
      judgedThrough = intake.JudgedThrough;
      return intake.More ? CoverageTurnStep.GoOn : CoverageTurnStep.End;
    }, _budget - _elapsed(), cancellationToken).ConfigureAwait(false);
    _queries += turns.Statements;
    return (judgedThrough, events, turns.Deferred);
  }

  // Walks the open list a page of streams at a time, from where the last audit stopped, as the store was walked before.
  private async Task<CoverageWalkResult> _judgeListedAsync(CoverageWalkQuery query, CancellationToken cancellationToken) {
    var gaps = new List<PerspectiveCoverageGap>();
    var start = query.From?.StreamId ?? query.After?.StreamId ?? Guid.Empty;
    while (true) {
      var listing = await store.ReadListedAsync(start, _limits.StreamsPerQuery, cancellationToken).ConfigureAwait(false);
      if (listing.Pairs.Count > 0) {
        var page = query with { MaxGaps = query.MaxGaps - gaps.Count, Streams = [.. listing.Pairs.Select(p => p.StreamId).Distinct()] };
        var found = await walk.RunAsync(page, _budget - _elapsed(), cancellationToken).ConfigureAwait(false);
        _queries += found.Queries;
        gaps.AddRange(found.Gaps);
        await store.SettleAsync(new CoverageFindings(found.Gaps, found.Waiting), _judged(listing.Pairs, page, found), clock.GetUtcNow(), cancellationToken)
          .ConfigureAwait(false);
        if (gaps.Count >= query.MaxGaps) {
          return new CoverageWalkResult(gaps, StoppedAt: null, Deferred: false);
        }
        if (found.Deferred || found.BudgetSpent) {
          return new CoverageWalkResult(gaps, found.StoppedAt ?? _startOf(page.Streams[0]), found.Deferred) { BudgetSpent = found.BudgetSpent };
        }
      }
      if (listing.NextStream is not { } next) {
        return new CoverageWalkResult(gaps, StoppedAt: null, Deferred: false);
      }
      if (_elapsed() >= _budget) {
        return new CoverageWalkResult(gaps, _startOf(next), Deferred: false) { BudgetSpent = true };
      }
      start = next;
      query = query with { After = null, From = null };
    }
  }

  // The listed pairs the walk judged: those of the streams before the one it stopped in, or ended its report in. The stream
  // it resumed in was read in part by an earlier audit, or only for the perspectives that audit's report had not reached, so
  // it waits for the next lap too: a pair listed again in between would otherwise leave on a judgement made before it was.
  // A pair left out stays on the list, which is always safe.
  private static List<CoverageListedPair> _judged(
      IReadOnlyList<CoverageListedPair> listed, CoverageWalkQuery page, CoverageWalkResult found) {
    if (found.Queries == 0) {
      return [];
    }
    var stoppedIn = found.Gaps.Count >= page.MaxGaps ? found.Gaps[^1].StreamId : found.StoppedAt?.StreamId;
    var resumedIn = page.From?.StreamId ?? page.After?.StreamId;
    return [.. listed.TakeWhile(p => p.StreamId != stoppedIn).Where(p => p.StreamId != resumedIn)];
  }

  private static CoverageWalkPosition _startOf(Guid stream) => new(stream, null, string.Empty, []);

  private TimeSpan _elapsed() => clock.GetElapsedTime(_started);

  private TimeSpan _auditInterval() => TimeSpan.FromMinutes(Math.Max(1, options.AuditIntervalMinutes));
}
