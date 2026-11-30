// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;

namespace Whizbang.Core;

/// <summary>
/// A single entry in the message type catalog — describes one concrete IMessage or
/// IPerspectiveFor&lt;&gt; type known to the current compilation.
/// </summary>
/// <param name="Type">The concrete CLR type.</param>
/// <param name="ClrTypeName">The current CLR type name as produced by <c>TypeNameFormatter.FormatClrTypeName</c>: the bare
/// form, without the assembly. The event store's <c>event_type</c> holds the stored form, <c>TypeNameFormatter.Format(Type)</c>
/// (#2254).</param>
/// <param name="Kind">One of <c>"event"</c>, <c>"command"</c>, <c>"message"</c> (a plain message, neither command nor
/// event, #2074) or <c>"perspective"</c>.</param>
/// <param name="PinnedId">The GUID from <c>[PinnedId]</c>, or null if the type is not pinned.</param>
public sealed record MessageTypeCatalogEntry(
  Type Type,
  string ClrTypeName,
  string Kind,
  string? PinnedId
) {
  /// <summary>
  /// The CLR names this pinned type was FORMERLY known by, from the committed pinned-type ledger
  /// (<c>.whizbang/pinned-type-ledger.json</c>). Empty for unpinned types or types that have never
  /// been renamed. Used by the registry populator to recognise an acknowledged rename and reconcile
  /// a stale <c>wh_message_type_registry</c> row (old name -&gt; current name) in place.
  /// </summary>
  public IReadOnlyList<string> FormerNames { get; init; } = [];

  /// <summary>
  /// The bare CLR names of <see cref="FormerNames"/>, for the lookups keyed by the bare name (the registry reconcile, the
  /// marker resolver, the declared-kind lookup). The ledger records a former name with its assembly when the type moved
  /// from another assembly (#2264); the history walks and the rewind grace keep that assembly through
  /// <see cref="TypeNameFormatter.FormatFormerName"/>, and these lookups read only its name part.
  /// </summary>
  /// <returns>Each distinct bare former name, blank names skipped.</returns>
  /// <docs>fundamentals/identity/pinned-type-ledger#a-type-that-moves-to-another-assembly</docs>
  /// <tests>tests/Whizbang.Core.Tests/FormerNameFromAnotherAssemblyTests.cs:TheRegistryReconcile_IsGivenTheBareFormerName_ItsRowsAreKeyedByAsync</tests>
  internal IEnumerable<string> FormerClrTypeNames() =>
    FormerNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(TypeNameFormatter.GetFullName).Distinct(StringComparer.Ordinal);

  /// <summary>
  /// The type's resolved ephemeral mode, or <c>null</c> when it is Sourced (the durable default). The
  /// generator resolves this from <c>[Ephemeral]</c> at compile time — whether declared directly, on a
  /// base record, or on a marker interface — so no reflection is needed to know how a message wants to
  /// be treated. Only events carry it; commands and perspectives are always Sourced here (a perspective's
  /// effective mode is <em>derived</em> from the events it applies, separately).
  /// </summary>
  public EphemeralInfo? Ephemeral { get; init; }

  /// <summary>
  /// Lowercase-hex content hash of the type's behavioral <em>settings</em> (its Sourced/Ephemeral mode +
  /// destruction/storage config), computed canonically by the generator at compile time. A change here
  /// means the type's storage/lifecycle behavior changed — the drift signal the fingerprint reconciler
  /// uses to trigger reclassification. Empty string when the generator predates this field.
  /// </summary>
  /// <docs>fundamentals/events/type-definition-fingerprint</docs>
  public string SettingsHash { get; init; } = "";

  /// <summary>
  /// Lowercase-hex content hash of the type's payload <em>schema</em> — a canonical, ordered signature of
  /// its serializable properties (name + declared type), computed by the generator at compile time. A
  /// change here means the payload shape evolved — the drift signal for versioning/upcasting and the
  /// forgotten-<c>[SchemaVersion]</c>-bump guard. One level deep (incremental-safe); deep nested-DTO
  /// changes are the job of explicit versioning. Empty string when the generator predates this field.
  /// </summary>
  /// <docs>fundamentals/events/type-definition-fingerprint</docs>
  public string SchemaHash { get; init; } = "";

  /// <summary>
  /// <c>true</c> when the type implements <c>ICollectiveEvent</c>, stamped by the generator at compile
  /// time. Load-bearing on the transport receive path: an incoming payload is a <c>JsonElement</c>
  /// there, so a runtime <c>payload is ICollectiveEvent</c> check is blind — the persisted
  /// <c>EventFlags.Collective</c> bit (which routes the event to the collective sink) must be derived
  /// from this compile-time stamp by type name instead.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events</docs>
  public bool IsCollective { get; init; }

  /// <summary>
  /// <c>true</c> when the type implements <c>ICompositeEvent</c>, stamped by the generator at compile
  /// time. Same transport-receive rationale as <see cref="IsCollective"/> for the
  /// <c>EventFlags.Composite</c> bit.
  /// </summary>
  /// <docs>fundamentals/messaging/composite-events</docs>
  public bool IsComposite { get; init; }

  /// <summary>
  /// <c>true</c> when the type implements <c>ICompactedEvent</c> (a permanent StateBased carry-forward
  /// origin), stamped by the generator at compile time. Same transport-receive rationale as
  /// <see cref="IsCollective"/> for the <c>EventFlags.Compacted</c> bit — a compaction summary crossing
  /// a service boundary must stay Compacted (guarded, never reaped) on the receiving side too.
  /// </summary>
  /// <docs>fundamentals/events/carry-forward-tier2</docs>
  public bool IsCompacted { get; init; }

  /// <summary>
  /// <c>true</c> when the event type carries <c>[TerminalEvent]</c> (declared on it or a base type), stamped by the
  /// generator at compile time. Same transport-receive rationale as <see cref="IsCollective"/> for the
  /// <c>EventFlags.Terminal</c> bit: a received terminal event seals the receiver's copy of its stream too.
  /// </summary>
  /// <docs>fundamentals/events/stream-end-of-life#terminal-events</docs>
  public bool IsTerminal { get; init; }

  /// <summary>
  /// Whether the type carries <c>[Superseding]</c> (latest wins). Stamped by the generator so the receive path, where the
  /// payload is a <c>JsonElement</c>, derives the <c>EventFlags.Superseding</c> bit by type name.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events</docs>
  public bool IsSuperseding { get; init; }

  /// <summary>
  /// The type's own payload limit from <c>[MaxPayloadSize]</c>, in bytes, or null when it declares none and the
  /// framework default applies. Zero or less turns the limit off for the type.
  /// </summary>
  /// <docs>fundamentals/messages/payload-size-limit</docs>
  public long? MaxPayloadBytes { get; init; }

  /// <summary>
  /// The type's own sequence integrity from <c>[SequenceIntegrity]</c> (declared on it or a base type), or null when it
  /// declares none and the configured default applies.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#on-the-event-type</docs>
  public Messaging.SequenceIntegrity? SequenceIntegrity { get; init; }

  /// <summary>
  /// The hold time <c>[SequenceIntegrity]</c> names for a bounded hold, in milliseconds; zero when it names none and the
  /// configured hold time applies.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#on-the-event-type</docs>
  public int SequenceHoldMilliseconds { get; init; }

  /// <summary>
  /// The gap wait <c>[SequenceIntegrity(GapWaitMilliseconds = ...)]</c> names, in milliseconds: the longest a receiver
  /// holds an event of this type for its missing predecessor (#1627). Zero when it names none and the configured gap
  /// wait applies.
  /// </summary>
  /// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
  /// <tests>tests/Whizbang.Generators.Tests/MessageTypeCatalogGeneratorTests.cs:Generator_StampsTheGapWaitOnEntriesAsync</tests>
  public int SequenceGapWaitMilliseconds { get; init; }

  /// <summary>
  /// The type's <see cref="Dispatch.DefaultRoutingAttribute"/> mode (declared on it or a base type), or
  /// null when it has none. Read at compile time, so the cascade needs no reflection.
  /// </summary>
  /// <docs>fundamentals/dispatcher/message-cascade#routed-message-cascading</docs>
  public Dispatch.DispatchModes? DefaultRouting { get; init; }
}

/// <summary>
/// Zero-reflection, AOT-safe enumeration of every concrete IMessage and IPerspectiveFor&lt;&gt;
/// type in the consumer assembly. Implementations are source-generated by
/// <c>MessageTypeCatalogGenerator</c>.
/// </summary>
/// <remarks>
/// Used by <c>IMessageTypeRegistryPopulator</c> at startup to upsert rows into
/// <c>wh_message_type_registry</c>, and by the rename tool (Phase 5) to detect
/// pinned-id drift.
/// </remarks>
/// <docs>fundamentals/identity/pinned-identity</docs>
public interface IMessageTypeCatalog {
  /// <summary>True when generated registrations supplied a catalog. The framework's null default returns false so
  /// catalog-driven passes (type-definition reconciliation, event flag derivation) skip rather than run over an empty set.</summary>
  bool IsAvailable => true;

  /// <summary>
  /// Returns every known concrete message / perspective type with its metadata.
  /// </summary>
  IReadOnlyList<MessageTypeCatalogEntry> GetAll();
}

/// <summary>
/// The catalog registered when no generated catalog exists in the host. The union catalog is only
/// built when at least one assembly contributed one, so a host with no message types previously
/// resolved null here; an empty catalog keeps every consumer on its ordinary path.
/// </summary>
/// <docs>fundamentals/identity/pinned-identity</docs>
public sealed class NullMessageTypeCatalog : IMessageTypeCatalog, INullDefault {
  /// <inheritdoc />
  public bool IsAvailable => false;

  /// <summary>The shared instance; the type carries no state.</summary>
  public static NullMessageTypeCatalog Instance { get; } = new();
  private NullMessageTypeCatalog() { }
  /// <inheritdoc />
  public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [];
}
