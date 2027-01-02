// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Whizbang.Core.Attributes;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Stream-integrity Phase B: the origin's periodic continuity checkpoint. "Between commit-sequence
/// watermark <see cref="FromCommitSequence"/> (exclusive) and <see cref="ToCommitSequence"/>
/// (inclusive), I emitted these per-(tenant, type) counts." Consumers count the events they have
/// persisted from this origin inside the same window — keyed by the per-event
/// <c>SourceCommitSequence</c> every live delivery already carries — and compare, for the types
/// they subscribe to. A deficit persisting past the NEXT checkpoint is a confirmed gap; a missing
/// checkpoint (3× interval) is a liveness alarm.
/// </summary>
/// <remarks>
/// <c>[Ephemeral]</c>: a checkpoint is a transient control signal — once every consumer has
/// consumed it, its body self-destructs on the standard consumption-gated path. The checkpoint
/// stream is the ORIGIN's service id (one homogeneous ephemeral stream per origin). Checkpoints
/// publish even when the window is empty — absence is the alarm, so silence must be abnormal.
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityCheckpointWorkerTests.cs</tests>
[PinnedId("7d2a9c4e-5b83-4f1a-9e67-0c8d3b2a1f54")]
[Ephemeral]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
public sealed record IntegrityCheckpoint : IEvent, IControlPlaneMessage {
  /// <summary>The checkpoint stream — the origin's service id (one stream per origin).</summary>
  [StreamId]
  public required Guid CheckpointStreamId { get; init; }

  /// <summary>The origin service's stable id (matches every event's <c>SourceServiceId</c>).</summary>
  public required Guid OriginServiceId { get; init; }

  /// <summary>The origin's logical service NAME — the directed-message Target a consumer uses to
  /// send a repair request back (<see cref="RequestRedeliveryCommand"/>).</summary>
  public required string OriginServiceName { get; init; }

  /// <summary>
  /// A topic THIS ORIGIN consumes — the address a consumer publishes directed integrity
  /// requests (manifest / redelivery / drill-down) to. Carried on the checkpoint because the
  /// requester cannot guess an origin-reachable topic in a domain-scoped topology; the origin
  /// is the only party that knows where it listens. Null from older origins — requesters fall
  /// back to their legacy behavior.
  /// </summary>
  public string? RequestTopic { get; init; }

  /// <summary>Exclusive window floor (the previous checkpoint's watermark).</summary>
  public required long FromCommitSequence { get; init; }

  /// <summary>Inclusive window watermark (the highest STAMPED commit sequence at publish time).</summary>
  public required long ToCommitSequence { get; init; }

  /// <summary>Per-(tenant, type) emission counts inside the window. Empty = quiet window.</summary>
  public List<CheckpointBucket> Buckets { get; init; } = [];

  /// <summary>
  /// The domains the origin owns (<c>RoutingOptions.OwnedDomains</c>), trimmed and without a trailing dot. Consumers
  /// persist them as a domain to owner map, used to re-attribute pre-origin history to its author, to direct repair and
  /// backfill at the owner, and to ignore an origin's counts for types another service owns (#2008, #2032). Additive:
  /// an origin built before this field announces none, and an empty list gives up every earlier claim.
  /// </summary>
  /// <docs>resilience/stream-integrity#ownership-is-exchanged-on-the-checkpoint</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityCheckpointWireSerializationTests.cs:IntegrityCheckpoint_FromAnOlderOriginWithoutOwnedDomains_ReadsAsEmptyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityCheckpointWireSerializationTests.cs:IntegrityCheckpoint_WithOwnedDomainsNull_ReadsAsEmptyAsync</tests>
  public List<string> OwnedDomains {
    get => _ownedDomains;
    // A payload that holds null for the field claims no domains, the same as an older origin's, which has no such field.
    init => _ownedDomains = value ?? [];
  }

  private readonly List<string> _ownedDomains = [];

  /// <summary>
  /// #2362: the origin's eligibility rules for the types in <see cref="Buckets"/>. The consumer compares them with its
  /// own over the types both name, and on a mismatch verifies nothing from this origin. Null from an origin on a release
  /// that predates the field, which is a mismatch too.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  public RuleFingerprint? RuleFingerprint { get; init; }

  /// <summary>
  /// #2847: the origin's addressed-delivery keep-set hash, or null from a release without addressed delivery. A
  /// receiver whose consumer directory holds a different hash for the origin redoes the handshake exchange with it: the
  /// drift net, riding a message that is already sent. Additive, and not part of any integrity rule, so the rule-semantics
  /// version does not move.
  /// </summary>
  /// <docs>messaging/addressed-delivery#the-drift-net</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityCheckpointWorkerTests.cs:RunCheckpointOnce_CarriesThisServicesKeepSetHash_AndNoneWithoutAddressedDeliveryAsync</tests>
  public string? DirectoryHash { get; init; }
}

/// <summary>One (tenant, event type) emission count inside a checkpoint window.</summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record CheckpointBucket {
  /// <summary>Tenant scope (<c>t</c> key), or null for unscoped events.</summary>
  public string? TenantScope { get; init; }

  /// <summary>Stored event type name.</summary>
  public required string EventType { get; init; }

  /// <summary>Events of this (tenant, type) emitted inside the window.</summary>
  public required int Count { get; init; }
}

/// <summary>
/// One advanced checkpoint window, as returned by
/// <see cref="IWorkCoordinator.AdvanceIntegrityCheckpointAsync"/>: the origin's previous watermark
/// (exclusive), the new watermark (inclusive), and the per-(tenant, type) counts between them.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record IntegrityCheckpointWindow {
  /// <summary>Exclusive window floor.</summary>
  public required long FromCommitSequence { get; init; }

  /// <summary>Inclusive watermark.</summary>
  public required long ToCommitSequence { get; init; }

  /// <summary>Per-(tenant, type) counts of the events this service wrote (#3497). Empty for a quiet or baseline window, and for
  /// one that moved only over what this service received.</summary>
  public IReadOnlyList<CheckpointBucket> Buckets { get; init; } = [];
}

/// <summary>
/// Stream-integrity Phase B: a CONFIRMED continuity gap — a per-(tenant, type) receipt deficit
/// against an origin's checkpoint window that persisted past the NEXT checkpoint (two-cycle
/// confirmation absorbs in-flight stragglers). This is the ops report; when the repair ladder is
/// at <see cref="IntegrityRepairMode.AutoRepairCapped"/> the consumer also sends a scoped
/// <see cref="RequestRedeliveryCommand"/> for exactly this window.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityCheckpointReceptorTests.cs</tests>
[PinnedId("a1e6d8c2-3f7b-4a95-8d21-6e4c9b0f7a38")]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
public sealed record IntegrityGapDetected : IEvent, IControlPlaneMessage {
  /// <summary>Report stream (one stream per report — reports are standalone ops facts).</summary>
  [StreamId]
  public required Guid ReportStreamId { get; init; }

  /// <summary>The origin the deficit is against.</summary>
  public required Guid OriginServiceId { get; init; }

  /// <summary>The origin's logical name (the repair Target).</summary>
  public required string OriginServiceName { get; init; }

  /// <summary>Tenant scope of the deficit bucket (null = unscoped).</summary>
  public string? TenantScope { get; init; }

  /// <summary>Event type of the deficit bucket.</summary>
  public required string EventType { get; init; }

  /// <summary>Exclusive window floor.</summary>
  public required long FromCommitSequence { get; init; }

  /// <summary>Inclusive window watermark.</summary>
  public required long ToCommitSequence { get; init; }

  /// <summary>The origin's emission count for the bucket.</summary>
  public required int ExpectedCount { get; init; }

  /// <summary>This consumer's persisted receipt count for the bucket.</summary>
  public required int ActualCount { get; init; }

  /// <summary>True when a scoped repair request was sent (ladder at AutoRepairCapped).</summary>
  public bool AutoRepairRequested { get; init; }
}

/// <summary>
/// The repair ladder position for confirmed gaps (stream-integrity Phase B).
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public enum IntegrityRepairMode {
  /// <summary>Report confirmed gaps only (default): detect and report, let an operator decide. Every
  /// report still states exactly what auto-repair would have done, so this is also the dry run.</summary>
  ReportOnly = 0,

  /// <summary>
  /// Report AND repair (opt-in): a scoped re-delivery request / local rebuild per confirmed gap.
  /// </summary>
  /// <remarks>
  /// Bounded in two dimensions, and both are required. Per occurrence,
  /// <c>MaxAutoRepairRequestsPerAudit</c> / <c>MaxAutoRepairRequestsPerCheckpoint</c> cap one
  /// batch (with the paced repair drain on, the drain's free room under <c>MaxRepairDrainBacklog</c>
  /// bounds the new buckets one comparison adds to the drain's ledger, at most
  /// <c>MaxRepairDrainAdmissionsPerComparison</c>, #2931). Across occurrences, the repair ledger's <c>RepairRequestBackoffSeconds</c> and
  /// <c>MaxRepairAttemptsPerBucket</c> cap how often the SAME bucket may be re-requested.
  /// <para>
  /// The second is what actually prevents a storm; a per-batch cap alone only sets its rate.
  /// Checkpoints fire on <c>CheckpointIntervalSeconds</c>, and a gap whose events are genuinely
  /// gone never heals, so it is re-confirmed and re-requested on every checkpoint for as long as
  /// the service runs. This documentation previously claimed the per-batch caps alone made a storm
  /// impossible. They do not, and the checkpoint rung consulted only those until it was corrected.
  /// </para>
  /// </remarks>
  AutoRepairCapped = 1,
}

/// <summary>
/// Stream-integrity Phase A: one digest bucket — the order-independent identity hash of a
/// (tenant, type, stream)'s events. Two-lane 64-bit XOR of <c>hashtextextended(event_id, seed)</c>
/// with seeds 0/1: 128-bit-equivalent collision resistance, self-inverse (deletions need no
/// bookkeeping), arrival-order independent (origins fold in commit order, consumers in receive
/// order — same digest). A1c: maintained INCREMENTALLY in <c>wh_stream_digests</c> by the write
/// paths (emit-chain folds, close/reclassify subtraction) and read via
/// <see cref="IWorkCoordinator.GetStreamDigestsAsync"/>; the on-demand recompute
/// (<see cref="IWorkCoordinator.ComputeStreamDigestsAsync"/>) remains the trust-but-verify sweep.
/// At <see cref="ManifestLevel.Types"/> the same record carries a per-(tenant, type) roll-up with
/// <see cref="StreamId"/> = <see cref="Guid.Empty"/> — valid because stream buckets partition the
/// type's events, so XOR-ing them equals folding every event of the type.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record StreamDigest {
  /// <summary>Tenant scope (<c>t</c> key), or null for unscoped events.</summary>
  public string? TenantScope { get; init; }

  /// <summary>Stored event type name.</summary>
  public required string EventType { get; init; }

  /// <summary>The stream, or <see cref="Guid.Empty"/> for a type-level roll-up.</summary>
  public required Guid StreamId { get; init; }

  /// <summary>XOR lane 0 (seed 0).</summary>
  public required long DigestLo { get; init; }

  /// <summary>XOR lane 1 (seed 1).</summary>
  public required long DigestHi { get; init; }

  /// <summary>Events folded into the digest.</summary>
  public required int EventCount { get; init; }

  /// <summary>
  /// #2103: XOR of the first 64 bits (big-endian) of every folded event id, or null when not computed (an older peer,
  /// or a stored bucket not yet backfilled). With <see cref="IdHi"/>, names the one event a bucket is missing.
  /// </summary>
  /// <docs>resilience/stream-integrity#one-missing-event-is-named</docs>
  public long? IdLo { get; init; }

  /// <summary>#2103: XOR of the last 64 bits of every folded event id, or null when not computed.</summary>
  /// <docs>resilience/stream-integrity#one-missing-event-is-named</docs>
  public long? IdHi { get; init; }

  /// <summary>When the bucket last changed (table reads only; null on recomputed rows). Both
  /// audit sides skip comparing buckets updated inside the settle window — the incremental
  /// equivalent of the recompute's created-at settle filter.</summary>
  public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>
/// #2927: a stream an origin cut before cuts carried their digest, and the stream version the cut reached (inclusive).
/// Announced in <see cref="IntegrityManifest.CutFloors"/>.
/// </summary>
/// <param name="StreamId">The stream.</param>
/// <param name="ThroughVersion">The last stream version the cut removed.</param>
/// <param name="BelowSequence">#2927: the lowest position of the origin's own events of the stream it still holds; null
/// when it holds none (the stream was cut whole). A consumer leaves out an event it holds with the origin's position when
/// that position is below it, so the floor never depends on the stream versions the consumer numbered its events at.</param>
/// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
public sealed record StreamCutFloor(Guid StreamId, long ThroughVersion, long? BelowSequence = null);

/// <summary>
/// #2946: a whole-history stream fold and the settle cutoff it was folded against: events created at or after
/// <paramref name="SettledBefore"/> are not in <paramref name="Digests"/>. An origin's answer carries the cutoff
/// (<see cref="IntegrityManifest.SettledBefore"/>), so the asker's fold leaves out the same events.
/// </summary>
/// <param name="Digests">The per-stream digests.</param>
/// <param name="SettledBefore">The cutoff, read from the folding store's clock at the moment of the fold; null from an
/// engine that does not read one.</param>
/// <docs>resilience/stream-integrity#both-sides-leave-out-the-same-unsettled-events</docs>
public sealed record SettledStreamDigests(IReadOnlyList<StreamDigest> Digests, DateTimeOffset? SettledBefore);

/// <summary>
/// #2943: one of an origin's own events in a digest bucket (tenant, type, stream): an event it wrote, whether stored or
/// archived. An asker that holds the bucket's events under that origin leaves these out when it proposes which of them
/// the origin holds under the asker's lane.
/// </summary>
/// <param name="StreamId">The bucket's stream.</param>
/// <param name="TenantScope">The bucket's tenant ('' for none).</param>
/// <param name="EventType">The bucket's stored event type.</param>
/// <param name="EventId">The event.</param>
/// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
public sealed record IntegrityOwnEvent(Guid StreamId, string TenantScope, string EventType, Guid EventId);

/// <summary>
/// #2927: this service's own events, from one origin, at or below the floors that origin announced: the part of each
/// bucket a comparison with that origin leaves out. <paramref name="Placed"/> is what the placed fold of the compared
/// window counts (the events with the origin's sequence inside it; every event, for a fold over the whole history);
/// <paramref name="Unplaced"/> is what the fold of events held without the origin's sequence counts.
/// </summary>
/// <param name="Placed">Per (tenant, type, stream): the prefix the placed fold counts.</param>
/// <param name="Unplaced">Per (tenant, type, stream): the prefix held without the origin's sequence.</param>
/// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
public sealed record IntegrityCutPrefix(IReadOnlyList<StreamDigest> Placed, IReadOnlyList<StreamDigest> Unplaced);

/// <summary>
/// Stream-integrity A1c: the outcome of one <see cref="IWorkCoordinator.VerifyDigestTableAsync"/>
/// pass — the trust-but-verify reconcile of the incrementally-maintained digest table against a
/// full recompute. Any non-zero drift means an unaccounted write path touched audited rows; the
/// pass HEALS the table (update/remove/add to match the recompute) and the caller alarms.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record DigestVerificationResult {
  /// <summary>Settled buckets the pass checked.</summary>
  public required int BucketsChecked { get; init; }

  /// <summary>Buckets whose digest/count disagreed with the recompute (healed in place).</summary>
  public required int DriftUpdated { get; init; }

  /// <summary>Phantom buckets with no backing events (removed).</summary>
  public required int DriftRemoved { get; init; }

  /// <summary>Buckets the table was missing entirely (added).</summary>
  public required int DriftAdded { get; init; }

  /// <summary>Total drifted buckets — zero means the incremental maintenance is provably clean.</summary>
  public int TotalDrift => DriftUpdated + DriftRemoved + DriftAdded;

  /// <summary>Streams a slice of the full-history compare took (#2361); zero for the whole-store heal.</summary>
  public int StreamsChecked { get; init; }

  /// <summary>Whether this slice reached the last stream, completing a pass over the store (#2361).</summary>
  public bool PassCompleted { get; init; }

  /// <summary>The runs the pass took, when <see cref="PassCompleted"/>; otherwise the runs so far (#2361).</summary>
  public int PassRuns { get; init; }
}

/// <summary>
/// #80-D: result of the sweep's SEAL backstop — each closed digest epoch recomputed from the
/// store, compared bucket-for-bucket, and refolded on drift. Manifest answers trust seals
/// without re-verifying, so this pass is the one place a bad seal gets caught; non-zero
/// <paramref name="EpochsDrifted"/> means an unaccounted write path touched sealed history.
/// </summary>
/// <param name="EpochsChecked">Closed epochs the pass compared (unsettled-arrival epochs skip).</param>
/// <param name="EpochsDrifted">Epochs whose stored folds disagreed with the recompute (refolded).</param>
/// <docs>resilience/stream-integrity</docs>
public sealed record EpochVerificationResult(int EpochsChecked, int EpochsDrifted);

/// <summary>
/// Stream-integrity Phase S: one row of the consumed-type registry — when an event type joined
/// this service's consumed set, and where its backfill stands.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record ConsumedTypeRegistration {
  /// <summary>Stored event type name (catalog wire name).</summary>
  public required string EventType { get; init; }

  /// <summary>The expansion's backfill lifecycle position.</summary>
  public required ConsumedTypeBackfillStatus Status { get; init; }
}

/// <summary>
/// Stream-integrity Phase S: the backfill lifecycle of a consumed-type registration.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public enum ConsumedTypeBackfillStatus {
  /// <summary>Registered on FIRST boot — nothing existed to miss, no backfill.</summary>
  Baseline = 0,

  /// <summary>Expansion detected, backfill not yet requested — the audit surface when backfill is disabled.</summary>
  Pending = 1,

  /// <summary>The broadcast re-delivery request was sent (completion graduates via the audit phases).</summary>
  Requested = 2,
}

/// <summary>
/// Stream-integrity tuning. The out-of-the-box posture is REPORT-AND-DECIDE: checkpoints, gap
/// detection, backfill, and the deep audit are ON, and repair runs at
/// <see cref="IntegrityRepairMode.ReportOnly"/> — confirmed gaps are reported (each report states
/// exactly what auto-repair would have done) and nothing is mutated unasked. Self-healing is the
/// opt-in <see cref="IntegrityRepairMode.AutoRepairCapped"/>, where every rung is hard-capped so a
/// mass divergence reports loudly instead of storming.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed class StreamIntegrityOptions {
  /// <summary>Publish periodic continuity checkpoints (default true).</summary>
  public bool CheckpointsEnabled { get; set; } = true;

  /// <summary>Checkpoint cadence in seconds (default 60). Also how long a pending gap waits before the consumer looks at it
  /// again when its origin sent no further checkpoint (<see cref="IIntegrityGapRecheck"/>, #3497).</summary>
  public int CheckpointIntervalSeconds { get; set; } = 60;

  /// <summary>
  /// The longest an origin goes without sending a checkpoint, in minutes (default 15, #2348). A checkpoint goes out on the
  /// first cycle after the origin wrote an event a checkpoint counts; while it writes none, only this heartbeat goes out
  /// (what it receives, other services' checkpoints among it, is not its news, #3497), so a
  /// consumer can still tell an idle origin from a lost one. A consumer calls an origin stale once this heartbeat plus two
  /// checkpoint intervals have passed without one. 0 or less sends every cycle, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#checkpoints-go-out-on-change</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityCheckpointWorkerTests.cs:RunCheckpointOnce_AnUnmovedWindow_WaitsForTheHeartbeat_AndAMovedOneGoesAtOnceAsync</tests>
  public int CheckpointHeartbeatMinutes { get; set; } = 15;

  /// <summary>
  /// How long a live origin can be silent: its heartbeat plus two checkpoint intervals (17 minutes with the defaults). The
  /// one source of two things that must not drift apart (#3497): a consumer calls an origin stale past it, and a checkpoint
  /// lives at the broker at least as long, so the last one sent still waits for a consumer that was down when it went out.
  /// </summary>
  /// <returns>The bound.</returns>
  /// <docs>resilience/stream-integrity#a-checkpoint-outlives-a-consumers-absence</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsDefaultsTests.cs:OriginSilenceBound_IsTheHeartbeatPlusTwoIntervals_AndAHeartbeatOfZeroAddsNothingAsync</tests>
  public TimeSpan GetOriginSilenceBound() =>
    TimeSpan.FromMinutes(Math.Max(0, CheckpointHeartbeatMinutes)) + TimeSpan.FromSeconds(CheckpointIntervalSeconds * 2L);

  /// <summary>Verify received counts against other origins' checkpoints (default true).</summary>
  public bool GapDetectionEnabled { get; set; } = true;

  /// <summary>What to do with a CONFIRMED gap (default <see cref="IntegrityRepairMode.ReportOnly"/>:
  /// detect and report, let an operator decide; <see cref="IntegrityRepairMode.AutoRepairCapped"/> is the
  /// opt-in to self-healing with storm caps). A default that mutates data unasked is not a default a
  /// consumer can trust out of the box; repair re-delivery has looped under a misconfigured consumer.</summary>
  public IntegrityRepairMode RepairMode { get; set; } = IntegrityRepairMode.ReportOnly;

  /// <summary>Storm cap: at most this many auto-repair requests per received checkpoint (default 10). A recheck of pending
  /// gaps (<see cref="IIntegrityGapRecheck"/>, #3497) spends from the same budget.</summary>
  public int MaxAutoRepairRequestsPerCheckpoint { get; set; } = 10;

  /// <summary>Wire topic repair requests publish to AND bundles return on. Null (default) = this service's own command
  /// inbox (#2078), or, for a service that consumes none, the first destination it consumes.</summary>
  public string? RepairTopic { get; set; }

  /// <summary>
  /// How long a directed integrity control message (a manifest request or answer, a redelivery request or answer, a
  /// drill-down or page follow) lives at the broker, in minutes (default 60, #2078). They are regenerated every
  /// integrity cycle, so a stale one is dropped by the broker rather than accumulated on a stopped service's
  /// subscription.
  /// </summary>
  /// <docs>resilience/stream-integrity#directed-integrity-traffic</docs>
  public int ControlMessageTimeToLiveMinutes { get; set; } = 60;

  /// <summary>
  /// #3215: bytes kept free under the transport's message size limit (<c>ITransport.MaxMessageSizeBytes</c>) for what the
  /// broker sends beside a directed integrity control message's body: its headers and the destination's properties. Every
  /// manifest ask and answer, origin-position ask and answer and redelivery request is measured serialized and split until
  /// each part fits the limit less this; a part that cannot fit is not sent and is counted in the
  /// <c>oversized_integrity_messages</c> health fact. Default 16 KiB. Ignored for a transport with no limit.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-messages-fit-the-transport</docs>
  public int ControlMessageHeadroomBytes { get; set; } = 16_384;

  /// <summary>
  /// Phase S: when the consumed-type set GROWS (a later boot adds event types), broadcast a
  /// state-only re-delivery request for the new types' history (default true). Disabling still
  /// RECORDS the expansion as Pending — the audit reports "pending backfill", not divergence.
  /// </summary>
  public bool BackfillOnSubscriptionGrowth { get; set; } = true;

  /// <summary>
  /// Events one backfill window asks an owner for (default 1,000, #2092). A grown subscription is backfilled in
  /// windows by the owner's commit sequence, one event type and owner at a time: the next window is requested only once
  /// the previous one is answered. The owner clamps it to its own <c>MaxEventsPerRequest</c>. Must be at least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SubscriptionBackfillOptionsTests.cs:Defaults_PaceTheBackfillSoItCannotFloodAsync</tests>
  public int BackfillWindowSize { get; set; } = 1_000;

  /// <summary>
  /// The backfill's pace, in events requested per minute across every type (default 6,000, #2092). Each window spends
  /// its full size from a token bucket that refills at this rate and holds at most one minute's worth (or one window,
  /// whichever is larger), so a store with millions of events is backfilled over hours instead of in one burst. Must be
  /// at least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SubscriptionBackfillOptionsTests.cs:Defaults_PaceTheBackfillSoItCannotFloodAsync</tests>
  public int BackfillEventsPerMinute { get; set; } = 6_000;

  /// <summary>
  /// Backfill windows awaiting their answer at once, across every type and owner (default 2, #2092). Must be at least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SubscriptionBackfillOptionsTests.cs:Defaults_PaceTheBackfillSoItCannotFloodAsync</tests>
  public int BackfillMaxConcurrentWindows { get; set; } = 2;

  /// <summary>
  /// Times one backfill window is requested without an answer before the backfill of that type stops (default 3,
  /// #2092). A window waits <see cref="RepairAnswerTimeoutMinutes"/> for its answer. An owner on a release that predates
  /// windowed backfill answers the request the legacy way, with no window answer, so after this many attempts the
  /// type's backfill ends as answered by a legacy owner and the integrity audit reports anything still missing. Must be
  /// at least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#paced-backfill</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/SubscriptionBackfillOptionsTests.cs:Defaults_PaceTheBackfillSoItCannotFloodAsync</tests>
  public int BackfillMaxWindowAttempts { get; set; } = 3;

  /// <summary>Phase A/L: run the scheduled deep audit (default true).</summary>
  public bool AuditEnabled { get; set; } = true;

  /// <summary>Phase A/L: audit cadence in minutes (default 1440 — daily).</summary>
  public int AuditIntervalMinutes { get; set; } = 1440;

  /// <summary>
  /// The longest an audit goes without asking an origin whose state has not moved, in minutes (default 60, #2349). After
  /// a window above the seal matched in full, the audit remembers, per origin, the seal, the origin's generation, the
  /// origin's last checkpoint position and the highest position this service holds from it; while all four are unchanged
  /// the window above the seal cannot have changed, so the audit skips the ask. It still asks at least once per this
  /// many minutes, so a loss on this side with nothing else moving is found. 0 or less asks every cycle, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerAskSkipTests.cs:Options_MaxAskSkipMinutes_DefaultsToOneHourAsync</tests>
  public int MaxAskSkipMinutes { get; set; } = 60;

  /// <summary>
  /// How long, in days, this service keeps its integrity state for an origin it no longer audits (default 30, #2866). An
  /// origin is no longer audited when no checkpoint from it announced a request address (it is not known here, or known
  /// without one): its seal cannot advance and holds no cut. Once nothing has been heard from it for this long (its last
  /// checkpoint, or its seal's last move when no checkpoint was ever recorded), the maintenance cycle forgets its seal, its
  /// drill cursors, its pending checkpoint gaps and its known-origin row, and logs each origin it forgot. An origin that
  /// returns starts fresh: its next checkpoint makes it known again and its audit verifies from the beginning. An origin
  /// this service audits is never forgotten. 0 or less never forgets, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-no-longer-audited-is-forgotten</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UnauditedOriginForgettingTests.cs</tests>
  public int UnauditedOriginRetentionDays { get; set; } = 30;

  /// <summary>
  /// Run the FIRST deep audit shortly after startup (default true) instead of waiting a full
  /// interval — historical divergence (a consumer that drifted before this boot) heals minutes
  /// after a deploy, not a day later. The startup audit fires after a 30-second floor plus a
  /// random splay of up to <see cref="StartupAuditMaxJitterSeconds"/>, so a fleet deploy's
  /// audits de-synchronize instead of storming; A1c's type-level exchange keeps each one at
  /// O(types) wire cost. False restores interval-first scheduling.
  /// </summary>
  public bool AuditOnStartup { get; set; } = true;

  /// <summary>Max random splay (seconds, default 300) added to the startup audit's 30-second
  /// floor — the deploy de-synchronizer.</summary>
  public int StartupAuditMaxJitterSeconds { get; set; } = 300;

  /// <summary>Phase A: both sides fold only events older than this (minutes, default 60) — an
  /// in-flight delivery must never read as divergence.</summary>
  public int AuditSettleWindowMinutes { get; set; } = 60;

  /// <summary>Phase A: digest rows per manifest chunk (default 500 — bounded payloads).</summary>
  public int MaxDigestsPerManifest { get; set; } = 500;

  /// <summary>
  /// Phase A: storm cap on the stream-scoped repairs one manifest comparison may start (default 25).
  /// A comparison is one received manifest chunk, so a window followed across several pages, or
  /// several origins audited in one cycle, each get their own allowance.
  /// </summary>
  /// <remarks>
  /// What the cap counts depends on who dispatches the repairs:
  /// <list type="bullet">
  ///   <item><description><b>Paced drain on</b> (<see cref="RepairDrainEnabled"/>, the default, with
  ///   <see cref="IntegrityRepairMode.AutoRepairCapped"/>): this cap does not apply. A comparison adds NEW
  ///   deficit buckets to the repair ledger the drain dispatches from up to the drain's free room (#2931):
  ///   the headroom under <see cref="MaxRepairDrainBacklog"/>, at most
  ///   <see cref="MaxRepairDrainAdmissionsPerComparison"/>. A fixed 25 per comparison kept an idle drain idle:
  ///   a 2,300-bucket backfill took about 92 hourly audits to enter repair while the seal waited.</description></item>
  ///   <item><description><b>Paced drain off</b> (the burst path): the cap bounds the repair requests
  ///   the comparison itself sends.</description></item>
  /// </list>
  /// </remarks>
  /// <docs>resilience/stream-integrity#repair-caps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestDrainAdmissionTests.cs</tests>
  public int MaxAutoRepairRequestsPerAudit { get; set; } = 25;

  /// <summary>
  /// The most NEW deficit buckets one manifest comparison may add to the paced repair drain's ledger (default 500), on
  /// top of the drain's free room, which bounds it first (#2931).
  /// </summary>
  /// <remarks>
  /// <para>
  /// With the drain on (<see cref="RepairDrainEnabled"/> and <see cref="IntegrityRepairMode.AutoRepairCapped"/>), a
  /// comparison admits new deficit buckets while the drain has room: up to the headroom left under
  /// <see cref="MaxRepairDrainBacklog"/>, and at most this many. A bucket the ledger already tracks is refreshed without
  /// counting, because it adds nothing to the backlog. A deficit past either bound is deferred, not dropped: it stays
  /// divergent, so a later audit re-detects it and admits it once there is room. Deferrals are logged and counted
  /// (<c>whizbang.stream_integrity.repairs_deferred</c>).
  /// </para>
  /// <para>
  /// So an idle drain takes a backfill as fast as it can serve it: admission follows the free room, and the drain's own
  /// pace (<see cref="RepairDrainRatePerSecond"/>) bounds what the origin is asked for. The ceiling bounds what one
  /// comparison adds before replicas see each other's rows: concurrent comparisons may each add up to this many past the
  /// backlog bound. The default is one full manifest chunk (<see cref="MaxDigestsPerManifest"/>), so with the default
  /// options the drain's free room is the only bound. Must be at least 1; host start fails otherwise.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#repair-caps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestDrainAdmissionTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceRepairAdmissionTests.cs:WithAnIdleDrain_SixtyDivergentBuckets_AreAllRepairedWithinTwoAuditsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  public int MaxRepairDrainAdmissionsPerComparison { get; set; } = 500;

  /// <summary>
  /// Upper bound on the paced repair drain's backlog: the per-stream repair-ledger rows the drain
  /// may claim, across every origin (default 10,000).
  /// </summary>
  /// <remarks>
  /// <para>
  /// With the drain on, a manifest comparison records each admitted deficit bucket as a ledger row
  /// and the drain dispatches those rows at <see cref="RepairDrainRatePerSecond"/>. Without a total
  /// bound the ledger grew with the number of divergent streams and accumulated across audits, for
  /// example after an upgrade that left a large history unstamped. Once the backlog reaches this
  /// bound, comparisons admit no new deficit buckets; buckets already tracked keep draining, and
  /// the deferred ones are re-detected by a later audit once the drain has made room.
  /// </para>
  /// <para>
  /// The bound is checked when a comparison admits buckets, so concurrent comparisons on several
  /// replicas may each add up to <see cref="MaxRepairDrainAdmissionsPerComparison"/> past it before they
  /// see each other's rows. At the default drain rate of 5 rows per second, 10,000 rows is a little
  /// over half an hour of dispatch. Must be at least 1; host start fails otherwise. Applies only
  /// while the drain is on and <see cref="RepairMode"/> is
  /// <see cref="IntegrityRepairMode.AutoRepairCapped"/>.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#repair-caps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestDrainAdmissionTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  public int MaxRepairDrainBacklog { get; set; } = 10_000;

  /// <summary>
  /// #80-B cursor-following: pages of a windowed stream-level answer the consumer follows per
  /// (origin, window) burst (default 8). Without following, a lane wider than one page only ever
  /// audited its first <see cref="MaxDigestsPerManifest"/> streams — the rest of the window was
  /// never compared, never repaired, and the seal never certified it. The cap bounds a paging
  /// storm; whatever it leaves unfollowed re-audits from the seal next cycle.
  /// </summary>
  public int MaxManifestPagesPerAudit { get; set; } = 8;

  /// <summary>
  /// The widest window, in commit sequences, an origin answers for one windowed audit request (default 500,000, #2107).
  /// An audit asks from the consumer's seal to the origin's settled head; after a seal reset, on a new consumer, or
  /// while a divergence holds the seal back, that span is most of the origin's history, and the stream-level drill-down
  /// over it read every event in it. The origin answers at most this many sequences and marks the answer
  /// <see cref="IntegrityManifest.WindowCapped"/>; the consumer seals a clean capped window and immediately asks for the
  /// next one from where it stopped, so history is walked in bounded slices instead of skipped or read at once.
  /// </summary>
  /// <remarks>
  /// The default is five of the default 100,000-sequence digest epochs (<c>integrity_epoch_width</c>): a window that
  /// starts on an epoch boundary answers its type-level roll-up from sealed epochs, and the widest live fringe is two
  /// epochs. At the 20 or so events an 8 KB page holds in a typical event store, the worst case for a drill-down into a
  /// type dense enough to fill every page of the window is about 25,000 pages, against the hundreds of thousands an
  /// uncapped window read on a large store. Lower it when drill-downs on a large store are still slow; raise it when a
  /// store with little history needs fewer round trips. Applied by the origin, so a consumer always follows the
  /// origin's setting. Must be at least 1; host start fails otherwise.
  /// </remarks>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:RequestReceptor_AnOpenEndedAsk_ReadsOneCappedWindow_AndSaysItWasCappedAsync</tests>
  public int MaxAuditWindowSequences { get; set; } = 500_000;

  /// <summary>
  /// The windows one audit pass walks against one origin, the first included (default 5, #2107). After each capped
  /// window (<see cref="MaxAuditWindowSequences"/>) the consumer asks for the next one from where it stopped, until the
  /// walk reaches the origin's settled head or this many windows have been asked for. Every window counts, verified or
  /// not: a window that does not verify is not sealed, so the seal stays at the first such window and the next audit
  /// starts again from there, but the windows after it are still compared, and their deficits recorded and repaired,
  /// in the same audit.
  /// </summary>
  /// <remarks>
  /// The trade-off is read load per audit against how much later history is checked behind a difference that has not
  /// healed. Each window is one bounded type-level answer, plus drill-downs for the types that disagree; five windows at
  /// the default cap compare 2.5 million sequences of history per audit, which catches a consumer up on a large store in
  /// a few daily audits without turning one audit into a scan of the whole store. Raise it to check more history behind
  /// a stuck difference or to catch up faster; lower it to bound an audit's load more tightly. Counted by a window
  /// number the request carries and the origin echoes, so the bound holds without any state on the consumer. Must be at
  /// least 1; host start fails otherwise.
  /// </remarks>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:ManifestReceptor_TheLastWindowTheBudgetAllows_SealsButAsksForNoMoreAsync</tests>
  public int MaxAuditWindowsPerAudit { get; set; } = 5;

  /// <summary>
  /// #2115: when the service is idle, re-check ledger rows whose report has gone stale, oldest first, instead of waiting
  /// for the daily audit to compare their buckets again (default true). A row clears only when its bucket is compared
  /// again, and the routine audit compares a bucket at most once a day; rows written under an older compare rule (an
  /// upgrade that changed the rule) otherwise linger for days, and with automatic repair on, the paced drain turns them
  /// into repair requests. A re-check asks the owner for a stream-level answer over the row's window, compares it, and
  /// removes the rows that now match or are undecided, exactly as the audit would; it never asks for a repair. Runs on
  /// the maintainer instance only, under the housekeeping idle gate.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs</tests>
  public bool LedgerRecheckEnabled { get; set; } = true;

  /// <summary>
  /// #2115: seconds between idle ledger re-check ticks (default 60). Each tick asks the idle gate first, so a busy
  /// service spends nothing but that question. Must be at least 1; host start fails otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  public int LedgerRecheckIntervalSeconds { get; set; } = 60;

  /// <summary>
  /// #2115: the most ledger rows one idle re-check tick claims (default 500). Rows that share an origin, type and window
  /// are asked in one request, so a tick sends at most this many requests and usually far fewer. At the default
  /// interval that is up to 30,000 rows an hour, which clears an upgrade's worth of stale rows within a few idle hours
  /// without turning one tick into a burst of answers. Must be at least 1; host start fails otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  public int LedgerRecheckRowsPerTick { get; set; } = 500;

  /// <summary>
  /// #2115: a ledger row is re-checked once its last report is older than this many minutes (default 120), and the
  /// re-check stops when no row is that old. Twice the default <see cref="AuditSettleWindowMinutes"/>: a row reported
  /// within the last two hours was compared recently and settled history has not moved under it since, so re-checking
  /// it would only repeat that answer. A row a re-check finds still divergent is reported again and waits this long
  /// before its next re-check. Must be at least 1; host start fails otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  public int LedgerRecheckAfterMinutes { get; set; } = 120;

  /// <summary>
  /// #2903: how many minutes after the last re-check ask an answered ledger row is asked again while that ask's answer has
  /// not been compared (default 10). A repair answer stamps the row answered and the next re-check asks the origin to
  /// compare it; a compared answer removes the row, moves its window or clears the answer. An answer that is never
  /// compared (refused by the compare gate or the pair guard during a rolling deploy, dropped by the generation guard,
  /// never sent by a silent origin, lost to a restart) left the row waiting <see cref="LedgerRecheckAfterMinutes"/> though
  /// the repair had healed it. Such a row is asked again after this wait while its answer is younger than
  /// <see cref="LedgerRecheckAfterMinutes"/>; an older one is re-checked by the threshold, as every row is. Must be at
  /// least 1; host start fails otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-never-compared-is-asked-again</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckTick_AnAskWhoseAnswerIsNeverCompared_IsAskedAgainOnceTheAnswerWaitHasPassedAsync</tests>
  public int LedgerRecheckAnswerWaitMinutes { get; set; } = 10;

  /// <summary>
  /// Bulk-deficit escalation: when a TYPE-level windowed roll-up shows this service missing at
  /// least this many events of one (tenant, type) in the window (default 1000), the consumer asks
  /// the origin for ONE state-only range-bounded backfill of the whole type instead of drilling
  /// down stream-by-stream — a large deficit paged 500 streams at a time with 25 repairs per
  /// cycle takes days the bulk path covers in one request. Small deficits keep the precise
  /// drill-down. 0 or negative disables escalation.
  /// </summary>
  public int BulkBackfillThresholdEvents { get; set; } = 1000;

  /// <summary>Phase L: storm cap on local rebuilds dispatched per audit cycle (default 5).</summary>
  public int MaxAutoRebuildsPerAudit { get; set; } = 5;

  /// <summary>
  /// Phase L: hard cap on coverage-gap REPORTS per audit cycle (default 100) — and the bound on
  /// the gap query itself. A systematically-uncovered perspective can surface thousands of gaps
  /// in one cycle; an unbounded report loop flooded a live consumer's dispatcher at startup and
  /// crashlooped the pod. The remainder re-audits next cycle as repairs shrink it.
  /// </summary>
  public int MaxCoverageGapReportsPerAudit { get; set; } = 100;

  /// <summary>
  /// Phase L: the most streams one query of the coverage walk visits (default 500, at least 1; host start fails otherwise).
  /// The audit walks the store up to <see cref="MaxCoverageGapReportsPerAudit"/> in queries of at most this many streams
  /// each, the next starting after the last stream the previous one visited (#3087). One unbounded query read every
  /// stream of a store with no gap, its events and a work-item probe per event, which at production volume was a hundred
  /// passes over the event table in one statement. Smaller pages make each statement cheaper and the audit run more of
  /// them. <see cref="MaxCoverageWalkEventsPerQuery"/> bounds the same query, and whichever fills first ends it: at the
  /// default, streams of four events or more end it on its events (#3382). At 50 streams, a query over streams of nine
  /// events read 450 of the 2000 events it may, and a walk took four times the queries.
  /// </summary>
  /// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerGapEligibilityTests.cs:TheGapQuery_AsksPagesOfTheConfiguredStreamsAsync</tests>
  public int MaxCoverageWalkStreamsPerQuery { get; set; } = DEFAULT_COVERAGE_WALK_STREAMS_PER_QUERY;

  /// <summary>
  /// Phase L (#3349): the events one query of the coverage walk reads (default 2000, at least 1; host start fails
  /// otherwise), beside the streams <see cref="MaxCoverageWalkStreamsPerQuery"/> lets it visit. A query that reaches it
  /// inside a stream ends there, and the next goes on after the last event read, so a stream of any size is read in
  /// pieces and judged once, over all its events. Bounded by streams alone, one page read a stream of 114,016 events in one
  /// 28-second statement. A smaller bound makes each statement shorter and the walk run more of them.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ACoverageWalkLimitBelowItsFloor_FailsNamingTheKeyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageWalkBoundedWorkTests.cs:AStreamOfManyEphemeralEvents_IsReadInBoundedStatements_AndTheGapAfterItIsFoundAsync</tests>
  public int MaxCoverageWalkEventsPerQuery { get; set; } = DEFAULT_COVERAGE_WALK_EVENTS_PER_QUERY;

  /// <summary>
  /// Phase L (#3349): the queries of the coverage walk this service runs at once, across all its instances (default 1, at
  /// least 1; host start fails otherwise). The audit and every bulk catch-up walk the store, on any instance; past this
  /// many, a walk waits <see cref="CoverageWalkTurnWait"/> and asks again, holding no connection while it waits. Set it
  /// below the server connections a transaction pooler gives the service, so a walk can never take the last one.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ACoverageWalkLimitBelowItsFloor_FailsNamingTheKeyAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageWalkBoundedWorkTests.cs:CatchUpsOfSeveralPerspectives_OnSeveralInstances_WaitForTheServicesOneWalk_HoldingNoConnectionAsync</tests>
  public int MaxConcurrentCoverageWalks { get; set; } = DEFAULT_CONCURRENT_COVERAGE_WALKS;

  /// <summary>
  /// Phase L (#3349): the queries a coverage walk runs before it rests for <see cref="CoverageWalkTurnWait"/> (default 50,
  /// at least 1; host start fails otherwise), so another walk of the service that waits for its turn gets one long before
  /// this one has read the whole store. Each turn costs the rest and a new admission as heavy work, which a busy server
  /// makes wait: a turn of 20 queries was a fraction of a second of reading, and most of a long walk went between them
  /// (#3382).
  /// </summary>
  /// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs:AWalk_RestsAfterItsTurn_HoldingNoLeaseAsync</tests>
  public int CoverageWalkQueriesPerTurn { get; set; } = DEFAULT_COVERAGE_WALK_QUERIES_PER_TURN;

  /// <summary>
  /// Phase L (#3349): how long, on average, a coverage walk rests after its turn, and how long one refused a turn waits
  /// before it asks again (default 250 milliseconds, more than zero; host start fails otherwise). Each wait is drawn from
  /// half to one and a half times this, so walks that wait together part.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageWalkTests.cs:ARefusedWalk_WaitsHoldingNoLease_AndAsksTheSamePageAgainAsync</tests>
  public TimeSpan CoverageWalkTurnWait { get; set; } = DefaultCoverageWalkTurnWait;

  /// <summary>
  /// Phase L (#3382): how long one audit walks the store for coverage gaps (default 5 minutes, more than zero; host start
  /// fails otherwise). When it is spent, the audit reports what the walk found and ends, and the next audit goes on from
  /// the position the walk stopped at, so a lap of a large store is spread over several audits. A page is always read
  /// before the budget is checked, so every audit moves the walk on. A healthy service has few gaps to fill
  /// <see cref="MaxCoverageGapReportsPerAudit"/>, so without a budget each audit walked the whole store, and on a store of
  /// 1.8 million streams it held the maintenance lane's heavy slot for hours. The default is half of the 10 minutes another
  /// heavy borrower waits for that slot before it gives up. A bulk catch-up is not bound by it: a catch-up keeps no
  /// position, so one cut short would start over and might never reach the end of the store.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lap-of-a-large-store-takes-several-audits</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ACoverageWalkLimitBelowItsFloor_FailsNamingTheKeyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.CoverageBudget.cs</tests>
  public TimeSpan CoverageWalkBudgetPerAudit { get; set; } = DefaultCoverageWalkBudgetPerAudit;

  /// <summary>
  /// Phase L (#3496): how long after one full pass over the event store began the next is due (default 24 hours, more than
  /// zero; host start fails otherwise). An audit reads the events since the last one, and a part of the store in
  /// proportion to this period: with an audit an hour and a day, one twenty-fourth of it. The pass finds a gap opened by a
  /// change no audit could see. A store too large for the period, within <see cref="CoverageWalkBudgetPerAudit"/> an audit,
  /// takes longer, and the audit says so in the log and in a health fact. Why a day: <c>ai-docs/quiet-when-idle.md</c>.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-full-coverage-pass</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ACoverageWalkLimitBelowItsFloor_FailsNamingTheKeyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageVerifierTests.cs:AFullPass_ReadsTheShareOfTheStoreThePeriodAsksForAsync</tests>
  public TimeSpan CoverageFullPassPeriod { get; set; } = DefaultCoverageFullPassPeriod;

  internal static readonly TimeSpan DefaultCoverageFullPassPeriod = TimeSpan.FromHours(24);
  internal static readonly TimeSpan DefaultCoverageWalkBudgetPerAudit = TimeSpan.FromMinutes(5);
  internal const int DEFAULT_COVERAGE_WALK_STREAMS_PER_QUERY = 500;
  internal const int DEFAULT_COVERAGE_WALK_EVENTS_PER_QUERY = 2000;
  internal const int DEFAULT_CONCURRENT_COVERAGE_WALKS = 1;
  internal const int DEFAULT_COVERAGE_WALK_QUERIES_PER_TURN = 50;
  internal static readonly TimeSpan DefaultCoverageWalkTurnWait = TimeSpan.FromMilliseconds(250);

  /// <summary>
  /// Phase L (#3294): a perspective whose coverage gaps in the current lap of the walk pass this many (default 50) is
  /// repaired by one bulk catch-up instead of <see cref="MaxAutoRebuildsPerAudit"/> streams an audit. The catch-up is one
  /// operation of the rebuild queue (<see cref="Perspectives.RebuildMode.CoverageCatchUp"/>): it walks the store for the
  /// perspective's gap streams and rebuilds them in batches of <see cref="CoverageCatchUpBatchStreams"/>, each batch
  /// admitted as heavy work. Only gaps a rebuild could still repair count: a state-based stream or a gap an earlier rebuild
  /// left unchanged does not. Applies at <see cref="IntegrityRepairMode.AutoRepairCapped"/> only; 0 or negative turns the
  /// bulk path off, so every gap takes the per-stream path. At the default an audit repaired 5 gaps an hour, about 120 a
  /// day, so a backlog of hundreds of thousands would have taken years.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerCoverageBacklogTests.cs:AStoreWithFarMoreGapsThanTheBudget_IsFullyRepaired_WithinABoundedNumberOfAuditsAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/IntegrityAuditWorkerCoverageBacklogTests.cs:ASmallGapCount_StillTakesThePerStreamPathAsync</tests>
  public int CoverageCatchUpThreshold { get; set; } = 50;

  /// <summary>
  /// Phase L (#3294): the coverage gaps one batch of a bulk catch-up reads from the walk (default 500, at least 1; host
  /// start fails otherwise), and so the most streams one of its rebuilds names: the rebuild command's own size guidance
  /// (<see cref="Commands.System.RebuildPerspectiveCommand.DEFAULT_STREAMS_PER_COMMAND"/>). Each batch is one heavy-work
  /// admission, so a busy server defers the rest to a later catch-up instead of starving live work.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-large-backlog-is-caught-up-in-bulk</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ACoverageCatchUpBatchBelowOneStream_FailsNamingTheKeyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveCoverageCatchUpTests.cs:ACatchUp_RebuildsThePerspectivesGapStreams_InBatchesOfTheConfiguredSize_UntilTheWalkEndsAsync</tests>
  public int CoverageCatchUpBatchStreams { get; set; } = Commands.System.RebuildPerspectiveCommand.DEFAULT_STREAMS_PER_COMMAND;

  /// <summary>
  /// Hard cap on divergence REPORTS published per manifest comparison (default 100). The sibling
  /// of <see cref="MaxCoverageGapReportsPerAudit"/>, and it exists for the identical reason: each
  /// report is a durable outbox write, so an unbounded per-stream loop is thousands of sequential
  /// database round-trips inside one message handler. That starved the host's HTTP pipeline until
  /// the always-healthy liveness endpoint stopped answering, and the fleet entered a restart loop
  /// — audit, starve, get killed, restart, audit again.
  /// <para>
  /// A manifest carries up to <see cref="MaxDigestsPerManifest"/> buckets, so the cap must sit
  /// below it to bound the fan-out. Suppressed divergences are not lost: the ledger keeps them
  /// unhealed, and the next comparison re-offers whatever is still divergent, so a persistent
  /// problem still converges — it just stops trying to name every stream in one breath.
  /// </para>
  /// </summary>
  public int MaxDivergenceReportsPerManifest { get; set; } = 100;


  /// <summary>
  /// Hard cap on confirmed-gap REPORTS published per received checkpoint (default 100). The third
  /// member of the same family as <see cref="MaxCoverageGapReportsPerAudit"/> and
  /// <see cref="MaxDivergenceReportsPerManifest"/>: <see cref="MaxAutoRepairRequestsPerCheckpoint"/>
  /// already bounded the repairs in that loop, but the report published alongside them ran free.
  /// Pending gaps are keyed by (tenant, event type), so their number grows with the deployment, not
  /// with any batch size — and each report is a durable outbox write on the same thread that owes
  /// the liveness probe an answer.
  /// <para>
  /// Suppressed gaps are not lost: an unhealed deficit is re-detected on the next checkpoint, so
  /// the condition keeps surfacing until it is actually repaired.
  /// </para>
  /// </summary>
  public int MaxGapReportsPerCheckpoint { get; set; } = 100;

  /// <summary>
  /// The fallback cadence of the opt-in checks (default 7, weekly at the daily audit default): on every Nth audit cycle
  /// the worker runs each enabled check, <see cref="FullHistoryCompare"/> and <see cref="SealRecheck"/>, whose schedule is
  /// not registered on the temporal engine. Once a check's schedule is registered, the counter stands down for that check.
  /// 0 or negative disables the fallback. With both checks off (the default since #2353) the counter runs nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public int FullSweepEveryNthAudit { get; set; } = 7;

  /// <summary>
  /// Alias for one release (#2353): the old cron of the full sweep, which ran both the full-history compare and the seal
  /// re-check. Setting it sets <see cref="FullHistoryCompareOptions.Schedule"/> and <see cref="SealRecheckOptions.Schedule"/>;
  /// reading it reads the former. A key under <c>FullHistoryCompare</c> or <c>SealRecheck</c> wins over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  public string? FullSweepCron {
    get => FullHistoryCompare.Schedule;
    set {
      FullHistoryCompare.Schedule = value;
      SealRecheck.Schedule = value;
    }
  }

  /// <summary>
  /// Alias for one release (#2353) of <see cref="SealRecheckOptions.MaxEpochsPerRun"/>; a key under <c>SealRecheck</c>
  /// wins over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  public int MaxEpochVerificationsPerSweep {
    get => SealRecheck.MaxEpochsPerRun;
    set => SealRecheck.MaxEpochsPerRun = value;
  }

  /// <summary>
  /// A1c: storm cap on the DRILL-DOWN — how many mismatched types one type-level manifest may
  /// escalate to stream-level manifest requests (default 10). Remaining mismatches re-audit next
  /// cycle; a healthy system drills down for zero.
  /// </summary>
  public int MaxDrillDownTypesPerAudit { get; set; } = 10;

  /// <summary>
  /// Minutes an UNCHANGED divergence stays silent after being reported (default 60). The same
  /// unhealed bucket re-detected on every audit cycle is cadence, not news — without this
  /// cooldown a persistent divergence floods the outbox with an
  /// <see cref="IntegrityDivergenceDetected"/> per bucket per cycle (observed live: tens of
  /// thousands of rows in hours, saturating a shared database server). A changed signature
  /// (either side's digest moved) always reports immediately.
  /// </summary>
  public int DivergenceReportCooldownMinutes { get; set; } = 60;

  /// <summary>
  /// Base seconds between repair requests for one divergent bucket (default 300); each further
  /// attempt doubles the wait. An origin that stays silent — down, or unable to help — is asked
  /// less and less often instead of hammered on every audit cycle.
  /// </summary>
  public int RepairRequestBackoffSeconds { get; set; } = 300;

  /// <summary>
  /// Repair attempts per divergent bucket before the requester stops asking (default 8). Past the cap the bucket is
  /// no longer requested at all and counts in <c>repair_exhausted_buckets</c>: it needs operator eyes, not a request
  /// loop (#2029). The divergence still re-reports at the cooldown cadence. A change repair can act on resets the
  /// budget: this store's digest of the bucket moved, or its deficit grew (#2030). New events on the origin's side
  /// alone do not.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
  public int MaxRepairAttemptsPerBucket { get; set; } = 8;

  /// <summary>
  /// #2742: minutes after repair gives up on a ledger row (marked unhealable or exhausted, or at
  /// <see cref="MaxRepairAttemptsPerBucket"/>) before the idle ledger re-check gives it a fresh repair ladder, so the
  /// origin is asked again (default 60). Each re-arm the row has already had doubles the wait, up to
  /// <see cref="GivenUpRearmMaxMinutes"/>, so a row that keeps giving up is asked less and less often instead of
  /// bouncing between asking and giving up. A row still being repaired is never re-armed. Must be at least 1; host start
  /// fails otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckTick_ClaimsReArmRowsRepairGaveUpOn_OnTheConfiguredBackOffAsync</tests>
  public int GivenUpRearmAfterMinutes { get; set; } = 60;

  /// <summary>
  /// #2742: the longest wait, in minutes, between repair giving up on a ledger row and the idle ledger re-check
  /// re-arming it, however often it was re-armed before (default 1440, one day). A gap that stays unrepairable is
  /// asked for at most this often, and one that becomes repairable (a release fixed the reason, or the origin can now
  /// answer) is asked for within this long. Must be at least <see cref="GivenUpRearmAfterMinutes"/>; host start fails
  /// otherwise.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-repair-given-up-on-is-asked-again-on-a-back-off</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/LedgerRecheckWorkerTests.cs:RecheckTick_ClaimsReArmRowsRepairGaveUpOn_OnTheConfiguredBackOffAsync</tests>
  public int GivenUpRearmMaxMinutes { get; set; } = 1440;

  /// <summary>
  /// How long a requested bucket waits for its answer before it may be asked for again, in minutes (default 180).
  /// A request is answered by a redelivery bundle; the bucket is not requested while the answer is on the way, and a
  /// bundle that lands for it stops the asking until the next comparison decides (#2029). The answer can wait in the
  /// origin's integrity queue (up to <c>Whizbang:Housekeeping:MaxDeferral</c>, one hour by default, before a forced
  /// pass) and then in this service's inbox, so the default covers that with room to spare, and stays well inside the
  /// daily audit so a request that was lost is asked for again the same day. Must be at least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#repair-waits-for-its-answer</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:RepairAnswerTimeout_DefaultsToThreeHoursAsync</tests>
  public int RepairAnswerTimeoutMinutes { get; set; } = 180;

  /// <summary>
  /// Run the paced repair drain (default true): a continuous worker that dispatches repair
  /// requests from the durable ledger at a steady rate instead of bursting a whole budget at
  /// each audit tick. Discovery (audits, checkpoints) records deficits; the drain sends.
  /// Requires a drain-capable coordinator; inert otherwise.
  /// </summary>
  /// <docs>proposals/paced-repair-drain</docs>
  public bool RepairDrainEnabled { get; set; } = true;

  /// <summary>
  /// The longest wait, in seconds, of an integrity poller that keeps finding nothing (default 60, #2346): the paced repair
  /// drain and the subscription backfill double their one-second wait on each idle tick up to this ceiling, and return to
  /// one second on the first tick that finds work. A new deficit or backfill therefore waits at most this long to start.
  /// 1 or less keeps the one-second tick, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-pollers-back-off</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/RepairDrainWorkerTests.cs:ExecuteAsync_AnIdleLedger_WaitsLongerUpToTheCeiling_AndAClaimReturnsItToOneSecondAsync</tests>
  public int IdlePollCeilingSeconds { get; set; } = 60;

  /// <summary>
  /// Steady-state repair dispatch rate in ledger rows per second (default 5). The drain's token
  /// bucket refills at this rate (burst cap 2×), so request traffic is spread over the whole
  /// interval instead of leaving in one audit-tick burst that saturates the broker.
  /// </summary>
  /// <docs>proposals/paced-repair-drain</docs>
  public double RepairDrainRatePerSecond { get; set; } = 5;

  /// <summary>
  /// Maximum ledger rows claimed in one drain pass (default 50) — bounds a single pass's claim
  /// round trip and the burst a freshly-filled token bucket can emit.
  /// </summary>
  /// <docs>proposals/paced-repair-drain</docs>
  public int RepairDrainBatchSize { get; set; } = 50;

  /// <summary>
  /// The most repair-ledger buckets that may await an answer at once (default 500); 0 turns the cap off. While this many
  /// requested buckets have their answer on the way, the paced repair drain claims no new row, and it resumes as answers
  /// land or time out (#2184).
  /// </summary>
  /// <remarks>
  /// <para>
  /// An answer can land up to <see cref="RepairAnswerTimeoutMinutes"/> after its request, so the request rate alone
  /// does not bound the load answers put on this service's store: at the default 5 rows a second, three hours of
  /// requests is 54,000 buckets whose answers could arrive together. The cap bounds that to its own size. At the
  /// default rate, 500 answers is 100 seconds of requests: while answers land within that, the cap is never reached and
  /// the drain runs at <see cref="RepairDrainRatePerSecond"/>; when they lag, the drain is paced to the rate they land at.
  /// A drain holding at the cap is logged once as a warning when the hold starts and once when it ends, and counted
  /// (<c>whizbang.stream_integrity.repair_drain_holds</c>); <c>repair_answer_pending_buckets</c> shows the count.
  /// </para>
  /// <para>
  /// The count covers every origin, because every answer lands in this service's store. Must not be negative; host
  /// start fails otherwise.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#outstanding-repair-answers-are-capped</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/RepairDrainWorkerTests.cs:DrainTick_AtTheOutstandingAnswerCap_ClaimsNothing_AndSaysSoOnceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:Validate_ANegativeOutstandingAnswerCap_FailsNamingTheKeyAsync</tests>
  public int MaxOutstandingRepairAnswers { get; set; } = 500;

  /// <summary>
  /// How long, in days, the origin that reported a repair-ledger row for a type no service owns may be silent before the
  /// integrity audit forgets the row (default 7, #2185).
  /// </summary>
  /// <remarks>
  /// <para>
  /// A type no service owns (no claim in the ownership map, and outside this service's own owned domains) is compared
  /// against the origin that reports it, so while that origin reports, its next comparison heals or refreshes the row.
  /// Once it stops, nothing compares the row again and no owner exists to repair it, so the row would hold
  /// <c>whizbang.stream_integrity.unhealed_buckets</c> up for good. The audit forgets it once the origin's last report of
  /// that type (the latest report across the (origin, type) pair's rows) is older than this. The origin's checkpoints do
  /// not count: an origin that checkpoints the types it owns says nothing about one it never answers for (#2703). A week outlasts a weekend outage or
  /// a paused deployment; an origin that comes back after it simply has its divergence found again by the next audit.
  /// </para>
  /// <para>
  /// Rows recorded under an origin that does not own the type are forgotten at once, whatever this says. Must be at least
  /// 1; host start fails otherwise.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#a-type-no-service-owns</docs>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/IntegrityAuditWorkerBranchCoverageTests.cs:RunAuditOnce_UnownedTypeRowsOfAnOriginSilentPastTheThreshold_AreForgottenAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:UnownedTypeOriginSilence_DefaultsToSevenDaysAsync</tests>
  public int UnownedTypeOriginSilenceDays { get; set; } = 7;

  /// <summary>
  /// How often the maintainer's integrity delivery drain runs, in seconds (default 15). Integrity deliveries (received
  /// checkpoints, manifest requests and chunks, redelivery requests, bundle reconciles) are recorded where they arrive
  /// and handled by the instance holding the maintainer duty on this cadence, under the housekeeping idle gate (#2001).
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int IntegrityDeliveryIntervalSeconds { get; set; } = 15;

  /// <summary>Integrity deliveries leased per round trip of the drain (default 50).</summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int IntegrityDeliveryBatchSize { get; set; } = 50;

  /// <summary>
  /// The most integrity deliveries one drain pass handles (default 500), so a pass admitted by the idle gate (or
  /// forced through after <c>Whizbang:Housekeeping:MaxDeferral</c>) is bounded; the rest waits for the next pass.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int MaxIntegrityDeliveriesPerPass { get; set; } = 500;

  /// <summary>
  /// How long a leased integrity delivery stays invisible to another drain, in seconds (default 300). It covers a
  /// maintainer-duty failover that briefly overlaps two drains; a delivery not completed or failed by then is due again.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int IntegrityDeliveryLeaseSeconds { get; set; } = 300;

  /// <summary>
  /// Attempts an integrity delivery gets before it is dropped with a warning naming its type and error (default 5).
  /// Control-plane traffic is dropped at its bound rather than dead-lettered: the next checkpoint, audit or repair
  /// cycle asks again.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int MaxIntegrityDeliveryAttempts { get; set; } = 5;

  /// <summary>
  /// The wait before retrying a failed integrity delivery, in seconds (default 30), doubled on each further attempt and
  /// capped at one hour.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-work-runs-on-the-maintainer</docs>
  public int IntegrityDeliveryRetryBackoffSeconds { get; set; } = 30;

  /// <summary>
  /// Alias for one release (#2353) of <see cref="SealingOptions.Enabled"/>; a key under <c>Sealing</c> wins over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  public bool EpochClosureEnabled {
    get => Sealing.Enabled;
    set => Sealing.Enabled = value;
  }

  /// <summary>
  /// Alias for one release (#2353) of <see cref="SealingOptions.MaxClosuresPerCycle"/>; a key under <c>Sealing</c> wins
  /// over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  public int MaxEpochClosuresPerMaintenanceCycle {
    get => Sealing.MaxClosuresPerCycle;
    set => Sealing.MaxClosuresPerCycle = value;
  }

  /// <summary>Sealing settled digest epochs (<c>Whizbang:StreamIntegrity:Sealing</c>, #2353). On by default.</summary>
  /// <docs>resilience/stream-integrity#sealing</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityCheckOptionsTests.cs:Sealing_IsOnByDefault_WithTheEpochWidthAndCapItHadAsync</tests>
  public SealingOptions Sealing { get; set; } = new();

  /// <summary>The sealed-history re-check (<c>Whizbang:StreamIntegrity:SealRecheck</c>, #2353). Off by default.</summary>
  /// <docs>resilience/stream-integrity#seal-re-check</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityCheckOptionsTests.cs:SealRecheck_IsOffByDefault_WithTheDocumentedLimitsAsync</tests>
  public SealRecheckOptions SealRecheck { get; set; } = new();

  /// <summary>The full-history compare (<c>Whizbang:StreamIntegrity:FullHistoryCompare</c>, #2353). Off by default.</summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityCheckOptionsTests.cs:FullHistoryCompare_IsOffByDefault_OnTheNightlyScheduleAsync</tests>
  public FullHistoryCompareOptions FullHistoryCompare { get; set; } = new();

  /// <summary>The pair guard (<c>Whizbang:StreamIntegrity:PairGuard</c>, #2362).</summary>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityPairGuardTests.cs:Options_AlertAfterTwoHoursByDefaultAsync</tests>
  public IntegrityPairGuardOptions PairGuard { get; set; } = new();

  /// <summary>
  /// Filling the origin positions of received events stored without one (<c>Whizbang:StreamIntegrity:OriginPositionFill</c>,
  /// #2544). On by default.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs</tests>
  public OriginPositionFillOptions OriginPositionFill { get; set; } = new();

  /// <summary>
  /// The integrity health report in the logs (<c>Whizbang:StreamIntegrity:HealthLog</c>, #3164). On by default.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-health-report</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityHealthLogOptionsTests.cs</tests>
  public IntegrityHealthLogOptions HealthLog { get; set; } = new();

  /// <summary>
  /// Recording the positions of events archived to an object store before the archive kept them
  /// (<c>Whizbang:StreamIntegrity:ArchivedPositionIndex</c>, #2708).
  /// </summary>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ArchivedPositionIndexOptionsTests.cs</tests>
  public ArchivedPositionIndexOptions ArchivedPositionIndex { get; set; } = new();

  /// <summary>
  /// Repairing digest buckets a restore before migration 1255 counted twice
  /// (<c>Whizbang:StreamIntegrity:DoubledDigestBucketRepair</c>, #3072): the bounds of the walk that finds them and of the
  /// repair, per maintenance cycle.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs</tests>
  public DoubledDigestBucketRepairOptions DoubledDigestBucketRepair { get; set; } = new();

  /// <summary>
  /// An operator's exclusion of received events from integrity checks (<c>Whizbang:StreamIntegrity:Exclusions</c>,
  /// #2588): how the maintenance step applies queued requests and how long the audit log is kept.
  /// </summary>
  /// <docs>resilience/integrity-exclusions#configuration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/IntegrityExclusionOptionsTests.cs</tests>
  public IntegrityExclusionOptions Exclusions { get; set; } = new();

  /// <summary>
  /// Identifying a store's legacy composite children by state (<c>Whizbang:StreamIntegrity:LegacyCompositeChildren</c>,
  /// #3184): the most rows one identification reads of each source, and the ids named per group.
  /// </summary>
  /// <docs>resilience/legacy-composite-children#configuration</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LegacyCompositeChildOptionsTests.cs</tests>
  public LegacyCompositeChildOptions LegacyCompositeChildren { get; set; } = new();

  /// <summary>
  /// Publish <see cref="IntegrityDivergenceDetected"/> / <see cref="IntegrityGapDetected"/> as
  /// durable events (default <c>false</c>).
  /// </summary>
  /// <remarks>
  /// <para>
  /// Stream integrity has two halves. REPAIR is a closed loop — a request goes to the origin, the
  /// origin answers, the divergence heals. REPORTING was an open loop: nothing in the framework
  /// consumes either report type, so every one published was a durable write that no code path
  /// ever read.
  /// </para>
  /// <para>
  /// The cost was not proportional to "some unread messages". Each report carries its own
  /// <c>ReportStreamId</c>, so it mints a NEW event stream — a stream row, an outbox row, an
  /// event-store pointer and body, and perspective work items, per sighting. With no consumer no
  /// cursor ever advances past them, so the consumption-gated reaper can never collect them
  /// either: not a backlog that drains, but unbounded permanent growth in the tables the work
  /// pump scans every poll.
  /// </para>
  /// <para>
  /// The state those reports described is what the durable ledger already holds — one row per
  /// divergent bucket, deduplicated, surviving restarts — and it is surfaced as gauges
  /// (<c>whizbang.integrity.unhealed_buckets</c> and friends) that go DOWN when things heal.
  /// A count of currently-broken things is what an operator can act on; a stream of past-tense
  /// notifications is not. Enable this only if you have a consumer that genuinely reacts.
  /// </para>
  /// </remarks>
  public bool PublishReportEvents { get; set; }

  /// <summary>
  /// Re-attribute this store's pre-origin history to the services that wrote it (default true; #2008). Runs on the
  /// maintainer under the housekeeping idle gate, and only when owned domains are registered: events of a type another
  /// service owns take that owner as origin and leave the local lane.
  /// </summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public bool ReattributionEnabled { get; set; } = true;

  /// <summary>Seconds between re-attribution passes (default 60). At least 1.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public int ReattributionIntervalSeconds { get; set; } = 60;

  /// <summary>Rows one re-attribution batch scans, by commit sequence (default 5000). At least 1.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public int ReattributionBatchSize { get; set; } = 5000;

  /// <summary>The most re-attribution batches one pass runs (default 20), so a pass admitted by the idle gate, or forced
  /// through, is bounded. At least 1.</summary>
  /// <docs>resilience/stream-integrity#re-attribution</docs>
  public int MaxReattributionBatchesPerPass { get; set; } = 20;

  /// <summary>
  /// Report <c>whizbang.stream_integrity.verified_percent</c> and <c>verified_percent_all_origins</c> (default true;
  /// #2261): each origin's verified watermark as a percentage of the latest commit sequence its checkpoints announced, and
  /// all origins weighted by what each committed. Derived from <c>sealed_through</c> and the checkpoints; a team that
  /// computes it from those itself can switch it off.
  /// </summary>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  public bool VerifiedPercentGaugeEnabled { get; set; } = true;

  /// <summary>
  /// Alias for one release (#2317) of <see cref="RepairCloseRatioGaugeEnabled"/>, the switch's name while the gauge was
  /// called <c>repair_progress_percent</c>; the new key wins over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  [Obsolete("Renamed RepairCloseRatioGaugeEnabled (#2317): the gauge is a close-to-open ratio, not progress. This alias is removed in the next release.")]
  public bool RepairProgressGaugeEnabled {
    get => RepairCloseRatioGaugeEnabled;
    set => RepairCloseRatioGaugeEnabled = value;
  }

  /// <summary>
  /// Alias for one release (#2317) of <see cref="CompletionWindowMinutes"/>; the new key wins over it.
  /// </summary>
  /// <docs>resilience/stream-integrity#configuration-aliases</docs>
  [Obsolete("Renamed CompletionWindowMinutes (#2317): the window drives both the close ratio and the backlog ETA. This alias is removed in the next release.")]
  public int RepairProgressWindowMinutes {
    get => CompletionWindowMinutes;
    set => CompletionWindowMinutes = value;
  }

  /// <summary>
  /// Report <c>whizbang.stream_integrity.repair_close_ratio_percent</c> (default true; #2261, renamed by #2317): ledger
  /// buckets closed as a percentage of buckets opened over <see cref="CompletionWindowMinutes"/>, per service. A
  /// direction signal: above 100 the backlog shrinks, below 100 it grows. How much is left, and when it will be done,
  /// are <c>ledger_open_buckets</c> and <c>backlog_eta_seconds</c>. Derived from <c>ledger_buckets_opened</c> and
  /// <c>ledger_buckets_closed</c>; a team that computes it from those itself can switch it off. Declared after its alias
  /// so the new key, bound last, wins when both are set.
  /// </summary>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepairCloseRatioOptionsTests.cs</tests>
  public bool RepairCloseRatioGaugeEnabled { get; set; } = true;

  /// <summary>
  /// Report <c>whizbang.stream_integrity.backlog_eta_seconds</c> (default true; #2261): the repairable open buckets
  /// divided by the net close rate over <see cref="CompletionWindowMinutes"/>, and no measurement while the backlog
  /// is flat or growing. Derived from <c>ledger_open_buckets</c> and the opened and closed counters; a team that computes
  /// it from those itself can switch it off.
  /// </summary>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  public bool BacklogEtaGaugeEnabled { get; set; } = true;

  /// <summary>
  /// The rolling window <c>repair_close_ratio_percent</c> and <c>backlog_eta_seconds</c> are computed over, in minutes
  /// (default 60; #2261, renamed by #2317). At least 1. Declared after its alias so the new key wins when both are set.
  /// </summary>
  /// <docs>resilience/stream-integrity#derived-completion-meters</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepairCloseRatioOptionsTests.cs</tests>
  public int CompletionWindowMinutes { get; set; } = 60;

  /// <summary>
  /// How far back, from a repaired event's origin time, this service can prove whether it handled the event
  /// (<c>Whizbang:StreamIntegrity:RepairReceptorLookback</c>, a duration; default seven days). It is also how long the
  /// handled ledger keeps its records (#2273).
  /// </summary>
  /// <remarks>
  /// <para>
  /// A repaired event runs a receptor only when the receptor is declared <see cref="RunOnRepairAttribute"/>, the event's
  /// origin time is inside this lookback, and the handled ledger shows this service never handled it. Anything else is
  /// stored and projected state only. The lookback in effect is clamped to the time the ledger starts covering, so a
  /// lookback raised past what the ledger holds cannot make an incomplete window look complete: it grows into the new
  /// value as the ledger fills.
  /// </para>
  /// <para>
  /// Zero turns receptors on repair off: every repaired event is state only. Must not be negative; host start fails
  /// otherwise.
  /// </para>
  /// </remarks>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:RepairReceptorLookback_DefaultsToSevenDays_AndBindsFromConfigurationAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamIntegrityOptionsValidatorTests.cs:RepairReceptorLookback_Negative_IsRejectedByNameAsync</tests>
  public TimeSpan RepairReceptorLookback { get; set; } = TimeSpan.FromDays(7);
}
