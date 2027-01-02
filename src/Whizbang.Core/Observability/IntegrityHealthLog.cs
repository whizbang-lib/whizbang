// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Observability;

/// <summary>
/// Writes the integrity health report to the logs (#3164), for an operator who reads no metrics: one line per origin pair
/// that is not healthy, at <see cref="IntegrityHealthLogOptions.Level"/>, every <see cref="IntegrityHealthLogOptions.Interval"/>;
/// one Information line for the service when every pair is healthy; and, between reports, a line at once for a pair that
/// became unhealthy or healthy again, and for the service turning healthy or not.
/// </summary>
/// <remarks>
/// The maintenance tick of the instance holding the maintainer duty hands it each report it builds
/// (<see cref="StreamIntegrityMetrics.HealthReport"/>), so only one instance reports. Every number it logs is a number of
/// that report, which reads the gauges' readings: the log never computes one of its own. Output is bounded: at most one
/// line per pair and one for the service per report, whatever the size of the backlog behind them.
/// </remarks>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthLogTests.cs</tests>
public sealed partial class IntegrityHealthLog {
  private readonly IntegrityHealthLogOptions _options;
  private readonly ILogger _logger;
  private readonly Lock _gate = new();

  // What the last report left: whether one was logged, when the last full one was, and what was unhealthy then.
  private bool _known;
  private DateTimeOffset _lastFull;
  private HashSet<Guid> _unhealthyPairs = [];
  private bool _serviceUnhealthy;

  /// <summary>Creates the log.</summary>
  /// <param name="options">The integrity options; <see cref="StreamIntegrityOptions.HealthLog"/> is read.</param>
  /// <param name="logger">Where the report is written.</param>
  public IntegrityHealthLog(IOptions<StreamIntegrityOptions> options, ILogger<IntegrityHealthLog> logger) {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(logger);
    _options = options.Value.HealthLog;
    _logger = logger;
  }

  /// <summary>
  /// Logs what <paramref name="report"/> calls for at <paramref name="now"/>: the full report when none was logged yet or
  /// the interval has passed since the last, otherwise only the changes of state. A report that was not taken logs nothing.
  /// </summary>
  /// <param name="report">The report the maintenance tick built.</param>
  /// <param name="now">The tick's clock.</param>
  public void Observe(IntegrityHealthReport report, DateTimeOffset now) {
    ArgumentNullException.ThrowIfNull(report);
    if (!_options.Enabled || !report.Reported) {
      return;
    }
    var unhealthy = report.Pairs.Where(p => !p.Healthy).ToList();
    var serviceUnhealthy = !report.ServiceHealthy;
    lock (_gate) {
      if (!_known || now - _lastFull >= _options.Interval) {
        _logFull(report, unhealthy, serviceUnhealthy);
        _lastFull = now;
        _known = true;
      } else {
        _logChanges(report, unhealthy, serviceUnhealthy);
      }
      _unhealthyPairs = [.. unhealthy.Select(p => p.OriginServiceId)];
      _serviceUnhealthy = serviceUnhealthy;
    }
  }

  /// <summary>
  /// Forgets what was logged, so the next report is logged in full at once: called when this instance stops holding the
  /// maintainer duty, so the instance that holds it next (this one again, later) states the whole picture.
  /// </summary>
  public void Reset() {
    lock (_gate) {
      _known = false;
      _unhealthyPairs = [];
      _serviceUnhealthy = false;
    }
  }

  private void _logFull(IntegrityHealthReport report, List<IntegrityPairReport> unhealthy, bool serviceUnhealthy) {
    foreach (var pair in unhealthy) {
      _logPair(report, pair);
    }
    if (serviceUnhealthy) {
      _logService(report);
    }
    if (report.Healthy) {
      _logHealthy(report);
    }
  }

  private void _logChanges(IntegrityHealthReport report, List<IntegrityPairReport> unhealthy, bool serviceUnhealthy) {
    foreach (var pair in unhealthy.Where(p => !_unhealthyPairs.Contains(p.OriginServiceId))) {
      _logPair(report, pair);
    }
    foreach (var pair in report.Pairs.Where(p => p.Healthy && _unhealthyPairs.Contains(p.OriginServiceId))) {
      LogPairRecovered(_logger, pair.OriginServiceName, pair.OriginServiceId, pair.SealedThrough);
    }
    if (serviceUnhealthy && !_serviceUnhealthy) {
      _logService(report);
    }
    if (report.Healthy && (_unhealthyPairs.Count > 0 || _serviceUnhealthy)) {
      _logHealthy(report);
    }
  }

  private void _logPair(IntegrityHealthReport report, IntegrityPairReport pair) {
    if (!_logger.IsEnabled(_options.Level)) {
      return;
    }
    var why = _why(pair);
    var verdict = _verdict(pair);
    var facts = _facts(pair.Facts);
    var marks = _marks(pair.ExclusionMarks);
    var coverageGaps = report.CoverageGapStreams;
    var bound = _bound(report);
    LogPairUnhealthy(_logger, _options.Level, pair.OriginServiceName, pair.OriginServiceId, pair.SealedThrough,
      pair.LatestCommitSequence, pair.UnverifiedSequences, pair.VerifiedPercent, verdict, why, pair.UnhealableBuckets,
      pair.ExhaustedBuckets, pair.UnplacedHeldEvents, pair.AwaitingOperator, pair.StreamsHeld, pair.StreamsHeldCapped,
      bound, coverageGaps, facts, marks, IntegrityHealthReport.DOCS_LINK);
  }

  private void _logService(IntegrityHealthReport report) {
    if (!_logger.IsEnabled(_options.Level)) {
      return;
    }
    var facts = _facts(report.ServiceFacts);
    var coverageGaps = report.CoverageGapStreams;
    var bound = _bound(report);
    var coverage = _coverage(report);
    LogServiceUnhealthy(_logger, _options.Level, bound, coverageGaps, facts, coverage, IntegrityHealthReport.DOCS_LINK);
  }

  private void _logHealthy(IntegrityHealthReport report) {
    var coverage = _coverage(report);
    LogAllHealthy(_logger, report.VerifiedPercentAllOrigins, report.RepairCloseRatioPercent, coverage, _options.Interval);
  }

  // #3496: no finding is not a proof: both lines about the service say whether its store has been read.
  private static string _coverage(IntegrityHealthReport report) =>
    report.Coverage?.ToString() ?? "perspective coverage has not been audited yet";

  // Why a pair is not healthy, in words, with the reason's code an operator can search for. A table, not a switch: a
  // string switch of seven or more cases compiles to length and character dispatch whose fall-through outcomes no
  // reason can take, so the one decision left here is whether the reason is known.
  private static readonly FrozenDictionary<string, string> _reasons = new Dictionary<string, string>(StringComparer.Ordinal) {
    [IntegrityPairReport.PINNED] = "repair gave up on a discrepancy at or above it (pinned)",
    [IntegritySealStops.SEALED_EPOCH] =
      "its first unproven position lies inside one of the origin's sealed epochs, which no narrower window can compare (sealed_epoch)",
    [IntegritySealStops.EXCLUDED_EVENTS] =
      "the origin's sealed epoch it stands at is short here, and events an operator excluded as unknown to the origin are among " +
      "what it lacks: the origin can count an event it can no longer name. Those a digest proved were taken out of its answer, " +
      "and wh_verified_placement_subset_outcomes names each bucket still short, with search-over-bound where more of them fit " +
      "than Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs lets the search read (excluded_events)",
    [IntegritySealStops.HELD_EVENTS] =
      "the window above it matches only with events held without the origin's position that could not be placed in it (held_events)",
    [IntegritySealStops.EPOCH_ANSWER_OVER_ONE_CHUNK] =
      "the window it stands at matched, but the origin's answer for it came in more than one manifest chunk and could not be " +
      "certified from them: the origin predates answers assembled across chunks, a chunk was split further to fit the " +
      "transport, or an earlier answer for the window never had every chunk compared; upgrade the origin, or raise " +
      "Whizbang:StreamIntegrity:MaxDigestsPerManifest on it above the epoch's digest count (logged when the stop is recorded) " +
      "while one answer still fits a transport message (epoch_answer_over_one_chunk)",
    [IntegrityPairReport.AWAITING_OPERATOR] = "events held without the origin's position were escalated to an operator and are still unsettled (awaiting_operator)",
    [IntegrityHealthFacts.LEGACY_CHILD_ELIGIBLE_DUPLICATES] =
      "legacy composite children held without the origin's position have the origin's copy beside them in their streams: " +
      "duplicates an operator can clear now (" + IntegrityHealthReport.LEGACY_DUPLICATES_DOCS_LINK + ") (legacy_child_eligible_duplicates)",
    [IntegrityHealthFacts.HELD_SUBSET_SEARCH_OVER_BOUND] =
      "the search by digest for the events a sealed epoch lacks among those held without the origin's position, or excluded as " +
      "unknown to it, stopped at its " +
      "work bound (Whizbang:StreamIntegrity:OriginPositionFill:HeldSubsetMaxPairs); wh_verified_placement_subset_outcomes " +
      "names each epoch with its deficit and candidates (held_subset_search_over_bound)",
    [IntegrityHealthFacts.LEGACY_CHILD_AWAITING_OPERATOR] =
      "legacy composite children held without the origin's position were escalated to an operator, and no answer from the " +
      "origin will change them (" + IntegrityHealthReport.LEGACY_DUPLICATES_DOCS_LINK + ") (legacy_child_awaiting_operator)",
    [IntegrityHealthFacts.ORIGIN_LOST_POSITIONED_EVENTS] = ORIGIN_LOST,
  }.ToFrozenDictionary(StringComparer.Ordinal);

  // #3266: why a sealed epoch cannot match when the origin lost what it delivered, and the operator's remedy.
  private const string ORIGIN_LOST =
    "this service holds events at positions inside sealed epochs that the origin answered it no longer holds, in its store, " +
    "its archive or any record of a purge, so those epochs cannot match; wh_origin_surplus_checks names each one lost with its " +
    "epoch, nothing excludes them on its own, and an operator who accepts the loss excludes them through the " +
    "reversible exclusion path (" + IntegrityHealthReport.ORIGIN_LOST_DOCS_LINK + ") (origin_lost_positioned_events)";

  // Why the pair is not healthy, in words. #3266: an origin's lost events explain a seal that stops for another reason too
  // (a sealed epoch they sit in), so their remedy is named whatever the first reason is.
  private static string _why(IntegrityPairReport pair) {
    var reason = pair.Reason!;
    var why = _reasons.TryGetValue(reason, out var known)
      ? known
      : string.Create(CultureInfo.InvariantCulture, $"the health fact '{reason}' is above zero");
    return reason != IntegrityHealthFacts.ORIGIN_LOST_POSITIONED_EVENTS
           && pair.Facts.Any(f => f.Name == IntegrityHealthFacts.ORIGIN_LOST_POSITIONED_EVENTS && f.Value > 0)
      ? why + "; and " + ORIGIN_LOST
      : why;
  }

  // #3289: the pair's exclusion marks by state, or that they were not read yet (never 0 for a count not read).
  private static string _marks(IntegrityExclusionMarks? marks) =>
    marks is null
      ? "exclusion marks not read yet"
      : string.Create(CultureInfo.InvariantCulture,
        $"{marks.Total} exclusion marks ({marks.Held} held at the origin, {marks.Pending} pending its answer, {marks.Unknown} unknown to it)");

  // #3293: how the reason is introduced. Only a pin or a recorded stop holds the seal, so only they are "why the seal stops";
  // a pair unhealthy for anything else says so, and that no recorded stop holds the seal, so an operator does not chase a
  // fact that stops nothing.
  private static string _verdict(IntegrityPairReport pair) =>
    pair.Reason == IntegrityPairReport.PINNED || pair.StopReason is not null
      ? "The seal stops because"
      : "No recorded stop holds the seal; the pair is unhealthy because";

  // #3294: the coverage-gap count is a floor while the walk's lap is in progress.
  private static string _bound(IntegrityHealthReport report) => report.CoverageGapStreamsAtLeast ? "at least " : "";

  // The facts as name=value, in the order recorded; "none" when there are none.
  private static string _facts(IReadOnlyList<IntegrityHealthFact> facts) =>
    facts.Count == 0
      ? "none"
      : string.Join(", ", facts.Select(f => string.Create(CultureInfo.InvariantCulture, $"{f.Name}={f.Value}")));

  [SuppressMessage("Major Code Smell", "S107:Methods should not have too many parameters", Justification = "A source-generated log message: each parameter is a structured field an operator filters or alerts on (origin, positions, counts, reason), so a parameter object would hide them from the log.")]
  [LoggerMessage(EventId = 31640,
    Message = "Integrity health: data from origin '{OriginServiceName}' ({OriginServiceId}) is not verified past its seal, which " +
              "stands at {SealedThrough} against the origin's last checkpoint at {LatestCommitSequence}: {UnverifiedSequences} " +
              "sequences unverified ({VerifiedPercent}% verified). {Verdict} {Reason}. Repair gave up on " +
              "{UnhealableBuckets} unhealable and {ExhaustedBuckets} exhausted discrepancies at or above the seal; " +
              "{UnplacedHeldEvents} events are held without the origin's position ({AwaitingOperator} awaiting an operator; a " +
              "blank count was not read yet, never 0); " +
              "the seal holds {StreamsHeld} streams from archiving (capped: {StreamsHeldCapped}); this service has " +
              "{CoverageGapStreamsBound}{CoverageGapStreams} coverage-gap streams; facts: {Facts}; {ExclusionMarks}. What to do: {DocsLink} (#3164)")]
  static partial void LogPairUnhealthy(ILogger logger, LogLevel level, string originServiceName, Guid originServiceId,
    long? sealedThrough, long? latestCommitSequence, long? unverifiedSequences, double? verifiedPercent, string verdict, string reason,
    long unhealableBuckets, long exhaustedBuckets, long? unplacedHeldEvents, long? awaitingOperator, long? streamsHeld,
    bool streamsHeldCapped, string coverageGapStreamsBound, long coverageGapStreams, string facts, string exclusionMarks,
    string docsLink);

  [LoggerMessage(EventId = 31641,
    Message = "Integrity health: this service is not healthy: {CoverageGapStreamsBound}{CoverageGapStreams} coverage-gap " +
              "streams (settled history a registered perspective never folded, as the last full lap of the audit's coverage " +
              "walk found, or at least that many while a lap is in progress); facts: {Facts}; {Coverage}. What to do: {DocsLink} (#3164)")]
  static partial void LogServiceUnhealthy(ILogger logger, LogLevel level, string coverageGapStreamsBound, long coverageGapStreams,
    string facts, string coverage, string docsLink);

  [LoggerMessage(EventId = 31642, Level = LogLevel.Information,
    Message = "Integrity health: every origin pair is healthy: no seal is pinned or stopped, no held event awaits an operator, " +
              "and no health fact is above zero ({VerifiedPercentAllOrigins}% of the history the origins announced is " +
              "verified; repair close ratio {RepairCloseRatioPercent}%); {Coverage}. The next report is in {Interval} (#3164)")]
  static partial void LogAllHealthy(
    ILogger logger, double? verifiedPercentAllOrigins, double? repairCloseRatioPercent, string coverage, TimeSpan interval);

  [LoggerMessage(EventId = 31643, Level = LogLevel.Information,
    Message = "Integrity health: origin '{OriginServiceName}' ({OriginServiceId}) is healthy again: nothing stops its seal, " +
              "which stands at {SealedThrough} (#3164)")]
  static partial void LogPairRecovered(ILogger logger, string originServiceName, Guid originServiceId, long? sealedThrough);
}
