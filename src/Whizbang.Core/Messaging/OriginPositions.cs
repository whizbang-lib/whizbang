// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;

namespace Whizbang.Core.Messaging;

/// <summary>
/// #2544: asks an origin for the commit sequences of events this service received from it without one. An origin's
/// outbox can publish an event before its commit-order stamper reaches it, and the receiver then stores the event with
/// no origin position: it sits in no audit window, so the windows it belongs to stay undecided and the seal for the
/// origin cannot advance. Only the origin knows the position. Sent DIRECTED at the origin (envelope Target) on the
/// address its checkpoint announced; the origin answers with <see cref="OriginPositionsAnswer"/> on <see cref="Topic"/>.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
/// <remarks>
/// Not in the control class (no <c>SystemControlTag</c>): each request names different events, so a later one must never
/// supersede an earlier one still in flight, as a paced backfill's window answer is not superseded either.
/// </remarks>
[PinnedId("12b2fde7-d290-4f8a-9e0a-c41133a047c9")]
public sealed record RequestOriginPositions : ICommand, IControlPlaneMessage {
  /// <summary>The asking service's logical name: the answer's Target.</summary>
  public required string RequesterService { get; init; }

  /// <summary>Wire topic the answer publishes to: the asker's own integrity address.</summary>
  public required string Topic { get; init; }

  /// <summary>The events whose position the asker lacks, all received from the addressed origin.</summary>
  public required IReadOnlyList<Guid> EventIds { get; init; }

  /// <summary>This request's id, echoed on its answer so a log line ties the two.</summary>
  public Guid? RequestId { get; init; }

  /// <summary>
  /// #2868: the asker's own rendering of the asked events' types, assembly version included, as its build renders them.
  /// Before #2266 a composite child's id hashed that rendering, so an origin on another build of the contract assembly
  /// recomputes the asker's id for a child with it. Null from an asker that predates the field or has no catalog; an
  /// origin that predates it ignores it.
  /// </summary>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  public IReadOnlyList<string>? TypeRenderings { get; init; }

  /// <summary>
  /// #2962: for each composite prefix (the first 80 bits) of an asked event the origin already answered unknown, every event
  /// the asker holds from that origin under the prefix, with the version-free type it stores each under. A composite's
  /// children keep its prefix, so this is the asker's whole set of the composite's children of the types it keeps. An
  /// origin places them only when its own copies of those types correspond exactly, by count and by type in ordinal order,
  /// and then by rank: a child the asker derived another id for before #2266 is placed at the origin's copy of it, even
  /// where the two sides numbered the children differently. A prefix holding more than the asker's bound is left out, and
  /// its children stay unknown. Null from an asker that predates the field (the origin answers as before); an origin that
  /// predates it ignores it.
  /// </summary>
  /// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
  public IReadOnlyList<HeldEvent>? HeldUnderAskedPrefixes { get; init; }

  /// <summary>
  /// #3345: for an ask about a sealed epoch's surplus, where the asker holds each asked event: its stream and its position
  /// at the origin. The origin keeps nothing of an event a whole-stream purge removed before purges kept positions, so it can
  /// tell that a purge covered the event only from these. Null for every other ask and from an asker that predates the field
  /// (the origin answers as before); an origin that predates it ignores it.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  public IReadOnlyList<HeldPosition>? HeldPositions { get; init; }
}

/// <summary>#3345: where the asker holds a positioned event it asks about (<see cref="RequestOriginPositions.HeldPositions"/>).</summary>
/// <param name="EventId">The event.</param>
/// <param name="StreamId">Its stream.</param>
/// <param name="CommitSequence">Its commit sequence at the origin, as the origin sent it.</param>
/// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
public sealed record HeldPosition(Guid EventId, Guid StreamId, long CommitSequence);

/// <summary>#2962: an event the asker holds under an asked composite prefix (<see cref="RequestOriginPositions.HeldUnderAskedPrefixes"/>).</summary>
/// <param name="EventId">The asker's id for it.</param>
/// <param name="EventType">The type it is stored under, version-free (<c>Namespace.Type, Assembly</c>).</param>
/// <docs>resilience/stream-integrity#composite-children-derived-before-2266</docs>
public sealed record HeldEvent(Guid EventId, string EventType);

/// <summary>One event's position at its origin (#2544).</summary>
/// <param name="EventId">The event.</param>
/// <param name="CommitSequence">Its commit sequence in the origin's store, always positive.</param>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
public sealed record OriginPosition(Guid EventId, long CommitSequence) {
  /// <summary>
  /// #2588: the tenant scope the origin stores the event under, or null for an unscoped event. Sent with
  /// <see cref="EventType"/> and <see cref="StreamId"/> (all three, or none from an older origin): the bucket the origin
  /// counts the event in, which an asker that excluded the event removes it from.
  /// </summary>
  /// <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
  public string? TenantScope { get; init; }

  /// <summary>#2588: the stored type name the origin counts the event under; null from an older origin.</summary>
  /// <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
  public string? EventType { get; init; }

  /// <summary>#2588: the stream the origin stores the event in; null from an older origin.</summary>
  /// <docs>resilience/integrity-exclusions#where-the-origin-holds-it</docs>
  public Guid? StreamId { get; init; }

  /// <summary>
  /// #2994: the version the origin appended the event at in its stream, for an event it wrote and still holds. The asker
  /// stores it as the event's origin stream version where it holds none, so received history from before events carried
  /// their version is ordered by it. Null from an older origin, and for an event the origin keeps only as a position.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public long? StreamVersion { get; init; }

  /// <summary>
  /// #2865: for a superseding event, the place the origin counts its key at in its own lane (its first copy's place, or
  /// the place a cut carried it at). An asker whose copy counts the key at another place moves it there. Null for any
  /// other event, and from an origin that predates the field.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
  public long? SlotPlace { get; init; }

  /// <summary>
  /// #2991: for a composite child the origin placed by exact correspondence with one of its own copies (an asked id it never
  /// wrote, derived before #2266), the copy's own id: the id the origin folds at this position. The asker records it and
  /// folds the child under it, so its window folds equal the origin's. Null for an event the origin holds under the asked
  /// id, and from an origin that predates the field; a receiver that predates it ignores it.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  public Guid? OriginEventId { get; init; }
}

/// <summary>
/// #2544: an origin's answer to <see cref="RequestOriginPositions"/>. Every asked id is in exactly one list:
/// <see cref="Positions"/> (the origin's commit sequence, from its store or its archive), <see cref="NotYetStamped"/>
/// (it holds the event but its stamper has not reached it: the asker asks again on its next lap) or
/// <see cref="Unknown"/> (it never wrote the event, or no longer holds it with a sequence: the asker stops asking).
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillE2ETests.cs</tests>
/// <remarks>Not in the control class, for the same reason as the request: every answer carries different events.</remarks>
[PinnedId("49f7cffc-8bb0-41dd-8b43-273b3dc651b2")]
public sealed record OriginPositionsAnswer : ICommand, IControlPlaneMessage {
  /// <summary>The answering origin's service id: the asker fills only events it holds from this origin.</summary>
  public required Guid OriginServiceId { get; init; }

  /// <summary>The answering origin's service name, for the asker's log.</summary>
  public string? OriginServiceName { get; init; }

  /// <summary>The request this answers, from <see cref="RequestOriginPositions.RequestId"/>.</summary>
  public Guid? RequestId { get; init; }

  /// <summary>The asked events the origin has a position for.</summary>
  public IReadOnlyList<OriginPosition> Positions { get; init; } = [];

  /// <summary>The asked events the origin holds but has not stamped yet.</summary>
  public IReadOnlyList<Guid> NotYetStamped { get; init; } = [];

  /// <summary>The asked events the origin cannot place: never written there, or gone without a sequence.</summary>
  public IReadOnlyList<Guid> Unknown { get; init; } = [];

  /// <summary>
  /// #3345: of the <see cref="Unknown"/> events, those the origin proves from its own records that it removed on purpose: a
  /// purge of their whole stream covered them, and it no longer counts them. Each stays in <see cref="Unknown"/> too, so an
  /// asker that predates the field reads the answer as before. Null when the origin proved none, when the ask did not say
  /// where the events are held (<see cref="RequestOriginPositions.HeldPositions"/>), and from an origin that predates the
  /// field: the asker then has no purge evidence, and the events wait for an operator.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  public IReadOnlyList<Guid>? Purged { get; init; }

  /// <summary>
  /// #2994: true from an origin whose release answers each position with the stream version it appended the event at
  /// (<see cref="OriginPosition.StreamVersion"/>). An origin of an earlier release sends none and leaves this false; the
  /// asker then asks that origin's history for its versions again later, so either service can be upgraded first.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  public bool AnswersStreamVersions { get; init; }

  /// <summary>
  /// #3087: the answering instance's integrity capability level (<see cref="Whizbang.Core.Addressing.IntegrityCapability"/>),
  /// the same value its hello and its heartbeat carry. The asker accepts the answer as evidence only for the questions that
  /// level can answer: a composite child's unknown, and a placed child's origin id, need
  /// <see cref="Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS"/>, and (#3264) the unknown of a legacy
  /// twin's sibling needs <see cref="Whizbang.Core.Addressing.IntegrityCapability.SETS_ASIDE_LEGACY_TWINS"/>; a plain position
  /// needs none. An answer from an instance that predates the field reads as
  /// <see cref="Whizbang.Core.Addressing.IntegrityCapability.NONE"/>.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-counts-only-for-the-questions-its-level-can-answer</docs>
  public int IntegrityLevel { get; init; }
}

/// <summary>
/// Filling the origin positions of received events stored without one (<c>Whizbang:StreamIntegrity:OriginPositionFill</c>,
/// #2544). On by default: the maintenance cycle asks each origin for a bounded batch of the positions this service lacks,
/// and the answers fill them.
/// </summary>
/// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs</tests>
public sealed class OriginPositionFillOptions {
  /// <summary>Ask origins for missing positions (<c>Whizbang:StreamIntegrity:OriginPositionFill:Enabled</c>, default true).</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>Events one request names (<c>...:OriginPositionFill:BatchSize</c>, default 500). At least 1.</summary>
  public int BatchSize { get; set; } = 500;

  /// <summary>Requests one maintenance cycle sends (<c>...:OriginPositionFill:MaxBatchesPerCycle</c>, default 10). At least 1.
  /// With the batch size, it bounds the held rows one cycle reads to 5,000 index entries by default. #3217: the position walk
  /// and the re-ask sources (pending exclusions, place checks, placed children) each have this budget, so a re-ask backlog
  /// never spends the walk's batches; the walk's grows to the catch-up budget while a backlog is caught up.</summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.WalkBudget.cs:Step_UnderDefaults_TheWalkAsksItsOwnBudget_WhileMorePlacedChildrenAreDueThanACycleSendsAsync</tests>
  public int MaxBatchesPerCycle { get; set; } = 10;

  /// <summary>
  /// The pause before an origin's walk starts over once it reached the end (<c>...:OriginPositionFill:LapPause</c>, default
  /// 30 minutes). An event the origin had not stamped yet is asked again on the next lap. Must be positive.
  /// </summary>
  public TimeSpan LapPause { get; set; } = TimeSpan.FromMinutes(30);

  /// <summary>
  /// How long an origin's unknown answer stands before the event is asked once more
  /// (<c>...:OriginPositionFill:UnknownRecheckAfter</c>, default 1 day, #2701). An origin can come to place an event it
  /// could not: one it archived to an object store before its archive kept positions is placed once its maintenance step
  /// indexed the object. Asking again restarts the wait, so a still-unknown event is asked once per interval. Must be
  /// positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  public TimeSpan UnknownRecheckAfter { get; set; } = TimeSpan.FromDays(1);

  /// <summary>
  /// How many times an origin answers an event unknown before the answer is acted on
  /// (<c>...:OriginPositionFill:UnknownAnswersBeforeResolution</c>, default 3, #2818). An event the origin genuinely never
  /// stored keeps its window undecided for good, so at this many answers it is resolved: excluded from integrity by rule
  /// when its stream holds the origin's copy of it, and otherwise reported for an operator's exclusion. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-never-stored-is-resolved</docs>
  public int UnknownAnswersBeforeResolution { get; set; } = 3;

  /// <summary>
  /// How many times an origin answers an event unknown before an audit may place it by digest
  /// (<c>...:OriginPositionFill:UnknownAnswersBeforePlacement</c>, default 1, #3343). When a sealed epoch lacks exactly the
  /// events held without a position, by count and 128-bit digest, that proves they belong there, and later answers, which
  /// come <see cref="UnknownRecheckAfter"/> apart, add nothing to the proof. One answer still matters: until the origin has
  /// said it cannot place an event, it may be about to position it. Excluding an event is not proven by a digest and keeps
  /// <see cref="UnknownAnswersBeforeResolution"/>. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-digest-places-a-held-event-after-one-unknown-answer</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.OneAnswer.cs:ASealHeldByEventsTheirDigestPlaces_AnsweredUnknownOnce_ReachesTheHeadWithoutASecondAnswerAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs:WindowedType_AHeldSubsetTheDifferenceNames_IsPlacedInTheEpoch_AndTheSealAdvancesAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_IsOnByDefault_WithTheDocumentedBoundsAsync</tests>
  public int UnknownAnswersBeforePlacement { get; set; } = 1;

  /// <summary>
  /// How fast the wait before asking again grows once an event has been answered unknown
  /// <see cref="UnknownAnswersBeforeResolution"/> times (<c>...:OriginPositionFill:UnknownRecheckBackoffFactor</c>,
  /// default 2, #3015). An event answered unknown n times, n at or past the bound, is asked again
  /// <see cref="UnknownRecheckAfter"/> × factor^(n − bound + 1) after it was last asked: with the defaults, two days after
  /// the third unknown answer, then four, eight, sixteen. Asks over a run of N days then number about log2(N), never one a
  /// day, yet an origin that comes to know the event (a newer build, an archive it finished indexing) is still asked in
  /// time. The answer that reaches the bound escalates the event to an operator, once. Greater than 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
  public double UnknownRecheckBackoffFactor { get; set; } = 2.0;

  /// <summary>
  /// The backlog of one origin at which a cycle catches up (<c>...:OriginPositionFill:CatchUpBacklog</c>, default 10,000,
  /// #2817): when any origin still holds at least this many received events without a position, the cycle sends up to
  /// <see cref="CatchUpMaxBatchesPerCycle"/> requests instead of <see cref="MaxBatchesPerCycle"/>. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#catching-up-a-large-backlog</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_AnOriginsBacklogAtTheCatchUpMark_TakesTheCatchUpBudget_AndNeverLessThanTheBaseAsync</tests>
  public long CatchUpBacklog { get; set; } = 10_000;

  /// <summary>
  /// The most requests one catching-up cycle sends (<c>...:OriginPositionFill:CatchUpMaxBatchesPerCycle</c>, default 400,
  /// #2817, #2862). A catching-up cycle sends what drains the whole backlog within <see cref="CatchUpTarget"/>, at most this
  /// many. Each request is still <see cref="BatchSize"/> events, so each answer's fill stays as small as a normal one; only
  /// the number per cycle grows. Never fewer than <see cref="MaxBatchesPerCycle"/>; set it to that value to turn catching up
  /// off. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#catching-up-a-large-backlog</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_AnOriginsBacklogAtTheCatchUpMark_TakesTheCatchUpBudget_AndNeverLessThanTheBaseAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Step_ACatchingUpCycle_SendsWhatDrainsTheBacklogWithinTheTarget_BetweenTheBaseAndTheCapAsync</tests>
  public int CatchUpMaxBatchesPerCycle { get; set; } = 400;

  /// <summary>
  /// The time a catching-up backlog is sized to drain in (<c>...:OriginPositionFill:CatchUpTarget</c>, default 2 hours,
  /// #2862). A catching-up cycle sends the requests that ask about the whole backlog, every origin's, within this many
  /// maintenance intervals, between <see cref="MaxBatchesPerCycle"/> and <see cref="CatchUpMaxBatchesPerCycle"/>. The
  /// origin answers each request in milliseconds; the answers are filled on the idle-gated integrity drain, so the hot path
  /// is not slowed. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#catching-up-a-large-backlog</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Step_ACatchingUpCycle_SendsWhatDrainsTheBacklogWithinTheTarget_BetweenTheBaseAndTheCapAsync</tests>
  public TimeSpan CatchUpTarget { get; set; } = TimeSpan.FromHours(2);

  /// <summary>
  /// The perspective rewinds that may wait before a catching-up cycle keeps to the base budget
  /// (<c>...:OriginPositionFill:CatchUpMaxPendingRewinds</c>, default 1,000, #3008). A fill that reorders a stream flags a
  /// full-replay rewind for every perspective on it, and those rewinds land on the perspective drain, which is not
  /// throttled against the fill: at the catch-up pace a large unpositioned history flagged tens of thousands of them in a
  /// few hours, and the drain fell behind. While at least this many cursors wait for their rewind, a cycle sends
  /// <see cref="MaxBatchesPerCycle"/> requests instead of the catch-up budget, and catches up again once the drain has
  /// worked them down. Read only by a catching-up cycle, as one bounded read of the flagged cursors' index. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#catching-up-a-large-backlog</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.cs:Step_ACatchingUpCycle_KeepsToTheBaseBudget_WhileTheRewindsItCausedWaitAsync</tests>
  public int CatchUpMaxPendingRewinds { get; set; } = 1_000;

  /// <summary>
  /// The most held rows one request's batch reads (<c>...:OriginPositionFill:MaxRowsReadPerBatch</c>, default 2,000, #2862).
  /// A batch asks only about events an integrity digest counts and not answered unknown within
  /// <see cref="UnknownRecheckAfter"/>; it reads past the other rows, up to this many, so they never spend a request. Never
  /// fewer than <see cref="BatchSize"/>. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EligibleOnly.cs:Ask_ReadsPastRowsItDoesNotAsk_UpToItsReadBound_SoABatchIsNotSpentOnThemAsync</tests>
  public int MaxRowsReadPerBatch { get; set; } = 2_000;

  /// <summary>
  /// Place by verification the events an origin purged before it kept per-event positions
  /// (<c>...:OriginPositionFill:PlaceVerified</c>, default true, #2979). Such an event is answered unknown forever while
  /// the origin's carried digest still counts it. It is placed in an epoch only when its stream's held events fold exactly
  /// to the origin's stream bucket, its positioned neighbours by stream version sit in that one epoch, and the epoch's fold
  /// with it placed equals the origin's digest of the epoch, asked in a single-epoch answer. An epoch that does not verify
  /// stays unsettled and reported. Off leaves such events waiting for an operator, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public bool PlaceVerified { get; set; } = true;

  /// <summary>
  /// The most proof and verification asks one maintenance cycle sends for verified placement
  /// (<c>...:OriginPositionFill:MaxPlacementAsksPerCycle</c>, default 10, #2979). At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-purged-before-its-position-was-kept-is-placed-by-verification</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BoundsBelowTheirFloor_FailNamingTheKeyAsync</tests>
  public int MaxPlacementAsksPerCycle { get; set; } = 10;

  /// <summary>
  /// The requests one maintenance cycle sends for the origin stream versions of received events stored without one
  /// (<c>...:OriginPositionFill:StreamVersionBatchesPerCycle</c>, default 10, #2994). They have a budget of their own, so
  /// a backlog of missing positions never starves them and they never spend its requests. Each request names up to
  /// <see cref="BatchSize"/> events and reads up to <see cref="MaxRowsReadPerBatch"/> rows. Nothing is asked while stream
  /// order rule 1 is in force. Zero or less asks for none.
  /// </summary>
  /// <docs>fundamentals/event-store/origin-version-order#history-is-given-its-versions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.StreamVersions.cs:Step_AsksForStreamVersions_WithinItsOwnBudget_AndTheAnswerFillsThemAsync</tests>
  public int StreamVersionBatchesPerCycle { get; set; } = 10;

  /// <summary>
  /// The most held events one placed-child re-ask reads to find the composite children to ask their origin's ids for again
  /// (<c>...:OriginPositionFill:PlacedChildReaskMaxRowsRead</c>, default 2,000, #3067). The re-ask reads the streams recorded
  /// as a settled identity difference through the stream index, and the next ask goes on where this one stopped, so a large
  /// identity backlog is read across asks and never in one statement. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Ask_ReadsAtMostItsBoundOfHeldEventsPerCall_AndGoesOnWhereItStoppedAsync</tests>
  public int PlacedChildReaskMaxRowsRead { get; set; } = DEFAULT_PLACED_CHILD_REASK_MAX_ROWS_READ;

  /// <summary>
  /// How long an origin that never announced that it names its composite children's ids may hold unresolved identity rows
  /// before it is named to an operator (<c>...:OriginPositionFill:UnannouncedOriginWarnAfter</c>, default 7 days, #3070).
  /// Such an origin (an earlier release) is never asked for the ids, so its rows stay unresolved and hold its seal; nothing
  /// times them out. Once its oldest such row is this old, the fill logs one warning naming the origin and its row count, so
  /// an operator upgrades it. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PlacedChildReask.cs:Step_CountsUnresolvedRowsByOrigin_AndWarnsOnceAboutAnOriginThatNeverAnnounced_PastTheAgeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public TimeSpan UnannouncedOriginWarnAfter { get; set; } = TimeSpan.FromDays(7);

  /// <summary>
  /// The most held events of a (tenant, type) bucket the held-subset search tries in combinations (<c>...:OriginPositionFill:HeldSubsetMaxCandidates</c>,
  /// default 24, #3071, #3075). In a window that is one epoch, the subset of the bucket's held events whose size is the deficit
  /// and whose digest is the difference is placed there by verification. A bucket holding more candidates than this is
  /// searched by digest instead, within <see cref="HeldSubsetMaxPairs"/> (#3243). At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Subset_MoreCandidatesThanTheCap_PlacesNothing_AndRecordsWhyAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public int HeldSubsetMaxCandidates { get; set; } = 24;

  /// <summary>
  /// The most combinations the held-subset search evaluates for one bucket (<c>...:OriginPositionFill:HeldSubsetMaxCombinations</c>,
  /// default 4,096, #3071, #3075). Only subsets of three or fewer events, or of all but three or fewer, are tried in
  /// combinations; past this many the bucket is searched by digest instead, within <see cref="HeldSubsetMaxPairs"/>
  /// (#3243). At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Subset.cs:Match_MoreCombinationsThanTheCap_PicksNoneAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public int HeldSubsetMaxCombinations { get; set; } = 4096;

  /// <summary>
  /// The most pairs of held events one search by digest reads for a bucket (<c>...:OriginPositionFill:HeldSubsetMaxPairs</c>,
  /// default 100,000, #3243). Past <see cref="HeldSubsetMaxCandidates"/> or <see cref="HeldSubsetMaxCombinations"/>, the
  /// held-subset search looks through the bucket's whole held set for the one subset of the deficit's size whose digest is
  /// the epoch's difference by hashing: one or two missing events read no pairs; three or four read every pair of held
  /// events (n(n - 1) / 2), so the default allows about 450 held events in a bucket, measured at under 0.2 s per bucket.
  /// A search past this many places nothing, records <c>search-over-bound</c> with the bucket's deficit and candidates,
  /// logs a warning, and states the <c>held_subset_search_over_bound</c> health fact until a wider bound, a position or an
  /// exclusion settles it. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.DigestSearch.cs:Subset_OverTheCap_PastTheWorkBound_PlacesNothing_RecordsWhy_AndStatesItAsAHealthFactAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public int HeldSubsetMaxPairs { get; set; } = DEFAULT_HELD_SUBSET_MAX_PAIRS;

  /// <summary>
  /// The most events of one (tenant, type) bucket of a sealed epoch the audit asks the origin about when this service holds
  /// more of the bucket than the origin folded (<c>...:OriginPositionFill:SurplusAskMaxEventsPerBucket</c>, default 5,000,
  /// #3266). The bucket's positioned events in the epoch are recorded once while its counts hold and asked as a re-ask of
  /// the fill; an event the origin answers it does not hold is stated as the <c>origin_lost_positioned_events</c> health
  /// fact, for an operator to exclude. A bucket holding more than this records none, and the audit logs that it did not ask.
  /// At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-lost</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public int SurplusAskMaxEventsPerBucket { get; set; } = DEFAULT_SURPLUS_ASK_MAX_EVENTS_PER_BUCKET;

  /// <summary>
  /// Exclude by rule the events of a sealed epoch's surplus that the origin proves it purged with their whole stream
  /// (<c>...:OriginPositionFill:ExcludePurgedSurplus</c>, default true, #3345). The origin removed them on purpose and no
  /// longer counts them, so the epoch cannot match while this service counts them. The exclusion is the reversible one an
  /// operator makes, marked <c>integrity (by rule)</c>; nothing is deleted, and an event an operator unexcludes is never
  /// excluded by the rule again. An event the origin does not hold and does not prove purged always waits for an operator.
  /// Off leaves the purged ones to an operator too, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public bool ExcludePurgedSurplus { get; set; } = true;

  /// <summary>
  /// How long before a purge this service, as the origin, must have stored the events it still holds next after and next
  /// before an asked position to answer that the purge covered the asked event
  /// (<c>...:OriginPositionFill:PurgeEvidenceMargin</c>, default 1 hour, #3345). Positions are given in the order events are
  /// committed, so an event at a lower position than one stored before the purge was itself stored before it. The margin
  /// rules out a transaction open across the purge and the difference between the clocks of a service's instances. An event
  /// written closer to the purge than this is not answered purged. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_BindsFromItsSectionAsync</tests>
  public TimeSpan PurgeEvidenceMargin { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// The share of unknown answers from which an origin is judged to answer unknown for nearly everything
  /// (<c>...:OriginPositionFill:UnknownHeavyRatio</c>, default 0.9, #3086), over at least <see cref="UnknownHeavyMinAnswers"/>
  /// recent answers. Such an origin is not caught up with (its asks keep to <see cref="MaxBatchesPerCycle"/>), one alert
  /// names it, and its events are not escalated one by one; it clears on its own once the share falls below this. Greater
  /// than 0 and at most 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_JudgesAnUnanswerableOrigin_AtNinetyPercentOverAThousandAnswers_AndBindsBothAsync</tests>
  public double UnknownHeavyRatio { get; set; } = 0.9;

  /// <summary>
  /// The fewest recent answers an origin's unknown share is judged over (<c>...:OriginPositionFill:UnknownHeavyMinAnswers</c>,
  /// default 1,000, #3086); the sample is kept recent by halving once it passes four times this. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-that-answers-unknown-for-nearly-everything</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/OriginPositionFillOptionsTests.cs:OriginPositionFill_JudgesAnUnanswerableOrigin_AtNinetyPercentOverAThousandAnswers_AndBindsBothAsync</tests>
  public int UnknownHeavyMinAnswers { get; set; } = 1000;

  /// <summary>
  /// The position walk's requests on each maintenance tick (<c>...:OriginPositionFill:WalkBatchesPerTick</c>, default 10,
  /// #3217). The walk asks on every tick, on the maintainer, also while the housekeeping idle gate defers the pass; on a
  /// service that is never idle a pass is forced only once an hour, so asking in the pass alone kept a large unpositioned
  /// history to about 5,000 events an hour. Each request names at most <see cref="BatchSize"/> events and reads at most
  /// <see cref="MaxRowsReadPerBatch"/> index entries, so a tick reads at most this many times that. Applying the answers
  /// (the fill, and the rewinds it flags) stays on the idle-gated integrity drain. Zero asks nothing on the tick; the pass
  /// still asks. At least 0.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs</tests>
  public int WalkBatchesPerTick { get; set; } = 10;

  /// <summary>
  /// The most walk requests that may wait for their answer to be filled before a tick asks no more
  /// (<c>...:OriginPositionFill:MaxOutstandingWalkAsks</c>, default 200, #3217). A request is outstanding from when it is
  /// sent until the integrity drain has applied its answer, so answers can never pile up faster than the gated drain fills
  /// them: at most this many answers (100,000 events by default) wait for a drain pass. Counted on the maintainer, in
  /// memory; a restart or a move of the maintainer duty starts from none, so at most this many more may be sent once. At
  /// least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs</tests>
  public int MaxOutstandingWalkAsks { get; set; } = 200;

  /// <summary>
  /// How long a walk request may wait for its answer to be filled before it no longer counts as outstanding
  /// (<c>...:OriginPositionFill:OutstandingWalkAskExpiry</c>, default 4 hours, #3217). An answer can be lost (an origin of
  /// an earlier release that does not echo the request id, or a delivery the drain dropped at its attempt bound); without
  /// an expiry such requests would hold the bound for good. Longer than a busy round trip, in which both services' drains
  /// are forced about once an hour. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#filling-missing-origin-positions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs</tests>
  public TimeSpan OutstandingWalkAskExpiry { get; set; } = TimeSpan.FromHours(4);

  /// <summary>The default of <see cref="PlacedChildReaskMaxRowsRead"/>.</summary>
  public const int DEFAULT_PLACED_CHILD_REASK_MAX_ROWS_READ = 2_000;

  /// <summary>The default of <see cref="SurplusAskMaxEventsPerBucket"/>.</summary>
  public const int DEFAULT_SURPLUS_ASK_MAX_EVENTS_PER_BUCKET = 5_000;

  /// <summary>The default of <see cref="HeldSubsetMaxPairs"/>, which is also the database's default when a call names none.</summary>
  public const int DEFAULT_HELD_SUBSET_MAX_PAIRS = 100_000;
}

/// <summary>
/// Recording the positions of events archived to an object store before the archive kept them
/// (<c>Whizbang:StreamIntegrity:ArchivedPositionIndex</c>, #2708). The driver's maintenance step reads such objects back
/// through the archive store in bounded batches, as many as a cycle's time budget allows, so the origin answers a position request for every event it
/// archived.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ArchivedPositionIndexOptionsTests.cs</tests>
public sealed class ArchivedPositionIndexOptions {
  /// <summary>
  /// The most archived objects one maintenance cycle reads (<c>...:ArchivedPositionIndex:BatchSize</c>, default 20). Each
  /// object holds at most the archive's chunk size of events. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ArchivedPositionIndexOptionsTests.cs:ArchivedPositionIndex_ReadsTwentyObjectsPerCycle_ByDefaultAsync</tests>
  public int BatchSize { get; set; } = 20;

  /// <summary>
  /// The time one maintenance cycle spends reading batches (<c>...:ArchivedPositionIndex:MaxCycleDuration</c>, default 10
  /// seconds). A cycle keeps reading batches of <see cref="BatchSize"/> until nothing unindexed is left, the walk reached
  /// the end of its pass, or this much time has passed; the next cycle continues where it stopped. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-archived-to-an-object-store-keep-their-position</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ArchivedPositionIndexOptionsTests.cs:ArchivedPositionIndex_SpendsAtMostTenSecondsPerCycle_ByDefaultAsync</tests>
  public TimeSpan MaxCycleDuration { get; set; } = TimeSpan.FromSeconds(10);
}
