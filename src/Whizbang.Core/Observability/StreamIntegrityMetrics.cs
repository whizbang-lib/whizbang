// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Whizbang.Core.Observability;

/// <summary>
/// Metrics for the stream-integrity subsystem (checkpoints, gap detection, backfill, deep audit,
/// self-healing repair). Meter name: <c>Whizbang.StreamIntegrity</c>.
/// </summary>
/// <remarks>
/// <para>
/// Stream integrity is SELF-HEALING by default (<see cref="Whizbang.Core.Messaging.IntegrityRepairMode.AutoRepairCapped"/>),
/// which makes this surface load-bearing: operators must be able to SEE what the healer detects
/// and repairs. The two alarm-worthy signals:
/// </para>
/// <list type="bullet">
///   <item><description><b>GapsDetected / DivergencesDetected sustained &gt; 0</b> — deliveries are
///   being lost and repaired; find the transport/infrastructure cause.</description></item>
///   <item><description><b>DigestDriftHealed &gt; 0</b> — the incrementally-maintained digest table
///   disagreed with the store recompute: an unaccounted write path touched audited rows.</description></item>
/// </list>
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityMetricsTests.cs</tests>
public sealed class StreamIntegrityMetrics {
#pragma warning disable CA1707
  /// <summary>OpenTelemetry meter name.</summary>
  public const string METER_NAME = "Whizbang.StreamIntegrity";

  /// <summary>The tag naming the origin service a reading is about.</summary>
  public const string ORIGIN_SERVICE_ID_TAG = "origin_service_id";

  /// <summary>The tag naming how a ledger bucket opened or closed (#2256).</summary>
  public const string HOW_TAG = "how";

  /// <summary><c>how</c> on <see cref="LedgerBucketsOpened"/>: a row recorded for a bucket the ledger did not hold.</summary>
  public const string OPENED_NEW = "new";

  /// <summary><c>how</c> on <see cref="LedgerBucketsOpened"/>: an unhealable mark lifted, so repair can act again.</summary>
  public const string OPENED_REOPENED = "reopened";

  /// <summary><c>how</c> on <see cref="LedgerBucketsClosed"/>: a comparison removed the row.</summary>
  public const string CLOSED_HEALED = "healed";

  /// <summary><c>how</c> on <see cref="LedgerBucketsClosed"/>: the row was removed without a heal.</summary>
  public const string CLOSED_FORGOTTEN = "forgotten";

  /// <summary><c>how</c> on <see cref="LedgerBucketsClosed"/>: the bucket was marked unhealable.</summary>
  public const string CLOSED_UNHEALABLE = "unhealable";
#pragma warning restore CA1707

  /// <summary>Phase B checkpoints this origin published (empty windows included — the liveness beat).</summary>
  public PassiveCounter<long> CheckpointsPublished { get; }

  /// <summary>Phase B checkpoints received from other origins. Tagged by origin.</summary>
  public PassiveCounter<long> CheckpointsReceived { get; }

  /// <summary>CONFIRMED continuity gaps (deficit persisted past the next checkpoint). Tagged by origin + event_type.</summary>
  public PassiveCounter<long> GapsDetected { get; }

  /// <summary>CONFIRMED audit divergences (bucket digest disagreed with the origin's manifest). Tagged by origin + event_type.</summary>
  public PassiveCounter<long> DivergencesDetected { get; }

  /// <summary>LOCAL coverage gaps (settled history a registered perspective never folded). Tagged by perspective.</summary>
  public PassiveCounter<long> CoverageGapsDetected { get; }

  /// <summary>
  /// LOCAL coverage gaps the audit reported for an operator instead of auto-rebuilding them (#2719, #2720), so they spent
  /// no rebuild budget. Tagged by perspective and reason (<see cref="COVERAGE_GAP_STATE_BASED"/>: the rebuilder refuses the
  /// state-based stream; <see cref="COVERAGE_GAP_UNCHANGED_AFTER_REBUILD"/>: an earlier auto-rebuild left the gap as it
  /// was, and the audit is backing off). Sustained non-zero means gaps no rebuild repairs.
  /// </summary>
  /// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerGapEligibilityTests.cs</tests>
  public PassiveCounter<long> CoverageGapsNeedingOperator { get; }

  /// <summary>The <c>reason</c> tag of <see cref="CoverageGapsNeedingOperator"/>.</summary>
  public const string COVERAGE_GAP_REASON_TAG = "reason";

  /// <summary><see cref="CoverageGapsNeedingOperator"/>: the stream is state-based, and a rebuild refuses it (#2720).</summary>
  public const string COVERAGE_GAP_STATE_BASED = "state_based";

  /// <summary><see cref="CoverageGapsNeedingOperator"/>: an earlier auto-rebuild left the gap unchanged (#2719).</summary>
  public const string COVERAGE_GAP_UNCHANGED_AFTER_REBUILD = "unchanged_after_rebuild";

  /// <summary>Scoped re-delivery repair requests sent. Tagged by source (checkpoint | audit) + origin.</summary>
  public PassiveCounter<long> RepairsRequested { get; }

  /// <summary>LOCAL rebuilds dispatched for coverage gaps. Tagged by perspective.</summary>
  public PassiveCounter<long> RebuildsRequested { get; }

  /// <summary>
  /// #3294: bulk coverage catch-ups the audit queued, one per perspective whose repairable gaps in a lap of the walk passed
  /// <c>CoverageCatchUpThreshold</c>. Tagged by perspective.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityMetricsTests.cs</tests>
  public PassiveCounter<long> CoverageCatchUpsRequested { get; }

  /// <summary>
  /// #3294: gap streams a bulk coverage catch-up handed to its batches' rebuilds. Tagged by perspective. Its rate is the
  /// catch-up's repair rate; flat while a catch-up is queued means the queue or the heavy-work admission is holding it.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageCatchUpTests.cs:ACatchUp_RebuildsThePerspectivesGapStreams_InBatchesOfTheConfiguredSize_UntilTheWalkEndsAsync</tests>
  public PassiveCounter<long> CoverageCatchUpStreams { get; }

  /// <summary>
  /// #3382: the queries the audit's coverage walk ran. Untagged. It moves while a lap of a large store is under way, so a
  /// lap spread over several audits is seen to go on; beside <see cref="CoverageLapsCompleted"/> it says how many a lap takes.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageBudget.cs:ALapOverSeveralAudits_IsMeasuredAsItGoes_AndWhenItEndsAsync</tests>
  public PassiveCounter<long> CoverageWalkQueries { get; }

  /// <summary>#3382: laps of the coverage walk the audit completed, from the start of the store to its end. Untagged.</summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageBudget.cs:ALapOverSeveralAudits_IsMeasuredAsItGoes_AndWhenItEndsAsync</tests>
  public PassiveCounter<long> CoverageLapsCompleted { get; }

  /// <summary>
  /// #3382: how long one completed lap of the coverage walk took, in seconds, from the start of its first audit's walk to its
  /// end, the time between audits included. Untagged. It is the longest a new coverage gap can wait to be found.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageBudget.cs:ALapOverSeveralAudits_IsMeasuredAsItGoes_AndWhenItEndsAsync</tests>
  public Histogram<double> CoverageLapDuration { get; }

  /// <summary>Manifest requests sent to origins by the audit worker. Tagged by origin, sweep and reason (#2349:
  /// nothing_remembered, moved, bound_reached, every_cycle or sweep; #3044: stream_starts, an ask made for the stream start
  /// questions it carries).</summary>
  public PassiveCounter<long> ManifestsRequested { get; }

  /// <summary>Manifest chunks answered as an origin. Tagged by level.</summary>
  public PassiveCounter<long> ManifestChunksSent { get; }

  /// <summary>Type-level mismatches escalated to stream-level manifest requests. Tagged by origin.</summary>
  public PassiveCounter<long> DrillDownsRequested { get; }

  /// <summary>
  /// #2102: windowed stream buckets a comparison could not decide because the consumer holds some of their events
  /// without the origin's commit sequence. Not deficits: none is recorded or repaired, and the full-history comparison
  /// decides those streams. Tagged by origin.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
  public PassiveCounter<long> UnplacedBuckets { get; }

  /// <summary>
  /// #3035: buckets a whole-history (table-level) comparison found differing from the origin only by composite children
  /// placed by correspondence, whose stored digest still folds the ids they are held under. Known, explained by their
  /// recorded placements: none is reported, repaired or kept open. Tagged by origin and level.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
  public PassiveCounter<long> PlacementExplainedBuckets { get; }

  /// <summary>
  /// #2115: ledger rows the idle re-check claimed and asked their owner to answer again. Tagged by origin.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  public PassiveCounter<long> LedgerRowsRechecked { get; }

  /// <summary>
  /// #2115: ledger rows a re-check answer removed, because their bucket now matches or is undecided. Tagged by origin.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  public PassiveCounter<long> LedgerRowsRecheckCleared { get; }

  /// <summary>
  /// #2106: stream digest buckets the id-lane backfill found disagreeing with their events and corrected, each also
  /// logged at Warning with its stored and recomputed values. Sustained non-zero means a write path changes digests
  /// without the shared fold. Tagged by kind (drift_updated | drift_removed | drift_added).
  /// </summary>
  /// <docs>resilience/stream-integrity#one-digest-fold</docs>
  public PassiveCounter<long> StreamDigestDriftCorrected { get; }

  /// <summary>Phase S state-only backfill requests broadcast for consumed-set growth (value = new type count).</summary>
  public PassiveCounter<long> BackfillsRequested { get; }

  /// <summary>#2092: paced backfill windows requested of owners, retries included. Tagged by event_type.</summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  public PassiveCounter<long> BackfillWindowsRequested { get; }

  /// <summary>#2092: events the answered backfill windows selected. Tagged by event_type.</summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  public PassiveCounter<long> BackfillEventsReceived { get; }

  /// <summary>#2092: paced backfills that ended. Tagged by outcome (complete | unanswered).</summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  public PassiveCounter<long> BackfillsEnded { get; }

  /// <summary>
  /// #2098: redelivery answers an origin stopped at its event bound with more of the selection left. A windowed
  /// backfill continues from where the answer stopped; any other request does not, so a non-zero rate on the
  /// "ordinary" kind means requests wider than the bound.
  /// Tagged by kind (window | ordinary).
  /// </summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  public PassiveCounter<long> RedeliveryAnswersCapped { get; }

  /// <summary>Settled digest buckets checked by the trust-but-verify sweep.</summary>
  public PassiveCounter<long> DigestBucketsVerified { get; }

  /// <summary>Digest buckets the sweep HEALED (drift — an unaccounted write path). Tagged by kind (updated | removed | added).</summary>
  public PassiveCounter<long> DigestDriftHealed { get; }

  /// <summary>Re-delivery requests served as an origin (repair + backfill flows).</summary>
  public PassiveCounter<long> RedeliveryRequestsReceived { get; }

  /// <summary>Origin side: seconds from receiving a manifest request to publishing its last chunk.
  /// Tagged level / windowed / recompute. Epoch-served answers should be milliseconds — a slow
  /// answer means the epochs are not serving and the fold fell back to the store.</summary>
  public Histogram<double> ManifestAnswerDuration { get; }

  /// <summary>Consumer side: seconds from receiving a manifest chunk to finishing its comparison
  /// (ledger batches and repair sends included). THE early warning for the compare-slower-than-
  /// arrival failure: when p99 approaches the manifest arrival interval, chunks queue behind the
  /// gate and every queued chunk holds its deserialized payload in memory.</summary>
  public Histogram<double> ManifestCompareDuration { get; }

  /// <summary>Origin side: seconds to select and publish one redelivery request's bundles.</summary>
  public Histogram<double> RedeliveryBuildDuration { get; }

  /// <summary>Seconds from a divergent bucket's FIRST sighting to its proven heal — the per-stream
  /// time-to-reconcile. Read back from the heal's own delete (the row already carried the clock);
  /// no extra work is done to measure it.</summary>
  public Histogram<double> BucketHealSeconds { get; }

  /// <summary>Manifest chunks declined at the non-queueing compare gate. Sustained growth means
  /// comparisons cannot keep up with arrivals — the pressure reading behind the gate.</summary>
  public PassiveCounter<long> ComparesDeclined { get; }

  /// <summary>Events selected and shipped in redelivery bundles as an origin.</summary>
  public PassiveCounter<long> RedeliveryEventsShipped { get; }

  /// <summary>#2704: the reason a redelivered event was refused: it alone is over the transport's message size limit.</summary>
  public const string REFUSED_TOO_LARGE = "too_large";

  /// <summary>
  /// #2970: the reason an archived event was left out of a redelivery answer: the archive object holding it is missing,
  /// unreadable, fails its check, or does not hold it although the archive's index places it there.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
  public const string REFUSED_ARCHIVE_UNREADABLE = "archive_unreadable";

  /// <summary>
  /// #2970: the <c>kind</c> of a redelivery answer that stopped at the origin's archive read budget
  /// (<c>RedeliveryPumpOptions.MaxArchiveObjectsPerAnswer</c>, <c>MaxArchiveBytesPerAnswer</c>).
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-reads-the-archive-through</docs>
  public const string CAPPED_ARCHIVE_BUDGET = "archive_budget";

  /// <summary>
  /// #2704: events an origin left out of a redelivery answer because they cannot be shipped: tagged by reason
  /// (<c>too_large</c>: the event alone serializes over the transport's message size limit and no body offload is
  /// configured). The rest of the answer ships; the receiver never marks the event's stream covered by it.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-repair-answer-fits-the-transport</docs>
  public PassiveCounter<long> RedeliveryEventsRefused { get; }

  /// <summary>Repair traffic discarded because RepairMode is ReportOnly: re-delivery requests declined as an
  /// origin, bundles completed without fan-out as a consumer, and parked rows swept by maintenance (tag
  /// <c>role</c>: origin_request, consumer_bundle, maintenance_sweep).</summary>
  public PassiveCounter<long> RepairTrafficDiscarded { get; }

  /// <summary>Windowed stream pages followed via the resume cursor (per follow).</summary>
  public PassiveCounter<long> ManifestPagesFollowed { get; }

  /// <summary>Cursor-follow chains stopped at MaxManifestPagesPerAudit. Persistent growth means
  /// lanes are wider than the page budget covers per audit — raise the cap or accept the pace.</summary>
  public PassiveCounter<long> ManifestPagesCapped { get; }

  /// <summary>Stored events whose empty origin columns a redelivery filled: history received before the store
  /// recorded origins, now verifiable under its origin. Growth during convergence after an upgrade is expected; it
  /// stops once that history has been redelivered once.</summary>
  /// <docs>resilience/stream-integrity#pre-stamp-history</docs>
  public PassiveCounter<long> OriginsAdopted { get; }

  /// <summary>Redelivered copies of a superseding key the store did not store again because it already holds a newer
  /// copy of that key (#2350): each is satisfied, so it is neither stored above the newest nor read as missing. Growth
  /// means consumers reap superseded copies before their origins do.</summary>
  /// <docs>fundamentals/events/superseding-events#redelivered-copies</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryReconcilerTests.cs:Reconcile_ACopyANewerHeldCopySupersedes_IsCountedSatisfied_AndNotADeficitAsync</tests>
  public PassiveCounter<long> RedeliveredCopiesSuperseded { get; }

  /// <summary>Stored events without an origin that a redelivery named an origin for but did not adopt, because the
  /// event's first hop names another service: an event this service authored, or one received from a third service,
  /// that the origin's store had filed as its own. Growth means an origin is redelivering events it did not author;
  /// the warning logged once per bundle names the origin.</summary>
  /// <docs>resilience/stream-integrity#pre-stamp-history</docs>
  public PassiveCounter<long> OriginsRefused { get; }

  /// <summary>Buckets recorded as ones repair cannot change: a redelivery answered with events that were all already
  /// stored under their origin, so repair stops asking for them. Each bucket is counted once.</summary>
  /// <docs>resilience/stream-integrity#unhealable-buckets</docs>
  public PassiveCounter<long> RepairsUnhealable { get; }

  /// <summary>
  /// #1792: deficit buckets a manifest comparison could not add to the paced repair drain's ledger,
  /// deferred to a later audit. Tagged by origin and reason: <c>per_audit_cap</c>
  /// (<c>MaxRepairDrainAdmissionsPerComparison</c> new buckets already admitted by this comparison; #2931, the tag keeps
  /// its name) or
  /// <c>backlog_cap</c> (the ledger holds <c>MaxRepairDrainBacklog</c> rows). Sustained growth means
  /// discovery outpaces the drain: raise <c>RepairDrainRatePerSecond</c> or accept the pace.
  /// </summary>
  public PassiveCounter<long> RepairsDeferred { get; }

  /// <summary>
  /// #2184: each time the paced repair drain starts holding because <c>MaxOutstandingRepairAnswers</c> buckets await
  /// their answer; counted once per hold, not per tick. A rising count means answers lag the requests: the drain is
  /// pacing itself to the rate they land at.
  /// </summary>
  /// <docs>resilience/stream-integrity#outstanding-repair-answers-are-capped</docs>
  public PassiveCounter<long> RepairDrainHolds { get; }

  /// <summary>Integrity deliveries recorded for the maintainer's drain (#2001); a copy already recorded is not counted
  /// again. Tagged by type.</summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public PassiveCounter<long> IntegrityDeliveriesQueued { get; }

  /// <summary>Integrity deliveries the maintainer's drain handled. Tagged by type.</summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public PassiveCounter<long> IntegrityDeliveriesProcessed { get; }

  /// <summary>Failed attempts at an integrity delivery, each retried after a backoff. Tagged by type.</summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public PassiveCounter<long> IntegrityDeliveriesFailed { get; }

  /// <summary>Integrity deliveries dropped: attempts spent, or no handler registered for the type. Tagged by type and
  /// reason (<c>attempts_exhausted</c> | <c>no_handler</c>). Each drop is also logged as a warning naming the type.</summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public PassiveCounter<long> IntegrityDeliveriesDropped { get; }

  /// <summary>Domains two services claim on their checkpoints, counted once per contesting pair and domain; neither
  /// claimant is used for the domain. Tagged by domain.</summary>
  /// <docs>resilience/stream-integrity#ownership-is-exchanged-on-the-checkpoint</docs>
  public PassiveCounter<long> OwnershipConflicts { get; }

  /// <summary>Redelivery requests an origin declined to answer. Tagged by reason (<c>own_request</c>: the service's
  /// own backfill broadcast came back to it).</summary>
  /// <docs>resilience/stream-integrity#redelivery-ships-only-what-the-origin-wrote</docs>
  public PassiveCounter<long> RedeliveryRequestsIgnored { get; }

  /// <summary>#2116: children of a redelivery bundle stored under their type's true owner, because the origin the bundle
  /// names does not own the type (it answered with events it had only received). Each bundle is also logged at Warning.</summary>
  /// <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
  public PassiveCounter<long> RedeliveredChildrenReattributed { get; }

  /// <summary>
  /// #2273: repaired events (children of a redelivery bundle) by how their receptors were decided: tag <c>delivery</c>
  /// is <c>state_only</c> or <c>receptors</c> (the event runs the receptors declared to run on repair), tag
  /// <c>reason</c> says why (<see cref="Messaging.RepairReceptorReason"/> in snake case). Counted when the bundle is
  /// expanded, so a child the inbox then drops as a duplicate is counted too.
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  public PassiveCounter<long> RepairedEvents { get; }

  /// <summary>#2116: stored events recorded under an origin that does not own their type, re-attributed to the owner by
  /// the misattributed-origin correction. Each batch is also logged at Warning, per type, origin and owner.</summary>
  /// <docs>resilience/stream-integrity#an-origin-that-does-not-own-the-type</docs>
  public PassiveCounter<long> MisattributedOriginsCorrected { get; }

  /// <summary>#2573: events this service wrote, stored under another origin before migration 594, returned to the local
  /// lane by the one-off restoration. Tag <c>shape</c> is <c>reaction</c> (stored with no origin position) or
  /// <c>return</c> (stored with the position of another service's redelivery bundle).</summary>
  /// <docs>resilience/stream-integrity#events-written-here-returned</docs>
  public PassiveCounter<long> WrittenHereOriginsRestored { get; }

  /// <summary>#2573: unpositioned events the restoration left under their origin because nothing proves this service wrote
  /// them (their origin disowned them, or nothing records their first hop's service).</summary>
  /// <docs>resilience/stream-integrity#events-written-here-returned</docs>
  public PassiveCounter<long> WrittenHereRestorationAmbiguous { get; }

  /// <summary>#2588: received events an operator excluded from integrity checks, tagged by <c>origin</c>.</summary>
  /// <docs>resilience/integrity-exclusions#metrics</docs>
  public PassiveCounter<long> ExclusionsMarked { get; }

  /// <summary>#2588: integrity exclusions an operator reversed, tagged by <c>origin</c>.</summary>
  /// <docs>resilience/integrity-exclusions#metrics</docs>
  public PassiveCounter<long> ExclusionsUnmarked { get; }

  /// <summary>#2544: events named in position requests sent to their origins, tagged by <c>origin</c>.</summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public PassiveCounter<long> OriginPositionsRequested { get; }

  /// <summary>#2544: received events whose missing origin position an origin's answer filled, tagged by <c>origin</c>.</summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public PassiveCounter<long> OriginPositionsFilled { get; }

  /// <summary>#2994: received events named in a request for their origin stream version, tagged by <c>origin</c>.</summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public PassiveCounter<long> OriginStreamVersionsRequested { get; }

  /// <summary>#2994: received events given the origin stream version an origin's answer carried, tagged by <c>origin</c>.</summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public PassiveCounter<long> OriginStreamVersionsFilled { get; }

  /// <summary>
  /// #3256: fill cycles in which an origin's count of received events without a position read the same as in the cycles
  /// before it, three or more in a row: the fill is asking and nothing is filled. Tagged by <c>origin</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-fill-that-makes-no-progress</docs>
  public PassiveCounter<long> OriginPositionFillNoProgress { get; }

  /// <summary>#2544: position answers that did not fill, tagged by <c>origin</c> and <c>answer</c>: <c>not_yet_stamped</c>
  /// (asked again on the next lap) or <c>unknown</c> (never asked again).</summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public PassiveCounter<long> OriginPositionsUnfilled { get; }

  /// <summary>
  /// #3015: received events escalated to an operator, tagged by <c>origin</c>: answered unknown the resolution bound's number
  /// of times with no origin copy in their stream. Each event counts once.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  public PassiveCounter<long> OriginPositionsEscalated { get; }

  /// <summary>
  /// #3345: received events excluded from integrity by rule, tagged by <c>origin</c>: positioned events of a sealed epoch's
  /// surplus whose origin answered that it purged their whole stream. Each exclusion counts once.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  public PassiveCounter<long> PurgedSurplusExcluded { get; }

  /// <summary>
  /// #3087: integrity answers that were not evidence, tagged by <c>kind</c>, the question the answer's level could not
  /// answer (<c>composite_child_unknown</c>: a composite child answered unknown; <c>placed_child_ids</c>: a placed child's
  /// re-ask). Such an answer counts toward nothing, and the question stays open.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
  public PassiveCounter<long> IncompatibleAnswers { get; }

  /// <summary>
  /// #3016: integrity requests dropped before they were sent because the same request (same origin, same events, same
  /// kind) had already been sent in the same cycle, tagged by <c>kind</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#one-request-per-cycle</docs>
  public PassiveCounter<long> DuplicateRequestsDropped { get; }

  /// <summary>
  /// Round 11 (#3068): ask sources of the origin-position fill that failed in a cycle, tagged by <c>source</c>
  /// (<see cref="OriginPositionFillSources"/>). A failed source costs that source the cycle: the fill's other sources and
  /// its stream-version asks still run, and the step reports the failure to the maintenance cycle, which counts a step that
  /// keeps failing (<c>whizbang.maintenance.task_failures</c>).
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_APlacedChildAskThatFails_StillSendsTheWalksAndTheVersionAsks_AndCountsTheFailureAsync</tests>
  public PassiveCounter<long> OriginPositionFillSourceFailures { get; }

  /// <summary>
  /// #3071, #3075: held-subset searches of one-epoch windows, one per (tenant, type) bucket searched, tagged by
  /// <c>outcome</c> (<see cref="HeldSubsetOutcomes"/>): <c>placed</c>, or why nothing was.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_AHeldSubsetNothingPlaces_IsAMismatch_AndItsOutcomeIsCountedAsync</tests>
  public PassiveCounter<long> HeldSubsetSearches { get; }

  /// <summary>The outcomes of a held-subset search: the values of <see cref="HeldSubsetSearches"/>' <c>outcome</c> tag.</summary>
  public static IReadOnlyList<string> HeldSubsetOutcomes { get; } =
    ["placed", "no-match", "ambiguous", "candidates-over-cap", "subset-size-over-cap", "combinations-over-cap", "not-one-epoch", "no-deficit"];

  /// <summary>
  /// #3072: digest buckets the doubled-bucket repair took, one per bucket, tagged by <c>outcome</c>
  /// (<see cref="DoubledDigestBucketOutcomes"/>): <c>repaired</c> (rewritten), <c>already-true</c> or <c>gone</c> (cleared,
  /// nothing written), or a refusal (<see cref="DoubledDigestBucketRefusals"/>), which is never written.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs:TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync</tests>
  public PassiveCounter<long> DoubledDigestBucketRepairs { get; }

  /// <summary>The refusals of the doubled-bucket repair: the outcomes it reports and keeps marked, never writing the bucket.</summary>
  public static IReadOnlyList<string> DoubledDigestBucketRefusals { get; } =
    ["not-wholly-live", "unrecognized"];

  /// <summary>Every outcome of the doubled-bucket repair: the values of <see cref="DoubledDigestBucketRepairs"/>' <c>outcome</c> tag.</summary>
  public static IReadOnlyList<string> DoubledDigestBucketOutcomes { get; } =
    ["repaired", "already-true", "gone", .. DoubledDigestBucketRefusals];

  /// <summary>
  /// #3074: groups the removed-row work took, one per group, tagged by <c>outcome</c> (<see cref="RemovedRowOutcomes"/>):
  /// <c>given-back</c> or <c>rebuilt</c> (written), <c>undecided</c> (queued for the rebuild), <c>reading</c> (its objects
  /// still to be read back), or <c>unbalanced</c> or <c>refused</c> (nothing written, kept and reported).
  /// </summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
  public PassiveCounter<long> RemovedRowGiveBacks { get; }

  /// <summary>Every outcome of the removed-row work: the values of <see cref="RemovedRowGiveBacks"/>' <c>outcome</c> tag.</summary>
  public static IReadOnlyList<string> RemovedRowOutcomes { get; } =
    ["given-back", "undecided", "unbalanced", "rebuilt", "reading", "refused"];

  /// <summary>The ask sources of the origin-position fill, in the order a cycle asks them: the values of
  /// <see cref="OriginPositionFillSourceFailures"/>' <c>source</c> tag.</summary>
  public static IReadOnlyList<string> OriginPositionFillSources { get; } =
    ["twinned-children", "exclusions", "places", "placed-children", "walk", "stream-versions"];

  /// <summary>
  /// #2979: received events placed in an epoch by verification, their origin having purged them before it kept positions,
  /// tagged by <c>origin</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
  public PassiveCounter<long> EventsPlacedByVerification { get; }

  /// <summary>
  /// #2979: single-epoch verification answers settled, tagged by <c>origin</c> and <c>outcome</c>: <c>placed</c> (the
  /// epoch verified), <c>not_verified</c> (nothing placed; the epoch stays unsettled and reported) or <c>nothing_left</c>
  /// (no asked event was still placeable).
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
  public PassiveCounter<long> PlacementVerifications { get; }

  /// <summary>#2544: perspective cursors rewound because a filled position changed the order of a stream they applied.</summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public PassiveCounter<long> OriginPositionRewinds { get; }

  /// <summary>#2591: rewinds a filled position's reorder asked for and skipped, because no event at or after the changed
  /// version that the perspective reads still has a body (the reap deleted them), so nothing could be replayed.</summary>
  /// <docs>resilience/stream-integrity#a-rewind-never-reaches-below-the-reap-floor</docs>
  public PassiveCounter<long> OriginPositionRewindsSkipped { get; }

  /// <summary>Stored events received before origins were recorded that re-attribution gave their owner as origin.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public PassiveCounter<long> OriginsReattributed { get; }

  /// <summary>Stored events of a type this service does not own, with no known owner; out of the local lane logically.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public PassiveCounter<long> OriginsUnattributed { get; }

  /// <summary>Stored events re-attribution left because their first hop names a service other than the owner.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public PassiveCounter<long> ReattributionHopDisagreements { get; }

  /// <summary>
  /// #2256: ledger buckets opened. Tagged by how: <c>new</c> (a row recorded for a bucket the ledger did not hold) or
  /// <c>reopened</c> (a bucket marked unhealable whose local side or deficit changed, so repair can act on it again).
  /// Completion over a window is <c>closed / opened</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  public PassiveCounter<long> LedgerBucketsOpened { get; }

  /// <summary>
  /// #2256: ledger buckets closed, each counted once. Tagged by how: <c>healed</c> (a comparison removed the row: it
  /// matches, or can no longer be confirmed), <c>forgotten</c> (removed without a heal: an unconsumed type, a type its
  /// origin does not own, the row cap, a purged stream) or <c>unhealable</c> (marked as a bucket repair cannot change; a
  /// later removal of that row is not counted again). ETA is <c>ledger_open_buckets / rate(closed)</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  public PassiveCounter<long> LedgerBucketsClosed { get; }

  /// <summary>The attribute naming which opt-in check an instrument measured (#2353): one of two values, never a stream or tenant.</summary>
  public const string CHECK_TAG = "check";

  /// <summary>The <see cref="CHECK_TAG"/> value of the sealed-history re-check.</summary>
  public const string CHECK_SEAL_RECHECK = "seal_recheck";

  /// <summary>The <see cref="CHECK_TAG"/> value of the full-history compare.</summary>
  public const string CHECK_FULL_HISTORY_COMPARE = "full_history_compare";

  /// <summary>Digest epochs sealed by the maintenance closure pass (#2353).</summary>
  /// <docs>resilience/stream-integrity#sealing</docs>
  public PassiveCounter<long> EpochsSealed { get; }

  /// <summary>#3219: sealed epochs the refold-queue drain took off the queue, drifted or not; its rate is the entries
  /// drained per tick.</summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public PassiveCounter<long> SealedEpochRefoldsDrained { get; }

  /// <summary>#3219: of the drained epochs, those whose fold had drifted and was rewritten.</summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public PassiveCounter<long> SealedEpochRefoldsRewritten { get; }

  /// <summary>Sealed epochs the re-check recomputed; tagged by check (#2353).</summary>
  /// <docs>resilience/stream-integrity#seal-re-check</docs>
  public PassiveCounter<long> EpochsRechecked { get; }

  /// <summary>Drift an opt-in check found: epochs for the re-check, buckets for the full-history compare; tagged by check (#2353).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public PassiveCounter<long> CheckDriftFound { get; }

  /// <summary>Streams the full-history compare's slices took: the history it covered (#2361).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public PassiveCounter<long> CompareStreamsCovered { get; }

  /// <summary>Slices of the full-history compare run (#2361).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public PassiveCounter<long> CompareSlices { get; }

  /// <summary>Passes of the full-history compare completed: a slice reached the last stream (#2361).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public PassiveCounter<long> ComparePassesCompleted { get; }

  /// <summary>Asks the audit skipped because nothing about the origin moved since the last full match (#2349); tagged by
  /// origin. Beside <see cref="ManifestsRequested"/>, whose <c>reason</c> tag says why each ask was made.</summary>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  public PassiveCounter<long> ManifestAsksSkipped { get; }

  /// <summary>Windowed asks this origin answered without folding, because nothing had settled at or above the ask's start
  /// (#2349); tagged by level. A type-level one is answered <c>NothingSettledAbove</c>; a stream-level page or a ledger
  /// re-check stays silent.</summary>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  public PassiveCounter<long> ManifestAnswersUnchanged { get; }

  /// <summary>The <c>reason</c> tag of <see cref="ManifestsRequested"/>: why the audit asked (#2349).</summary>
  public const string ASK_REASON_TAG = "reason";

  /// <summary>The runs one completed pass of the full-history compare took (#2361).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public Histogram<long> ComparePassRuns { get; }

  /// <summary>How long one run of an opt-in check took, in seconds; tagged by check (#2353).</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public Histogram<double> CheckDuration { get; }

  private static readonly string[] _deferralReasons = ["per_audit_cap", "backlog_cap"];
  private static readonly string[] _repairSources = ["checkpoint", "audit", "bulk", "drain", "operator"];
  private static readonly string[] _checks = [CHECK_SEAL_RECHECK, CHECK_FULL_HISTORY_COMPARE];
  private static readonly string[] _driftKinds = ["updated", "removed", "added", "epoch-refolded"];
  private static readonly string[] _discardRoles = ["origin_request", "consumer_bundle", "maintenance_sweep"];

  /// <summary>Initializes a new instance of <see cref="StreamIntegrityMetrics"/>.</summary>
  public StreamIntegrityMetrics(WhizbangMetrics whizbangMetrics) {
    ArgumentNullException.ThrowIfNull(whizbangMetrics);
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);
    EpochsSealed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.epochs_sealed",
      description: "Digest epochs the maintenance closure pass sealed");
    SealedEpochRefoldsDrained = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.sealed_epoch_refolds_drained",
      description: "Sealed digest epochs the refold-queue drain took off the queue (#3219); its rate is the entries drained per tick");
    SealedEpochRefoldsRewritten = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.sealed_epoch_refolds_rewritten",
      description: "Of the drained epochs, those whose fold had drifted and was rewritten (#3219)");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.sealed_epoch_refolds_waiting",
      _refoldsWaiting,
      description: "Sealed digest epochs still queued for a deferred refold after the latest drain (#3219); no series until a drain reports, and none after a failed one");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.sealed_epoch_refold_oldest_age_seconds",
      _refoldOldestAge,
      unit: "s",
      description: "How long the oldest entry still in the sealed-epoch refold queue has waited (#3219); no series while nothing waits");
    EpochsRechecked = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.epochs_rechecked",
      description: "Sealed epochs the sealed-history re-check recomputed; tagged by check");
    CheckDriftFound = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.check_drift_found",
      description: "Drift an opt-in check found (epochs for seal_recheck, buckets for full_history_compare); tagged by check. Non-zero means an unaccounted write path");
    CheckDuration = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.check_duration", unit: "s",
      description: "One run of an opt-in integrity check, end to end; tagged by check");
    CompareStreamsCovered = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.compare_streams_covered",
      description: "Streams the full-history compare's slices took: the history it covered");
    ManifestAsksSkipped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifest_asks_skipped",
      description: "Asks the audit skipped because the seal, the origin generation, the origin's checkpoint position and the highest position held from it are unchanged since the last full match; tagged by origin");
    ManifestAnswersUnchanged = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifest_answers_unchanged",
      description: "Windowed asks this origin answered without folding because nothing had settled at or above the window start; tagged by level");
    CompareSlices = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.compare_slices",
      description: "Slices of the full-history compare run; each heals at most MaxPerRun streams");
    ComparePassesCompleted = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.compare_passes_completed",
      description: "Passes of the full-history compare completed over the streams written within its lookback");
    ComparePassRuns = meter.CreateHistogram<long>(
      "whizbang.stream_integrity.compare_pass_runs",
      description: "The runs one completed pass of the full-history compare took");

    CheckpointsPublished = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.checkpoints_published",
      description: "Continuity checkpoints published (empty windows included — the liveness beat)");
    CheckpointsReceived = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.checkpoints_received",
      description: "Continuity checkpoints received; tagged by origin");
    GapsDetected = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.gaps_detected",
      description: "CONFIRMED continuity gaps; tagged by origin + event_type — sustained non-zero means deliveries are being lost");
    DivergencesDetected = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.divergences_detected",
      description: "CONFIRMED audit divergences; tagged by origin + event_type");
    CoverageGapsDetected = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_gaps_detected",
      description: "LOCAL perspective coverage gaps; tagged by perspective");
    RepairsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repairs_requested",
      description: "Scoped re-delivery repair requests sent; tagged by source (checkpoint | audit) + origin");
    CoverageGapsNeedingOperator = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_gaps_needing_operator",
      description: "LOCAL coverage gaps reported for an operator and not auto-rebuilt; tagged by perspective and reason (state_based | unchanged_after_rebuild)");
    RebuildsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.rebuilds_requested",
      description: "LOCAL rebuilds dispatched for coverage gaps; tagged by perspective");
    CoverageCatchUpsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_catch_ups_requested",
      description: "Bulk coverage catch-ups the audit queued for a perspective past CoverageCatchUpThreshold; tagged by perspective");
    CoverageCatchUpStreams = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_catch_up_streams",
      description: "Gap streams a bulk coverage catch-up handed to its batches' rebuilds; tagged by perspective");
    CoverageWalkQueries = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_walk_queries",
      description: "Queries the audit's coverage walk ran; it moves while a lap spread over several audits goes on");
    CoverageLapsCompleted = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.coverage_laps_completed",
      description: "Laps of the coverage walk the audit completed, from the start of the store to its end");
    CoverageLapDuration = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.coverage_lap_duration", unit: "s",
      description: "One completed lap of the coverage walk, from its first audit's walk to its end, the time between audits included");
    ManifestsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifests_requested",
      description: "Manifest requests sent to origins; tagged by origin, sweep and reason (why the audit asked)");
    ManifestChunksSent = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifest_chunks_sent",
      description: "Manifest chunks answered as an origin; tagged by level");
    DrillDownsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.drill_downs_requested",
      description: "Type-level mismatches escalated to stream-level requests; tagged by origin");
    UnplacedBuckets = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.unplaced_buckets",
      description: "Windowed stream buckets left undecided because events are held without the origin's sequence; tagged by origin");
    PlacementExplainedBuckets = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.placement_explained_buckets",
      description: "Buckets whose stored digest differs from the origin's only by children placed by correspondence: known, not reported; tagged by origin and level");
    LedgerRowsRechecked = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.ledger_rows_rechecked",
      description: "Ledger rows the idle re-check asked their owner to answer again; tagged by origin");
    LedgerRowsRecheckCleared = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.ledger_rows_recheck_cleared",
      description: "Ledger rows a re-check answer removed because their bucket now matches or is undecided; tagged by origin");
    StreamDigestDriftCorrected = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.stream_digest_drift_corrected",
      description: "Stream digest buckets the id-lane backfill found drifted from their events and corrected; tagged by kind");
    BackfillsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.backfills_requested",
      description: "State-only backfill requests broadcast for consumed-set growth (value = new type count)");
    DigestBucketsVerified = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.digest_buckets_verified",
      description: "Settled digest buckets checked by the trust-but-verify sweep");
    DigestDriftHealed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.digest_drift_healed",
      description: "Digest buckets the sweep healed; tagged by kind (updated | removed | added) — non-zero means an unaccounted write path");
    RedeliveryRequestsReceived = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivery_requests_received",
      description: "Re-delivery requests served as an origin (repair + backfill flows)");

    ManifestAnswerDuration = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.manifest_answer_duration", unit: "s",
      description: "Origin: receipt of a manifest request to its last chunk published (epoch-served answers should be ms)");
    ManifestCompareDuration = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.manifest_compare_duration", unit: "s",
      description: "Consumer: receipt of a manifest chunk to comparison done — p99 nearing the arrival interval means chunks are queuing");
    RedeliveryBuildDuration = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.redelivery_build_duration", unit: "s",
      description: "Origin: one redelivery request's select-and-publish, end to end");
    BucketHealSeconds = meter.CreateHistogram<double>(
      "whizbang.stream_integrity.bucket_heal_seconds", unit: "s",
      description: "First sighting of a divergent bucket to its proven heal — per-stream time-to-reconcile");
    ComparesDeclined = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.compares_declined",
      description: "Manifest chunks declined at the busy compare gate; sustained growth = comparisons losing to arrivals");
    RedeliveryEventsShipped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivery_events_shipped",
      description: "Events selected and shipped in redelivery bundles as an origin");
    RedeliveryEventsRefused = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivery_events_refused",
      description: "Events an origin left out of a redelivery answer because they cannot be shipped; tagged by reason (too_large | archive_unreadable)");
    ManifestPagesFollowed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifest_pages_followed",
      description: "Windowed stream pages followed via the resume cursor");
    ManifestPagesCapped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.manifest_pages_capped",
      description: "Cursor-follow chains stopped at the per-window page budget");
    OriginsAdopted = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origins_adopted",
      description: "Stored events whose empty origin columns a redelivery filled (history received before origins were recorded)");
    RedeliveredCopiesSuperseded = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivered_copies_superseded",
      description: "Redelivered copies of a superseding key not stored again because a newer copy of the key is held");
    OriginsRefused = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origins_refused",
      description: "Stored events without an origin that a redelivery did not adopt because their first hop names another service");
    RepairsUnhealable = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repairs_unhealable",
      description: "Buckets a redelivery could not change; repair stops asking for them until they change or heal");
    RepairsDeferred = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repairs_deferred",
      description: "Deficit buckets a comparison deferred instead of adding to the paced repair drain's ledger; tagged by origin + reason (per_audit_cap | backlog_cap)");
    RepairDrainHolds = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repair_drain_holds",
      description: "Times the paced repair drain stopped claiming because MaxOutstandingRepairAnswers buckets awaited their answer; once per hold");
    RepairTrafficDiscarded = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repair_traffic_discarded",
      description: "Repair requests, bundles and parked repair rows discarded because RepairMode is ReportOnly (tag role)");

    IntegrityDeliveriesQueued = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.deliveries_queued",
      description: "Integrity deliveries recorded for the maintainer's drain; tagged by type");
    IntegrityDeliveriesProcessed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.deliveries_processed",
      description: "Integrity deliveries the maintainer's drain handled; tagged by type");
    IntegrityDeliveriesFailed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.deliveries_failed",
      description: "Failed attempts at an integrity delivery, retried after a backoff; tagged by type");
    IntegrityDeliveriesDropped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.deliveries_dropped",
      description: "Integrity deliveries dropped (attempts spent, or no handler); tagged by type + reason");
    OwnershipConflicts = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.ownership_conflicts",
      description: "Domains two services claim, once per contesting pair and domain; neither claimant is used; tagged by domain");
    RedeliveryRequestsIgnored = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivery_requests_ignored",
      description: "Redelivery requests an origin declined to answer; tagged by reason (own_request | pair_halted)");
    RepairedEvents = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.repaired_events",
      description: "Repaired events by how their receptors were decided; tagged by delivery (state_only | receptors) + reason");
    RedeliveredChildrenReattributed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivered_children_reattributed",
      description: "Redelivery bundle children stored under their type's true owner because the bundle's origin does not own the type");
    MisattributedOriginsCorrected = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.misattributed_origins_corrected",
      description: "Stored events recorded under an origin that does not own their type, re-attributed to the owner");
    WrittenHereOriginsRestored = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.written_here_origins_restored",
      description: "Events written here and stored under another origin, returned to the local lane; tagged by shape (reaction | return)");
    WrittenHereRestorationAmbiguous = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.written_here_restoration_ambiguous",
      description: "Unpositioned events left under their origin because nothing proves they were written here");
    ExclusionsMarked = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.exclusions_marked",
      description: "Received events an operator excluded from integrity checks; tagged by origin");
    ExclusionsUnmarked = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.exclusions_unmarked",
      description: "Integrity exclusions an operator reversed; tagged by origin");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.excluded_events",
      () => _exclusionMeasurements(pending: false),
      description: "Received events excluded from integrity checks, per origin");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.exclusions_pending",
      () => _exclusionMeasurements(pending: true),
      description: "Integrity exclusions whose place at the origin is not known yet, per origin; their buckets are undecided");
    // #3289: every mark is in one state, so the three series of an origin sum to its marks; growth points upstream.
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.exclusion_marks",
      _observeExclusionMarks,
      description: "Integrity exclusion marks per origin and state: held (removed from the origin's answers), pending (the " +
                   "origin not asked yet) and unknown (the origin does not hold the event)");
    OriginPositionsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_positions_requested",
      description: "Received events named in position requests sent to their origins; tagged by origin");
    OriginPositionsFilled = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_positions_filled",
      description: "Received events whose missing origin position an origin's answer filled; tagged by origin");
    OriginStreamVersionsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_stream_versions_requested",
      description: "Received events named in requests for their origin stream version; tagged by origin");
    OriginStreamVersionsFilled = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_stream_versions_filled",
      description: "Received events given the origin stream version an origin's answer carried; tagged by origin");
    OriginPositionFillNoProgress = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_position_fill.no_progress",
      description: "Fill cycles in which an origin's count of received events without a position has not moved for three cycles or more; tagged by origin");
    OriginPositionsUnfilled = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_positions_not_filled",
      description: "Position answers that filled nothing; tagged by origin and answer (not_yet_stamped | unknown)");
    DuplicateRequestsDropped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.duplicate_requests_dropped",
      description: "Integrity requests dropped before they were sent, as repeats of one sent in the same cycle; tagged by kind");
    OriginPositionFillSourceFailures = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_position_fill_source_failures",
      description: "Ask sources of the origin-position fill that failed in a cycle (the others still ran); tagged by source");
    OriginPositionFillSourceFailures.Touch("source", OriginPositionFillSources);
    HeldSubsetSearches = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.held_subset_searches",
      description: "Held-subset searches of one-epoch windows, one per bucket searched; tagged by outcome (placed, or why nothing was)");
    HeldSubsetSearches.Touch(OUTCOME_TAG, HeldSubsetOutcomes);
    DoubledDigestBucketRepairs = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.doubled_digest_bucket_repairs",
      description: "Digest buckets a restore before migration 1255 counted twice, taken by the repair; tagged by outcome (repaired, already-true, gone, or why it was refused)");
    DoubledDigestBucketRepairs.Touch(OUTCOME_TAG, DoubledDigestBucketOutcomes);
    RemovedRowGiveBacks = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.removed_row_give_backs",
      description: "Groups the removed-row work took (#3074), one per group; tagged by outcome (given-back, rebuilt, undecided, reading, or why nothing was written)");
    RemovedRowGiveBacks.Touch(OUTCOME_TAG, RemovedRowOutcomes);
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.removed_row_findings",
      _observeRemovedRowFindings,
      description: "Groups whose removed counts have no event behind them (#3074), by shape: held-live (counted as removed while held) or unbalanced (not the sum of the carried parts)");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.removed_row_check_groups_left",
      _observeRemovedRowCheckGroupsLeft,
      description: "Groups the walk that checks every group once for a removed count with no event behind it has still to check (#3237): those a removed row or a recorded event names, past its cursor; 0 once the walk is done");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.doubled_digest_buckets",
      _observeDoubledDigestBuckets,
      description: "Digest buckets marked as counted twice by a restore before migration 1255 (#3072), by state: pending (waiting for the repair) or refused (kept marked, never written); and unwalked, the rolled-off buckets the walk that marks them has still to visit (#3223)");
    IncompatibleAnswers = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.incompatible_answers",
      description: "Integrity answers that were not evidence because the answering instance's level could not answer the question; tagged by kind: composite_child_unknown or placed_child_ids");
    PurgedSurplusExcluded = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.purged_surplus_excluded",
      description: "Received events excluded from integrity by rule because their origin answered that it purged their whole stream and no longer counts them; tagged by origin");
    OriginPositionsEscalated = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_positions_escalated",
      description: "Received events escalated to an operator, their origin having answered them unknown the resolution bound's number of times; tagged by origin");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.origin_positions_awaiting_operator",
      () => _perOrigin(_awaitingOperator),
      description: "Received events escalated to an operator and still unsettled (held without a position, not placed), per origin");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.identity_unresolved_buckets",
      _observeIdentityUnresolved,
      description: "Ledger rows of composite children held under legacy ids whose origin ids are not resolved yet (#3070), per origin "
                   + "and announced (true when the origin names ids on request, false when it never announced it, so it is never asked)");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.instances_by_level",
      _observeInstancesByLevel,
      description: "Live instances of this service by the integrity capability level each announces in its heartbeat (#3087), "
                   + "per level; an instance of a release before it announces none and counts as level 0");
    EventsPlacedByVerification = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.events_placed",
      description: "Received events placed in an epoch by verification, purged by their origin before it kept positions; tagged by origin");
    PlacementVerifications = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.placement_verifications",
      description: "Single-epoch verification answers settled; tagged by origin and outcome (placed | not_verified | nothing_left)");
    OriginPositionRewinds = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_position_rewinds",
      description: "Perspective cursors rewound because a filled origin position changed a stream's order");
    OriginPositionRewindsSkipped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origin_position_rewinds_skipped",
      description: "Rewinds a filled origin position asked for and skipped: every event the replay would read had its body reaped");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.origin_positions_unfilled",
      () => {
        var unfilled = _unfilledPositions;
        var measurements = new Measurement<long>[unfilled.Count];
        for (var i = 0; i < unfilled.Count; i++) {
          measurements[i] = new Measurement<long>(unfilled[i].Unfilled,
            new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, unfilled[i].OriginServiceId.ToString()));
        }
        return measurements;
      },
      description: "Received events still held without their origin's commit sequence, per origin (digest-eligible events)");
    OriginsReattributed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origins_reattributed",
      description: "Stored events received before origins were recorded that re-attribution gave their owner as origin");
    OriginsUnattributed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.origins_unattributed",
      description: "Stored events of a type this service does not own whose owner is not known");
    ReattributionHopDisagreements = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.reattribution_hop_disagreements",
      description: "Stored events re-attribution left because their first hop names a service other than the owner");

    LedgerBucketsOpened = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.ledger_buckets_opened",
      description: "Integrity ledger buckets opened; tagged by how (new | reopened)");
    LedgerBucketsClosed = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.ledger_buckets_closed",
      description: "Integrity ledger buckets closed, each once; tagged by how (healed | forgotten | unhealable)");

    BackfillWindowsRequested = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.backfill_windows_requested",
      description: "Paced backfill windows requested of owners, retries included; tagged by event_type");
    BackfillEventsReceived = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.backfill_events_received",
      description: "Events the answered paced backfill windows selected; tagged by event_type");
    BackfillsEnded = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.backfills_ended",
      description: "Paced backfills that ended; tagged by outcome (complete | unanswered)");
    RedeliveryAnswersCapped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivery_answers_capped",
      description: "Redelivery answers stopped at the origin's event bound with more selected, or at its archive read budget; tagged by kind (window | ordinary | archive_budget)");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unaudited_seals",
      () => Volatile.Read(ref _unauditedSeals),
      description: "Seals this service holds for origins it does not audit (no checkpoint, or none with a request address): they cannot advance and hold no cut");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.backfill_windows_in_flight",
      () => _backfill.WindowsInFlight,
      description: "Paced backfill windows requested and awaiting their answer");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.backfill_remaining_events",
      () => {
        var remaining = _backfill.Remaining;
        var measurements = new Measurement<long>[remaining.Count];
        for (var i = 0; i < remaining.Count; i++) {
          measurements[i] = new Measurement<long>(remaining[i].Events,
            new KeyValuePair<string, object?>("event_type", remaining[i].EventType));
        }
        return measurements;
      },
      description: "Events each running paced backfill is estimated to have left, by event_type; falls to zero as it finishes");

    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.sealed_through",
      () => {
        var seals = _ledger.Seals;
        var measurements = new Measurement<long>[seals.Count];
        for (var i = 0; i < seals.Count; i++) {
          measurements[i] = new Measurement<long>(seals[i].SealedThrough,
            new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, seals[i].OriginServiceId.ToString()));
        }
        return measurements;
      },
      description: "Per-origin verified watermark — the exclusive end of the highest window that audited clean and complete");

    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.ledger_backpressure_open_rows",
      () => {
        var held = _ledger.Backpressure;
        var measurements = new Measurement<long>[held.Count];
        for (var i = 0; i < held.Count; i++) {
          measurements[i] = new Measurement<long>(held[i].OpenRows,
            new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, held[i].OriginServiceId.ToString()));
        }
        return measurements;
      },
      description: "Open ledger stream rows of each origin at the cap (#3083): while it reports, that origin's audit opens no new stream row, and the differences wait for rows to close");

    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unhealed_buckets",
      () => _ledger.UnhealedBuckets,
      description: "Divergent buckets currently unhealed (ledger rows), every kind; unhealed_buckets_by_kind splits it. Falls as repair works: a heal deletes the row");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unhealed_buckets_by_kind",
      () => _kindMeasurements(_ledger),
      description: "Unhealed buckets by kind (deficit | surplus | digest_mismatch | unknown), adding up to unhealed_buckets; only a deficit is one repair heals");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.repair_exhausted_buckets",
      () => _ledger.RepairExhausted,
      description: "Unhealed buckets that have spent their repair budget and stopped asking — these need operator attention, not patience");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.oldest_unhealed_age_seconds",
      () => _ledger.OldestUnhealedAgeSeconds,
      description: "Age of the longest-standing unhealed divergence; distinguishes a transient blip from a stuck one");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.repair_answer_pending_buckets",
      () => _ledger.AnswerPendingBuckets,
      description: "Buckets whose repair request is out and whose answer has not landed; they are not requested again meanwhile");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.repair_answered_buckets",
      () => _ledger.AnsweredBuckets,
      description: "Buckets a redelivery answered that wait for the next comparison to decide healed or still divergent");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unhealed_deficit_events",
      () => _ledger.UnhealedDeficitEvents,
      description: "Missing events, summed, in the buckets repair can still act on (neither unhealable nor exhausted); the data left to heal");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unhealable_buckets",
      () => _ledger.UnhealableBuckets,
      description: "Ledger rows marked unhealable, which repair cannot change; splits unhealed_buckets into repairable and unhealable");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.deliveries_pending",
      () => _ledger.IntegrityDeliveriesPending,
      description: "Integrity deliveries waiting for the maintainer's drain; one value per service");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.oldest_delivery_age_seconds",
      () => _ledger.OldestIntegrityDeliveryAgeSeconds,
      description: "How long the oldest integrity delivery has waited for the maintainer's drain");

    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.ledger_open_buckets",
      () => _backlogMeasurements(_backlog),
      description: "Open integrity ledger buckets by origin and state (waiting | answered | unhealable | exhausted | open); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.outbound_deliveries",
      () => _outboundMeasurements(_backlog),
      description: "Integrity deliveries waiting in the queue the maintainer drains; reported by the maintainer duty's holder only");

    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.verified_percent",
      () => _verifiedMeasurements(_verified),
      unit: "%",
      description: "Derived (#2261): each origin's verified watermark as a percentage of the latest commit sequence its checkpoints announced, by origin_service_id");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.verified_percent_all_origins",
      () => _optional(_verified.AllOrigins),
      unit: "%",
      description: "Derived (#2261): verified_percent over all origins, weighted by the commit sequences each announced");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.repair_close_ratio_percent",
      () => _optional(_rates.CloseRatioPercent),
      unit: "%",
      description: "Derived (#2261, #2317): ledger buckets closed as a percentage of buckets opened over the rolling window, per service. A direction signal, not progress: above 100 the backlog shrinks, below 100 it grows; ledger_open_buckets and backlog_eta_seconds say how much is left. Reported by the maintainer duty's holder only");
    // #2317: the same reading under the name it had before; kept for one release so dashboards do not go blank.
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.repair_progress_percent",
      () => _optional(_rates.CloseRatioPercent),
      unit: "%",
      description: "Deprecated (#2317): renamed repair_close_ratio_percent, which reports the same value; this name is removed in the next release");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.backlog_eta_seconds",
      () => _optional(_rates.EtaSeconds),
      unit: "s",
      description: "Derived (#2261): repairable open buckets over the window's net close rate; no measurement while the backlog is flat or growing; reported by the maintainer duty's holder only");

    // #2365: the rest of section 2.7. Each reports nothing until it has a reading, never a zero that reads as a value.
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.recheck_enabled",
      () => _enabledMeasurements(_checksEnabled),
      description: "1 when the opt-in check is turned on, 0 when off; tagged by check (seal_recheck | full_history_compare)");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.recheck_last_run_timestamp",
      () => _lastRuns.Select(r => new Measurement<double>(r.Value, new KeyValuePair<string, object?>(CHECK_TAG, r.Key))),
      unit: "s",
      description: "Unix time the opt-in check last ran in this process; tagged by check. No series until it has run");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.recheck_coverage_ratio",
      () => _seals.SealRecheckCoverageRatio is { } ratio
        ? [new Measurement<double>(ratio, new KeyValuePair<string, object?>(CHECK_TAG, CHECK_SEAL_RECHECK))]
        : (Measurement<double>[])[],
      description: "Share of the epochs sealed within SealRecheck:Lookback that were re-checked within SealRecheck:RecheckEvery; tagged by check; reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.epoch_frontier",
      () => _seals.Lanes.Select(l => new Measurement<long>(l.SealedThrough, _lane(l))),
      description: "Per lane, the sequence below which every digest epoch is sealed (the empty origin_service_id is the local lane); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.seal_age_seconds",
      () => _seals.Lanes.Select(l => new Measurement<double>(l.AgeSeconds, _lane(l))),
      unit: "s",
      description: "Per lane, seconds since the epoch frontier last advanced; a value that keeps growing while events arrive means sealing has stopped; reported by the maintainer duty's holder only");

    SealLowered = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.seal_lowered",
      description: "Seals this service lowered for an origin; tagged by reason (rewrite | rule_change | unknown)");
    SealLowered.Touch(REASON_TAG, [SEAL_LOWERED_REWRITE, SEAL_LOWERED_RULE_CHANGE, SEAL_LOWERED_UNKNOWN]);
    RedeliveredThenReaped = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.redelivered_then_reaped",
      description: "Deficit buckets a redelivery answer filled that a later comparison found short again, once per answer: the resync loop. Target 0");
    CarriedCompactions = meter.CreatePassiveCounter<long>(
      "whizbang.stream_integrity.carried_compactions",
      description: "Cuts (a prefix truncate or an archive) that removed events and carried their digest; tagged by kind (truncate | archive)");
    CarriedCompactions.Touch(KIND_TAG, [COMPACTION_TRUNCATE, COMPACTION_ARCHIVE]);
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.open_window_events",
      () => _seals.Lanes.Where(l => l.OpenWindowEvents.HasValue).Select(l => new Measurement<long>(
        l.OpenWindowEvents!.Value, _lane(l), new KeyValuePair<string, object?>(CAPPED_TAG, l.OpenWindowCapped))),
      description: "Per lane, the events above the epoch frontier, waiting to be sealed, counted up to a cap (capped=true: at least that many); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.origin_generation",
      () => _seals.OriginGeneration is { } generation ? [new Measurement<long>(generation)] : (Measurement<long>[])[],
      description: "This service's origin generation: it moves when the service rewrites history a consumer verified; reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.carried_streams",
      () => _seals.CarriedStreams is { } carried
        ? [new Measurement<long>(carried, new KeyValuePair<string, object?>(CAPPED_TAG, _seals.CarriedStreamsCapped))]
        : (Measurement<long>[])[],
      description: "Stream digest buckets that still carry the per-stream detail of a cut, counted up to a cap (capped=true: at least that many); falls as the resting period rolls the detail off; reported by the maintainer duty's holder only");

    // #3164: the integrity health report's numbers the gauges above do not already report, each from the reading the
    // report reads, so the report states no number a gauge does not.
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.origin_latest_sequence",
      _observeLatestSequences,
      description: "Per origin, the highest commit sequence its checkpoints announced (#3164): what sealed_through is measured against");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.unverified_sequences",
      _observeUnverifiedSequences,
      description: "Per origin, the sequences its checkpoints announced that are not verified yet (#3164): latest - min(max(sealed_through - 1, 0), latest); reported with verified_percent");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.seal_pinning_buckets",
      _observeSealPinning,
      description: "Per audited origin and state (unhealable | exhausted), the discrepancies repair gave up on at or above the seal, which pin it (#3164); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.seal_pin_age_seconds",
      _observeSealPinAge,
      unit: "s",
      description: "Per pinned audited origin, seconds since the pin (unhealable or exhausted at or above the seal) was first seen (#3190); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.seal_stopped",
      _observeSealStopped,
      description: "1 per audited origin whose seal the audit found cannot advance, tagged by reason (sealed_epoch | held_events), while the seal has not passed the stop (#3164); reported by the maintainer duty's holder only");
    _ = meter.CreateObservableGauge(
      "whizbang.stream_integrity.health_facts",
      _observeHealthFacts,
      description: "Each health fact recorded, per origin (the empty origin_service_id: the whole service) and fact name (#3164); above zero needs attention; reported by the maintainer duty's holder only");

    // Issue #711: closed tag domains exist at zero from construction (see PassiveCounter).
    LedgerBucketsOpened.Touch(HOW_TAG, _openedHows);
    LedgerBucketsClosed.Touch(HOW_TAG, _closedHows);
    RepairsRequested.Touch("source", _repairSources);
    ManifestChunksSent.Touch("level", Enum.GetNames<Whizbang.Core.Messaging.ManifestLevel>());
    DigestDriftHealed.Touch("kind", _driftKinds);
    CheckDriftFound.Touch(CHECK_TAG, _checks);
    EpochsRechecked.Touch(CHECK_TAG, [CHECK_SEAL_RECHECK]);
    RepairTrafficDiscarded.Touch("role", _discardRoles);
    RepairsDeferred.Touch(REASON_TAG, _deferralReasons);
    BackfillsEnded.Touch(OUTCOME_TAG, _backfillOutcomes);
    RedeliveryAnswersCapped.Touch("kind", _cappedKinds);
    RedeliveryEventsRefused.Touch(REASON_TAG, _refusalReasons);
    foreach (var reason in Enum.GetValues<Whizbang.Core.Messaging.RepairReceptorReason>()) {
      RepairedEvents.Touch(_repairedTags(reason));
    }
  }

  // #2260: one measurement per kind, each always present (zero when none), so a healed kind falls to zero.
  private static Measurement<long>[] _kindMeasurements(LedgerGaugeSnapshot reading) => [
    new(reading.DeficitBuckets, new KeyValuePair<string, object?>(LedgerBucketKinds.TAG, LedgerBucketKinds.DEFICIT)),
    new(reading.SurplusBuckets, new KeyValuePair<string, object?>(LedgerBucketKinds.TAG, LedgerBucketKinds.SURPLUS)),
    new(reading.DigestMismatchBuckets, new KeyValuePair<string, object?>(LedgerBucketKinds.TAG, LedgerBucketKinds.DIGEST_MISMATCH)),
    new(reading.UnknownKindBuckets, new KeyValuePair<string, object?>(LedgerBucketKinds.TAG, LedgerBucketKinds.UNKNOWN)),
  ];

  // #2261: one series per origin with a known latest; none when the reading is withdrawn.
  private static Measurement<double>[] _verifiedMeasurements(IntegrityVerifiedReading reading) {
    var measurements = new Measurement<double>[reading.Origins.Count];
    for (var i = 0; i < reading.Origins.Count; i++) {
      measurements[i] = new Measurement<double>(reading.Origins[i].Percent,
        new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, reading.Origins[i].OriginServiceId.ToString()));
    }
    return measurements;
  }

  // #2261: a derived value with no value reports no measurement, never a sentinel.
  private static Measurement<double>[] _optional(double? value) => value is { } v ? [new Measurement<double>(v)] : [];

  private static readonly string[] _openedHows = [OPENED_NEW, OPENED_REOPENED];
  private static readonly string[] _closedHows = [CLOSED_HEALED, CLOSED_FORGOTTEN, CLOSED_UNHEALABLE];

  // One measurement per origin and state; none at all when this instance does not report the backlog (#2256).
  private static Measurement<long>[] _backlogMeasurements(LedgerBacklogSnapshot reading) {
    if (!reading.Reported) {
      return [];
    }
    var measurements = new Measurement<long>[reading.Buckets.Count];
    for (var i = 0; i < reading.Buckets.Count; i++) {
      var count = reading.Buckets[i];
      measurements[i] = new Measurement<long>(count.Buckets,
        new KeyValuePair<string, object?>("origin", count.Origin),
        new KeyValuePair<string, object?>(STATE_TAG, count.State));
    }
    return measurements;
  }

  private static Measurement<long>[] _outboundMeasurements(LedgerBacklogSnapshot reading) =>
    reading.Reported ? [new Measurement<long>(reading.OutboundDeliveries)] : [];

  /// <summary>Counts <paramref name="count"/> repaired events decided for <paramref name="reason"/> (#2273).</summary>
  /// <param name="reason">Why they were delivered as they were.</param>
  /// <param name="count">How many.</param>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityMetricsRepairedEventsTests.cs</tests>
  public void RecordRepairedEvents(Whizbang.Core.Messaging.RepairReceptorReason reason, long count) =>
    RepairedEvents.Add(count, _repairedTags(reason));

  // One delivery per reason: only a child the ledger proves never handled runs receptors.
  private static TagList _repairedTags(Whizbang.Core.Messaging.RepairReceptorReason reason) => new() {
    { "delivery", reason == Whizbang.Core.Messaging.RepairReceptorReason.NeverHandled ? "receptors" : "state_only" },
    { REASON_TAG, _repairReasonNames[(int)reason] },
  };

  private static readonly string[] _repairReasonNames = [
    "requested_state_only", "no_lookback", "no_origin_time", "outside_lookback", "before_ledger_coverage",
    "ledger_unavailable", "already_handled", "never_handled",
  ];

  private static readonly string[] _backfillOutcomes = ["complete", "unanswered"];
  private static readonly string[] _cappedKinds = ["window", "ordinary", CAPPED_ARCHIVE_BUDGET];
  private static readonly string[] _refusalReasons = [REFUSED_TOO_LARGE, REFUSED_ARCHIVE_UNREADABLE];

  private volatile BackfillGaugeSnapshot _backfill = BackfillGaugeSnapshot.Empty;

  private long _unauditedSeals;

  private volatile IReadOnlyList<(Guid OriginServiceId, long Unfilled)> _unfilledPositions = [];
  private volatile IReadOnlyList<(Guid OriginServiceId, long Awaiting)> _awaitingOperator = [];
  // #3245: whether this instance has read each count at all; before then the health report states it as not read, never 0.
  private volatile bool _unfilledRead;
  private volatile bool _awaitingRead;

  private volatile IReadOnlyList<(Guid OriginServiceId, long Excluded, long Pending)> _exclusions = [];

  /// <summary>
  /// Publishes, per origin, the integrity exclusions this service holds and how many are pending (#2588), read each
  /// maintenance cycle by the exclusion step.
  /// </summary>
  /// <param name="exclusions">The counts per origin; null resets to none.</param>
  /// <docs>resilience/integrity-exclusions#metrics</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityExclusionsApiTests.cs:Step_AppliesQueuedRequests_LogsAWarningPerOriginAndBatch_AndPublishesTheGaugesAsync</tests>
  public void UpdateExclusions(IReadOnlyList<(Guid OriginServiceId, long Excluded, long Pending)>? exclusions) =>
    _exclusions = exclusions ?? [];

  /// <summary>
  /// Publishes, per origin, the integrity exclusion marks by state (#3289): held at the origin, pending its answer, and
  /// unknown to it, read each maintenance cycle by the exclusion step, for the <c>exclusion_marks</c> gauge and the health
  /// report.
  /// </summary>
  /// <param name="marks">The counts per origin; null resets to not read.</param>
  /// <docs>resilience/integrity-exclusions#metrics</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityExclusionMarksReadingTests.cs:TheMarks_AreAGauge_PerOriginAndState_EveryStateOfEveryOriginReadAsync</tests>
  public void UpdateExclusionMarks(IReadOnlyList<(Guid OriginServiceId, long Held, long Pending, long Unknown)>? marks) =>
    _exclusionMarks = marks;

  // #3289: null until the exclusion step has read the marks, so a report never states a count it did not read as 0.
  private volatile IReadOnlyList<(Guid OriginServiceId, long Held, long Pending, long Unknown)>? _exclusionMarks;

  private IEnumerable<Measurement<long>> _observeExclusionMarks() =>
    (_exclusionMarks ?? []).SelectMany(m => new[] {
      new Measurement<long>(m.Held, _originTag(m.OriginServiceId), new KeyValuePair<string, object?>(STATE_TAG, "held")),
      new Measurement<long>(m.Pending, _originTag(m.OriginServiceId), new KeyValuePair<string, object?>(STATE_TAG, "pending")),
      new Measurement<long>(m.Unknown, _originTag(m.OriginServiceId), new KeyValuePair<string, object?>(STATE_TAG, "unknown")),
    });

  // An origin's marks in the report: what the step read for it, zero when it read none for it; null before any read.
  private static IntegrityExclusionMarks? _marksOf(
      IReadOnlyList<(Guid OriginServiceId, long Held, long Pending, long Unknown)>? marks, Guid origin) {
    if (marks is null) {
      return null;
    }
    foreach (var (originServiceId, held, pending, unknown) in marks) {
      if (originServiceId == origin) {
        return new IntegrityExclusionMarks(held, pending, unknown);
      }
    }
    return new IntegrityExclusionMarks(0, 0, 0);
  }

  private Measurement<long>[] _exclusionMeasurements(bool pending) {
    var exclusions = _exclusions;
    var measurements = new Measurement<long>[exclusions.Count];
    for (var i = 0; i < exclusions.Count; i++) {
      measurements[i] = new Measurement<long>(pending ? exclusions[i].Pending : exclusions[i].Excluded,
        new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, exclusions[i].OriginServiceId.ToString()));
    }
    return measurements;
  }

  /// <summary>
  /// Publishes, per origin, how many received events this service still holds without the origin's commit sequence
  /// (#2544), read each maintenance cycle by the position fill.
  /// </summary>
  /// <param name="unfilled">The count per origin; null resets to none.</param>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_AsksEachOriginInBoundedBatches_CountsAndLogsEachAsync</tests>
  public void UpdateUnfilledOriginPositions(IReadOnlyList<(Guid OriginServiceId, long Unfilled)>? unfilled) {
    _unfilledPositions = unfilled ?? [];
    _unfilledRead = true;
  }

  /// <summary>
  /// #3015: publishes, per origin, the received events escalated to an operator and still unsettled, read each maintenance
  /// cycle by the position fill.
  /// </summary>
  /// <param name="awaiting">The count per origin; null resets to none.</param>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.UnknownBackoff.cs:Step_PublishesTheEventsAwaitingAnOperator_PerOriginAsync</tests>
  public void UpdateOriginPositionsAwaitingOperator(IReadOnlyList<(Guid OriginServiceId, long Awaiting)>? awaiting) {
    _awaitingOperator = awaiting ?? [];
    _awaitingRead = true;
  }

  private volatile long[] _doubledDigestBuckets = [0, 0];   // pending, refused: replaced whole, so a reading is never torn

  /// <summary>
  /// #3072: publishes the marked doubled buckets left after a repair cycle: those waiting and those refused.
  /// </summary>
  /// <param name="pending">The marked buckets waiting for the repair.</param>
  /// <param name="refused">The marked buckets the repair refused, kept for the report.</param>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketRepairStep.cs:TheStep_RepairsMarkedBuckets_ReportsEachAndGaugesWhatIsLeftAsync</tests>
  public void UpdateDoubledDigestBuckets(long pending, long refused) =>
    _doubledDigestBuckets = [pending, refused];

  private long _doubledDigestBucketsUnwalked = -1;   // -1: not known (the walk's index is not built yet)

  /// <summary>
  /// #3223: publishes how many rolled-off buckets the walk that marks doubled buckets has still to visit, read after each
  /// repair cycle, as the <c>unwalked</c> state of <c>whizbang.stream_integrity.doubled_digest_buckets</c>. Null (the
  /// framework has not built the index of rolled-off buckets, so the walk reads every stream) publishes no reading.
  /// </summary>
  /// <param name="unwalked">The rolled-off buckets past the walk's cursor; 0 once the walk is done; null when not known.</param>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.DoubledBucketWalk.cs:TheStep_ReportsHowFarTheWalkHasGot_AndGaugesWhatIsLeft_UntilItReachesTheDoubledBucketAsync</tests>
  public void UpdateDoubledDigestBucketWalk(long? unwalked) =>
    Interlocked.Exchange(ref _doubledDigestBucketsUnwalked, unwalked ?? -1);

  private Measurement<long>[] _observeDoubledDigestBuckets() {
    var reading = _doubledDigestBuckets;
    var unwalked = Interlocked.Read(ref _doubledDigestBucketsUnwalked);
    Measurement<long> pending = new(reading[0], new KeyValuePair<string, object?>(STATE_TAG, "pending"));
    Measurement<long> refused = new(reading[1], new KeyValuePair<string, object?>(STATE_TAG, "refused"));
    return unwalked < 0
      ? [pending, refused]
      : [pending, refused, new Measurement<long>(unwalked, new KeyValuePair<string, object?>(STATE_TAG, "unwalked"))];
  }

  private volatile long[] _removedRowFindings = [0, 0];   // held-live, unbalanced: replaced whole, so a reading is never torn

  /// <summary>
  /// #3074: publishes the groups whose removed counts have no event behind them, read after each removed-row cycle.
  /// </summary>
  /// <param name="heldLive">The groups counting as removed events the store holds.</param>
  /// <param name="unbalanced">The groups whose removed rows are not the sum of their carried parts.</param>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowStep.cs:TheStep_ChecksEveryGroupOnce_GivesBackRebuildsAndReportsAsync</tests>
  public void UpdateRemovedRowFindings(long heldLive, long unbalanced) =>
    _removedRowFindings = [heldLive, unbalanced];

  private long _removedRowCheckGroupsLeft = -1;   // -1: not known (no pass has read it, or another instance holds the walk)

  /// <summary>
  /// #3237: publishes how many groups the removed-row walk has still to check, read after each pass, as
  /// <c>whizbang.stream_integrity.removed_row_check_groups_left</c>. Null (another instance holds the walk) publishes no
  /// reading.
  /// </summary>
  /// <param name="groupsLeft">The groups past the walk's cursor that a removed row or a recorded event names; 0 once the
  /// walk is done; null when not known.</param>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkDriver.cs:AWalkAnotherInstanceHolds_ChecksNothing_AndLeavesTheGaugeUnknownAsync</tests>
  public void UpdateRemovedRowCheckGroupsLeft(long? groupsLeft) =>
    Interlocked.Exchange(ref _removedRowCheckGroupsLeft, groupsLeft ?? -1);

  private Measurement<long>[] _observeRemovedRowCheckGroupsLeft() {
    var left = Interlocked.Read(ref _removedRowCheckGroupsLeft);
    return left < 0 ? [] : [new Measurement<long>(left)];
  }

  private Measurement<long>[] _observeRemovedRowFindings() {
    var reading = _removedRowFindings;
    return [new Measurement<long>(reading[0], new KeyValuePair<string, object?>("shape", "held-live")),
            new Measurement<long>(reading[1], new KeyValuePair<string, object?>("shape", "unbalanced"))];
  }

  private volatile IReadOnlyList<IntegrityLevelInstances> _instancesByLevel = [];

  /// <summary>
  /// #3087: publishes how many live instances of this service announce each integrity capability level in their
  /// heartbeat, read each maintenance cycle by the integrity level report.
  /// </summary>
  /// <param name="readings">One per level at least one live instance announces.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:InstancesByLevel_ReportsEachLevelItIsGiven_AndNothingBeforeAReadingAsync</tests>
  public void UpdateInstancesByLevel(IReadOnlyList<IntegrityLevelInstances> readings) => _instancesByLevel = readings;

  private IEnumerable<Measurement<long>> _observeInstancesByLevel() =>
    _instancesByLevel.Select(r => new Measurement<long>(r.Instances,
      new KeyValuePair<string, object?>("level", r.Level.ToString(System.Globalization.CultureInfo.InvariantCulture))));

  private volatile IReadOnlyList<IdentityUnresolvedReading> _identityUnresolved = [];

  /// <summary>
  /// #3070: publishes, per origin, the unresolved identity rows this service holds (composite children placed under their
  /// legacy ids whose origin ids the re-ask has not resolved yet), read each maintenance cycle by the position fill.
  /// </summary>
  /// <param name="readings">One per origin holding such rows.</param>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
  public void UpdateIdentityUnresolved(IReadOnlyList<IdentityUnresolvedReading> readings) =>
    _identityUnresolved = readings;

  private IEnumerable<Measurement<long>> _observeIdentityUnresolved() =>
    _identityUnresolved.Select(r => new Measurement<long>(r.Buckets,
      new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, r.OriginServiceId.ToString()),
      new KeyValuePair<string, object?>("announced", r.NamesIds ? "true" : "false")));

  private static Measurement<long>[] _perOrigin(IReadOnlyList<(Guid OriginServiceId, long Count)> counts) {
    var measurements = new Measurement<long>[counts.Count];
    for (var i = 0; i < counts.Count; i++) {
      measurements[i] = new Measurement<long>(counts[i].Count,
        new KeyValuePair<string, object?>(ORIGIN_SERVICE_ID_TAG, counts[i].OriginServiceId.ToString()));
    }
    return measurements;
  }

  /// <summary>
  /// Publishes how many seals this service holds for origins it does not audit (#2544): no checkpoint from the origin was
  /// recorded, or none announced a request address, so the seal has no path to advance. Read each maintenance cycle.
  /// </summary>
  /// <param name="count">The seals nothing audits.</param>
  /// <docs>resilience/stream-integrity#a-seal-nothing-audits</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutOfUnauditedOriginSqlTests.cs:Step_WarnsNamingEachUnauditedOrigin_AndGaugesHowManyThereAreAsync</tests>
  public void UpdateUnauditedSeals(long count) => Volatile.Write(ref _unauditedSeals, count);

  /// <summary>Publishes the paced backfill's current state to its gauges (#2092), swapped atomically like the ledger's.</summary>
  /// <param name="snapshot">The reading; null resets to empty.</param>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/SubscriptionBackfillWorkerTests.cs</tests>
  public void UpdateBackfillGauges(BackfillGaugeSnapshot snapshot) =>
    _backfill = snapshot ?? BackfillGaugeSnapshot.Empty;

  /// <summary>The backfill reading the gauges would currently report.</summary>
  internal BackfillGaugeSnapshot CurrentBackfillGaugesForTest => _backfill;

  private volatile LedgerBacklogSnapshot _backlog = LedgerBacklogSnapshot.NotReported;

  /// <summary>
  /// Publishes the open repair backlog to its gauges (#2256), or withdraws it: the not-reported reading (or null) makes
  /// both gauges report no series at all, which is what an instance that does not hold the maintainer duty reports.
  /// </summary>
  /// <param name="snapshot">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityBacklogMetricsTests.cs</tests>
  public void UpdateLedgerBacklog(LedgerBacklogSnapshot? snapshot) =>
    _backlog = snapshot ?? LedgerBacklogSnapshot.NotReported;

  /// <summary>The backlog reading the gauges would currently report.</summary>
  internal LedgerBacklogSnapshot CurrentLedgerBacklogForTest => _backlog;

  /// <summary>
  /// Records buckets newly marked unhealable (each once): <see cref="RepairsUnhealable"/>, and the same buckets as
  /// closed (<c>how=unhealable</c>) on <see cref="LedgerBucketsClosed"/>, so the two cannot disagree (#2256).
  /// </summary>
  /// <param name="buckets">Buckets the mark changed.</param>
  /// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityBacklogMetricsTests.cs</tests>
  public void RecordBucketsMarkedUnhealable(long buckets) {
    if (buckets <= 0) {
      return;
    }
    RepairsUnhealable.Add(buckets);
    LedgerBucketsClosed.Add(buckets, new KeyValuePair<string, object?>(HOW_TAG, CLOSED_UNHEALABLE));
  }

  private volatile IntegrityVerifiedReading _verified = IntegrityVerifiedReading.NotReported;

  /// <summary>
  /// Publishes the <c>verified_percent</c> gauges' reading (#2261), or withdraws it (null): both gauges then report no
  /// series.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityCompletionMetricsTests.cs</tests>
  public void UpdateVerifiedPercent(IntegrityVerifiedReading? reading) =>
    _verified = reading ?? IntegrityVerifiedReading.NotReported;

  /// <summary>The verified reading the gauges would currently report.</summary>
  internal IntegrityVerifiedReading CurrentVerifiedPercentForTest => _verified;

  private volatile RepairRatesReading _rates = RepairRatesReading.NotReported;

  /// <summary>
  /// Publishes the <c>repair_close_ratio_percent</c> and <c>backlog_eta_seconds</c> reading (#2261, #2317), or withdraws
  /// it (null): the gauges then report no series, which is what an instance that does not report the backlog reports.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityCompletionMetricsTests.cs</tests>
  public void UpdateRepairRates(RepairRatesReading? reading) =>
    _rates = reading ?? RepairRatesReading.NotReported;

  /// <summary>The repair rates reading the gauges would currently report.</summary>
  internal RepairRatesReading CurrentRepairRatesForTest => _rates;

  private long _talliedOpened;
  private long _talliedClosed;

  /// <summary>
  /// #2261: the buckets the opened and closed counters counted that the shared tally has not been told of yet. The
  /// counters are the source, whoever adds to them, so the tally and the counters cannot disagree.
  /// </summary>
  internal (long Opened, long Closed) PendingLedgerTally() =>
    (LedgerBucketsOpened.Total - Interlocked.Read(ref _talliedOpened), LedgerBucketsClosed.Total - Interlocked.Read(ref _talliedClosed));

  /// <summary>#2261: records that the shared tally now holds these buckets.</summary>
  /// <param name="opened">Buckets opened that were written.</param>
  /// <param name="closed">Buckets closed that were written.</param>
  internal void MarkLedgerTallied(long opened, long closed) {
    _ = Interlocked.Add(ref _talliedOpened, opened);
    _ = Interlocked.Add(ref _talliedClosed, closed);
  }

  private static Measurement<long>[] _enabledMeasurements(ChecksEnabled? enabled) {
    if (enabled is null) {
      return [];
    }
    return [_checkOn(enabled.SealRecheck, CHECK_SEAL_RECHECK), _checkOn(enabled.FullHistoryCompare, CHECK_FULL_HISTORY_COMPARE)];
  }

  private static Measurement<long> _checkOn(bool on, string check) =>
    new(on ? 1 : 0, new KeyValuePair<string, object?>(CHECK_TAG, check));

  private static KeyValuePair<string, object?> _lane(LaneSeal lane) =>
    new(ORIGIN_SERVICE_ID_TAG, lane.OriginServiceId.ToString());

  /// <summary>The <c>reason</c> of <see cref="SealLowered"/>: the origin rewrote history this service had verified.</summary>
  public const string SEAL_LOWERED_REWRITE = Whizbang.Core.Messaging.IntegrityHistoryMoved.REWRITE;

  /// <summary>The <c>reason</c> of <see cref="SealLowered"/>: the eligibility rules changed.</summary>
  public const string SEAL_LOWERED_RULE_CHANGE = Whizbang.Core.Messaging.IntegrityHistoryMoved.RULE_CHANGE;

  /// <summary>The <c>reason</c> of <see cref="SealLowered"/>: the origin said no reason it knows (an older release).</summary>
  public const string SEAL_LOWERED_UNKNOWN = Whizbang.Core.Messaging.IntegrityHistoryMoved.UNKNOWN;

  /// <summary>
  /// Deficit buckets a redelivery answer filled that a later comparison found short again (#2365, owner decision): one
  /// turn of the resync loop, where what repair delivered is lost again, usually to this service's own cleanup. Counted
  /// once per answer, from the ledger. Target 0. Untagged.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public PassiveCounter<long> RedeliveredThenReaped { get; }

  /// <summary>
  /// Seals this service lowered for an origin (#2365), tagged by <c>reason</c>: <c>rewrite</c> when the origin's history
  /// generation moved, so history this service had verified was rewritten, and <c>rule_change</c> when the eligibility
  /// rules changed. Each lowering means the next audits re-verify from the lowered seal.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public PassiveCounter<long> SealLowered { get; }

  /// <summary>
  /// Cuts that carried their digest (#2365): a prefix truncate or an archive that removed events, whose digest the bucket
  /// keeps (#2363). Tagged by <c>kind</c> (<c>truncate</c> | <c>archive</c>).
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public PassiveCounter<long> CarriedCompactions { get; }

  /// <summary>Counts one lowered seal (#2365).</summary>
  /// <param name="reason"><see cref="SEAL_LOWERED_REWRITE"/> or <see cref="SEAL_LOWERED_RULE_CHANGE"/>.</param>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:SealLowered_AndCarriedCompactions_ExistAtZeroForEveryValue_AndCountByItAsync</tests>
  public void RecordSealLowered(string reason) => SealLowered.Add(1, new KeyValuePair<string, object?>(REASON_TAG, reason));

  /// <summary>Counts one cut that carried its digest (#2365).</summary>
  /// <param name="archived">True for an archive, false for a truncate.</param>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:SealLowered_AndCarriedCompactions_ExistAtZeroForEveryValue_AndCountByItAsync</tests>
  public void RecordCarriedCompaction(bool archived) =>
    CarriedCompactions.Add(1, new KeyValuePair<string, object?>(KIND_TAG, archived ? COMPACTION_ARCHIVE : COMPACTION_TRUNCATE));

  private const string REASON_TAG = "reason";
  private const string KIND_TAG = "kind";
  private const string OUTCOME_TAG = "outcome";
  private const string STATE_TAG = "state";
  private const string COMPACTION_TRUNCATE = "truncate";
  private const string COMPACTION_ARCHIVE = "archive";
  private const string CAPPED_TAG = "capped";

  private volatile ChecksEnabled? _checksEnabled;
  private readonly System.Collections.Concurrent.ConcurrentDictionary<string, double> _lastRuns = new(StringComparer.Ordinal);
  private volatile IntegritySealReading _seals = IntegritySealReading.NotReported;

  private sealed record ChecksEnabled(bool SealRecheck, bool FullHistoryCompare);

  /// <summary>Publishes whether each opt-in check is turned on (#2365).</summary>
  /// <param name="sealRecheck"><c>SealRecheck:Enabled</c>.</param>
  /// <param name="fullHistoryCompare"><c>FullHistoryCompare:Enabled</c>.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:WhetherEachCheckIsOn_IsOneSeriesPerCheckAsync</tests>
  public void UpdateChecksEnabled(bool sealRecheck, bool fullHistoryCompare) =>
    _checksEnabled = new ChecksEnabled(sealRecheck, fullHistoryCompare);

  /// <summary>Records that an opt-in check ran (#2365).</summary>
  /// <param name="check"><see cref="CHECK_SEAL_RECHECK"/> or <see cref="CHECK_FULL_HISTORY_COMPARE"/>.</param>
  /// <param name="at">When it ran.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:WhenACheckLastRan_IsItsUnixTime_PerCheckAsync</tests>
  public void RecordCheckRan(string check, DateTimeOffset at) => _lastRuns[check] = at.ToUnixTimeSeconds();

  /// <summary>
  /// Publishes the seal reading (#2365): each lane's epoch frontier and its age, and the seal re-check's coverage; null
  /// withdraws it, so an instance without the maintainer duty reports no series.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/StreamIntegrityObservabilityMetricsTests.cs:ASealReading_IsTheFrontierAndAgePerLane_AndTheRecheckCoverageAsync</tests>
  public void UpdateSealReading(IntegritySealReading? reading) => _seals = reading ?? IntegritySealReading.NotReported;

  private volatile LedgerGaugeSnapshot _ledger = LedgerGaugeSnapshot.Empty;

  /// <summary>
  /// Publishes the ledger's current state to the gauges above.
  /// </summary>
  /// <remarks>
  /// These gauges are what an operator watches instead of a stream of report events. A counter
  /// ("how many divergences have we ever noticed") only ever rises and says nothing about now;
  /// these fall on their own as buckets heal, because healing deletes the row. Written from a
  /// collector on an interval and read by the meter's observation callback, so the snapshot is
  /// swapped atomically rather than mutated field by field — a half-updated reading would be
  /// indistinguishable from a real one.
  /// </remarks>
  public void UpdateLedgerGauges(LedgerGaugeSnapshot snapshot) =>
    _ledger = snapshot ?? LedgerGaugeSnapshot.Empty;

  /// <summary>The reading the gauges would currently report — the observation callbacks' source.</summary>
  internal LedgerGaugeSnapshot CurrentLedgerGaugesForTest => _ledger;

  private volatile IntegrityHealthReading _health = IntegrityHealthReading.NotReported;

  /// <summary>
  /// Publishes the integrity health reading (#3164) to its gauges and to the health report, or withdraws it (null): the
  /// gauges then report no series and the report is not reported, which is what an instance that does not hold the
  /// maintainer duty reports.
  /// </summary>
  /// <param name="reading">The reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthReportTests.cs</tests>
  public void UpdateIntegrityHealth(IntegrityHealthReading? reading) {
    var health = reading ?? IntegrityHealthReading.NotReported;
    // #3245: a reading that read the held counts publishes them to their gauges, so an instance that has just taken the
    // maintainer duty states them before its first position fill, and the report's numbers stay the gauges' values.
    if (health.Reported && health.UnfilledOriginPositions is { } unfilled) {
      UpdateUnfilledOriginPositions(unfilled);
    }
    if (health.Reported && health.OriginPositionsAwaitingOperator is { } awaiting) {
      UpdateOriginPositionsAwaitingOperator(awaiting);
    }
    _health = health;
  }

  /// <summary>
  /// #3219: publishes one drain of the sealed-epoch refold queue: the epochs it drained and refolded are counted, and the
  /// epochs still waiting and the oldest wait are gauged. A reading that was not reported (no queue, or a failed drain)
  /// counts nothing and withdraws the gauges, so a drain that stopped reports no series rather than an empty queue.
  /// </summary>
  /// <param name="drain">The drain's reading; null withdraws it.</param>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/SealedEpochRefoldDrainMetricsTests.cs</tests>
  public void UpdateSealedEpochRefoldDrain(Whizbang.Core.Messaging.SealedEpochRefoldDrain? drain) {
    var reading = drain ?? Whizbang.Core.Messaging.SealedEpochRefoldDrain.NotReported;
    if (reading.Reported) {
      SealedEpochRefoldsDrained.Add(reading.Drained);
      SealedEpochRefoldsRewritten.Add(reading.Refolded);
    }
    _refoldDrain = reading;
  }

  private volatile Whizbang.Core.Messaging.SealedEpochRefoldDrain _refoldDrain = Whizbang.Core.Messaging.SealedEpochRefoldDrain.NotReported;

  // #3219: the queue the latest drain left; no series until a drain reported, and none after one that did not.
  private Measurement<long>[] _refoldsWaiting() =>
    _refoldDrain is { Reported: true } drain ? [new Measurement<long>(drain.Waiting)] : [];

  private Measurement<double>[] _refoldOldestAge() =>
    _refoldDrain is { Reported: true, OldestAgeSeconds: { } age } ? [new Measurement<double>(age)] : [];

  /// <summary>The health reading the gauges would currently report.</summary>
  internal IntegrityHealthReading CurrentIntegrityHealthForTest => _health;

  /// <summary>
  /// The integrity health report (#3164), built from the readings these gauges report and nothing else: the health
  /// reading, the seals and verified percentages, the held events, the repair rates, and (from
  /// <paramref name="maintenance"/>) the streams each origin's seal holds. No number in it is computed here.
  /// </summary>
  /// <param name="maintenance">The maintenance gauges, for the streams each origin's seal holds; null leaves them unknown.</param>
  /// <returns>The report; <see cref="IntegrityHealthReport.NotReported"/> while the health reading is not reported.</returns>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/IntegrityHealthReportTests.cs</tests>
  public IntegrityHealthReport HealthReport(MaintenanceMetrics? maintenance = null) {
    var health = _health;
    if (!health.Reported) {
      return IntegrityHealthReport.NotReported;
    }
    var seals = _ledger.Seals;
    var verified = _verified;
    // #3245: a count this instance has not read yet is stated as not read (null), never as 0.
    var unfilled = _unfilledRead ? _unfilledPositions : null;
    var awaiting = _awaitingRead ? _awaitingOperator : null;
    var held = maintenance?.CurrentCutsAwaitingSeal;
    var rates = _rates;
    var marks = _exclusionMarks;
    var pairs = new List<IntegrityPairReport>(health.Pairs.Count);
    foreach (var pair in health.Pairs) {
      var origin = pair.OriginServiceId;
      var seal = seals.FirstOrDefault(s => s.OriginServiceId == origin);
      var percent = verified.Origins.FirstOrDefault(o => o.OriginServiceId == origin);
      PendingRows? streams = held is { Reported: true } ? held.Origins.GetValueOrDefault(origin) : null;
      pairs.Add(new IntegrityPairReport(origin, pair.OriginServiceName) {
        SealedThrough = seal?.SealedThrough,
        LatestCommitSequence = seal?.LatestCommitSequence,
        UnverifiedSequences = percent?.UnverifiedSequences,
        VerifiedPercent = percent?.Percent,
        UnhealableBuckets = pair.UnhealableBuckets,
        ExhaustedBuckets = pair.ExhaustedBuckets,
        StopReason = pair.StopReason,
        UnplacedHeldEvents = unfilled is null ? null : _countOf(unfilled, origin),
        AwaitingOperator = awaiting is null ? null : _countOf(awaiting, origin),
        StreamsHeld = streams?.Rows,
        StreamsHeldCapped = streams?.Capped ?? false,
        Facts = pair.Facts,
        ExclusionMarks = _marksOf(marks, origin),
        PinnedSince = pair.PinnedSince,
        PinAgeSeconds = pair.PinAgeSeconds,
      });
    }
    return new IntegrityHealthReport {
      Reported = true,
      Pairs = pairs,
      ServiceFacts = health.ServiceFacts,
      Coverage = health.Coverage,
      VerifiedPercentAllOrigins = verified.AllOrigins,
      RepairCloseRatioPercent = rates.CloseRatioPercent,
      BacklogEtaSeconds = rates.EtaSeconds,
    };
  }

  // The count a per-origin reading holds for the origin; an origin the reading leaves out has none.
  private static long _countOf(IReadOnlyList<(Guid OriginServiceId, long Count)> counts, Guid origin) {
    foreach (var (id, count) in counts) {
      if (id == origin) {
        return count;
      }
    }
    return 0;
  }

  private static KeyValuePair<string, object?> _originTag(Guid origin) => new(ORIGIN_SERVICE_ID_TAG, origin.ToString());

  private IEnumerable<Measurement<long>> _observeLatestSequences() =>
    _ledger.Seals.Where(s => s.LatestCommitSequence.HasValue)
      .Select(s => new Measurement<long>(s.LatestCommitSequence!.Value, _originTag(s.OriginServiceId)));

  private IEnumerable<Measurement<long>> _observeUnverifiedSequences() =>
    _verified.Origins.Select(o => new Measurement<long>(o.UnverifiedSequences, _originTag(o.OriginServiceId)));

  private IEnumerable<Measurement<long>> _observeSealPinning() => _health.Pairs.SelectMany(_pinningOf);

  private IEnumerable<Measurement<double>> _observeSealPinAge() =>
    _health.Pairs.Where(p => p.PinAgeSeconds.HasValue)
      .Select(p => new Measurement<double>(p.PinAgeSeconds!.Value, _originTag(p.OriginServiceId)));

  // Both states for every pair, zero when none, so a pin that clears falls to zero rather than vanishing.
  private static Measurement<long>[] _pinningOf(IntegrityPairHealth pair) => [
    new(pair.UnhealableBuckets, _originTag(pair.OriginServiceId), new KeyValuePair<string, object?>(STATE_TAG, LedgerBacklogStates.UNHEALABLE)),
    new(pair.ExhaustedBuckets, _originTag(pair.OriginServiceId), new KeyValuePair<string, object?>(STATE_TAG, LedgerBacklogStates.EXHAUSTED)),
  ];

  private IEnumerable<Measurement<long>> _observeSealStopped() =>
    _health.Pairs.Where(p => p.StopReason is not null)
      .Select(p => new Measurement<long>(1, _originTag(p.OriginServiceId), new KeyValuePair<string, object?>(REASON_TAG, p.StopReason)));

  private IEnumerable<Measurement<long>> _observeHealthFacts() {
    var health = _health;
    return health.Pairs.SelectMany(p => p.Facts.Select(f => (p.OriginServiceId, Fact: f)))
      .Concat(health.ServiceFacts.Select(f => (OriginServiceId: Guid.Empty, Fact: f)))
      .Select(x => new Measurement<long>(x.Fact.Value, _originTag(x.OriginServiceId), new KeyValuePair<string, object?>("fact", x.Fact.Name)));
  }
}

/// <summary>An atomically-swappable reading of the integrity ledger, for the gauges.</summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record LedgerGaugeSnapshot {
  /// <summary>Nothing diverged (also the pre-first-collection reading).</summary>
  public static LedgerGaugeSnapshot Empty { get; } = new();

  /// <summary>Divergent buckets currently unhealed.</summary>
  public long UnhealedBuckets { get; init; }

  /// <summary>Unhealed buckets past their repair-attempt budget.</summary>
  public long RepairExhausted { get; init; }

  /// <summary>Seconds since the oldest unhealed bucket first diverged (0 when none).</summary>
  public double OldestUnhealedAgeSeconds { get; init; }

  /// <summary>Buckets whose repair request is out and whose answer has not landed (#2029).</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  public long AnswerPendingBuckets { get; init; }

  /// <summary>Buckets a redelivery answered that wait for the next comparison (#2029).</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  public long AnsweredBuckets { get; init; }

  /// <summary>Integrity deliveries waiting for the maintainer's drain (#2035).</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  public long IntegrityDeliveriesPending { get; init; }

  /// <summary>Seconds the oldest waiting integrity delivery has waited (0 when none, #2035).</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  public double OldestIntegrityDeliveryAgeSeconds { get; init; }

  /// <summary>The deficit events, summed, of the deficit buckets repair can still act on: not unhealable and not
  /// exhausted (#2203). The data left to heal; 0 when none, and a bucket whose deficit is unknown adds nothing.</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerHealRemainingGaugesSqlTests.cs:Summary_SumsTheDeficitOfRepairableBuckets_AndCountsTheUnhealableOnesAsync</tests>
  public long UnhealedDeficitEvents { get; init; }

  /// <summary>Ledger rows marked unhealable, exhausted or not (#2203).</summary>
  /// <docs>resilience/stream-integrity#integrity-gauges</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityLedgerHealRemainingGaugesSqlTests.cs:Summary_SumsTheDeficitOfRepairableBuckets_AndCountsTheUnhealableOnesAsync</tests>
  public long UnhealableBuckets { get; init; }

  /// <summary>Unhealed buckets whose comparison found fewer events here than at the origin: the only kind a redelivery
  /// heals (#2260).</summary>
  /// <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
  public long DeficitBuckets { get; init; }

  /// <summary>Unhealed buckets whose comparison found more events here than at the origin (#2260). Repair cannot remove
  /// them: asking the origin for more adds nothing, and local history is never deleted on a remote's say-so.</summary>
  /// <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
  public long SurplusBuckets { get; init; }

  /// <summary>Unhealed buckets whose two sides hold the same number of events with different digests: the same events
  /// under different ids (#2260). A redelivery re-ships what is already here, so repair cannot heal them.</summary>
  /// <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
  public long DigestMismatchBuckets { get; init; }

  /// <summary>Unhealed buckets whose kind no comparison has stated yet (#2260): rows written before kinds were recorded,
  /// or by the single-key report. The next comparison that sights the bucket states it.</summary>
  /// <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
  public long UnknownKindBuckets { get; init; }

  /// <summary>Per-origin verified watermarks (one gauge series each). Empty until the collector
  /// reads the seals — a tiny table it visits in the same breath as the ledger summary.</summary>
  public IReadOnlyList<OriginSeal> Seals { get; init; } = [];

  /// <summary>
  /// #3083: the origins whose open ledger rows are at the cap, whose audit opens no new stream row until rows close. Read
  /// in the same breath as the seals.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
  public IReadOnlyList<LedgerBackpressure> Backpressure { get; init; } = [];
}

/// <summary>#3083: an origin under ledger backpressure, for the gauge and the alert.</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="Since">When its open stream rows reached the cap.</param>
/// <param name="OpenRows">Its open stream rows.</param>
/// <docs>resilience/stream-integrity#the-ledger-is-a-bounded-work-queue</docs>
public sealed record LedgerBackpressure(Guid OriginServiceId, DateTimeOffset Since, long OpenRows);

/// <summary>One origin's verified watermark, for the <c>sealed_through</c> gauge.</summary>
/// <param name="OriginServiceId">The audited origin.</param>
/// <param name="SealedThrough">Exclusive end of the highest window that audited clean and complete.</param>
/// <param name="LatestCommitSequence">The highest commit sequence the origin's checkpoints announced (inclusive), for
/// <c>verified_percent</c> (#2261); null when no checkpoint announced one.</param>
/// <docs>resilience/stream-integrity</docs>
public sealed record OriginSeal(Guid OriginServiceId, long SealedThrough, long? LatestCommitSequence = null);

/// <summary>An atomically swappable reading of the paced backfill, for its gauges (#2092).</summary>
/// <docs>resilience/stream-integrity#paced-backfill</docs>
public sealed record BackfillGaugeSnapshot {
  /// <summary>Nothing running (also the reading before the first tick).</summary>
  public static BackfillGaugeSnapshot Empty { get; } = new();

  /// <summary>Windows requested and awaiting their answer.</summary>
  public int WindowsInFlight { get; init; }

  /// <summary>Each running backfill's estimated remaining events, by event type.</summary>
  public IReadOnlyList<BackfillRemaining> Remaining { get; init; } = [];
}

/// <summary>One running backfill's estimated remaining events, for the <c>backfill_remaining_events</c> gauge.</summary>
/// <param name="EventType">The event type.</param>
/// <param name="Events">Events estimated to remain.</param>
/// <docs>resilience/stream-integrity#paced-backfill</docs>
public sealed record BackfillRemaining(string EventType, long Events);

/// <summary>
/// An atomically swappable reading of the open repair backlog (#2256), for the <c>ledger_open_buckets</c> and
/// <c>outbound_deliveries</c> gauges. Read only by the instance whose turn it is to do the maintainer's work.
/// </summary>
/// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
public sealed record LedgerBacklogSnapshot {
  /// <summary>No reading: this instance does not report the backlog (another holds the duty, the read failed, or the
  /// engine keeps no ledger). The gauges report no series, never a zero.</summary>
  public static LedgerBacklogSnapshot NotReported { get; } = new();

  /// <summary>Whether this reading is reported at all.</summary>
  public bool Reported { get; init; }

  /// <summary>The open buckets, one entry per origin and state.</summary>
  public IReadOnlyList<LedgerBacklogCount> Buckets { get; init; } = [];

  /// <summary>Integrity deliveries waiting in the queue the maintainer drains.</summary>
  public long OutboundDeliveries { get; init; }
}

/// <summary>The open buckets of one origin in one state, for the <c>ledger_open_buckets</c> gauge (#2256).</summary>
/// <param name="Origin">The origin's service name, or its id when its name is not known.</param>
/// <param name="State">One of <see cref="LedgerBacklogStates"/>.</param>
/// <param name="Buckets">Buckets in that state.</param>
/// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
public sealed record LedgerBacklogCount(string Origin, string State, long Buckets);

/// <summary>
/// The <c>state</c> tag values of the <c>ledger_open_buckets</c> gauge (#2256). Each bucket is in exactly one, decided in
/// this order: unhealable, exhausted, waiting, answered, open.
/// </summary>
/// <docs>resilience/stream-integrity#repair-backlog-and-eta</docs>
public static class LedgerBacklogStates {
  /// <summary>Marked as a bucket repair cannot change.</summary>
  public const string UNHEALABLE = "unhealable";

  /// <summary>Spent its repair budget; repair asks no more.</summary>
  public const string EXHAUSTED = "exhausted";

  /// <summary>A repair request is out and its answer has not landed.</summary>
  public const string WAITING = "waiting";

  /// <summary>Answered, waiting for the next comparison to decide healed or still divergent.</summary>
  public const string ANSWERED = "answered";

  /// <summary>Everything else: divergent and waiting its turn in the repair drain or the next comparison.</summary>
  public const string OPEN = "open";
}

/// <summary>
/// The <c>kind</c> tag values of the <c>unhealed_buckets_by_kind</c> gauge (#2260). Each unhealed bucket is exactly one;
/// the four add up to <c>unhealed_buckets</c>.
/// </summary>
/// <docs>resilience/stream-integrity#unhealed-buckets-by-kind</docs>
public static class LedgerBucketKinds {
  /// <summary>The tag key.</summary>
  public const string TAG = "kind";

  /// <summary>Fewer events here than at the origin: data genuinely missing, and the only kind repair heals.</summary>
  public const string DEFICIT = "deficit";

  /// <summary>More events here than at the origin.</summary>
  public const string SURPLUS = "surplus";

  /// <summary>The same number of events on both sides with different digests: the same events under different ids.</summary>
  public const string DIGEST_MISMATCH = "digest_mismatch";

  /// <summary>No comparison has stated the bucket's kind yet.</summary>
  public const string UNKNOWN = "unknown";
}

/// <summary>
/// The <c>verified_percent</c> gauges' reading (#2261), computed by <see cref="IntegrityCompletion.Verified"/> from the
/// seals the ledger gauges read.
/// </summary>
/// <docs>resilience/stream-integrity#derived-completion-meters</docs>
public sealed record IntegrityVerifiedReading {
  /// <summary>No reading: the gauge is switched off, or nothing has been read. Both gauges report no series.</summary>
  public static IntegrityVerifiedReading NotReported { get; } = new();

  /// <summary>Whether this reading is reported at all.</summary>
  public bool Reported { get; init; }

  /// <summary>Each origin whose latest commit sequence is known, with its verified percentage.</summary>
  public IReadOnlyList<OriginVerifiedPercent> Origins { get; init; } = [];

  /// <summary>All origins, weighted by the commit sequences each announced; null when none is known.</summary>
  public double? AllOrigins { get; init; }
}

/// <summary>One origin's verified percentage, for the <c>verified_percent</c> gauge (#2261).</summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="Percent">Its verified sequences as a percentage of its latest commit sequence, 0 to 100.</param>
/// <docs>resilience/stream-integrity#derived-completion-meters</docs>
public sealed record OriginVerifiedPercent(Guid OriginServiceId, double Percent) {
  /// <summary>
  /// #3164: the origin's sequences not verified yet, <c>latest - min(max(sealed_through - 1, 0), latest)</c>: the
  /// unverified lag the <c>unverified_sequences</c> gauge and the integrity health report state.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  public long UnverifiedSequences { get; init; }
}

/// <summary>
/// The <c>repair_close_ratio_percent</c> and <c>backlog_eta_seconds</c> gauges' reading (#2261, #2317), computed over the
/// rolling window by the instance that reports the backlog.
/// </summary>
/// <docs>resilience/stream-integrity#derived-completion-meters</docs>
public sealed record RepairRatesReading {
  /// <summary>No reading: another instance reports it, it is switched off, or the tally could not be read.</summary>
  public static RepairRatesReading NotReported { get; } = new();

  /// <summary>Whether this reading is reported at all.</summary>
  public bool Reported { get; init; }

  /// <summary>Buckets closed as a percentage of buckets opened over the window, a direction signal rather than progress;
  /// null when none opened, or switched off.</summary>
  public double? CloseRatioPercent { get; init; }

  /// <summary>Seconds until the repairable backlog empties at the window's net close rate; null while the backlog is
  /// flat or growing, when the backlog was not read, or switched off.</summary>
  public double? EtaSeconds { get; init; }
}

/// <summary>
/// The seal reading (#2365): per lane, how far digest epochs are sealed and how long ago the frontier last moved, and the
/// share of recently sealed epochs the seal re-check covered.
/// </summary>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
public sealed record IntegritySealReading {
  /// <summary>No reading: the gauges report no series.</summary>
  public static IntegritySealReading NotReported { get; } = new();

  /// <summary>True when the reading was taken.</summary>
  public bool Reported { get; init; }

  /// <summary>Each lane with a frontier.</summary>
  public IReadOnlyList<LaneSeal> Lanes { get; init; } = [];

  /// <summary>
  /// The share of the epochs sealed within <c>SealRecheck:Lookback</c> that were re-checked within
  /// <c>SealRecheck:RecheckEvery</c>; null when none was sealed within the lookback.
  /// </summary>
  public double? SealRecheckCoverageRatio { get; init; }

  /// <summary>This service's origin generation; null when not read.</summary>
  public long? OriginGeneration { get; init; }

  /// <summary>Stream digest buckets carrying a cut's digest, counted up to a cap; null when not read.</summary>
  public long? CarriedStreams { get; init; }

  /// <summary>True when <see cref="CarriedStreams"/> stopped at its cap: there are at least that many.</summary>
  public bool CarriedStreamsCapped { get; init; }
}

/// <summary>One lane's seal (#2365).</summary>
/// <param name="OriginServiceId">The lane: the origin's id, or the empty id for the local lane.</param>
/// <param name="SealedThrough">The sequence below which every epoch is sealed.</param>
/// <param name="AgeSeconds">Seconds since the frontier last advanced.</param>
/// <param name="OpenWindowEvents">Events of the lane above its frontier, counted up to a cap; null when not counted.</param>
/// <param name="OpenWindowCapped">True when the count stopped at its cap.</param>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
public sealed record LaneSeal(
  Guid OriginServiceId, long SealedThrough, double AgeSeconds, long? OpenWindowEvents = null, bool OpenWindowCapped = false);

/// <summary>
/// #3070: one origin's unresolved identity rows: composite children a consumer placed under their legacy ids whose origin
/// ids the placed-child re-ask has not resolved yet.
/// </summary>
/// <param name="OriginServiceId">The origin.</param>
/// <param name="OriginServiceName">Its name, from its checkpoints; its id when none was recorded.</param>
/// <param name="NamesIds">Whether it names its children's ids on request (it announced so, or answered as such a release
/// does); when false it is never asked, and its rows hold its seal until it is upgraded.</param>
/// <param name="Buckets">The unresolved ledger rows.</param>
/// <param name="OldestLostAt">When the oldest of them was recorded.</param>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
public readonly record struct IdentityUnresolvedReading(
  Guid OriginServiceId, string OriginServiceName, bool NamesIds, long Buckets, DateTimeOffset OldestLostAt);

/// <summary>How many live instances of the service announce one integrity capability level in their heartbeat (#3087).</summary>
/// <param name="Level">The level; an instance that announced none, or no whole number, counts as level 0.</param>
/// <param name="Instances">The live instances announcing it.</param>
/// <docs>resilience/stream-integrity#integrity-instruments</docs>
public readonly record struct IntegrityLevelInstances(int Level, long Instances);
