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
}

/// <summary>
/// The local coverage audit's memory between cycles, kept in the process and never stored (#2719): where the next gap
/// query resumes, and which gaps an auto-rebuild already tried. A gap that comes back unchanged after a rebuild is backed
/// off (skipped on its next 1, 2, 4 ... appearances, up to <see cref="MAX_SKIPPED_APPEARANCES"/>) and reported for an
/// operator instead, a gap no rebuild has tried goes before one that was tried, and the oldest tried goes first, so a few
/// gaps no rebuild can fix cannot hold the budget. A gap missing from a whole pass over the store was repaired, and is
/// forgotten when the pass ends.
/// </summary>
/// <remarks>
/// A restart, or the maintainer duty moving to another instance, starts the memory over: the cost is one more rebuild of
/// each unfixable gap, after which the back-off resumes. Nothing durable is written for it.
/// </remarks>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerGapEligibilityTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveGapRepairLedgerTests.cs</tests>
internal sealed class PerspectiveGapRepairLedger {
  /// <summary>The most appearances an unchanged gap is skipped between two rebuilds of it.</summary>
  internal const int MAX_SKIPPED_APPEARANCES = 32;

  private readonly Lock _lock = new();
  private readonly Dictionary<(string Perspective, Guid Stream), Attempt> _attempts = [];
  private PerspectiveCoverageGap? _resumeAfter;
  private long _pass;
  private long _attemptClock;

  /// <summary>The gap the next query resumes after; null starts a new pass from the beginning.</summary>
  internal PerspectiveCoverageGap? ResumeAfter {
    get {
      lock (_lock) {
        return _resumeAfter;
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

  /// <summary>
  /// Decides each gap of one page and records the page: the rebuilds are the untried gaps first, in page order, then the
  /// tried ones whose back-off is over, oldest attempt first, up to <paramref name="budget"/>.
  /// </summary>
  /// <param name="page">The gaps the query returned, in its order.</param>
  /// <param name="cap">The page size the query was asked for: a full page resumes after its last gap, a short one ends the pass.</param>
  /// <param name="budget">The rebuilds this cycle may request.</param>
  /// <param name="isStateBased">Whether the rebuilder refuses the gap's stream for its perspective.</param>
  /// <returns>One decision per gap, in page order.</returns>
  internal IReadOnlyList<CoverageGapDecision> Plan(
      IReadOnlyList<PerspectiveCoverageGap> page, int cap, int budget, Func<PerspectiveCoverageGap, bool> isStateBased) {
    lock (_lock) {
      var decisions = new CoverageGapDecision[page.Count];
      var untried = new List<int>();
      var retries = new List<(int Index, long LastAttempt)>();
      for (var i = 0; i < page.Count; i++) {
        decisions[i] = _classify(page[i], isStateBased, untried, retries, i);
      }
      var chosen = untried.Concat(retries.OrderBy(r => r.LastAttempt).Select(r => r.Index)).Take(Math.Max(0, budget));
      foreach (var index in chosen) {
        decisions[index] = CoverageGapDecision.Rebuild;
        _recordAttempt(page[index]);
      }
      _endPage(page, cap);
      return decisions;
    }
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

  private void _endPage(IReadOnlyList<PerspectiveCoverageGap> page, int cap) {
    if (page.Count >= cap) {
      _resumeAfter = page[^1];
      return;
    }
    // The pass reached the end of the store: a tried gap it never saw again was repaired.
    _resumeAfter = null;
    foreach (var key in _attempts.Where(a => a.Value.LastSeenPass < _pass).Select(a => a.Key).ToList()) {
      _attempts.Remove(key);
    }
    _pass++;
  }

  private sealed class Attempt {
    public int EventCount { get; init; }
    public int Attempts { get; set; }
    public long LastAttempt { get; set; }
    public long LastSeenPass { get; set; }
    public int SkipsLeft { get; set; }
  }
}
