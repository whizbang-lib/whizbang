// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Bitmask categorizing events on the event store and on transport
/// (outbox / inbox). One column (<c>flags INTEGER NOT NULL DEFAULT 0</c>)
/// per row replaces multiple per-category boolean columns — new event
/// categories ship by adding a new flag value, no schema migration
/// required.
/// </summary>
/// <remarks>
/// <para>
/// Whizbang's framework dispatch checks specific flag combinations to
/// route events through the right path. The
/// <see cref="Collective"/> flag fires the collective-event apply
/// pipeline; the <see cref="Composite"/> flag fires the per-stream
/// expansion at the transport boundary. An event with no flags set
/// (<see cref="None"/>) is a regular per-stream event.
/// </para>
/// <para>
/// <strong>Why a bitmask, not booleans:</strong> two booleans
/// (<c>is_collective</c>, <c>is_composite</c>) couldn't be extended
/// without another schema migration. A bitmask defers that decision —
/// adding <c>Compensating</c> or <c>Migrating</c> tomorrow costs zero
/// migrations. Postgres handles bitwise ops at index speed
/// (<c>WHERE (flags &amp; 1) = 1</c>).
/// </para>
/// <para>
/// <strong>Multiple flags coexist:</strong> a single event can be both
/// composite and another category in the future. The framework only
/// inspects the specific flag it cares about at each dispatch site,
/// rather than treating the value as a discriminated enum.
/// </para>
/// <para>
/// <strong>Two kinds of flag — the extension convention.</strong> Values fall into two groups:
/// <em>category</em> flags describe what an event <em>is</em> (<see cref="Collective"/>,
/// <see cref="Composite"/>); <em>treatment</em> flags tell the framework to bypass or alter some
/// functionality for an event (<see cref="NoRebroadcast"/> is the first). Treatment flags are
/// <strong>not composite-specific</strong> — any event can carry one. The convention for adding a new
/// treatment flag:
/// </para>
/// <list type="number">
///   <item><description>Add the bit here (next free position) and ship it <strong>with the gate that reads it</strong> — a flag with no gate is dead code.</description></item>
///   <item><description>Let an event opt in by a <strong>marker interface</strong> (the builders already derive <see cref="Composite"/>/<see cref="Collective"/> via <c>payload is IXxxEvent</c>) for a type-level treatment, or by setting <see cref="Observability.IMessageEnvelope.Flags"/> on the envelope for a <strong>per-instance</strong> treatment.</description></item>
///   <item><description>Composites <strong>propagate</strong> their treatment flags to fan-out children (today the child stamp carries <see cref="NoRebroadcast"/>; extend that line when a composite should pass a new flag down).</description></item>
/// </list>
/// </remarks>
/// <docs>fundamentals/messaging/composite-events#treatment-flags</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventFlagsTransportTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/NoRebroadcastGuardTests.cs</tests>
[Flags]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "EventFlags is the natural name for the [Flags] enum stored in the wh_event_store / wh_outbox / wh_inbox 'flags' column. CA1711's 'Flags' suffix rule is exactly the case where the suffix carries semantic meaning that the rule was not designed for.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2344:Enumeration type names should not have Flags or Enum suffixes", Justification = "Public API; the rename is scheduled with the other 1.0 breaking changes.")]
public enum EventFlags {
  /// <summary>Regular per-stream event. No special handling.</summary>
  None = 0,

  /// <summary>
  /// Event is a collective mutation — descriptor for "apply this
  /// mutation to every row in the scope." Dispatched through
  /// <c>ICollectiveDispatcher</c> instead of the per-stream Apply path.
  /// </summary>
  Collective = 1 << 0,

  /// <summary>
  /// Event is a wire-only composite envelope — multiple inner events
  /// bundled into one transport hop. The receiver expands it before the
  /// inbox stores anything.
  /// </summary>
  Composite = 1 << 1,

  /// <summary>
  /// Per-instance marker on a fan-out child: this message is confined to the inbox → event-store →
  /// local-processing path and MUST NOT be re-broadcast. Composite fan-out stamps every child with this
  /// flag; the outbox-enqueue boundary hard-checks it and drops any flagged message, turning "children
  /// never outbox" into an enforced invariant on top of hop-based echo suppression (defense-in-depth).
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events#no-rebroadcast</docs>
  NoRebroadcast = 1 << 2,

  /// <summary>
  /// Lifecycle flag: this event is <strong>ephemeral</strong> — a <em>self-destructing</em> StateBased event
  /// (event-driven, not a durable Sourced fact). Derived at dispatch from the compile-time <c>[Ephemeral]</c>
  /// authority (via <see cref="IEphemeralModeResolver"/> / the <c>IEphemeralEvent</c> marker) and persisted on
  /// <c>wh_event_store.flags</c>. The emit chain reads <c>(flags &amp; 8) = 8</c> to offload the event body to
  /// <c>wh_event_body</c>, and the consumption-gated reaper reads it to know which bodies are eligible for
  /// deletion. This is the <strong>self-destruct</strong> signal (the reaper), distinct from the
  /// <strong>StateBased</strong> "not replayed" signal that the rebuild/rewind guards use — see
  /// <see cref="Compacted"/> and <see cref="IsStateBased"/>.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Ephemeral = 1 << 3,

  /// <summary>
  /// Lifecycle flag: this event is <strong>compacted</strong> — a <em>permanent</em> StateBased event (E3
  /// Tier-2). It is the authoritative carry-forward origin at a state-based stream's head: not replayed from
  /// the log (like ephemeral), but <strong>never reaped</strong> (unlike ephemeral) — it is the source of
  /// truth. The reaper (keyed on <see cref="Ephemeral"/>) never touches it; the rebuild/rewind guards (keyed
  /// on StateBased = <c>Ephemeral | Compacted</c>) refuse to replay it. See <see cref="IsStateBased"/>.
  /// </summary>
  /// <docs>fundamentals/events/ephemeral-events</docs>
  Compacted = 1 << 4,

  /// <summary>
  /// Treatment flag: this event was declared <strong>at-most-once</strong> (a schedule occurrence whose
  /// schedule uses <c>ScheduleDeliveryGuarantee.AtMostOnce</c>), so nothing owes it to anyone. The stream and
  /// epoch digests, the integrity checkpoint counts and the re-delivery selection all leave it out
  /// (<c>(flags &amp; 32) = 0</c>): a consumer that never received it is not missing it, and sending it again
  /// is the one thing its guarantee forbids. The occurrence spawn sets it on the outbox row and the emit chain
  /// copies it to <c>wh_event_store.flags</c>. It does not change replay: the event stays in the log.
  /// </summary>
  /// <docs>resilience/stream-integrity</docs>
  AtMostOnce = 1 << 5,

  /// <summary>
  /// Treatment flag: this event <strong>ends its stream</strong>. Its type carries
  /// <see cref="Attributes.TerminalEventAttribute"/>, which the message-type catalog generator registers, so the flag is
  /// stamped without reflection on every path that stores the event (the outbox, the inbox and a direct append). Storing
  /// it seals the stream in the same transaction (<c>wh_stream_lifecycle.state = 'Sealed'</c>), and every later append to
  /// the stream is refused. Read only on a Sourced event: an ephemeral event or a compaction origin
  /// (<c>(flags &amp; 24) &lt;&gt; 0</c>) has no lifecycle row to seal, so the flag does nothing there.
  /// </summary>
  /// <docs>fundamentals/events/stream-end-of-life#terminal-events</docs>
  Terminal = 1 << 6,

  /// <summary>
  /// Treatment flag: this event is <strong>superseding</strong> (latest wins). Its type carries
  /// <see cref="Attributes.SupersedingAttribute"/>, which the message-type catalog generator registers, so the flag is
  /// stamped without reflection on every path that stores the event, with the event's key
  /// (<see cref="Attributes.SupersedingKeyAttribute"/>) in <c>wh_event_store.supersede_key</c>. Once a newer event of the
  /// same type and key is stored on its stream and every consumer has processed it, maintenance gives an event carrying
  /// it the treatment of its type's layout (<see cref="Lifecycle.SupersedeLayout"/>, #2435): it keeps it whole, keeps its
  /// envelope and gives up its body, or removes it. It is not StateBased (<see cref="EventFlagsExtensions.IsStateBased"/>):
  /// the newest event of each key stays in the log, so a rebuild or a rewind replays it.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events</docs>
  Superseding = 1 << 7,

  /// <summary>
  /// Treatment flag: an operator <strong>excluded this event from integrity checks</strong> (#2588). Set only on a
  /// received event (history recorded under another origin), only by <c>IIntegrityExclusions</c>, never by a writer or
  /// the wire. The SQL eligibility rule (version 2) reads <c>(flags &amp; 256) = 0</c>, so every stream digest, sealed
  /// epoch, held fold and checkpoint count leaves the event out, and the comparison removes it from the origin's answer
  /// too. It does not change replay: the event stays in the log and its perspectives keep it. Reversed by unexcluding.
  /// </summary>
  /// <docs>resilience/integrity-exclusions</docs>
  IntegrityExcluded = 1 << 8,

  /// <summary>
  /// Provenance flag: this received event came in a redelivery bundle its <strong>writer answered</strong> about its own
  /// events (#2867). A redelivery child's stored first hop is the bundle's lineage hop, which names the service that
  /// answered; with this flag that name is the writer's, so the origin correction counts it like any writer's first hop
  /// instead of giving the event to the owner of its type's namespace. Set by the receiver from the bundle's
  /// <c>AnsweredByWriter</c>, and by the correction on a child it returns to the service that answered it once the
  /// owner disowned it. Not read by any eligibility rule.
  /// </summary>
  /// <docs>resilience/stream-integrity#the-first-hop-names-the-origin</docs>
  AnsweredByWriter = 1 << 9,

  /// <summary>
  /// Storage flag: this event's <strong>body is not inline</strong> (#2435). Its body row holds a locator
  /// (<see cref="EventBodyLocatorKind"/>) instead of the content, so a reader that holds the envelope knows it must
  /// resolve the body (<see cref="EventBodyResolver"/>) without reading the body row first, and every other read pays
  /// nothing. Set where the locator is written (the superseded-event reaper, when it turns an older copy into a marker),
  /// never by a writer of events and never on the wire: the locator is local storage, so the bit is removed from the
  /// flags of an event that is sent to another service. No digest or eligibility rule reads it.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#the-flag</docs>
  BodyNotInline = 1 << 10,

  // Future flags add new values here without requiring schema migrations.
}

/// <summary>
/// Helpers over <see cref="EventFlags"/> for the <strong>StateBased</strong> factoring: the "not replayed,
/// current state is the source of truth" base that both <see cref="EventFlags.Ephemeral"/> (self-destructing)
/// and <see cref="EventFlags.Compacted"/> (permanent) share. The rebuild/rewind guards and homogeneity key off
/// <see cref="IsStateBased"/>; the reaper keys off <see cref="EventFlags.Ephemeral"/> alone.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events</docs>
public static class EventFlagsExtensions {
  /// <summary>The bitmask matching any StateBased event (<c>Ephemeral | Compacted</c>) — the replay-guard signal.</summary>
  private const int STATE_BASED_MASK = (1 << 3) | (1 << 4);

  /// <summary>
  /// True when the flags mark a StateBased event (ephemeral OR compacted) — i.e. one whose current state,
  /// not the event log, is the source of truth, so it must never be rebuilt/rewound from events.
  /// </summary>
  public static bool IsStateBased(this EventFlags flags) => ((int)flags & STATE_BASED_MASK) != 0;
}
