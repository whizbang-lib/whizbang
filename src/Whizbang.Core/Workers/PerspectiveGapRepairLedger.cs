// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Workers;

/// <summary>What the integrity audit does with one coverage gap in a cycle (#2719, #2720).</summary>
internal enum CoverageGapDecision {
  /// <summary>An auto-rebuild of the gap's stream is requested.</summary>
  Rebuild,

  /// <summary>Reported only: the cycle's rebuild budget is spent, or the host repairs nothing.</summary>
  ReportOnly,

  /// <summary>Reported for an operator: the stream is state-based, and the rebuilder refuses it (#2720).</summary>
  StateBased,

  /// <summary>Reported for an operator: an earlier auto-rebuild left the gap unchanged, and the audit is backing off (#2719).</summary>
  UnchangedAfterRebuild,

  /// <summary>Left to the bulk catch-up of its perspective, queued now or still running, and spends no budget (#3294).</summary>
  CatchingUp,
}

/// <summary>
/// What one lap of the coverage walk has found so far (#3294): a lap is the pages from the start of the store to its end.
/// </summary>
/// <param name="Streams">The distinct streams with a gap the lap has found, each counted once across its pages.</param>
/// <param name="Completed">True when this page ended the lap, so <paramref name="Streams"/> is its exact total.</param>
/// <param name="Record">True when the count should be recorded now: always at the end of a lap, and mid-lap only once it is
/// more than the last completed lap's total, which stands until then, or more than zero when no lap has completed yet
/// (#3382: a lap under way that found nothing says nothing).</param>
/// <param name="GapsByPerspective">The gaps the lap has found per perspective, in ordinal name order.</param>
internal sealed record CoverageLap(
  long Streams, bool Completed, bool Record, IReadOnlyList<KeyValuePair<string, long>> GapsByPerspective) {
  /// <summary>The audits that have walked a part of this lap (#3382).</summary>
  public int Audits { get; init; }

  /// <summary>The statements those audits ran.</summary>
  public long Queries { get; init; }

  /// <summary>When the lap's first walk started.</summary>
  public DateTimeOffset StartedAt { get; init; }
}

/// <summary>A bulk catch-up the audit should queue (#3294): the perspective and the repairable gaps its lap has found.</summary>
/// <param name="PerspectiveName">The perspective.</param>
/// <param name="LapGaps">Its gaps this lap a rebuild could still repair.</param>
internal sealed record CoverageCatchUpDue(string PerspectiveName, long LapGaps);

/// <summary>One page's plan: a decision per gap, the catch-ups to queue, and the lap so far.</summary>
/// <param name="Decisions">One decision per gap, in page order.</param>
/// <param name="CatchUpsDue">The bulk catch-ups to queue now, in ordinal perspective order.</param>
/// <param name="Lap">The lap so far, including this page.</param>
internal sealed record CoverageGapPlan(
  IReadOnlyList<CoverageGapDecision> Decisions, IReadOnlyList<CoverageCatchUpDue> CatchUpsDue, CoverageLap Lap);

/// <summary>
/// The local coverage audit's memory between cycles, kept in the process and never stored (#2719): where the next gap
/// query resumes, and which gaps an auto-rebuild already tried. A gap that comes back unchanged after a rebuild is backed
/// off (skipped on its next 1, 2, 4 ... appearances, up to <see cref="MAX_SKIPPED_APPEARANCES"/>) and reported for an
/// operator instead, a gap no rebuild has tried goes before one that was tried, and the oldest tried goes first, so a few
/// gaps no rebuild can fix cannot hold the budget. A gap missing from a whole pass over the store was repaired, and is
/// forgotten when the pass ends.
/// </summary>
/// <remarks>
/// <para>
/// A restart, or the maintainer duty moving to another instance, starts the memory over: the cost is one more rebuild of
/// each unfixable gap, after which the back-off resumes. Nothing durable is written for it.
/// </para>
/// <para>
/// #3294: it also counts each lap of the walk (<see cref="CoverageLap"/>), and decides when a perspective's backlog is past
/// the catch-up threshold. Such a perspective is caught up in bulk by one queued catch-up, and its gaps spend no per-stream
/// budget while it runs. A catch-up that finished is not queued again for the perspective until a later lap, then after
/// 2, 4 ... laps up to <see cref="MAX_CATCH_UP_WAIT_LAPS"/> while each lap still finds it past the threshold, so gaps no
/// rebuild repairs cannot have the store walked for them every audit. A lap that finds it at or below the threshold resets
/// the wait.
/// </para>
/// </remarks>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerGapEligibilityTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveGapRepairLedgerTests.cs</tests>
internal sealed class PerspectiveGapRepairLedger {
  /// <summary>The most appearances an unchanged gap is skipped between two rebuilds of it.</summary>
  internal const int MAX_SKIPPED_APPEARANCES = 32;

  /// <summary>The most laps a perspective waits between two bulk catch-ups that each left it past the threshold.</summary>
  internal const int MAX_CATCH_UP_WAIT_LAPS = 32;

  private readonly Lock _lock = new();
  private readonly Dictionary<(string Perspective, Guid Stream), Attempt> _attempts = [];
  private PerspectiveCoverageGap? _resumeAfter;
  private CoverageWalkPosition? _resumeFrom;
  private long _pass;
  private long _attemptClock;
  private readonly Dictionary<string, long> _lapGaps = new(StringComparer.Ordinal);
  private readonly Dictionary<string, long> _lapRepairable = new(StringComparer.Ordinal);
  private readonly Dictionary<string, CatchUp> _catchUps = new(StringComparer.Ordinal);
  private long _lapStreams;
  private Guid? _lapLastStream;
  private long _lastLapStreams;
  private DateTimeOffset _lapStartedAt;
  private int _lapAudits;
  private long _lapQueries;

  /// <summary>The gap the next query resumes after; null starts a new pass from the beginning.</summary>
  internal PerspectiveCoverageGap? ResumeAfter {
    get {
      lock (_lock) {
        return _resumeAfter;
      }
    }
  }

  /// <summary>
  /// The position a walk stopped at because the server was too busy for it (#3349) or its budget was spent (#3382), which
  /// the next one goes on from instead of <see cref="ResumeAfter"/>; null after a walk that filled its page or ended the lap.
  /// </summary>
  internal CoverageWalkPosition? ResumeFrom {
    get {
      lock (_lock) {
        return _resumeFrom;
      }
    }
  }

  /// <summary>The gaps a rebuild has tried and that are still remembered.</summary>
  internal int TrackedCount {
    get {
      lock (_lock) {
        return _attempts.Count;
      }
    }
  }

  /// <summary>The bulk catch-ups queued and not yet seen finished, with the request each was queued under.</summary>
  internal IReadOnlyList<KeyValuePair<string, Guid>> CatchUpsInFlight() {
    lock (_lock) {
      return [.. _catchUps.Where(c => c.Value.InFlight is not null).Select(c => KeyValuePair.Create(c.Key, c.Value.InFlight.GetValueOrDefault()))];
    }
  }

  /// <summary>Adds one audit's walk to the lap (#3382), before its page is planned.</summary>
  /// <param name="startedAt">When the walk started; the lap's start when it is the lap's first.</param>
  /// <param name="queries">The statements it ran.</param>
  internal void Walked(DateTimeOffset startedAt, int queries) {
    lock (_lock) {
      if (_lapAudits++ == 0) {
        _lapStartedAt = startedAt;
      }
      _lapQueries += queries;
    }
  }

  /// <summary>
  /// Decides each gap of one page and records the page: the gaps of a perspective caught up in bulk are left to its
  /// catch-up, and the rebuilds are the untried gaps first, in page order, then the tried ones whose back-off is over,
  /// oldest attempt first, up to <paramref name="budget"/>.
  /// </summary>
  /// <param name="page">The gaps the query returned, in its order.</param>
  /// <param name="cap">The page size the query was asked for: a full page resumes after its last gap, a short one ends the pass.</param>
  /// <param name="budget">The rebuilds this cycle may request.</param>
  /// <param name="isStateBased">Whether the rebuilder refuses the gap's stream for its perspective.</param>
  /// <param name="catchUpThreshold">The repairable gaps one lap may find of a perspective before it is caught up in bulk;
  /// 0 or negative queues no catch-up.</param>
  /// <param name="stoppedAt">Where a walk cut short by a busy server (#3349) or its budget (#3382) stopped: the lap goes on
  /// from there, however short the page; null when the walk ran to its cap or to the end of the store.</param>
  /// <returns>The page's plan.</returns>
  internal CoverageGapPlan Plan(
      IReadOnlyList<PerspectiveCoverageGap> page, int cap, int budget, Func<PerspectiveCoverageGap, bool> isStateBased,
      int catchUpThreshold = 0, CoverageWalkPosition? stoppedAt = null) {
    lock (_lock) {
      var decisions = new CoverageGapDecision[page.Count];
      var untried = new List<int>();
      var retries = new List<(int Index, long LastAttempt)>();
      for (var i = 0; i < page.Count; i++) {
        decisions[i] = _classify(page[i], isStateBased, untried, retries, i);
      }
      _tally(page, untried.Concat(retries.Select(r => r.Index)));
      var due = _catchUpsDue(catchUpThreshold);
      var catchingUp = _catchUps.Where(c => c.Value.InFlight is not null).Select(c => c.Key)
        .Concat(due.Select(d => d.PerspectiveName)).ToHashSet(StringComparer.Ordinal);
      bool leftToCatchUp(int index) {
        if (!catchingUp.Contains(page[index].PerspectiveName)) {
          return false;
        }
        decisions[index] = CoverageGapDecision.CatchingUp;
        return true;
      }
      untried.RemoveAll(leftToCatchUp);
      retries.RemoveAll(r => leftToCatchUp(r.Index));
      var chosen = untried.Concat(retries.OrderBy(r => r.LastAttempt).Select(r => r.Index)).Take(Math.Max(0, budget));
      foreach (var index in chosen) {
        decisions[index] = CoverageGapDecision.Rebuild;
        _recordAttempt(page[index]);
      }
      var lap = _endPage(page, cap, catchUpThreshold, stoppedAt);
      return new CoverageGapPlan(decisions, due, lap);
    }
  }

  /// <summary>Records that the bulk catch-up of <paramref name="perspectiveName"/> was queued under <paramref name="requestId"/>.</summary>
  internal void CatchUpQueued(string perspectiveName, Guid requestId) {
    lock (_lock) {
      if (!_catchUps.TryGetValue(perspectiveName, out var catchUp)) {
        catchUp = new CatchUp();
        _catchUps[perspectiveName] = catchUp;
      }
      catchUp.InFlight = requestId;
    }
  }

  /// <summary>
  /// Records that the bulk catch-up of <paramref name="perspectiveName"/> finished: the perspective may have another once
  /// the wait is over, a lap from now at first and twice as many laps after each catch-up that left it past the threshold.
  /// </summary>
  internal void CatchUpFinished(string perspectiveName) {
    lock (_lock) {
      if (!_catchUps.TryGetValue(perspectiveName, out var catchUp)) {
        return;
      }
      catchUp.InFlight = null;
      catchUp.EligibleFromPass = _pass + catchUp.WaitLaps;
      catchUp.WaitLaps = Math.Min(catchUp.WaitLaps * 2, MAX_CATCH_UP_WAIT_LAPS);
    }
  }

  // Adds the page to the lap: its gaps per perspective, those a rebuild could repair, and its streams, a stream the
  // previous page ended on counted once.
  private void _tally(IReadOnlyList<PerspectiveCoverageGap> page, IEnumerable<int> repairable) {
    foreach (var perspective in page.Select(g => g.PerspectiveName)) {
      _lapGaps[perspective] = _lapGaps.GetValueOrDefault(perspective) + 1;
    }
    foreach (var index in repairable) {
      var perspective = page[index].PerspectiveName;
      _lapRepairable[perspective] = _lapRepairable.GetValueOrDefault(perspective) + 1;
    }
    _lapStreams += page.Select(g => g.StreamId).Distinct().Count(stream => stream != _lapLastStream);
    if (page.Count > 0) {
      _lapLastStream = page[^1].StreamId;
    }
  }

  // The perspectives past the threshold this lap with no catch-up running and no wait left, in ordinal order.
  private List<CoverageCatchUpDue> _catchUpsDue(int threshold) {
    if (threshold <= 0) {
      return [];
    }
    return [.. _lapRepairable
      .Where(p => p.Value > threshold
                  && (!_catchUps.TryGetValue(p.Key, out var catchUp) || (catchUp.InFlight is null && _pass >= catchUp.EligibleFromPass)))
      .OrderBy(p => p.Key, StringComparer.Ordinal)
      .Select(p => new CoverageCatchUpDue(p.Key, p.Value))];
  }

  private CoverageGapDecision _classify(
      PerspectiveCoverageGap gap, Func<PerspectiveCoverageGap, bool> isStateBased,
      List<int> untried, List<(int Index, long LastAttempt)> retries, int index) {
    if (isStateBased(gap)) {
      return CoverageGapDecision.StateBased;
    }
    var key = (gap.PerspectiveName, gap.StreamId);
    if (!_attempts.TryGetValue(key, out var attempt) || attempt.EventCount != gap.EventCount) {
      // Never tried, or the stream moved since the rebuild: a new gap as far as the back-off is concerned.
      _attempts.Remove(key);
      untried.Add(index);
      return CoverageGapDecision.ReportOnly;
    }
    attempt.LastSeenPass = _pass;
    if (attempt.SkipsLeft > 0) {
      attempt.SkipsLeft--;
      return CoverageGapDecision.UnchangedAfterRebuild;
    }
    retries.Add((index, attempt.LastAttempt));
    return CoverageGapDecision.ReportOnly;
  }

  private void _recordAttempt(PerspectiveCoverageGap gap) {
    var key = (gap.PerspectiveName, gap.StreamId);
    if (!_attempts.TryGetValue(key, out var attempt)) {
      attempt = new Attempt { EventCount = gap.EventCount };
      _attempts[key] = attempt;
    }
    attempt.Attempts++;
    attempt.LastAttempt = ++_attemptClock;
    attempt.LastSeenPass = _pass;
    attempt.SkipsLeft = Math.Min(1 << Math.Min(attempt.Attempts - 1, 30), MAX_SKIPPED_APPEARANCES);
  }

  private CoverageLap _endPage(IReadOnlyList<PerspectiveCoverageGap> page, int cap, int threshold, CoverageWalkPosition? stoppedAt) {
    var byPerspective = _lapGaps.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
    _resumeFrom = stoppedAt;
    if (stoppedAt is not null || page.Count >= cap) {
      _resumeAfter = stoppedAt is null ? page[^1] : null;
      return _lap(completed: false, record: _lapStreams > _lastLapStreams, byPerspective);
    }
    // The pass reached the end of the store: a tried gap it never saw again was repaired.
    _resumeAfter = null;
    foreach (var key in _attempts.Where(a => a.Value.LastSeenPass < _pass).Select(a => a.Key).ToList()) {
      _attempts.Remove(key);
    }
    // A perspective this lap found at or below the threshold, with no catch-up running, starts its wait over.
    foreach (var key in _catchUps.Where(c => c.Value.InFlight is null && _lapRepairable.GetValueOrDefault(c.Key) <= threshold)
                 .Select(c => c.Key).ToList()) {
      _catchUps.Remove(key);
    }
    var lap = _lap(completed: true, record: true, byPerspective);
    _lastLapStreams = _lapStreams;
    _lapStreams = 0;
    _lapAudits = 0;
    _lapQueries = 0;
    _lapLastStream = null;
    _lapGaps.Clear();
    _lapRepairable.Clear();
    _pass++;
    return lap;
  }

  private CoverageLap _lap(bool completed, bool record, IReadOnlyList<KeyValuePair<string, long>> byPerspective) =>
    new(_lapStreams, completed, record, byPerspective) { Audits = _lapAudits, Queries = _lapQueries, StartedAt = _lapStartedAt };

  private sealed class CatchUp {
    public Guid? InFlight { get; set; }
    public long EligibleFromPass { get; set; }
    public int WaitLaps { get; set; } = 1;
  }

  private sealed class Attempt {
    public int EventCount { get; init; }
    public int Attempts { get; set; }
    public long LastAttempt { get; set; }
    public long LastSeenPass { get; set; }
    public int SkipsLeft { get; set; }
  }
}
