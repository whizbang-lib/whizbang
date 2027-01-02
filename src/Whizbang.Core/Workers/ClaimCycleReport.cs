// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace Whizbang.Core.Workers;

/// <summary>
/// Reports when the claim loop is holding work without completing it.
/// </summary>
/// <remarks>
/// <para>
/// Exists because a starved claim loop is indistinguishable from an idle one from outside the
/// process. A service can hold a small leased working set, leave the majority of a large backlog
/// unclaimed, consume almost no CPU, log nothing and stay up — so crash alerting, error-rate
/// alerting and liveness probes all report health while the backlog does not move. Widening
/// dispatch concurrency, enabling stream parallelism, adding replicas and tuning the commit path
/// are all downstream of claim; when claim is the constraint none of them move the number.
/// </para>
/// <para>
/// The distinguishing signal is already computed by the claim loop and then discarded: whether a
/// claim returned the same work set as the previous claim. <c>claim_work</c>'s eligible CTEs match
/// every leased-but-uncompleted row, so a row awaiting its completion flush is re-offered on the
/// next poll by design. A short run of repeats is therefore normal. A SUSTAINED run means rows are
/// leased to this instance and are not completing, which is the starvation case — while a genuinely
/// empty claim against an empty store is just an idle service.
/// </para>
/// <para>
/// Reporting is deliberately client-side: it needs no schema change, no extra query against a table
/// that is already the contended one, and no additional load on the path being diagnosed.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/ClaimCycleReportTests.cs</tests>
public sealed partial class ClaimCycleReport {

  private readonly int _threshold;
  private int _repeatStreak;
  private readonly TimeSpan _stallAfter;
  private readonly TimeProvider _time;
  private int _nextWarnAt;
  private TimeSpan _nextWarnAfter;
  private long _streakStarted;
  private bool _warned;

  /// <summary>Consecutive claims that re-offered the previous work set.</summary>
  public int CurrentRepeatStreak => _repeatStreak;

  /// <summary>Total claim cycles observed.</summary>
  public long TotalCycles { get; private set; }

  /// <summary>Cycles that returned no work at all.</summary>
  public long EmptyCycles { get; private set; }

  /// <summary>Cycles that returned the same work set as the previous cycle.</summary>
  public long RepeatCycles { get; private set; }

  /// <summary>Cycles that returned work not seen in the previous cycle.</summary>
  public long ProductiveCycles { get; private set; }

  /// <summary>
  /// Initializes a new instance of the <see cref="ClaimCycleReport"/> class.
  /// </summary>
  /// <param name="repeatStreakThreshold">
  /// Consecutive repeats before the loop is reported as stalled. Must be at least one; a
  /// non-positive value would either warn on the first ordinary re-offer or never warn at all.
  /// </param>
  public ClaimCycleReport(int repeatStreakThreshold) : this(repeatStreakThreshold, TimeSpan.Zero, TimeProvider.System) {
  }

  /// <summary>
  /// Initializes a report that calls the loop stalled only once the repeats have also lasted
  /// <paramref name="stallAfter"/> (#3495).
  /// </summary>
  /// <param name="repeatStreakThreshold">Consecutive repeats before the loop can be reported as stalled; at least one.</param>
  /// <param name="stallAfter">
  /// How long the repeats must have lasted. A count alone says less the more often the loop claims: eight repeats are over
  /// a minute at one claim every ten seconds and eight seconds at one a second, which ordinary work can take.
  /// </param>
  /// <param name="time">The clock the repeats are timed on.</param>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/ClaimWorkerCalmCadenceTests.cs:WorkOfferedAgainAndAgain_IsReportedByHowLong_NotByHowManyClaimsAsync</tests>
  public ClaimCycleReport(int repeatStreakThreshold, TimeSpan stallAfter, TimeProvider time) {
    ArgumentOutOfRangeException.ThrowIfLessThan(repeatStreakThreshold, 1);
    ArgumentNullException.ThrowIfNull(time);
    _threshold = repeatStreakThreshold;
    _stallAfter = stallAfter;
    _time = time;
    _nextWarnAt = repeatStreakThreshold;
    _nextWarnAfter = stallAfter;
  }

  /// <summary>
  /// Records one claim cycle and reports a stall or a recovery when the state changes.
  /// </summary>
  /// <param name="claimedAnything">Whether the cycle returned any work.</param>
  /// <param name="wasRepeat">Whether the returned work set matched the previous cycle's.</param>
  /// <param name="logger">Logger for the stall and recovery lines.</param>
  public void Record(bool claimedAnything, bool wasRepeat, ILogger logger) =>
    Record(claimedAnything, wasRepeat, logger, details: null);

  /// <summary>
  /// Records one claim cycle and reports a stall (with repeating stream diagnostics when provided) or a recovery when the state changes.
  /// </summary>
  /// <param name="claimedAnything">Whether the cycle returned any work.</param>
  /// <param name="wasRepeat">Whether the returned work set matched the previous cycle's.</param>
  /// <param name="logger">Logger for the stall and recovery lines.</param>
  /// <param name="details">Optional summary of the repeating streams, oldest repeat age, and active perspectives.</param>
  public void Record(bool claimedAnything, bool wasRepeat, ILogger logger, ClaimRepeatDetails? details) {
    ArgumentNullException.ThrowIfNull(logger);

    TotalCycles++;
    if (!claimedAnything) {
      EmptyCycles++;
    } else if (wasRepeat) {
      RepeatCycles++;
    } else {
      ProductiveCycles++;
    }

    if (claimedAnything && wasRepeat) {
      if (_repeatStreak++ == 0) {
        _streakStarted = _time.GetTimestamp();
      }
      if (_repeatStreak >= _nextWarnAt && _time.GetElapsedTime(_streakStarted) >= _nextWarnAfter) {
        _emitStallWarning(logger, details);
        _warned = true;
        // Back off geometrically. A stalled loop keeps polling, so one line per cycle would bury
        // the incident in its own alert volume; going silent instead would hide how long it lasted.
        _nextWarnAt = _repeatStreak * 4;
        _nextWarnAfter *= 4;
      }
      return;
    }

    // An empty claim does not clear the streak on its own — an empty store and a stalled loop can
    // interleave — but genuine progress does, and is worth reporting so the incident has an end.
    if (claimedAnything) {
      if (_warned) {
        LogClaimRecovered(logger, _repeatStreak);
      }
      _warned = false;
      _repeatStreak = 0;
      _nextWarnAt = _threshold;
      _nextWarnAfter = _stallAfter;
    }
  }

  private void _emitStallWarning(ILogger logger, ClaimRepeatDetails? details) {
    if (details is null) {
      LogClaimStalled(logger, _repeatStreak, RepeatCycles, ProductiveCycles);
      return;
    }

    var ageSeconds = details.OldestLeaseAge is { } age ? (long)age.TotalSeconds : 0L;
    var summary = string.Create(
      System.Globalization.CultureInfo.InvariantCulture,
      $"outbox={details.OutboxStreams.Count}, inbox={details.InboxStreams.Count}, perspective={details.PerspectiveStreams.Count}, oldestRepeatAgeSeconds={ageSeconds}");
    var activePerspectives = details.Perspectives.Count > 0 ? string.Join(", ", details.Perspectives.Take(5)) : "none";
    LogClaimStalledDetailed(
      logger,
      _repeatStreak,
      RepeatCycles,
      ProductiveCycles,
      summary,
      _formatSampleStreams(details),
      activePerspectives);
  }

  private static string _formatSampleStreams(ClaimRepeatDetails details) {
    const int MAX_SAMPLES = 5;
    var samples = new List<string>(MAX_SAMPLES);
    _appendSampleStreams(samples, "outbox", details.OutboxStreams, MAX_SAMPLES);
    _appendSampleStreams(samples, "inbox", details.InboxStreams, MAX_SAMPLES);
    _appendSampleStreams(samples, "perspective", details.PerspectiveStreams, MAX_SAMPLES);
    return samples.Count > 0 ? string.Join(", ", samples) : "none";
  }

  private static void _appendSampleStreams(List<string> samples, string kind, IReadOnlyList<Guid> streams, int maxSamples) {
    foreach (var id in streams) {
      if (samples.Count >= maxSamples) {
        return;
      }
      samples.Add($"{kind}:{id}");
    }
  }

  [LoggerMessage(
    EventId = 92,
    Level = LogLevel.Warning,
    Message = "Claim loop has re-offered the SAME work set {RepeatStreak} consecutive times: rows are "
            + "leased to this instance and are not completing, so the backlog cannot drain even though "
            + "the process is healthy and polling. This is not an idle service. Totals so far: "
            + "{RepeatCycles} repeat cycles, {ProductiveCycles} productive cycles.")]
  static partial void LogClaimStalled(ILogger logger, int repeatStreak, long repeatCycles, long productiveCycles);

  [LoggerMessage(
    EventId = 94,
    Level = LogLevel.Warning,
    Message = "Claim loop has re-offered the SAME work set {RepeatStreak} consecutive times: "
            + "{Summary}, activePerspectives=[{ActivePerspectives}], sampleStreams=[{SampleStreams}]. "
            + "Totals so far: {RepeatCycles} repeat cycles, {ProductiveCycles} productive cycles.")]
  static partial void LogClaimStalledDetailed(
    ILogger logger,
    int repeatStreak,
    long repeatCycles,
    long productiveCycles,
    string summary,
    string sampleStreams,
    string activePerspectives);

  [LoggerMessage(
    EventId = 93,
    Level = LogLevel.Information,
    Message = "Claim loop recovered after {RepeatStreak} repeated cycles: fresh work claimed.")]
  static partial void LogClaimRecovered(ILogger logger, int repeatStreak);
}

/// <summary>
/// Diagnostic snapshot of the repeating streams in a stalled claim cycle (#3194).
/// </summary>
/// <param name="OutboxStreams">Repeating outbox stream IDs.</param>
/// <param name="InboxStreams">Repeating inbox stream IDs.</param>
/// <param name="PerspectiveStreams">Repeating perspective stream IDs.</param>
/// <param name="OldestLeaseAge">Time elapsed since the earliest repeating stream first began repeating, if known.</param>
/// <param name="Perspectives">Distinct perspective names currently draining on repeating perspective streams.</param>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
public sealed record ClaimRepeatDetails(
  IReadOnlyList<Guid> OutboxStreams,
  IReadOnlyList<Guid> InboxStreams,
  IReadOnlyList<Guid> PerspectiveStreams,
  TimeSpan? OldestLeaseAge,
  IReadOnlyList<string> Perspectives);
