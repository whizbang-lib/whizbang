// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Whizbang.Core.Attributes;
using Whizbang.Core.Events.System;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Stream-integrity A1c: the granularity of a manifest exchange. The scheduled audit starts at
/// <see cref="Types"/> — O(types) wire cost — and drills down to <see cref="Streams"/> only for
/// the (capped) types whose roll-ups disagree.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public enum ManifestLevel {
  /// <summary>Per-(tenant, type, stream) digest rows — the drill-down + repair granularity.</summary>
  Streams = 0,

  /// <summary>Per-(tenant, type) roll-ups (<see cref="StreamDigest.StreamId"/> = empty) — the
  /// cheap first pass of the hierarchical audit.</summary>
  Types = 1,
}

/// <summary>
/// Stream-integrity Phase A: asks an origin for its identity manifest — the digests of its OWN
/// emissions for the requester's subscribed types. Sent DIRECTED at the origin (envelope Target);
/// the origin answers with <see cref="IntegrityManifest"/> events targeted back at
/// <see cref="RequesterService"/> on <see cref="Topic"/>. A1c: <see cref="Level"/> picks the
/// granularity (the worker asks for <see cref="ManifestLevel.Types"/> first);
/// <see cref="UseRecompute"/> forces the full-sweep recompute instead of the maintained table —
/// the trust-but-verify cycle that also covers busy buckets settle-skipped on table-driven cycles.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
[PinnedId("c9f4b1e7-2a6d-4c38-9b05-7e1f8d3a6c92")]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
public sealed record RequestIntegrityManifest : ICommand, IControlPlaneMessage {
  /// <summary>
  /// #2657: the most <see cref="WrittenHereCandidates"/> one request carries, and the most an origin looks up: the proof
  /// is asked again on the next re-check, so one request never grows with the surplus.
  /// </summary>
  public const int MAX_WRITTEN_HERE_CANDIDATES = 500;

  /// <summary>The auditing consumer's logical name — becomes the manifests' Target.</summary>
  public required string RequesterService { get; init; }

  /// <summary>Wire topic the manifests publish to.</summary>
  public required string Topic { get; init; }

  /// <summary>Types to manifest (the requester's subscribed set); null = all.</summary>
  public IReadOnlyList<string>? EventTypes { get; init; }

  /// <summary>
  /// Event namespaces the requester absorbs (#2058): it stores every event in them whether or not anything there
  /// consumes it, so their types are audited too. The origin adds its own audited event types in these namespaces to
  /// <see cref="EventTypes"/>. Null or empty adds nothing; an origin that predates the field ignores it and answers
  /// <see cref="EventTypes"/> alone.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-integrity-surface-is-what-the-service-consumes</docs>
  public IReadOnlyList<string>? EventNamespaces { get; init; }

  /// <summary>Requested granularity (default <see cref="ManifestLevel.Streams"/> — wire-compatible
  /// with pre-A1c requests).</summary>
  public ManifestLevel Level { get; init; }

  /// <summary>True = answer from a full recompute over the event store (the sweep cycle);
  /// false (default) = answer from the maintained digest table.</summary>
  public bool UseRecompute { get; init; }

  /// <summary>
  /// #80-B: true = a NEGOTIATED-SCOPE ask — the origin answers only the window
  /// <c>[<see cref="SinceSequence"/>, <see cref="UntilSequence"/>)</c> (epoch-served) and stamps
  /// the watermark fields on the manifest. False (default) = the legacy full-history ask,
  /// byte-identical behavior — old peers never see a windowed answer they did not ask for.
  /// </summary>
  public bool Windowed { get; init; }

  /// <summary>Inclusive window start — the asker's current verified watermark (default 0 =
  /// nothing verified yet). Only read when <see cref="Windowed"/>.</summary>
  public long SinceSequence { get; init; }

  /// <summary>Exclusive window end; null = through the origin's settled max. Only read when
  /// <see cref="Windowed"/>.</summary>
  public long? UntilSequence { get; init; }

  /// <summary>The asker's page bound for stream-level answers (null = the origin's
  /// <c>MaxDigestsPerManifest</c>). The ASKER'S memory is the constraint the page protects.</summary>
  public int? MaxDigests { get; init; }

  /// <summary>Stream-level resume cursor from the previous answer's
  /// <see cref="IntegrityManifest.ResumeAfterStreamId"/> (null = the window's first page).</summary>
  public Guid? ResumeAfterStreamId { get; init; }

  /// <summary>
  /// #2107: which window of one audit pass this asks for, the first being 1 (0, the default and what a sender that
  /// predates the field sends, is read as 1). The origin echoes it on its answer
  /// (<see cref="IntegrityManifest.WindowNumber"/>), and the consumer stops asking for further windows once it reaches
  /// <see cref="StreamIntegrityOptions.MaxAuditWindowsPerAudit"/>.
  /// </summary>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  public int WindowNumber { get; init; }

  /// <summary>
  /// #2115: a re-check of ledger rows the consumer already holds, asked by its idle re-check: the answer is compared like
  /// any stream-level answer (a matching or undecided bucket is removed from the ledger), but it never leads to a repair
  /// request. The origin echoes it (<see cref="IntegrityManifest.Recheck"/>). False on every other request, and from a
  /// sender that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  public bool Recheck { get; init; }

  /// <summary>
  /// #2262: the origin generation the asker last recorded beside its seal for this origin. The origin answers how far
  /// its history was rewritten since (<see cref="IntegrityManifest.RewrittenSinceGeneration"/>,
  /// <see cref="IntegrityManifest.RewrittenFrom"/>), so a new generation lowers the asker's seal only that far. Null on
  /// first contact and from a sender that predates the field; the origin then vouches for nothing.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  public long? KnownOriginGeneration { get; init; }

  /// <summary>
  /// #2362: the sender's eligibility rules for the event types this message is about. The receiver compares them with its
  /// own over the types both name, and halts the pair on a mismatch. Null from a sender on a release that predates the
  /// field, which the receiver treats as a mismatch: it may count differently.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  public RuleFingerprint? RuleFingerprint { get; init; }

  /// <summary>
  /// #2365: this request's id, echoed on every answer to it, so a trace or a log line ties an answer to its request.
  /// Null from a sender on a release that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public Guid? RequestId { get; init; }

  /// <summary>
  /// #2365: the W3C <c>traceparent</c> of the span that sent this request. The origin's answer starts under it, so the
  /// answer joins the requester's trace across services. Null when the sender had no span, or predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public string? TraceParent { get; init; }

  /// <summary>
  /// #2657: this requester's own service id, which an origin's store records as the origin of the events it received
  /// from this requester. Sent with <see cref="WrittenHereCandidates"/>; null from a requester that predates them.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public Guid? RequesterServiceId { get; init; }

  /// <summary>
  /// #2657: events the requester stores under this origin in buckets where it counts more than this origin reported (a
  /// surplus): events it may have written itself, that came back to it under this origin. The origin answers which of
  /// them it holds as received from the requester (<see cref="IntegrityManifest.ReceivedFromRequester"/>), and the
  /// requester returns exactly those to its own lane. Null or empty asks nothing; an origin that predates the field
  /// ignores it and names nothing, so nothing moves.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public IReadOnlyList<Guid>? WrittenHereCandidates { get; init; }

  /// <summary>
  /// #2816: on a type-level audit ask, the seal the asker holds on this origin when it asks: how far it has verified the
  /// origin's history. The origin records it as the asker's seal (<c>Sealing:CutWaitsForConsumers</c> reads it). A walk
  /// that continues past an unverified window asks from where that window stopped, so the window's start is not the seal.
  /// Null from an asker that predates the field; the origin then records the start of the first window of an audit only.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-consumer-reports-the-seal-it-holds</docs>
  public long? ConsumerSealedThrough { get; init; }

  /// <summary>
  /// #2815: on a windowed stream-level re-check, the streams of the ledger rows it re-checks. The origin answers those
  /// streams alone, in one page, and echoes them (<see cref="IntegrityManifest.RequestedStreamIds"/>), so every row is
  /// compared however many streams the type has in the window. Null asks for every stream of the types, paged; an origin
  /// that predates the field answers so.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  public IReadOnlyList<Guid>? StreamIds { get; init; }

  /// <summary>
  /// #2929: with <see cref="StreamIds"/> on a windowed stream-level ask, asks for each named stream's whole history from
  /// <see cref="SinceSequence"/> to <see cref="UntilSequence"/> (null: the settled head) in one answer, which the origin's
  /// window cap (<c>MaxAuditWindowSequences</c>) does not shorten: a fold of named streams costs their events, not the
  /// window's width. Asked for the buckets a window left undecided because events are held there without the origin's
  /// sequence: every held event of such a stream counts in every window, so only the stream's whole history decides it.
  /// An origin that predates the field answers the capped window, and the bucket waits for the next audit, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
  public bool WholeStreams { get; init; }

  /// <summary>
  /// #3034: on a windowed stream-level ask, asks the origin to count, in each stream's digest of the window, the history of
  /// the stream it holds only in its archive: its own events archived to the archive table or, indexed by position, to an
  /// object store. A whole-stream archive needs no consumer seal by default (<c>Sealing:CutWaitsForConsumers</c>), so a
  /// consumer missing an event of an archived stream mismatches the window at type level, where sealed epochs keep what a
  /// cut removed, and without it the drill-down finds no stream to repair. Set only by a consumer that counts its own
  /// archived history the same way (<see cref="IWorkCoordinator.CountsArchivedHistoryInWindows"/>); an origin that
  /// predates the field answers as before and does not echo it (<see cref="IntegrityManifest.CountsArchivedHistory"/>).
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  public bool CountsArchivedHistory { get; init; }

  /// <summary>
  /// #2813: on a type-level ask that continues a walk after a window the origin shortened to fit one chunk, how many
  /// positions the origin should fold first: twice the shortened window's width, so a type-rich origin folds about what
  /// it answers instead of its whole window cap before shortening again. The origin shortens further when even that does
  /// not fit one chunk, and never folds past its cap. Null asks for the cap; an origin that predates the field ignores it.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  public long? WindowWidthHint { get; init; }

  /// <summary>
  /// #2813: how many positions the earlier windows of this audit's walk covered (0 on its first window), echoed on the
  /// answer (<see cref="IntegrityManifest.AuditPositionsWalked"/>). The walk stops once it has covered
  /// <see cref="StreamIntegrityOptions.MaxAuditWindowsPerAudit"/> times <see cref="StreamIntegrityOptions.MaxAuditWindowSequences"/>
  /// positions, however many windows that took, so a type-rich origin's shortened windows do not slow its consumers'
  /// catch-up. Null from an asker that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  public long? AuditPositionsWalked { get; init; }

  /// <summary>
  /// #2865: on a type-level ask that narrows a window that did not match, the exclusive end of the range the window's
  /// first unproven position lies in. The ask covers the first part of that range from the seal; the origin echoes the
  /// value (<see cref="IntegrityManifest.NarrowingUntil"/>), so a match seals that part and the asker narrows what is left
  /// of the range, and a mismatch narrows the part it asked for. Null on every other ask, and from an asker that predates
  /// the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  public long? NarrowingUntil { get; init; }

  /// <summary>
  /// #2927: on a windowed type-level ask, true when the asker reads an answer whose window the origin aligned to its epoch
  /// grid (<see cref="IntegrityManifest.EpochWidth"/>): over history the origin has sealed into epochs, a window starting or
  /// ending inside an epoch would fold that part from the events still stored, without what a cut removed, while the asker
  /// still holds them. False from an asker that predates the field, which the origin then answers over the exact window.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
  public bool AlignsToEpochs { get; init; }

  /// <summary>
  /// #2943: with <see cref="WrittenHereCandidates"/>, the streams of the surplus rows the candidates come from: the origin
  /// answers the digest buckets it holds under the requester's lane for them
  /// (<see cref="IntegrityManifest.RequesterLaneDigests"/>), which say exactly what it holds as received from the
  /// requester when it no longer stores the events (a stream archived there). Null from a requester that predates it.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public IReadOnlyList<Guid>? WrittenHereStreams { get; init; }

  /// <summary>
  /// #3044: the most <see cref="StreamStartQuestions"/> one ask carries; the rest are asked on later audits.
  /// </summary>
  public const int MAX_STREAM_START_QUESTIONS = 500;

  /// <summary>
  /// #3044: on a type-level audit ask, streams of this origin whose start the asker cannot settle alone: it holds them from
  /// a version above 1, and no cut it recorded says why (a cut before cuts recorded their floor, 460, left none). The
  /// origin answers where it holds each from, live or archived, and how far it cut each
  /// (<see cref="IntegrityManifest.StreamStarts"/>), so the asker tells a lost start, which repair resends, from a cut.
  /// Null or empty asks nothing; an origin that predates the field ignores it and answers nothing, and the starts stay
  /// unknown and are reported.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
  public IReadOnlyList<Guid>? StreamStartQuestions { get; init; }
}

/// <summary>
/// Stream-integrity Phase A: one chunk of an origin's identity manifest — digest rows of its own
/// emissions. <c>[Ephemeral]</c>: superseded control data, reaped once consumed. Comparison is
/// per-bucket independent, so chunks need no assembly protocol — a lost chunk's buckets simply
/// re-audit next cycle.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.cs</tests>
[PinnedId("e2b7d9f4-6c15-4a83-b270-9d4e1c8f5a36")]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
[Ephemeral]
public sealed record IntegrityManifest : IEvent, IControlPlaneMessage {
  /// <summary>The manifest stream — the origin's service id.</summary>
  [StreamId]
  public required Guid ManifestStreamId { get; init; }

  /// <summary>The origin's stable id (what consumers key received rows on).</summary>
  public required Guid OriginServiceId { get; init; }

  /// <summary>The origin's logical name (the repair Target).</summary>
  public required string OriginServiceName { get; init; }

  /// <summary>Digest rows for this chunk.</summary>
  public List<StreamDigest> Digests { get; init; } = [];

  /// <summary>Granularity of <see cref="Digests"/> (default <see cref="ManifestLevel.Streams"/>).</summary>
  public ManifestLevel Level { get; init; }

  /// <summary>True when the digests came from a full recompute (the sweep cycle) — the consumer
  /// then compares against its OWN recompute; false = table-driven, compared against the
  /// consumer's table with settle-skipping. Drill-down requests inherit this flag.</summary>
  public bool Recomputed { get; init; }

  /// <summary>#80-B: echo of the ask's window start. Null = a legacy unwindowed answer.</summary>
  public long? SinceSequence { get; init; }

  /// <summary>
  /// #80-B: the watermark — the exclusive end sequence this answer actually covered, capped at
  /// the origin's settled max. The asker's next window starts here; it advances its seal to it
  /// ONLY when the window answered completely (<see cref="ResumeAfterStreamId"/> null). Null = a
  /// legacy unwindowed answer, or the engine could not window — no coverage claim is made.
  /// </summary>
  public long? ComputedThrough { get; init; }

  /// <summary>#80-B: stream-level paging cursor — non-null means the window is NOT complete; ask
  /// again from this stream id and do not advance any seal. Stamped on every chunk of the answer
  /// (chunks share one window).</summary>
  public Guid? ResumeAfterStreamId { get; init; }

  /// <summary>
  /// #80-C: total chunks in this answer (0 = a legacy answer that never said). A receiver certifies only a window it
  /// provably saw ALL of: the seal advances on a single-chunk (<c>ChunkCount == 1</c>) clean window, or (#3293) on a
  /// windowed type-level answer in several chunks once every chunk of the one answer its <see cref="AnswerId"/> names
  /// matched. Other multi-chunk windows still compare and repair; they just never certify. #2813: an origin shortens a
  /// windowed type-level answer until it fits one chunk, and on its epoch grid no further than one epoch.
  /// </summary>
  public int ChunkCount { get; init; }

  /// <summary>
  /// #80-F: the origin's history generation — bumped whenever folded history legitimately
  /// mutates (a close-the-books truncation, a reclassification). A consumer seeing it change
  /// resets its seal and re-verifies instead of alarming on deliberate change; sealed-range
  /// divergence WITHOUT a generation change remains damage. Null = a pre-generation origin.
  /// </summary>
  public long? OriginGeneration { get; init; }

  /// <summary>
  /// #2262: the generation <see cref="RewrittenFrom"/> counts from, echoing the ask's
  /// <see cref="RequestIntegrityManifest.KnownOriginGeneration"/>. Null when the ask named none, or when the origin's
  /// rewrite log no longer reaches back to it; a consumer then resets its seal on a new generation, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  public long? RewrittenSinceGeneration { get; init; }

  /// <summary>
  /// #2262: the lowest position of the origin's own lane that any rewrite after
  /// <see cref="RewrittenSinceGeneration"/> touched. Null with a since-generation set means nothing was rewritten
  /// since. A consumer keeps a seal at or below it and lowers a seal above it to it, never to 0.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  public long? RewrittenFrom { get; init; }

  /// <summary>
  /// #2964: the rewrites after <see cref="RewrittenSinceGeneration"/> by event type (<see cref="IntegrityRewriteScope"/>), so
  /// a consumer lowers its seal only for a rewrite of a type it consumes, and otherwise keeps it and adopts the generation.
  /// <see cref="RewrittenFrom"/> stays the lowest of them all, for a consumer that predates this field. Null from an origin
  /// that predates it, or that cannot vouch: the consumer then uses <see cref="RewrittenFrom"/>, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
  public IntegrityRewriteScope? RewriteScope { get; init; }

  /// <summary>
  /// #2107: true when the origin shortened the window at its <see cref="StreamIntegrityOptions.MaxAuditWindowSequences"/>,
  /// or (#2813) so that a type-level answer fits one chunk: <see cref="ComputedThrough"/> is the end of the slice it
  /// answered, not its settled head, and more settled history follows. A consumer that seals a clean capped window asks
  /// for the next one from <see cref="ComputedThrough"/>.
  /// False on an uncapped answer and on an answer from an origin that predates the cap.
  /// </summary>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  public bool WindowCapped { get; init; }

  /// <summary>
  /// #2107: the echo of the request's <see cref="RequestIntegrityManifest.WindowNumber"/>: which window of the asker's
  /// audit pass this answers (0 from an origin that predates the field, read as 1).
  /// </summary>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  public int WindowNumber { get; init; }

  /// <summary>
  /// #2115: the echo of the request's <see cref="RequestIntegrityManifest.Recheck"/>: this answer re-checks ledger rows,
  /// so its comparison removes what now matches and never asks for a repair.
  /// </summary>
  /// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
  public bool Recheck { get; init; }

  /// <summary>
  /// #2225: on a stream-level answer, the event types its ask named (after the origin added the types of the asker's
  /// absorbed namespaces): the types of the whole walk. A follow-up page asks for these, so a type that has no streams on
  /// one page stays in the walk for the pages after it. Null on a type-level answer, and from an origin that predates the
  /// field; the follow-up then asks for the types on this page, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#windowed-manifests</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityManifestReceptorTests.WalkTypes.cs:ManifestReceptor_AFollowUpPage_AsksForEveryTypeTheWalkStartedWith_NotOnlyThoseOnThePageAsync</tests>
  public IReadOnlyList<string>? RequestedEventTypes { get; init; }

  /// <summary>
  /// #2349: true when the origin had nothing settled at or above the ask's window start, so it computed nothing and
  /// answers only to say so (no digests, <see cref="ComputedThrough"/> equal to the start). The asker reads it as a
  /// full match of an empty window. Only a type-level answer carries it; an origin that predates the field stays silent
  /// instead, and an asker that predates it compares the empty window as a quiet one.
  /// </summary>
  /// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
  public bool NothingSettledAbove { get; init; }

  /// <summary>
  /// #2362: true when the origin halted the pair because the requester's rules differ from its own (or the requester
  /// sent none). The answer carries no digests, only the origin's <see cref="RuleFingerprint"/>, so the requester names
  /// the same differing types and halts the pair too. False from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  public bool PairHalted { get; init; }

  /// <summary>
  /// #2657: of the request's <see cref="RequestIntegrityManifest.WrittenHereCandidates"/>, the events this origin holds
  /// as received from the requester: the proof the requester wrote them. Carried on every chunk of the answer; null when
  /// nothing was asked or none is held so, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public IReadOnlyList<Guid>? ReceivedFromRequester { get; init; }

  /// <summary>
  /// #2815: on a windowed stream-level answer, the stream this page starts after: the ask's
  /// <see cref="RequestIntegrityManifest.ResumeAfterStreamId"/>, or <see cref="Guid.Empty"/> for a window's first page.
  /// With <see cref="ResumeAfterStreamId"/> (the page's last stream) it bounds the streams the page covered, so a re-check
  /// knows that a stream inside those bounds the page did not name holds nothing in the window at the origin. Null on
  /// every other answer, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  public Guid? PageAfterStreamId { get; init; }

  /// <summary>
  /// #2815: the echo of the ask's <see cref="RequestIntegrityManifest.StreamIds"/> when the origin answered only those
  /// streams: the answer is then the whole of them over its window, and its silence about one of them means the origin
  /// holds nothing of it there. Null on every other answer, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-recheck-walks-a-wide-window</docs>
  public IReadOnlyList<Guid>? RequestedStreamIds { get; init; }

  /// <summary>
  /// #2927: the streams this origin cut before cuts carried their digest, each with the version the cut reached
  /// (inclusive): the origin's answer describes only what it still holds of them, and nothing holds the digest of what it
  /// removed. A consumer leaves its own events of such a stream from this origin at or below the version out of every
  /// fold it compares with this answer, so both sides compare what both still hold; events above it are compared as
  /// before, so a gap there is still found. Null from an origin that predates the field or has no such cut: a consumer
  /// then compares everything it holds, and a surplus stays visible.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
  public IReadOnlyList<StreamCutFloor>? CutFloors { get; init; }

  /// <summary>
  /// #3054: on a stream-level answer, the streams this chunk names whose archived history this origin cannot place in a
  /// window (archive rows a prefix truncate wrote before it kept each event's place): no stream-level comparison of them
  /// can be right. A consumer compares none of them, records each once as a stream no repair changes, and stops drilling
  /// into it; the type-level window they sit in stays unsealed. Null from an origin that predates the field or has none: a
  /// consumer then compares every stream, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
  public IReadOnlyList<Guid>? UncomparableStreamIds { get; init; }

  /// <summary>
  /// #2813: true when the origin answered less than its window cap because the answer would not fit one chunk, or it
  /// folded only the width the ask hinted (<see cref="RequestIntegrityManifest.WindowWidthHint"/>). The next window of the
  /// walk then hints twice this one's width. False otherwise, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  public bool Shortened { get; init; }

  /// <summary>
  /// #3034: the echo of <see cref="RequestIntegrityManifest.CountsArchivedHistory"/>: this stream-level window counts the
  /// origin's archived history of each stream it names. The asker then counts its own archived history of those streams
  /// the same way; without the echo (an origin that predates it, or one that cannot) both sides count live history only.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-counts-archived-history-at-stream-level</docs>
  public bool CountsArchivedHistory { get; init; }

  /// <summary>
  /// #2813: the echo of the ask's <see cref="RequestIntegrityManifest.AuditPositionsWalked"/>. Null when the ask carried
  /// none, and from an origin that predates the field; the walk then counts its windows instead.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-is-answered-in-one-chunk</docs>
  public long? AuditPositionsWalked { get; init; }

  /// <summary>
  /// #2865: the echo of the ask's <see cref="RequestIntegrityManifest.NarrowingUntil"/>: this answer covers the first part
  /// of a window that did not match, so a match proves only that part and heals nothing beyond it, and the walk does not go
  /// on from it. Null on every other answer, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
  public long? NarrowingUntil { get; init; }

  /// <summary>
  /// #2927: the width of the origin's epochs when it aligned this answer's window to them (the ask set
  /// <see cref="RequestIntegrityManifest.AlignsToEpochs"/>), with <see cref="EpochSealedEnd"/>: a window over sealed epochs
  /// starts and ends on an epoch boundary, so its fold includes what cuts removed there. Null when the window was not
  /// aligned, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
  public long? EpochWidth { get; init; }

  /// <summary>
  /// #2927: with <see cref="EpochWidth"/>, the end of the history the origin has sealed into epochs (exclusive): within it
  /// the origin answers no window narrower than one epoch, so an asker narrowing toward a gap stops at the epoch.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
  public long? EpochSealedEnd { get; init; }

  /// <summary>
  /// #2943: the digest buckets the origin holds under the requester's lane for the ask's
  /// <see cref="RequestIntegrityManifest.WrittenHereStreams"/>. The requester returns to its own lane the events it holds
  /// under the origin that are not the origin's own (<see cref="OriginOwnEventIds"/>), when they fold to one of these
  /// buckets exactly. Null when the ask named
  /// no streams or the origin holds nothing under the requester's lane there, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public IReadOnlyList<StreamDigest>? RequesterLaneDigests { get; init; }

  /// <summary>
  /// #3044: the answer to the ask's <see cref="RequestIntegrityManifest.StreamStartQuestions"/>, one entry per stream asked
  /// about, on every chunk of the answer. Null when nothing was asked, and from an origin that predates the field: the asker
  /// then leaves the starts unknown and reports them, never guessing.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
  public IReadOnlyList<StreamStartAnswer>? StreamStarts { get; init; }

  /// <summary>
  /// #2943: with <see cref="RequesterLaneDigests"/>, the origin's own events in those buckets (stored or archived). The
  /// requester proposes as the events the origin holds under its lane those it holds under the origin that are not among
  /// these, and returns them only when they fold to the bucket exactly. Null when no bucket was answered.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-proves-what-was-written-here</docs>
  public IReadOnlyList<Guid>? OriginOwnEventIds { get; init; }

  /// <summary>
  /// #2946: on a stream-level answer folded over the whole history, the settle cutoff the origin folded against: it left
  /// out the events created at or after this instant, by its own clock at the moment it folded. The asker's fold leaves out
  /// the events it received at or after the same instant instead of measuring the settle window again at the later moment
  /// it compares, when it would count events the answer could not. Null on a windowed or table answer (their bounds are
  /// positions or update times) and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#both-sides-leave-out-the-same-unsettled-events</docs>
  public DateTimeOffset? SettledBefore { get; init; }

  /// <summary>
  /// #2362: the sender's eligibility rules for the event types this message is about. The receiver compares them with its
  /// own over the types both name, and halts the pair on a mismatch. Null from a sender on a release that predates the
  /// field, which the receiver treats as a mismatch: it may count differently.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-pair-guard</docs>
  public RuleFingerprint? RuleFingerprint { get; init; }

  /// <summary>
  /// #2365: why this origin's history moved since the generation the ask named (<see cref="RequestIntegrityManifest.KnownOriginGeneration"/>):
  /// <c>rule_change</c> when its eligibility rules changed after that generation, <c>rewrite</c> otherwise. Null when the
  /// ask named no generation or the generation has not moved, and from an origin on a release that predates the field,
  /// which the receiver counts as <c>unknown</c>. An optional field: the rule semantics version does not change.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-instruments</docs>
  public string? HistoryMovedReason { get; init; }

  /// <summary>#2365: the id of the request this answers, echoed from it; null when the request named none.</summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public Guid? RequestId { get; init; }

  /// <summary>
  /// #3293: the id of the one answer this chunk is part of, on every chunk of a windowed type-level answer that goes out in
  /// more than one (<see cref="ChunkCount"/> above 1), with the chunk's own <see cref="ChunkIndex"/>. The asker records each
  /// chunk that matched under this id and certifies the window once every chunk of the answer matched: an id per answer, not
  /// per request, so chunks of two answers to one request (an ask the inbox delivered twice) never complete each other.
  /// Null on a one-chunk answer, on a part the transport limit split further (<see cref="IntegrityWireRules"/>), and from an
  /// origin that predates the field; such a window is certified from one chunk only, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
  public Guid? AnswerId { get; init; }

  /// <summary>
  /// #3293: with <see cref="AnswerId"/>, this chunk's place in its answer, from 0 to <see cref="ChunkCount"/> less one.
  /// Null whenever <see cref="AnswerId"/> is.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
  public int? ChunkIndex { get; init; }

  /// <summary>
  /// #3293: with <see cref="AnswerId"/>, how many digests the whole answer holds across its chunks, so an asker that cannot
  /// certify the window says how far over one chunk it is. Null whenever <see cref="AnswerId"/> is, and on the parts of a
  /// chunk the transport limit split further, which keep the count of the answer they came from.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
  public int? AnswerDigestCount { get; init; }

  /// <summary>
  /// #2365: the W3C <c>traceparent</c> of the origin's answer span, itself in the request's trace. The receiver's work on
  /// this answer starts under it. Null from an origin with no span, or one that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public string? TraceParent { get; init; }
}

/// <summary>
/// #2349: whether the audit asks an origin this cycle, and why. The audit remembers, per origin, the state at the last
/// full match (the seal, the origin's generation, the origin's last checkpoint position and the highest position held
/// from it); <see cref="Skip"/> means all four are unchanged and the last ask is younger than
/// <see cref="StreamIntegrityOptions.MaxAskSkipMinutes"/>. Every other value asks. The values are the store's codes.
/// </summary>
/// <docs>resilience/stream-integrity#unchanged-origins-are-not-asked</docs>
public enum IntegrityAskDecision {
  /// <summary>Ask: no full match is remembered for the origin (first contact, a mismatch since, or a store without the memo).</summary>
  NothingRemembered = 0,

  /// <summary>Ask: at least one of the four remembered values moved since the last full match.</summary>
  Moved = 1,

  /// <summary>Ask: nothing moved, but the last ask is at least the maximum skip old.</summary>
  BoundReached = 2,

  /// <summary>Skip: nothing moved and the last ask is younger than the maximum skip.</summary>
  Skip = 3,
}

/// <summary>
/// #80-D: the occurrence a scheduled integrity-sweep fires at the configured idle-time cron. The
/// driver's built-in receptor reacts by running one full sweep
/// (<see cref="Whizbang.Core.Workers.IIntegritySweepRunner"/>) — the trust-but-verify pass that
/// catches exactly the state the epoch seals and audit seals assume is fine. A command (imperative
/// "sweep now"), riding the F2 occurrence mechanism like <c>ScheduledPrefixTruncate</c>.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegritySweepSchedulingTests.cs</tests>
[PinnedId("a7d2e9c4-5b18-4f36-8e0a-1c9b7d4f2a85")]
public sealed record ScheduledIntegritySweep : ICommand {
  /// <summary>
  /// The check this occurrence runs (#2353): each enabled check has its own schedule. Null on an occurrence scheduled
  /// before #2353, whose schedule was the full sweep's, so it runs the full-history compare.
  /// </summary>
  /// <docs>resilience/stream-integrity#full-history-compare</docs>
  public Whizbang.Core.Workers.IntegrityCheck? Check { get; init; }
}

/// <summary>
/// #3293: what recording one matched chunk of an answer in several chunks found
/// (<see cref="IWorkCoordinator.IntegrityRecordAnswerChunkAsync"/>).
/// </summary>
/// <param name="Completed">True only for the call whose chunk was the answer's last to match: every chunk of the answer has
/// now matched, so its window is certified, and no other call for that answer returns true.</param>
/// <param name="EarlierIncomplete">True when another answer for the same window of the same origin was recorded and has not
/// completed: an earlier answer for the window was never certified, so the window stopped the seal at least once.</param>
/// <docs>resilience/stream-integrity#an-answer-in-several-chunks-is-assembled</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityAnswerChunkSqlTests.cs</tests>
public readonly record struct IntegrityAnswerChunkRecorded(bool Completed, bool EarlierIncomplete);

/// <summary>
/// #2262: what an origin vouches about its history since a generation: every rewrite of its own lane after
/// <paramref name="SinceGeneration"/> touched nothing below <paramref name="RewrittenFrom"/> (null: nothing was rewritten
/// since). A consumer's generation guard lowers its seal to <paramref name="RewrittenFrom"/> when the seal is above it,
/// and keeps it otherwise.
/// </summary>
/// <param name="SinceGeneration">The generation the floor counts from.</param>
/// <param name="RewrittenFrom">The lowest rewritten position after it; null when nothing was rewritten.</param>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteFloorSqlTests.cs</tests>
public sealed record IntegrityHistoryRewrite(long SinceGeneration, long? RewrittenFrom) {
  /// <summary>
  /// #2964: what the rewrites after <see cref="SinceGeneration"/> touched, by event type, so a consumer lowers its seal
  /// only for a rewrite of a type it consumes. Null from an engine that does not record it: every rewrite then counts.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
  public IntegrityRewriteScope? Scope { get; init; }

  /// <summary>
  /// #3024: on the consumer's side, the rewritten ranges it counts (of the types it compares, and of unknown types), which
  /// the generation guard subtracts from what the consumer verified: the seal falls to the first position they reached
  /// below it, and the verified history they did not reach is kept. Null when the origin's answer carried no ranges: the
  /// guard then lowers the seal to <see cref="RewrittenFrom"/>, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-seal-keeps-what-a-rewrite-did-not-reach</docs>
  public IReadOnlyList<IntegrityRewriteRange>? Ranges { get; init; }
}

/// <summary>
/// #2964: what an origin's rewrites of its own lane since a generation touched, by event type. A rewrite the origin knows
/// the types of (a sealed epoch refolded because events of it changed: the buckets whose digest changed name them) is
/// recorded per type; any other rewrite (a range of history, whatever it held) is recorded without types and lowers every
/// consumer's seal. A consumer's floor is the lowest of <see cref="UnscopedFrom"/> and the floors of the types it consumes;
/// none of them means nothing it verified was rewritten.
/// </summary>
/// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteTypeScopeSqlTests.cs</tests>
public sealed record IntegrityRewriteScope {
  /// <summary>The lowest position a rewrite whose types are not known touched; null when every rewrite named its types.</summary>
  public long? UnscopedFrom { get; init; }

  /// <summary>Per event type (the stored name, as digests carry it), the lowest position a rewrite of it touched.</summary>
  public List<IntegrityTypeRewrite> Types { get; init; } = [];

  /// <summary>
  /// #3024: the ranges of the origin's own lane the rewrites reached, merged per type, so a consumer re-verifies those
  /// ranges for the types it consumes and keeps its verification of the history between and above them. A range whose
  /// <see cref="IntegrityRewriteRange.EventType"/> is null may hold any type; one whose
  /// <see cref="IntegrityRewriteRange.Until"/> is null has no end known. <see cref="UnscopedFrom"/> and
  /// <see cref="Types"/> stay the lowest of them, for a consumer that predates this field. Null from an origin that
  /// predates it: the consumer then lowers its seal to the floor, as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
  public List<IntegrityRewriteRange>? Ranges { get; init; }
}

/// <summary>
/// #3024: a range of an origin's own lane a rewrite reached, <c>[From, Until)</c>, for one event type.
/// </summary>
/// <param name="EventType">The stored event type name, as the origin's digests carry it; null when the rewrite's types are
/// not known, so the range counts for every consumer.</param>
/// <param name="From">The first position the rewrite reached.</param>
/// <param name="Until">The end of the range, exclusive; null when no end is known, so the range reaches the head.</param>
/// <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginRewriteRangeSqlTests.cs</tests>
public sealed record IntegrityRewriteRange(string? EventType, long From, long? Until);

/// <summary>#2964: the lowest position of an origin's own lane a rewrite of one event type touched.</summary>
/// <param name="EventType">The stored event type name, as the origin's digests carry it.</param>
/// <param name="RewrittenFrom">The lowest position a rewrite of it touched.</param>
/// <docs>resilience/stream-integrity#a-rewrite-lowers-only-the-seals-of-the-types-it-touched</docs>
public sealed record IntegrityTypeRewrite(string EventType, long RewrittenFrom);

/// <summary>
/// Stream-integrity #80-B: the result of a NEGOTIATED-SCOPE digest read — digests for a sequence
/// window <c>[since, until)</c> plus the two-dimensional resume cursor. The window is half-open on
/// purpose: epoch boundaries align exactly and <see cref="ComputedThrough"/> (the exclusive end
/// actually covered, capped at the settled max) IS the next ask's <c>since</c> — verified history
/// is never re-shipped.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EpochWindowedDigestSqlTests.cs</tests>
public sealed record WindowedDigestResult {
  /// <summary>Digest rows for the covered window (and page, at stream level).</summary>
  public required IReadOnlyList<StreamDigest> Digests { get; init; }

  /// <summary>The exclusive end sequence this answer actually covered — the watermark. Always
  /// capped at the origin's settled max: an answer never claims coverage of what has not settled.</summary>
  public required long ComputedThrough { get; init; }

  /// <summary>Stream-level paging cursor: non-null = the window is NOT complete — ask again from
  /// this stream id and do not advance any seal; null = the window answered completely.</summary>
  public Guid? ResumeAfterStreamId { get; init; }
}

/// <summary>
/// Stream-integrity Phase A: a CONFIRMED audit divergence — a (tenant, type, stream) bucket whose
/// consumer-side digest disagrees with the origin's manifest (missing events, or a differing
/// fold). The ops report; at <see cref="IntegrityRepairMode.AutoRepairCapped"/> a stream-scoped
/// re-delivery request also goes back to the origin.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
[PinnedId("f8a3c6e1-9d47-4b28-a5c1-3e7b0d9f2a64")]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
public sealed record IntegrityDivergenceDetected : IEvent, IControlPlaneMessage {
  /// <summary>Report stream (one per report).</summary>
  [StreamId]
  public required Guid ReportStreamId { get; init; }

  /// <summary>The origin the divergence is against.</summary>
  public required Guid OriginServiceId { get; init; }

  /// <summary>The origin's logical name.</summary>
  public required string OriginServiceName { get; init; }

  /// <summary>Tenant scope of the divergent bucket (null = unscoped).</summary>
  public string? TenantScope { get; init; }

  /// <summary>Event type of the divergent bucket.</summary>
  public required string EventType { get; init; }

  /// <summary>The audited stream.</summary>
  public required Guid AuditedStreamId { get; init; }

  /// <summary>The origin's event count for the bucket.</summary>
  public required int OriginCount { get; init; }

  /// <summary>This consumer's event count for the bucket (0 = the stream is missing entirely).</summary>
  public required int LocalCount { get; init; }

  /// <summary>True when a stream-scoped repair request was sent (ladder at AutoRepairCapped).</summary>
  public bool AutoRepairRequested { get; init; }
}

/// <summary>
/// Stream-integrity Phase L: a LOCAL coverage gap — a stream holds settled events a registered
/// perspective should fold, but that perspective has no cursor on the stream and no pending work
/// (typically: the perspective was born after the history). Repair is LOCAL (rebuild), never
/// cross-service. Ephemeral (#3356): an operational report in a stream of its own, kept for
/// <c>Whizbang:Ephemeral:SystemEvents:Ttl</c> like the rewind and rebuild events.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
[PinnedId("b5e8d2a7-4f91-4c36-8a05-6d3c9e1b7f48")]
[SystemControlTag(Tag = Tags.SystemTags.CONTROL, Properties = [])]
public sealed record PerspectiveCoverageGapDetected : IEphemeralSystemEvent, IControlPlaneMessage {
  /// <summary>Report stream (one per report).</summary>
  [StreamId]
  public required Guid ReportStreamId { get; init; }

  /// <summary>The uncovered perspective.</summary>
  public required string PerspectiveName { get; init; }

  /// <summary>The stream with unfolded history.</summary>
  public required Guid GapStreamId { get; init; }

  /// <summary>Settled events on the stream the perspective should fold.</summary>
  public required int EventCount { get; init; }

  /// <summary>True when a local rebuild was dispatched (ladder at AutoRepairCapped).</summary>
  public bool AutoRebuildRequested { get; init; }
}

/// <summary>
/// Stream-integrity Phase L: one local coverage gap, as returned by
/// <see cref="IWorkCoordinator.GetPerspectiveCoverageGapsAsync"/>.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public sealed record PerspectiveCoverageGap {
  /// <summary>The stream with unfolded history.</summary>
  public required Guid StreamId { get; init; }

  /// <summary>The uncovered perspective.</summary>
  public required string PerspectiveName { get; init; }

  /// <summary>Settled events on the stream.</summary>
  public required int EventCount { get; init; }
}
