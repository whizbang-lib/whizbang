// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// Why an origin's seal stops below the origin's head, as the audit records it (#3164). A pin by a discrepancy repair gave
/// up on is read from the ledger instead and is not one of these.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public static class IntegritySealStops {
  /// <summary>
  /// The first unproven position lies inside one of the origin's sealed epochs, which no narrower window can compare: the
  /// seal stays at the epoch until it matches (#2927).
  /// </summary>
  public const string SEALED_EPOCH = "sealed_epoch";

  /// <summary>
  /// The first unproven position lies inside one of the origin's sealed epochs, as for <see cref="SEALED_EPOCH"/>, and events
  /// an operator excluded as unknown to the origin are among what the epoch lacks (#3321): a digest proved the origin still
  /// counts some of them there, and something else keeps the epoch unmatched, or the search over them stopped at its bound.
  /// </summary>
  /// <docs>resilience/integrity-exclusions#an-excluded-event-the-origin-still-counts</docs>
  public const string EXCLUDED_EVENTS = "excluded_events";

  /// <summary>
  /// The window above the seal matches only with events held without the origin's position that could not be placed in
  /// it: the seal stops before it until they are positioned, placed or excluded (#3014).
  /// </summary>
  public const string HELD_EVENTS = "held_events";

  /// <summary>
  /// The window the seal stands at matched, but its answer came in more than one manifest chunk and could not be certified
  /// from them (#3293): the origin predates answers assembled across chunks, a chunk was split further to fit the
  /// transport, or an earlier answer for the window never had every chunk compared. The seal stays at the window's start
  /// until an answer for it is certified.
  /// </summary>
  public const string EPOCH_ANSWER_OVER_ONE_CHUNK = "epoch_answer_over_one_chunk";
}

/// <summary>
/// The names of the health facts the framework records (#3164). A health fact is a named count of something that needs an
/// operator's attention, recorded by whatever part of the framework finds it, per origin or for the whole service, and
/// reported by the integrity health report and the <c>whizbang.stream_integrity.health_facts</c> gauge. A count above
/// zero makes its pair (or the service) unhealthy.
/// </summary>
/// <remarks>
/// This is the extension point for additional health facts: a new finding records its count under a new name through
/// <see cref="Whizbang.Core.Messaging.IWorkCoordinator.IntegrityRecordHealthFactAsync"/>, and the report, the gauge and
/// the SQL report pick it up with no change of their own.
/// </remarks>
/// <docs>resilience/stream-integrity#health-facts</docs>
public static class IntegrityHealthFacts {
  /// <summary>
  /// The streams the audit's coverage walk found a registered perspective never folded (service-wide), counted over a whole
  /// lap of the walk (#3294): the pages from the start of the store to its end, each counted once. A completed lap records
  /// its exact total, at the lap's completion. While a lap is in progress the fact is a floor, flagged by
  /// <see cref="COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS"/>: what the lap has found so far, recorded only once it is more than
  /// the last completed lap's total, which stands until then. Before #3294 it counted one page of the walk, at most
  /// <c>MaxCoverageGapReportsPerAudit</c> gaps, so a backlog of any size read as the cap. In a store that keeps what the audit
  /// verified (#3496) it is the streams with a gap on the audit's open list, recorded at every audit, and a floor until a
  /// full pass has read the whole store.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-coverage-gap-count-is-a-laps-total</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerCoverageBacklogTests.cs:TheFact_StatesTheLapTotal_AndAtLeastWhileTheLapIsInProgressAsync</tests>
  public const string COVERAGE_GAP_STREAMS = "coverage_gap_streams";

  /// <summary>
  /// 1 while <see cref="COVERAGE_GAP_STREAMS"/> is a floor: the walk's lap is in progress and has already found more gap
  /// streams than the last completed lap's total, so the service has at least that many (#3294). 0 once a lap completes
  /// and the count is its exact total. It is never above zero while <see cref="COVERAGE_GAP_STREAMS"/> is zero, so it
  /// changes no health state, and it orders after it, so it never names the reason either.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-coverage-gap-count-is-a-laps-total</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerCoverageBacklogTests.cs:TheFact_StatesTheLapTotal_AndAtLeastWhileTheLapIsInProgressAsync</tests>
  public const string COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS = "coverage_gap_streams_lap_in_progress";

  /// <summary>
  /// The hours, rounded up, by which the full coverage pass under way (#3496) has run over its period
  /// (<c>Whizbang:StreamIntegrity:CoverageFullPassPeriod</c>); 0 while it has not. The store is too large to be read within
  /// the period by audits of <c>CoverageWalkBudgetPerAudit</c> each, so a gap that no audit could see waits longer than
  /// configured to be found. Service-wide, recorded at every audit.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageVerification.cs:AFullPassOverItsPeriod_SaysSo_InTheLogAndTheHealthFactAsync</tests>
  public const string COVERAGE_FULL_PASS_OVERDUE_HOURS = "coverage_full_pass_overdue_hours";

  /// <summary>
  /// Per origin, the legacy composite children (#3184) whose stream holds the origin's copy of them: duplicates the #2818
  /// rule excludes only after days of re-asks, which the operator's cleanup excludes now
  /// (<c>resilience/legacy-composite-children#clearing-the-duplicates</c>). Recorded each maintenance cycle from the
  /// identification's counts (<see cref="Whizbang.Core.Messaging.ILegacyCompositeChildren.IdentifyAsync"/>).
  /// </summary>
  /// <remarks>
  /// The children waiting for the origin's answer are no health fact: waiting is their normal state between the origin's
  /// daily re-asks, with nothing for an operator to do, so a fact for them would warn for days. Their count stays
  /// available through the identification and <c>wh_legacy_composite_children</c>.
  /// </remarks>
  public const string LEGACY_CHILD_ELIGIBLE_DUPLICATES = "legacy_child_eligible_duplicates";

  /// <summary>
  /// Per origin, the legacy composite children (#3244) escalated to an operator and still unsettled: the origin answered each
  /// unknown to the bound, and no further answer will change it (<c>resilience/legacy-composite-children#awaiting-an-operator</c>).
  /// Recorded each maintenance cycle from the identification's counts, as
  /// <see cref="LEGACY_CHILD_ELIGIBLE_DUPLICATES"/> is.
  /// </summary>
  public const string LEGACY_CHILD_AWAITING_OPERATOR = "legacy_child_awaiting_operator";

  /// <summary>
  /// Per origin (#3267; service-wide before it), 1 when the last identification of the legacy composite children (#3244)
  /// read that origin to its bound (<see cref="Whizbang.Core.Messaging.LegacyCompositeChildOptions.MaxRowsRead"/>, a bound
  /// of each origin's own), so that origin's counts are floors; 0 after a complete read of it. Raise the bound until it
  /// reads 0.
  /// </summary>
  public const string LEGACY_CHILD_REPORT_TRUNCATED = "legacy_child_report_truncated";

  /// <summary>
  /// The sealed digest epochs (service-wide) whose deferred refold (#3205) has waited in the refold queue longer than two
  /// maintenance intervals: a queue that is not draining, so those epochs' seals answer with folds that may be stale.
  /// Recorded by every drain (<see cref="Whizbang.Core.Messaging.IWorkCoordinator.DrainSealedEpochRefoldsAsync"/>, #3219),
  /// and back to zero once they drain.
  /// </summary>
  public const string SEALED_EPOCH_REFOLDS_UNDRAINED = "sealed_epoch_refolds_undrained";

  /// <summary>
  /// The addressees (an origin asked, or a requester answered) whose last integrity message of a kind could not be made
  /// to fit the transport's message size limit, service-wide (#3215): a part of it that cannot be split further was not
  /// sent (<see cref="Whizbang.Core.Messaging.IntegrityWire"/>). Recorded by the sending instance when the count changes.
  /// </summary>
  public const string OVERSIZED_INTEGRITY_MESSAGES = "oversized_integrity_messages";

  /// <summary>
  /// Per origin, the sealed epochs its seal has not passed whose held-subset search by digest stopped at its work bound
  /// (<c>OriginPositionFill:HeldSubsetMaxPairs</c>, #3243): more held events could hold what the epoch lacks than the bound
  /// lets one search read, so nothing is placed and the seal stays at the epoch. Each such epoch is recorded with its
  /// deficit and candidates in <c>wh_verified_placement_subset_outcomes</c>. Recorded by every held-subset search of the
  /// origin, and back to zero once a wider bound, a position or an exclusion settles them.
  /// </summary>
  public const string HELD_SUBSET_SEARCH_OVER_BOUND = "held_subset_search_over_bound";

  /// <summary>
  /// Per origin, the events this service holds at positions inside sealed epochs its seal has not passed that the origin
  /// answered it does not hold, in its store, its archive or any record of a purge (#3266): data the origin lost after
  /// delivering it, so those epochs cannot match and the seal stays below them. <c>wh_origin_surplus_checks</c> names each
  /// event (answer 2) with its epoch. Nothing excludes them on its own: an operator who accepts the loss excludes them
  /// through the reversible exclusion path (<c>resilience/stream-integrity#an-event-the-origin-lost</c>), and the fact falls
  /// back to zero once they are excluded, the origin holds them again, or the seal passes their epoch.
  /// </summary>
  public const string ORIGIN_LOST_POSITIONED_EVENTS = "origin_lost_positioned_events";
}

/// <summary>One recorded health fact (#3164).</summary>
/// <param name="Name">The fact's name, one of <see cref="IntegrityHealthFacts"/> or a name another part records.</param>
/// <param name="Value">The count; above zero needs attention.</param>
/// <param name="RecordedAt">When it was last recorded.</param>
/// <docs>resilience/stream-integrity#health-facts</docs>
public readonly record struct IntegrityHealthFact(string Name, long Value, DateTimeOffset RecordedAt);

/// <summary>
/// One audited origin pair's health findings as the database states them (#3164): the discrepancies repair gave up on at
/// or above the seal, why the seal stops when the audit recorded a reason, and the facts recorded for the origin.
/// </summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="OriginServiceName">Its name, from its checkpoints; its id when none was recorded.</param>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public sealed record IntegrityPairHealth(Guid OriginServiceId, string OriginServiceName) {
  /// <summary>Discrepancies marked unhealable at or above the seal.</summary>
  public long UnhealableBuckets { get; init; }

  /// <summary>Discrepancies whose repair budget is spent at or above the seal (and not unhealable).</summary>
  public long ExhaustedBuckets { get; init; }

  /// <summary>One of <see cref="IntegritySealStops"/> while the seal has not passed the stop the audit recorded; else null.</summary>
  public string? StopReason { get; init; }

  /// <summary>The facts recorded for this origin.</summary>
  public IReadOnlyList<IntegrityHealthFact> Facts { get; init; } = [];

  /// <summary>When this origin's pin was first seen (#3190); null when not pinned.</summary>
  public DateTimeOffset? PinnedSince { get; init; }

  /// <summary>How long, in seconds, this origin has stayed pinned (<c>seal_pin_age_seconds</c>, #3190); null when not pinned.</summary>
  public double? PinAgeSeconds { get; init; }
}

/// <summary>
/// The health findings of every audited origin pair and of the service (#3164), read by the instance holding the
/// maintainer duty on its maintenance tick, from <c>wh_integrity_health_report</c>.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-health-report</docs>
public sealed record IntegrityHealthReading {
  /// <summary>No reading: another instance reports it, the read failed, or the engine keeps no ledger.</summary>
  public static IntegrityHealthReading NotReported { get; } = new();

  /// <summary>Whether the reading was taken.</summary>
  public bool Reported { get; init; }

  /// <summary>Every audited origin pair: an origin with a seal and a request address.</summary>
  public IReadOnlyList<IntegrityPairHealth> Pairs { get; init; } = [];

  /// <summary>The facts recorded for the whole service, such as <see cref="IntegrityHealthFacts.COVERAGE_GAP_STREAMS"/>.</summary>
  public IReadOnlyList<IntegrityHealthFact> ServiceFacts { get; init; } = [];

  /// <summary>What the perspective coverage audit has verified (#3496); null before its first audit.</summary>
  /// <docs>resilience/stream-integrity#what-the-coverage-audit-reports</docs>
  public Whizbang.Core.Messaging.CoverageVerificationStatus? Coverage { get; init; }

  /// <summary>
  /// Per origin, the events held without its position (<c>wh_origin_positions_unfilled</c>), read with the findings on the
  /// same tick (#3245); null when the reading did not read them. Published to the <c>origin_positions_unfilled</c> gauge, so
  /// an instance that has just taken the maintainer duty reports the count before its first position fill.
  /// </summary>
  public IReadOnlyList<(Guid OriginServiceId, long Unfilled)>? UnfilledOriginPositions { get; init; }

  /// <summary>
  /// Per origin, the held events escalated to an operator and still unsettled (<c>wh_origin_positions_awaiting_operator</c>),
  /// read with the findings on the same tick (#3245); null when the reading did not read them.
  /// </summary>
  public IReadOnlyList<(Guid OriginServiceId, long Awaiting)>? OriginPositionsAwaitingOperator { get; init; }
}
