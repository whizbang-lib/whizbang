// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// The integrity health report (#3164): for each audited origin pair, where its seal stands against the origin's last
/// checkpoint, why it stops when something stops it, and what is waiting on it; for the service, the facts recorded for
/// it and the derived completion readings. Built by <see cref="StreamIntegrityMetrics.HealthReport"/> from the readings
/// the integrity gauges report, never computed a second time: every number in it is a gauge's value.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthReportTests.cs</tests>
public sealed record IntegrityHealthReport {
  /// <summary>The docs section that says what to do about each finding.</summary>
  public const string DOCS_LINK = "https://whizbang-lib.github.io/docs/v1.0.0/resilience/stream-integrity#integrity-health-report";

  /// <summary>The docs section that says how to clear the legacy composite children eligible for exclusion now (#3184).</summary>
  public const string LEGACY_DUPLICATES_DOCS_LINK =
    "https://whizbang-lib.github.io/docs/v1.0.0/resilience/legacy-composite-children#clearing-the-duplicates";

  /// <summary>The docs section that says how to settle the events an origin lost after delivering them (#3266).</summary>
  public const string ORIGIN_LOST_DOCS_LINK =
    "https://whizbang-lib.github.io/docs/v1.0.0/resilience/stream-integrity#an-event-the-origin-lost";

  /// <summary>No report: the health reading was not taken (another instance holds the maintainer duty, or the read failed).</summary>
  public static IntegrityHealthReport NotReported { get; } = new();

  /// <summary>Whether the report was built from a health reading.</summary>
  public bool Reported { get; init; }

  /// <summary>Every audited origin pair, healthy or not.</summary>
  public IReadOnlyList<IntegrityPairReport> Pairs { get; init; } = [];

  /// <summary>The facts recorded for the whole service.</summary>
  public IReadOnlyList<IntegrityHealthFact> ServiceFacts { get; init; } = [];

  /// <summary>What the perspective coverage audit has verified (#3496); null before its first audit.</summary>
  /// <docs>resilience/stream-integrity#what-the-coverage-audit-reports</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthLogTests.cs:TheServiceLines_SayWhatCoverageIsVerifiedAsync</tests>
  public Whizbang.Core.Messaging.CoverageVerificationStatus? Coverage { get; init; }

  /// <summary>The <c>verified_percent_all_origins</c> reading; null when it has none.</summary>
  public double? VerifiedPercentAllOrigins { get; init; }

  /// <summary>The <c>repair_close_ratio_percent</c> reading; null when it has none.</summary>
  public double? RepairCloseRatioPercent { get; init; }

  /// <summary>The <c>backlog_eta_seconds</c> reading; null when it has none.</summary>
  public double? BacklogEtaSeconds { get; init; }

  /// <summary>The <see cref="IntegrityHealthFacts.COVERAGE_GAP_STREAMS"/> fact; 0 when none was recorded.</summary>
  public long CoverageGapStreams => ServiceFacts.FirstOrDefault(f => f.Name == IntegrityHealthFacts.COVERAGE_GAP_STREAMS).Value;

  /// <summary>
  /// True while <see cref="CoverageGapStreams"/> is a floor (#3294): the coverage walk's lap is in progress and has found at
  /// least that many, recorded by <see cref="IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS"/>; false once a lap
  /// completed, when it is the lap's exact total. In a store that keeps what the audit verified (#3496), true until a full
  /// pass has read the whole store.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-coverage-gap-count-is-a-laps-total</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthLogTests.cs:AServiceWhoseCoverageLapIsInProgress_SaysTheCountIsAFloorAsync</tests>
  public bool CoverageGapStreamsAtLeast =>
    ServiceFacts.Any(f => f.Name == IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS && f.Value > 0);

  /// <summary>True when no fact recorded for the service is above zero.</summary>
  public bool ServiceHealthy => FirstFactAboveZero(ServiceFacts) is null;

  /// <summary>The name of the first fact above zero in ordinal name order (the SQL report's order); null when none is.</summary>
  /// <param name="facts">The facts.</param>
  /// <returns>The fact's name, or null.</returns>
  internal static string? FirstFactAboveZero(IReadOnlyList<IntegrityHealthFact> facts) =>
    facts.Where(f => f.Value > 0).Select(f => f.Name).Order(StringComparer.Ordinal).FirstOrDefault();

  /// <summary>True when every pair and the service are healthy.</summary>
  public bool Healthy => ServiceHealthy && Pairs.All(p => p.Healthy);
}

/// <summary>One audited origin pair in the integrity health report (#3164).</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="OriginServiceName">Its name, from its checkpoints; its id when none was recorded.</param>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public sealed record IntegrityPairReport(Guid OriginServiceId, string OriginServiceName) {
  /// <summary>The seal (<c>sealed_through</c>): positions below it are verified. Null when not read yet.</summary>
  public long? SealedThrough { get; init; }

  /// <summary>The origin's last checkpoint's commit sequence (<c>origin_latest_sequence</c>); null when none announced one.</summary>
  public long? LatestCommitSequence { get; init; }

  /// <summary>The origin's sequences not verified yet (<c>unverified_sequences</c>); null when the latest is not known.</summary>
  public long? UnverifiedSequences { get; init; }

  /// <summary>The verified percentage (<c>verified_percent</c>); null when the latest is not known.</summary>
  public double? VerifiedPercent { get; init; }

  /// <summary>Discrepancies unhealable at or above the seal (<c>seal_pinning_buckets</c>, state unhealable).</summary>
  public long UnhealableBuckets { get; init; }

  /// <summary>Discrepancies exhausted at or above the seal (<c>seal_pinning_buckets</c>, state exhausted).</summary>
  public long ExhaustedBuckets { get; init; }

  /// <summary>Why the audit recorded the seal stops (<c>seal_stopped</c>), one of <see cref="IntegritySealStops"/>; else null.</summary>
  public string? StopReason { get; init; }

  /// <summary>Events from the origin held without its position (<c>origin_positions_unfilled</c>); null when this instance has
  /// not read the count yet (#3245), never 0 for a count it did not read.</summary>
  public long? UnplacedHeldEvents { get; init; }

  /// <summary>Of those, the events escalated to an operator and still unsettled (<c>origin_positions_awaiting_operator</c>);
  /// null when this instance has not read the count yet (#3245).</summary>
  public long? AwaitingOperator { get; init; }

  /// <summary>Streams the origin's seal holds from a cut (<c>eligible_not_yet_deleted_by_origin</c>); null when not read.</summary>
  public long? StreamsHeld { get; init; }

  /// <summary>True when <see cref="StreamsHeld"/> stopped at its cap.</summary>
  public bool StreamsHeldCapped { get; init; }

  /// <summary>The facts recorded for the origin (<c>health_facts</c>).</summary>
  public IReadOnlyList<IntegrityHealthFact> Facts { get; init; } = [];

  /// <summary>
  /// The integrity exclusion marks of the origin's events by state (<c>exclusion_marks</c>, #3289); zero for an origin with
  /// none, null while this instance has not read them yet. Information: never a reason the pair is unhealthy.
  /// </summary>
  /// <docs>resilience/integrity-exclusions#metrics</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityExclusionMarksReadingTests.cs:TheHealthReport_StatesEachPairsMarks_ZeroForAnOriginWithNone_AndNotReadBeforeTheyAreReadAsync</tests>
  public IntegrityExclusionMarks? ExclusionMarks { get; init; }

  /// <summary>When this origin's pin was first seen (#3190); null when not pinned.</summary>
  public DateTimeOffset? PinnedSince { get; init; }

  /// <summary>Seconds this origin has stayed pinned (<c>seal_pin_age_seconds</c>, #3190); null when not pinned.</summary>
  public double? PinAgeSeconds { get; init; }

  /// <summary>True when repair gave up on nothing at or above the seal, no stop is recorded, no event awaits an operator, and
  /// no fact recorded for the origin is above zero.</summary>
  public bool Healthy => Reason is null;

  /// <summary>
  /// The first reason the pair is not healthy, in this order: <see cref="PINNED"/>, the <see cref="StopReason"/>,
  /// <see cref="AWAITING_OPERATOR"/>, then the first fact above zero by its name; null when healthy.
  /// </summary>
  public string? Reason {
    get {
      if (UnhealableBuckets + ExhaustedBuckets > 0) {
        return PINNED;
      }
      return StopReason ?? (AwaitingOperator > 0 ? AWAITING_OPERATOR : IntegrityHealthReport.FirstFactAboveZero(Facts));
    }
  }

  /// <summary>The <see cref="Reason"/> when repair gave up on a discrepancy at or above the seal.</summary>
  public const string PINNED = "pinned";

  /// <summary>The <see cref="Reason"/> when held events were escalated to an operator and are still unsettled.</summary>
  public const string AWAITING_OPERATOR = "awaiting_operator";
}

/// <summary>
/// An origin's integrity exclusion marks by state (#3289): held at the origin (removed from its answers), pending its
/// answer (their buckets undecided), and unknown to it (nothing to remove).
/// </summary>
/// <param name="Held">Marks the origin holds.</param>
/// <param name="Pending">Marks whose place at the origin is not known yet.</param>
/// <param name="Unknown">Marks the origin answered it does not hold.</param>
/// <docs>resilience/integrity-exclusions#metrics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityExclusionMarksReadingTests.cs:TheHealthReport_StatesEachPairsMarks_ZeroForAnOriginWithNone_AndNotReadBeforeTheyAreReadAsync</tests>
public sealed record IntegrityExclusionMarks(long Held, long Pending, long Unknown) {
  /// <summary>Every mark, whatever its state.</summary>
  public long Total => Held + Pending + Unknown;
}
