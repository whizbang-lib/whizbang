// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Minting;

/// <summary>
/// A composite whose children ride as <b>raw stored wire JSON</b> plus wire type names instead of
/// typed <see cref="IMessage"/> instances. The origin already holds each child's exact wire-form
/// JSON (<c>event_data</c>); rehydrating it into typed payloads only to re-serialize them
/// polymorphically is redundant work, an upcast/version-skew fidelity risk, and an AOT cliff — a
/// consumer payload shape whose metadata is not reachable through the polymorphic resolver chain
/// (observed live: a collection-typed property) makes the re-serialization throw, so the repair
/// never ships. Raw carry removes the class: the origin needs no type knowledge at all, and the
/// receive-side fan-out builds children directly from the raw payloads.
/// </summary>
/// <remarks>
/// <see cref="InnerPayloads"/> and <see cref="InnerTypeNames"/> are parallel (same order, same
/// count). The fan-out is STRICT: any desync fails the whole expansion — these composites are
/// machine-built, so a mismatch is a producer bug, never data.
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs:TryExpand_RawComposite_ChildrenBuiltFromRawPayloadsAsync</tests>
public interface IRawInnerComposite : ICompositeEvent {
  /// <summary>Each child's raw stored payload JSON, verbatim from the origin's store.</summary>
  IReadOnlyList<JsonElement> InnerPayloads { get; }

  /// <summary>Each child's stored wire type name ("Type, Assembly"), parallel to <see cref="InnerPayloads"/>.</summary>
  IReadOnlyList<string> InnerTypeNames { get; }

  /// <summary>
  /// Each child's ORIGINAL stream id, parallel to <see cref="InnerPayloads"/> — or null/empty
  /// when the producer predates the field (#596), in which case children take the composite's own
  /// stream (its hop, then its own <c>[StreamId]</c>; #1798). When present, expansion restores each child to its own
  /// stream: the composite is transport packaging, never a stream-identity rewrite —
  /// collapsing many source streams onto one serialized the producer's parallelism behind a
  /// single drain lane at every receiver.
  /// </summary>
  IReadOnlyList<Guid>? InnerStreamIds => null;
}

/// <summary>
/// A composite whose children must keep <b>caller-supplied</b> message identities instead of the
/// fan-out's fresh ids. Normal composites bundle NEW events (fresh ids are correct); a re-delivery
/// bundle carries PREVIOUSLY PERSISTED events whose original ids are load-bearing — consumers
/// converge via the event-id conflict skip, so a re-minted id would append a duplicate instead of
/// skipping an already-present event.
/// </summary>
/// <remarks>
/// <see cref="InnerEventIds"/> is parallel to <see cref="ICompositeEvent.InnerEvents"/> (same order,
/// same count). The fan-out is STRICT for identity-preserving composites: a null inner event or an
/// id/inner count mismatch fails the whole expansion (routed to the DLQ) rather than desynchronizing
/// the pairing — these bundles are machine-built, so a mismatch is a producer bug, never data.
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs</tests>
public interface IIdentityPreservingComposite : ICompositeEvent {
  /// <summary>Original message ids, parallel to the inner events (same order and count).</summary>
  IReadOnlyList<Guid> InnerEventIds { get; }

  /// <summary>
  /// The origin service the bundled events were emitted by, or <see cref="Guid.Empty"/> when
  /// unknown. When set, fanned-out children carry it as their source identity — a repaired window
  /// recounts under the SAME origin the live delivery would have (stream-integrity Phase B).
  /// </summary>
  Guid OriginServiceId => Guid.Empty;

  /// <summary>
  /// Original origin commit sequences, parallel to <see cref="InnerEventIds"/> (same order and
  /// count when non-null; null entries = the event predates commit-sequence stamping). Null list =
  /// not carried. When present, fanned-out children carry each event's ORIGINAL sequence so
  /// windowed integrity accounting sees the repaired events inside their original window.
  /// </summary>
  IReadOnlyList<long?>? InnerCommitSequences => null;

  /// <summary>
  /// #2800: original origin stream versions, parallel to <see cref="InnerEventIds"/> (same order and count when non-null;
  /// a null entry is an event with no version). Null list = not carried: the children then carry no version, and their
  /// commit sequence or id places them as before.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  IReadOnlyList<long?>? InnerStreamVersions => null;

  /// <summary>
  /// #2832: each child's derivation fingerprint, parallel to <see cref="InnerEventIds"/> (same order and count when
  /// non-null; a null entry is an event whose id was minted). Null list = not carried: the children then carry none, and
  /// a receiver deduplicates them as before.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
  IReadOnlyList<int?>? InnerDerivationFingerprints => null;

  /// <summary>
  /// #3372: which version of which message each child's payload was written as, parallel to the payloads, with a null entry
  /// for one nobody said it of. Null when that is every child, so a bundle of messages that never changed carries nothing new,
  /// and from an older build, whose children are of unknown versions.
  /// </summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  IReadOnlyList<Whizbang.Core.Observability.MessageContractStamp?>? InnerContracts => null;

  /// <summary>
  /// The window of origin commit sequences the bundle answers (#2143), echoed from the request; null when the origin did
  /// not say (an origin that predates the field), in which case a bundle that changed nothing marks its buckets as before.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
  RedeliveryAnswerWindow? AnsweredWindow => null;

  /// <summary>
  /// #2365: the request the bundle answers and the origin's answer span, which the receiver's repair starts under; the
  /// default (neither) when the origin did not say.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  Whizbang.Core.Observability.IntegrityTraceLink TraceLink => default;
}

/// <summary>
/// Stream-integrity R1: the re-delivery bundle. One instance carries one stream's repair slice —
/// original events in version order, with their original ids — published wire-only at the origin
/// and expanded by the normal composite fan-out at consumers. Identity preservation makes
/// convergence free: consumers that already hold an inner event skip it via the event-id conflict;
/// consumers missing it append and converge through the standard late-history path.
/// </summary>
/// <remarks>
/// <see cref="CompositeEventBase.Atomicity"/> stays <see cref="FanoutAtomicity.Independent"/> (the
/// base default): one poison inner event must not dead-letter a stream's whole repair — the next
/// integrity cycle re-detects any remainder.
/// </remarks>
/// <docs>resilience/stream-integrity</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CompositeInboxFanoutTests.cs</tests>
[PinnedId("b3d9f2a1-6c47-4e0d-9a58-1f2e3c4d5b6a")]
public sealed class RedeliveryComposite
  : CompositeEventBase, IIdentityPreservingComposite, IRawInnerComposite, IControlPlaneMessage {
  /// <summary>
  /// Each child's raw stored payload JSON, verbatim from the origin's <c>event_data</c> — the
  /// origin never rehydrates typed payloads (see <see cref="IRawInnerComposite"/>).
  /// </summary>
  public List<JsonElement> InnerPayloads { get; init; } = [];

  /// <summary>Each child's stored wire type name ("Type, Assembly"), parallel to <see cref="InnerPayloads"/>.</summary>
  public List<string> InnerTypeNames { get; init; } = [];

  /// <summary>Original message ids, parallel to <see cref="InnerPayloads"/>.</summary>
  public List<Guid> InnerEventIds { get; init; } = [];

  /// <summary>The origin service the bundled events were emitted by (Guid.Empty = unknown).</summary>
  public Guid OriginServiceId { get; init; }

  /// <summary>
  /// #2867: true when the answering service selected only events it wrote (every answer since #2032), so it is each
  /// child's writer: a receiver keeps it as the children's origin whatever service owns their namespace, and stores each
  /// child marked <see cref="Whizbang.Core.Messaging.EventFlags.AnsweredByWriter"/>. False from an origin that predates
  /// the field: its answer may be a relay's, and the children follow ownership.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
  public bool AnsweredByWriter { get; init; }

  /// <summary>Original origin commit sequences, parallel to <see cref="InnerEventIds"/> (null = not carried).</summary>
  public List<long?>? InnerCommitSequences { get; init; }

  /// <summary>
  /// #2932: the version the origin appended each child at in its stream, parallel to <see cref="InnerEventIds"/>, so a
  /// repaired event is stored with its origin stream version as a live one is (#2800). Null from an origin that predates
  /// the field: its children then carry no version, and their commit sequence or id places them as before. A consumer
  /// that predates the field ignores it.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceRedeliveredEventOriginStreamVersionTests.cs:ARepairedEvent_IsStoredWithTheVersionTheOriginAppendedItAt_AsALiveOneIsAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryPumpAnswerBundlingTests.cs:InnerStreamVersions_RoundTripOnTheWire_AndAreAbsentFromAnOlderOriginsBundleAsync</tests>
  public List<long?>? InnerStreamVersions { get; init; }

  /// <summary>
  /// #2832: each child's derivation fingerprint as the origin stored it, parallel to <see cref="InnerEventIds"/>, so a
  /// repaired event is told apart from another emission under its id. Null from an origin that predates the field.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryPumpAnswerBundlingTests.cs:PublishAnswer_EachChildCarriesTheDerivationFingerprintItsOriginStoredAsync</tests>
  public List<int?>? InnerDerivationFingerprints { get; init; }

  /// <summary>
  /// #3372: which version of which message each child's payload was written as, parallel to the payloads, with a null entry
  /// for one nobody said it of. Null when that is every child, so a bundle of messages that never changed carries nothing new,
  /// and from an older build, whose children are of unknown versions.
  /// </summary>
  /// <docs>fundamentals/events/message-contract-versions</docs>
  public List<Whizbang.Core.Observability.MessageContractStamp?>? InnerContracts { get; init; }

  /// <summary>
  /// The stream the origin stored each child on, parallel to <see cref="InnerPayloads"/> (#1798). Null on a bundle
  /// minted before the field: its children are then filed under the bundle's own <see cref="CompositeEventBase.StreamId"/>,
  /// which the pump sets to the one stream every child of a bundle shares.
  /// </summary>
  public List<Guid>? InnerStreamIds { get; init; }

  /// <summary>
  /// True when an operator asked for this redelivery (<see cref="RequestRedeliveryCommand.OperatorRequested"/>): the
  /// receiving service applies it even when it is report-only, which opts out of automatic repair only.
  /// </summary>
  public bool OperatorRequested { get; init; }

  /// <summary>
  /// True when the origin echoed the window this bundle answers (#2143) in <see cref="AnsweredFromCommitSequence"/> and
  /// <see cref="AnsweredToCommitSequence"/>. False on a bundle from an origin that predates the fields.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
  public bool AnswersWindow { get; init; }

  /// <summary>The answered window's exclusive floor; null = from the beginning (#2143).</summary>
  public long? AnsweredFromCommitSequence { get; init; }

  /// <summary>The answered window's inclusive ceiling; null = to the head (#2143).</summary>
  public long? AnsweredToCommitSequence { get; init; }

  /// <summary>
  /// The streams this bundle carries only part of the answer for (#2149): split across bundles, running across a page of
  /// the origin's selection, or stopped at its cap. The receiver never marks their buckets from this bundle. Null when
  /// every stream it carries is whole, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-marks-only-what-it-covered</docs>
  public List<Guid>? AnsweredPartialStreamIds { get; init; }

  /// <summary>
  /// More bundles of this answer follow this one (#2311): the receiver leaves a type lane waiting on a bundle that
  /// changed nothing and continues the answer, so only the answer's last bundle can mark it. False on the answer's last
  /// bundle, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-as-a-whole</docs>
  public bool AnswerContinues { get; init; }

  /// <summary>
  /// #2977: on an answer's last bundle, that the answer left something it was asked for behind: it stopped at the origin's
  /// event cap or archive read budget, or an event could not be read or sent. The receiver then never marks a type lane
  /// from it. False on every other bundle, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-answer-that-left-something-out</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryPumpWindowTests.MoreRemains.cs:AnswerMoreRemains_RoundTripsOnTheWire_AndIsFalseFromAnOlderOriginAsync</tests>
  public bool AnswerMoreRemains { get; init; }

  /// <summary>#2365: the id of the request this answers, echoed from it; null when the request named none.</summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public Guid? RequestId { get; init; }

  /// <summary>
  /// #2365: the W3C <c>traceparent</c> of the origin's answer span, itself in the request's trace. The receiver's work on
  /// this answer starts under it. Null from an origin with no span, or one that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-traces</docs>
  public string? TraceParent { get; init; }

  /// <summary>
  /// The answer this bundle belongs to (#2340), the same on every bundle of one answer. Null from an origin that
  /// predates the field, and on a bundle that answers no request.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-once-all-of-it-is-in</docs>
  public Guid? AnswerId { get; init; }

  /// <summary>The bundle's place in its answer, counting from 0 in the order the origin published (#2340).</summary>
  /// <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-once-all-of-it-is-in</docs>
  public int AnswerBundleIndex { get; init; }

  /// <summary>
  /// How many bundles the answer has (#2340): set only on its last bundle, so the receiver knows when every bundle of
  /// the answer has committed, whatever order they commit in.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-whole-type-answer-is-judged-once-all-of-it-is-in</docs>
  public int? AnswerBundleCount { get; init; }

  /// <summary>
  /// The answer is to a request for a whole type (#2341): it named no streams and no events. Only such an answer can mark
  /// a type lane; an answer to a request for named streams leaves the type lane as it was.
  /// </summary>
  /// <docs>resilience/stream-integrity#only-a-whole-type-answer-marks-the-type-lane</docs>
  public bool AnswersWholeType { get; init; }

  /// <summary>
  /// The requested event types this origin does not serve (#2703): types outside its owned domains, whose events it never
  /// ships however many it holds (#2008). Named on the answer's last bundle only, which is an empty bundle when the answer
  /// carried nothing. The receiver forgets its repair-ledger rows of these types under this origin, since no answer from
  /// it will ever bring them. Null when the request named no such type, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-origin-answers-every-request</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryReconcilerNotServedTests.cs:NotServedEventTypes_RoundTripsOnTheWire_AndIsAbsentFromAnOlderOriginsBundleAsync</tests>
  public List<string>? NotServedEventTypes { get; init; }

  /// <summary>
  /// The requested streams this origin purged (#3052): streams the request named whose events the answer carried none of,
  /// and of which the origin keeps a purge record, so no answer from it will ever bring them. Named on the answer's last
  /// bundle only. The receiver marks its repair-ledger deficit rows of these streams under this origin as ones repair cannot
  /// change, reported once. Null when the answer names none, and from an origin that predates the field.
  /// </summary>
  /// <docs>resilience/stream-integrity#an-event-the-origin-purged-is-a-recorded-loss</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RedeliveryReconcilerPurgedTests.cs:PurgedStreamIds_RoundTripsOnTheWire_AndIsAbsentFromAnOlderOriginsBundleAsync</tests>
  public List<Guid>? PurgedStreamIds { get; init; }

  IReadOnlyList<Guid> IIdentityPreservingComposite.InnerEventIds => InnerEventIds;

  Guid IIdentityPreservingComposite.OriginServiceId => OriginServiceId;

  IReadOnlyList<long?>? IIdentityPreservingComposite.InnerCommitSequences => InnerCommitSequences;

  IReadOnlyList<long?>? IIdentityPreservingComposite.InnerStreamVersions => InnerStreamVersions;

  IReadOnlyList<int?>? IIdentityPreservingComposite.InnerDerivationFingerprints => InnerDerivationFingerprints;

  IReadOnlyList<Whizbang.Core.Observability.MessageContractStamp?>? IIdentityPreservingComposite.InnerContracts => InnerContracts;

  RedeliveryAnswerWindow? IIdentityPreservingComposite.AnsweredWindow =>
    AnswersWindow
      ? new RedeliveryAnswerWindow(AnsweredFromCommitSequence, AnsweredToCommitSequence) {
        PartialStreamIds = AnsweredPartialStreamIds,
        Continues = AnswerContinues,
        MoreRemains = AnswerMoreRemains,
        // #2340, #2341: the bundle's place in its answer; none from an origin that predates it.
        Part = _answerPart(),
      }
      : null;

  Whizbang.Core.Observability.IntegrityTraceLink IIdentityPreservingComposite.TraceLink => new(RequestId, TraceParent);

  private RedeliveryAnswerPart? _answerPart() =>
    AnswerId is { } answerId ? new RedeliveryAnswerPart(answerId, AnswerBundleIndex, AnswerBundleCount, AnswersWholeType) : null;

  IReadOnlyList<JsonElement> IRawInnerComposite.InnerPayloads => InnerPayloads;

  IReadOnlyList<string> IRawInnerComposite.InnerTypeNames => InnerTypeNames;

  IReadOnlyList<Guid>? IRawInnerComposite.InnerStreamIds => InnerStreamIds is { Count: > 0 } ? InnerStreamIds : null;
}
