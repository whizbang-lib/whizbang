// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Whizbang.Core.Policies;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Observability;

/// <summary>
/// Wraps a message with metadata for routing, tracing, and debugging.
/// Carries context across network boundaries and through the entire execution pipeline.
/// </summary>
/// <typeparam name="TMessage">The type of the message payload</typeparam>
/// <docs>fundamentals/persistence/observability</docs>
/// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_Constructor_SetsAllPropertiesAsync</tests>
/// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_RequiresAtLeastOneHopAsync</tests>
public class MessageEnvelope<TMessage> : IMessageEnvelope<TMessage> {
  /// <summary>
  /// Envelope schema version. Defaults to 1.
  /// </summary>
  /// <docs>fundamentals/dispatcher/routing#envelope-versioning</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeVersionTests.cs</tests>
  [JsonPropertyName("v")]
  public int Version { get; init; } = 1;

  /// <summary>
  /// Context describing how this message was dispatched (mode + source).
  /// Required for new envelopes. An envelope with no dispatch context (a v1 envelope, or an occurrence the temporal
  /// engine fires) has the v1 context, Outbox from Local, the original cascade behavior. The setter keeps it when it
  /// is given null: the .NET 10 System.Text.Json source generator assigns every required member again after the
  /// constructor, from the same arguments, so an absent "dc" reached here as null over the constructor's default
  /// and every receptor stage that reads the dispatch mode threw (#3276).
  /// </summary>
  /// <docs>fundamentals/dispatcher/routing#dispatch-context</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeVersionTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/MessageEnvelopeVersionTests.cs:V1Envelope_RequiredMembersReassignedFromAbsentArguments_KeepsTheDefaultDispatchContextAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ScheduleOccurrenceIdSqlTests.cs:AScheduledFire_IsReadByTheOutboxDrain_WithTheV1DispatchContextAsync</tests>
  [JsonPropertyName("dc")]
  public required MessageDispatchContext DispatchContext {
    get => _dispatchContext;
    init => _dispatchContext = value ?? _v1DispatchContext;
  }

  // Assigned by the required setter on every construction path; the v1 context until then.
  private readonly MessageDispatchContext _dispatchContext = _v1DispatchContext;

  // One instance for every v1 envelope: the context is an immutable record (init-only members), so sharing it shares
  // no state, and an envelope does not allocate a context only for the setter to replace it.
  private static readonly MessageDispatchContext _v1DispatchContext = new() {
    Mode = Dispatch.DispatchModes.Outbox,
    Source = Messaging.MessageSource.Local
  };

  /// <summary>
  /// Unique identifier for this specific message.
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_Constructor_SetsAllPropertiesAsync</tests>
  [JsonPropertyName("id")]
  public required MessageId MessageId { get; init; }

  /// <summary>
  /// The actual message payload (strongly-typed).
  /// Also implements IMessageEnvelope.Payload as object for heterogeneous collections.
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_Constructor_SetsAllPropertiesAsync</tests>
  [JsonPropertyName("p")]
  public required TMessage Payload { get; set; }

  /// <summary>
  /// Explicit implementation of non-generic Payload property.
  /// Returns the same Payload instance, boxed if necessary.
  /// </summary>
  [JsonIgnore]
  object IMessageEnvelope.Payload => Payload!;

  /// <summary>
  /// Hops this message has taken through the system.
  /// Each hop records routing, scope delta, metadata, caller information, and policy decisions.
  /// Hops are additive-only (immutable once added).
  /// At least one hop is required (the originating hop).
  /// </summary>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_RequiresAtLeastOneHopAsync</tests>
  [JsonPropertyName("h")]
  public required List<MessageHop> Hops { get; init; }

  /// <summary>
  /// Per-receptor invocation records captured after each receptor fires against this
  /// envelope. Parallel to <see cref="Hops"/>. Used by
  /// <see cref="Messaging.IReceptorDedupStore"/> to enforce "exactly once per receptor
  /// per message". Nullable: envelopes deserialized before this field existed roundtrip
  /// without it, and fresh envelopes only allocate the list when the first record is
  /// recorded.
  /// </summary>
  /// <remarks>
  /// NOT consulted by security, scope, source-service, or trace-context extraction —
  /// those walk <see cref="Hops"/> only.
  /// </remarks>
  /// <docs>fundamentals/receptors/exactly-once-firing</docs>
  [JsonPropertyName("rin")]
  public List<ReceptorInvocationRecord>? ReceptorInvocations {
    get => Volatile.Read(ref _receptorInvocations);
    set => Volatile.Write(ref _receptorInvocations, value);
  }

  private List<ReceptorInvocationRecord>? _receptorInvocations;

  /// <summary>
  /// Slice 26 — service_id of the service that originated this event in its event store.
  /// Set at outbox-publish time by joining to <c>wh_service_config</c> (or to
  /// <c>wh_event_store.origin_service_id</c> for 1:1 forwarded events). Downstream
  /// consumers persist this into <c>wh_inbox.source_service_id</c> and use it as
  /// part of the per-source cursor key.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  [JsonPropertyName("sid")]
  public Guid SourceServiceId { get; init; }

  /// <summary>
  /// Slice 26 — the commit_sequence value the source service stamped for this event.
  /// Monotonic only within the same <see cref="SourceServiceId"/>. Downstream consumers
  /// compare against their cached cursor per source to detect inversions.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  [JsonPropertyName("sseq")]
  public long SourceCommitSequence { get; init; }

  /// <summary>
  /// The version the origin's store appended this event at in its stream (#2800): the event's position in its stream at
  /// <see cref="SourceServiceId"/>, assigned in the transaction that appended it and so known before the commit-order
  /// stamper reaches the row. Every event a producer of this release publishes carries it, whatever its
  /// <see cref="Messaging.SequenceIntegrity"/>: an event published before its stamp (<see cref="SourceCommitSequence"/>
  /// zero) is still placed in its origin's order by it. Null for an event from an older producer, or a message that is
  /// not an event; omitted from the wire when null, so such a wire reads as before.
  /// </summary>
  /// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeOriginVersionWireTests.cs</tests>
  [JsonPropertyName("sver")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public long? SourceStreamVersion { get; init; }

  /// <summary>
  /// #2832: a fingerprint of the inputs this message's id was derived from, so a store that finds the id already written
  /// can tell a retry of the same emission from a different emission that derived the same id. Stamped where the
  /// envelope is serialized for storage or the wire, from the derivation the dispatcher recorded (see
  /// <c>DerivationFingerprints</c>); null for a minted id, a carried one, or an older producer, and omitted from the
  /// wire when null, so such a wire reads as before.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeDerivationFingerprintWireTests.cs</tests>
  [JsonPropertyName("dfp")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public int? DerivationFingerprint { get; init; }

  /// <summary>
  /// #3216: for an ordinary composite, each child's commit sequence at <see cref="SourceServiceId"/>, by the child's
  /// ordinal in the composite (zero where the child has none: a null inner, a child the origin had not stamped yet, or one
  /// it does not hold). A composite has no row in its origin's event store, so it carries no position of its own; its
  /// children do, under the ids every receiver derives for them, and the drain reads them back so a receiver stores each
  /// child at its origin's position. Null for every other message and for a composite from an older producer, and omitted
  /// from the wire when null, so such a wire reads as before. Settable, as the drain stamps it on the envelope it rebuilds
  /// for the wire once the store has answered.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeInnerSourcePositionsWireTests.cs</tests>
  [JsonPropertyName("iseq")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public List<long>? InnerSourceCommitSequences { get; set; }

  /// <summary>
  /// #3216: for an ordinary composite, the version each child was appended at in its stream at
  /// <see cref="SourceServiceId"/>, by ordinal (zero where the child has none); see <see cref="InnerSourceCommitSequences"/>.
  /// Known from the append, so it places a child its origin had not stamped yet. Omitted from the wire when null.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopeInnerSourcePositionsWireTests.cs</tests>
  [JsonPropertyName("iver")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public List<long>? InnerSourceStreamVersions { get; set; }

  /// <inheritdoc />
  [JsonPropertyName("cv")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public MessageContractStamp? Contract { get; set; }

  IReadOnlyList<long>? IMessageEnvelope.InnerSourceCommitSequences => InnerSourceCommitSequences;

  IReadOnlyList<long>? IMessageEnvelope.InnerSourceStreamVersions => InnerSourceStreamVersions;

  /// <summary>
  /// Slice 26 — optional causality reference. Populated when this event was emitted
  /// in response to another event (e.g., a handler reacted to an upstream event and
  /// emitted a new one). Forensic only; NOT consulted by cursor logic — projection
  /// authors must write idempotent, source-independent apply logic.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  [JsonPropertyName("cbid")]
  public Guid? CausedByServiceId { get; init; }

  /// <summary>
  /// Slice 26 — companion to <see cref="CausedByServiceId"/>. The upstream event's
  /// <see cref="SourceCommitSequence"/>.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  [JsonPropertyName("cbseq")]
  public long? CausedByCommitSequence { get; init; }

  /// <summary>
  /// For an order-critical event (<see cref="Messaging.SequenceIntegrity.UntilStamped"/>), the commit sequence its
  /// producer stamped on the previous event of its stream that went out carrying its own sequence; null for every
  /// other event (#1627). A receiver that consumes <see cref="PredecessorType"/> holds this event, for a bounded time,
  /// until an event of <see cref="SourceServiceId"/> at this position has arrived. Omitted from the wire when null, so
  /// the normal flow carries nothing new, and a wire without it (an older producer) reads as the normal flow.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopePredecessorWireTests.cs</tests>
  [JsonPropertyName("pseq")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public long? PredecessorCommitSequence { get; init; }

  /// <summary>
  /// The type of the event <see cref="PredecessorCommitSequence"/> names, in the assembly-qualified wire form; null when
  /// it names none (#1627). Omitted from the wire when null.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EnvelopePredecessorWireTests.cs</tests>
  [JsonPropertyName("ptyp")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? PredecessorType { get; init; }

  /// <summary>
  /// The <c>wh_event_store.commit_sequence</c> value stamped by THIS database's stamper when
  /// the event was written locally. Distinct from <see cref="SourceCommitSequence"/>, which
  /// belongs to the originating service; <c>LocalCommitSequence</c> is the consuming database's
  /// own monotonic stamp and is what the perspective runner's idempotency filter compares
  /// against <see cref="Lenses.PerspectiveMetadata.CommitSequence"/>. Populated by event-store
  /// reads (<c>ReadPolymorphicAsync</c>, <c>DeserializeStreamEvents</c>) when the row's
  /// <c>commit_sequence</c> column is non-null; null for in-memory stores or rows the
  /// stamper hasn't caught up to. NOT serialized — derived from the local row at read time.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  [System.Text.Json.Serialization.JsonIgnore]
  public long? LocalCommitSequence { get; set; }

  /// <summary>
  /// The id this envelope's message is stored under when that differs from <see cref="MessageId"/>: a send that
  /// is also handled here keeps an id of its own for the local run (so what the handler emits orders after its
  /// cause), and a local run of a returned message builds an envelope for the result it cascades. What the
  /// handler emits names this id as its cause. NOT serialized.
  /// </summary>
  /// <docs>fundamentals/messages/cascade-context#returned-message-lineage</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/EmissionCauseTests.cs</tests>
  internal MessageId? StoredMessageId { get; set; }

  /// <inheritdoc />
  MessageId IMessageEnvelope.EmissionCause => StoredMessageId ?? MessageId;

  /// <summary>
  /// The event's position in its stream, the <c>wh_event_store.version</c> the local store assigned when it appended
  /// the event. Unlike <see cref="LocalCommitSequence"/>, which records when the stamper reached the row, this is the
  /// order the stream was actually written in: a row stamped after the fact can carry a commit sequence below an
  /// earlier version's (#1352). Populated by event-store reads that know the column; null otherwise. NOT serialized,
  /// derived from the local row at read time.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives#rebuild</docs>
  [System.Text.Json.Serialization.JsonIgnore]
  public long? LocalStreamVersion { get; set; }

  /// <summary>
  /// True when the event is the first in its stream on the local store: the event at version 1, or at version 0 for a
  /// stream whose numbering began there (a version-1 event of a stream that also holds a version 0 is not first).
  /// Decided by the read from the event's own position, never by a perspective row, so every replay of the stream reads
  /// the same answer; the perspective runner hands it to an <c>Apply</c> as
  /// <see cref="Perspectives.ApplyContext.IsFirstEventInStream"/> (#1878). False when the read does not know the
  /// event's position. NOT serialized, derived from the local rows at read time.
  /// </summary>
  /// <docs>fundamentals/perspectives/perspectives-with-actions#no-row-contract</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FirstEventInStreamTests.cs:TheInMemoryStore_MarksOnlyTheStreamsFirstEventAsync</tests>
  [System.Text.Json.Serialization.JsonIgnore]
  public bool IsFirstInLocalStream { get; set; }

  /// <summary>
  /// Per perspective, the commit sequence of the cursor's event this event follows in the stream's order although it was
  /// stored below it (#2933), as the drain fetch judged it (<c>StreamEventData.FollowsCursorAt</c>); null when no
  /// perspective's fetch did. The perspective runner applies such an event, neither dropping it as applied nor rewinding
  /// for it, only when the value is the commit sequence its row records. NOT serialized, derived at read time.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#after-the-cursor-in-its-origins-order</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/FollowsCursorOrderTests.cs</tests>
  [System.Text.Json.Serialization.JsonIgnore]
  internal IReadOnlyDictionary<string, long>? FollowsCursorAt { get; set; }

  /// <inheritdoc />
  [System.Text.Json.Serialization.JsonIgnore]
  public Messaging.EventFlags Flags { get; init; } = Messaging.EventFlags.None;

  /// <summary>
  /// Logical service identity this message is directed at (<see cref="IMessageEnvelope.Target"/>);
  /// <c>null</c> = broadcast. Serialized as <c>tgt</c> and omitted when null so undirected
  /// envelopes pay zero wire cost. Settable: the directed publisher (re-delivery pump, manifest
  /// responder) stamps it on an already-built envelope.
  /// </summary>
  /// <docs>fundamentals/messaging/directed-messages</docs>
  [JsonPropertyName("tgt")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public string? Target { get; set; }

  /// <summary>
  /// Stream-integrity Phase S: state-only delivery marker — build state, never fire trigger
  /// receptors. Omitted from the wire when false (the overwhelmingly common case).
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  [JsonPropertyName("sto")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool StateOnly { get; set; }

  /// <summary>
  /// A repaired event this service can prove it never handled: only receptors declared
  /// <see cref="Messaging.RunOnRepairAttribute"/> run for it (#2273). Set by the receive-side fan-out of a redelivery
  /// bundle on the child rows it stores, so it rides the stored envelope, never a producer's wire. Omitted when false.
  /// </summary>
  /// <docs>resilience/stream-integrity#repaired-events-and-receptors</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepairedEnvelopeRoundTripTests.cs</tests>
  [JsonPropertyName("rep")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public bool Repaired { get; set; }

  /// <summary>
  /// The priority the producer declared (lower is more urgent; 0 = not declared). One small field on the
  /// wire, omitted when undeclared. The consumer decides the effective number at its receive boundary.
  /// </summary>
  /// <docs>fundamentals/messaging/message-priority#the-number-and-the-bucket</docs>
  [JsonPropertyName("pri")]
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
  public int Priority { get; set; }

  /// <summary>
  /// The dispatch's own payload limit (<c>DispatchOptions.WithMaxPayloadBytes</c>), carried from the dispatch
  /// call to the point where the envelope is serialized. Never serialized: the limit is the producer's.
  /// </summary>
  [JsonIgnore]
  internal long? PayloadLimitOverride {
    get => _overrides?.PayloadLimit;
    set {
      if (value is not null || _overrides is not null) {
        (_overrides ??= new()).PayloadLimit = value;
      }
    }
  }

  /// <summary>
  /// The dispatch's own sequence integrity (<c>DispatchOptions.WithSequenceIntegrity</c>), carried from the dispatch
  /// call to the point where the outbox row is built. Never serialized: the setting is the origin's.
  /// </summary>
  [JsonIgnore]
  internal Messaging.SequenceIntegrity? SequenceIntegrityOverride {
    get => _overrides?.SequenceIntegrity;
    set {
      if (value is not null || _overrides is not null) {
        (_overrides ??= new()).SequenceIntegrity = value;
      }
    }
  }

  /// <summary>The dispatch's own bounded hold time, carried as <see cref="SequenceIntegrityOverride"/> is.</summary>
  [JsonIgnore]
  internal TimeSpan? SequenceHoldTimeOverride {
    get => _overrides?.SequenceHoldTime;
    set {
      if (value is not null || _overrides is not null) {
        (_overrides ??= new()).SequenceHoldTime = value;
      }
    }
  }

  // What one dispatch set for its own message. Hardly any does, so an envelope holds one reference for all of it.
  private DispatchOverrides? _overrides;

  /// <summary>
  /// Parameterless constructor for object initializer syntax.
  /// </summary>
  public MessageEnvelope() {
  }

  /// <summary>
  /// Constructor for JSON deserialization with backward compatibility.
  /// V1 envelopes missing version/dispatchContext get safe defaults.
  /// </summary>
  [System.Text.Json.Serialization.JsonConstructor]
  [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
  public MessageEnvelope(
    MessageId messageId,
    TMessage payload,
    List<MessageHop> hops,
    int version = 1,
    MessageDispatchContext? dispatchContext = null) {
    MessageId = messageId;
    Payload = payload;
    Hops = hops;
    Version = version;
    // v1 envelopes (pre-DispatchContext) take the v1 context; the setter supplies it for a null.
    // Explicit fallback tests: tests/Whizbang.Core.Tests/Observability/MessageEnvelopeVersionTests.cs
    DispatchContext = dispatchContext!;
  }

  /// <summary>
  /// A view of an envelope built for an <see cref="object"/> payload, typed as the message's own type, for
  /// code that looks the envelope up by the message's type (an event-store append inside a receptor). It
  /// shares the hop and receptor-invocation lists, so a hop or record added through either is seen by both
  /// (#1410 follow-up).
  /// </summary>
  internal static MessageEnvelope<TMessage> RetypedFrom(MessageEnvelope<object> source, TMessage payload) => new() {
    Version = source.Version,
    DispatchContext = source.DispatchContext,
    MessageId = source.MessageId,
    Payload = payload,
    Hops = source.Hops,
    ReceptorInvocations = source.GetOrCreateReceptorInvocations(),
    SourceServiceId = source.SourceServiceId,
    SourceCommitSequence = source.SourceCommitSequence,
    CausedByServiceId = source.CausedByServiceId,
    CausedByCommitSequence = source.CausedByCommitSequence,
    PredecessorCommitSequence = source.PredecessorCommitSequence,
    PredecessorType = source.PredecessorType,
    SourceStreamVersion = source.SourceStreamVersion,
    Contract = source.Contract,
    LocalCommitSequence = source.LocalCommitSequence,
    LocalStreamVersion = source.LocalStreamVersion,
    Flags = source.Flags,
    Target = source.Target,
    StateOnly = source.StateOnly,
    Repaired = source.Repaired,
    Priority = source.Priority,
    PayloadLimitOverride = source.PayloadLimitOverride,
    SequenceIntegrityOverride = source.SequenceIntegrityOverride,
    SequenceHoldTimeOverride = source.SequenceHoldTimeOverride,
  };

  /// <summary>
  /// Adds a hop to the message's journey.
  /// Called automatically during message processing to track where the message has been.
  /// </summary>
  /// <param name="hop">The hop to add</param>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_AddHop_AddsHopToListAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_AddHop_MaintainsOrderedListAsync</tests>
  public void AddHop(MessageHop hop) {
    Hops.Add(hop);
  }

  /// <summary>
  /// Returns <see cref="ReceptorInvocations"/>, allocating and assigning an empty list
  /// if it is currently null. Used by <see cref="Messaging.EnvelopeReceptorDedupStore"/>.
  /// </summary>
  public List<ReceptorInvocationRecord> GetOrCreateReceptorInvocations() =>
    ReceptorInvocationLog.GetOrCreate(ref _receptorInvocations, _newReceptorInvocations);

  private static readonly Func<List<ReceptorInvocationRecord>> _newReceptorInvocations = static () => [];

  /// <summary>
  /// Gets the current topic by walking backwards through current message hops until a non-null value is found.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The topic from the most recent current hop, or null if no hops have a topic</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentTopic_ReturnsNull_WhenNoHopsHaveTopicAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentTopic_ReturnsMostRecentNonNullTopicAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentTopic_IgnoresCausationHopsAsync</tests>
  public string? GetCurrentTopic() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      if (Hops[i].Type == HopType.Current && !string.IsNullOrEmpty(Hops[i].Topic)) {
        return Hops[i].Topic;
      }
    }
    return null;
  }

  /// <summary>
  /// Gets the current stream key by walking backwards through current message hops until a non-null value is found.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The stream key from the most recent current hop, or null if no hops have a stream key</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentStreamId_ReturnsNull_WhenNoHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentStreamId_ReturnsMostRecentNonNullStreamIdAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentStreamId_IgnoresCausationHopsAsync</tests>
  public string? GetCurrentStreamId() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      if (Hops[i].Type == HopType.Current && !string.IsNullOrEmpty(Hops[i].StreamId)) {
        return Hops[i].StreamId;
      }
    }
    return null;
  }

  /// <summary>
  /// Gets the current partition index by walking backwards through current message hops until a non-null value is found.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The partition index from the most recent current hop, or null if no hops have a partition index</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentPartitionIndex_ReturnsNull_WhenNoHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentPartitionIndex_ReturnsMostRecentNonNullValueAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentPartitionIndex_IgnoresCausationHopsAsync</tests>
  public int? GetCurrentPartitionIndex() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      if (Hops[i].Type == HopType.Current && Hops[i].PartitionIndex.HasValue) {
        return Hops[i].PartitionIndex;
      }
    }
    return null;
  }

  /// <summary>
  /// Gets the current sequence number by walking backwards through current message hops until a non-null value is found.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The sequence number from the most recent current hop, or null if no hops have a sequence number</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSequenceNumber_ReturnsNull_WhenNoHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSequenceNumber_ReturnsMostRecentNonNullValueAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSequenceNumber_IgnoresCausationHopsAsync</tests>
  public long? GetCurrentSequenceNumber() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      if (Hops[i].Type == HopType.Current && Hops[i].SequenceNumber.HasValue) {
        return Hops[i].SequenceNumber;
      }
    }
    return null;
  }

  /// <summary>
  /// Gets the current scope by walking forward through current message hops and merging deltas.
  /// Each hop's ScopeDelta is applied to build the full ScopeContext.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The merged ScopeContext from all current hops, or null if no hops have scope deltas</returns>
  /// <tests>tests/Whizbang.Core.Integration.Tests/Observability/ScopeDeltaIntegrationTests.cs</tests>
  public ScopeContext? GetCurrentScope() {
    // Defensive: Handle null or empty hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    // Walk forwards through current hops, applying each delta
    return Hops
      .Where(h => h.Type == HopType.Current)
      .Select(hop => hop.Scope)
      .Where(scope => scope != null)
      .Aggregate((ScopeContext?)null, (current, scope) => scope!.ApplyTo(current));
  }

  /// <summary>
  /// Gets the current security context by walking backwards through current message hops until a non-null value is found.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>The security context from the most recent current hop, or null if no hops have a security context</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSecurityContext_ReturnsNull_WhenNoHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSecurityContext_ReturnsMostRecentNonNullValueAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentSecurityContext_IgnoresCausationHopsAsync</tests>
  [Obsolete("Use GetCurrentScope() instead. This method returns the old SecurityContext type.")]
  public SecurityContext? GetCurrentSecurityContext() {
    // Defensive: Handle null or empty hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      // Return a simple SecurityContext from the first hop's scope for backwards compatibility.
      // GetCurrentScope aggregates these same current hops and ScopeContext.Scope is a required,
      // non-nullable member, so a hop that carries a scope always yields one here — the test is
      // part of the condition rather than a second exit nothing can take.
      if (Hops[i].Type == HopType.Current && Hops[i].Scope != null && GetCurrentScope() is { } scope) {
        return new SecurityContext {
          UserId = scope.Scope.UserId,
          TenantId = scope.Scope.TenantId
        };
      }
    }
    return null;
  }

  /// <summary>
  /// Gets the message timestamp from the first hop.
  /// Every message originates somewhere, so the first hop's timestamp is the message timestamp.
  /// </summary>
  /// <returns>The timestamp of the first hop</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetMessageTimestamp_ReturnsFirstHopTimestampAsync</tests>
  public DateTimeOffset GetMessageTimestamp() {
    return Hops?.Count > 0 ? Hops[0].Timestamp : DateTimeOffset.UtcNow;
  }

  /// <summary>
  /// Gets the correlation ID from the first hop.
  /// The first hop establishes the correlation context for the entire message flow.
  /// </summary>
  /// <returns>The correlation ID from the first hop, or null if not set</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_Constructor_SetsAllPropertiesAsync</tests>
  public CorrelationId? GetCorrelationId() {
    return Hops?.Count > 0 ? Hops[0].CorrelationId : null;
  }

  /// <summary>
  /// Gets the causation ID from the first hop.
  /// The first hop establishes what message caused this message to be created.
  /// </summary>
  /// <returns>The causation ID from the first hop, or null if not set</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_Constructor_SetsAllPropertiesAsync</tests>
  public MessageId? GetCausationId() {
    return Hops?.Count > 0 ? Hops[0].CausationId : null;
  }

  /// <summary>
  /// Gets a specific metadata value by walking backwards through current message hops until the key is found.
  /// Later hops override earlier hops for the same key.
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <param name="key">The metadata key to retrieve</param>
  /// <returns>The JsonElement value from the most recent current hop that has this key, or null if not found</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetMetadata_ReturnsNull_WhenKeyNotFoundAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetMetadata_ReturnsLatestValue_WhenKeyExistsInMultipleHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetMetadata_IgnoresCausationHopsAsync</tests>
  public JsonElement? GetMetadata(string key) {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return null;
    }

    for (int i = Hops.Count - 1; i >= 0; i--) {
      if (Hops[i].Type == HopType.Current && Hops[i].Metadata != null && Hops[i].Metadata!.TryGetValue(key, out var value)) {
        return value;
      }
    }
    return null;
  }

  /// <summary>
  /// Gets all metadata by stitching together metadata from all current message hops.
  /// Later hops override earlier hops for the same key (dictionary merge).
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>A dictionary containing all metadata with later hops taking precedence</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllMetadata_StitchesAllMetadataAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllMetadata_ReturnsEmpty_WhenNoHopsHaveMetadataAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllMetadata_IgnoresCausationHopsAsync</tests>
  public IReadOnlyDictionary<string, JsonElement> GetAllMetadata() {
    var result = new Dictionary<string, JsonElement>();

    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return result;
    }

    // Walk forwards through current hops only, later hops override earlier ones
    // S3267: Multi-statement loop body — LINQ would reduce readability
#pragma warning disable S3267
    foreach (var hop in Hops.Where(h => h.Type == HopType.Current)) {
      if (hop.Metadata != null) {
        foreach (var kvp in hop.Metadata) {
          result[kvp.Key] = kvp.Value;
        }
      }
    }
#pragma warning restore S3267

    return result;
  }

  /// <summary>
  /// Gets all policy decisions by stitching together decisions from all current message hops.
  /// Returns decisions in chronological order (first hop to last hop).
  /// Filters to only HopType.Current hops (ignores causation hops).
  /// </summary>
  /// <returns>A list containing all policy decisions across all current hops</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_ReturnsEmpty_WhenNoHopsHaveTrailsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_ReturnsSingleHopDecisionsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_StitchesDecisionsAcrossMultipleHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_MaintainsChronologicalOrderAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_SkipsHopsWithoutTrailsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetAllPolicyDecisions_IgnoresCausationHopsAsync</tests>
  public IReadOnlyList<PolicyDecision> GetAllPolicyDecisions() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return [];
    }

    // Walk forwards through current hops only to maintain chronological order
    return [.. Hops
      .Where(h => h.Type == HopType.Current && h.Trail != null)
      .SelectMany(hop => hop.Trail!.Decisions)];
  }

  /// <summary>
  /// Gets all causation hops (hops from the parent/causation message).
  /// These provide distributed tracing context showing what led to this message.
  /// Returns hops in the order they appear in the list.
  /// </summary>
  /// <returns>A list containing all causation hops</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCausationHops_ReturnsEmpty_WhenNoCausationHopsAsync</tests>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCausationHops_ReturnsOnlyCausationHopsAsync</tests>
  public IReadOnlyList<MessageHop> GetCausationHops() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return [];
    }

    return [.. Hops.Where(h => h.Type == HopType.Causation)];
  }

  /// <summary>
  /// Gets all current message hops (excluding causation hops).
  /// Returns hops in the order they appear in the list.
  /// </summary>
  /// <returns>A list containing all current message hops</returns>
  /// <tests>tests/Whizbang.Observability.Tests/MessageTracingTests.cs:MessageEnvelope_GetCurrentHops_ReturnsOnlyCurrentHopsAsync</tests>
  public IReadOnlyList<MessageHop> GetCurrentHops() {
    // Defensive: Handle null or empty Hops gracefully
    if (Hops == null || Hops.Count == 0) {
      return [];
    }

    return [.. Hops.Where(h => h.Type == HopType.Current)];
  }
}

/// <summary>The limits one dispatch gave its own message, which its options carry and no other message has.</summary>
internal sealed class DispatchOverrides {
  /// <summary>The largest payload, in bytes.</summary>
  public long? PayloadLimit { get; set; }

  /// <summary>How strictly the event's order is kept.</summary>
  public Messaging.SequenceIntegrity? SequenceIntegrity { get; set; }

  /// <summary>How long a receiver holds the event for the one before it.</summary>
  public TimeSpan? SequenceHoldTime { get; set; }
}
