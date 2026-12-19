// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;

namespace Whizbang.Sagas.Generated;

/// <summary>
/// The message-type catalog of <c>Whizbang.Sagas</c> (#2766): every message the saga framework publishes, as the
/// message-type catalog generator would describe it. <c>Whizbang.Sagas</c> is compiled without the message generators, so
/// without this a host that runs sagas had none of these types in its catalog: the receive path could not derive a framework
/// event's flags, and under the OptIn audit mode its events went unaudited because the type could not be resolved.
/// </summary>
/// <remarks>
/// <para>
/// Registered by <see cref="SagasJsonContextInitializer"/> when the assembly loads, as each generated catalog registers
/// itself, so the host's union catalog includes it with no application step. Every entry carries what its type declares:
/// kind, pinned id, ephemeral mode, and former names; the fingerprint hashes are left empty, so the type-definition
/// reconciler skips these types as it skips any entry it was not given hashes for.
/// </para>
/// <para>
/// A new framework message type is added to <see cref="Messages"/>, which registers its wire names too (#3221), and to
/// <see cref="SagasJsonContext"/>; <c>SagasMessageTypeCatalogTests</c> fails when a message type the assembly declares is
/// missing or described differently, and <c>FrameworkWireNameTests</c> when one does not resolve on receive.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/SagasMessageTypeCatalogTests.cs</tests>
public sealed class SagasMessageTypeCatalog : IMessageTypeCatalog {
  private const string EVENT = "event";
  private const string COMMAND = "command";

  /// <summary>
  /// The one list of the framework's message types (#3221): each entry is the type's catalog entry and the registration
  /// of its wire names, so a type listed here resolves on receive by construction. <see cref="SagasJsonContextInitializer"/>
  /// registers every entry's wire names; the catalog serves every entry.
  /// </summary>
  internal static IReadOnlyList<SagasMessageType> Messages { get; } = [
    _command<CancelSagaCommand>("41d93ba4-84c1-42b9-a103-4c117eca8a3f"),
    _event<SagaAbandonDeadlineEvent>("e84b1bfc-4e54-4728-90e3-10bfd34e9c13"),
    _event<SagaAbandonedEvent>("1131f35e-b596-4a6e-a8c4-b24ead6e3fc6"),
    // IEphemeralEvent carries a bare [Ephemeral]: the defaults.
    _event<SagaCancelAccepted>("41617afe-5ab2-4385-bdc3-84d98a30c7f0",
      ephemeral: new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow)),
    _event<SagaCanceledEvent>("157619bb-a579-40aa-9736-8cbb7d6340ed"),
    _event<SagaClosedEvent>("6c1f0e9a-4b7d-4e2a-9f35-8d0b2c7e5a41"),
    _event<SagaCommittedEvent>(null),
    // Rows and messages stored under the name the stall had before it was renamed, and messages in flight under it during
    // a rolling deploy, still resolve as the renamed type.
    _event<SagaCompletionStalledEvent>(null, formerNames: ["Whizbang.Sagas.SagaCompletionAbandonedEvent"]),
    _event<SagaCompletionWatchdogTickEvent>(null),
    _event<SagaContinuationRequestedEvent>(null),
    // The default saga event base is cataloged but never sent as itself: it is the polymorphic base of every saga event,
    // whose metadata each consumer's generated context owns with the base's derived types. Registering it here, with no
    // derived types, would shadow that metadata
    // (SagaEventSerializationTests.GeneratedSagaEvent_RoundTripsThroughItsEventBaseAsync fails when it does).
    _eventBase<SagaEventBase>(),
    _event<SagaReclaimDueEvent>("f85a2e45-24cf-4d3f-97b0-1e0525272d13"),
    _event<SagaRolledBackEvent>(null),
  ];

  private static readonly IReadOnlyList<MessageTypeCatalogEntry> _all = [.. Messages.Select(static m => m.Entry)];

  /// <summary>The one instance; the catalog holds no state of its own.</summary>
  public static SagasMessageTypeCatalog Instance { get; } = new();

  private SagasMessageTypeCatalog() { }

  /// <inheritdoc />
  public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _all;

  private static SagasMessageType _event<TEvent>(
      string? pinnedId, EphemeralInfo? ephemeral = null, IReadOnlyList<string>? formerNames = null)
      where TEvent : class, IEvent =>
    new(_entry<TEvent>(EVENT, pinnedId, ephemeral, formerNames), SagasJsonContextInitializer.RegisterWireNames<TEvent, IEvent>);

  private static SagasMessageType _eventBase<TEvent>() where TEvent : class, IEvent =>
    new(_entry<TEvent>(EVENT, pinnedId: null, ephemeral: null, formerNames: null), static _ => { });

  private static SagasMessageType _command<TCommand>(string? pinnedId) where TCommand : class, ICommand =>
    new(_entry<TCommand>(COMMAND, pinnedId, ephemeral: null, formerNames: null),
      SagasJsonContextInitializer.RegisterWireNames<TCommand, ICommand>);

  private static MessageTypeCatalogEntry _entry<TMessage>(
      string kind, string? pinnedId, EphemeralInfo? ephemeral, IReadOnlyList<string>? formerNames) where TMessage : IMessage =>
    new(typeof(TMessage), TypeNameFormatter.FormatClrTypeName(typeof(TMessage)), kind, pinnedId) {
      Ephemeral = ephemeral,
      FormerNames = formerNames ?? [],
    };
}

/// <summary>A framework message type: its catalog entry, and the registration of its wire names from that entry.</summary>
/// <param name="Entry">The type's catalog entry.</param>
/// <param name="RegisterWireNames">Registers the type's wire names (bare, envelope, former names) and polymorphic routes.</param>
internal sealed record SagasMessageType(MessageTypeCatalogEntry Entry, Action<MessageTypeCatalogEntry> RegisterWireNames);
