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
/// A new framework message type is added here and in <see cref="SagasJsonContextInitializer"/>;
/// <c>SagasMessageTypeCatalogTests</c> fails when a message type the assembly declares is missing or described differently.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#the-closing-event</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Generated/SagasMessageTypeCatalogTests.cs</tests>
public sealed class SagasMessageTypeCatalog : IMessageTypeCatalog {
  private const string EVENT = "event";
  private const string COMMAND = "command";

  private static readonly IReadOnlyList<MessageTypeCatalogEntry> _all = [
    _entry<CancelSagaCommand>(COMMAND, "41d93ba4-84c1-42b9-a103-4c117eca8a3f"),
    _entry<SagaAbandonDeadlineEvent>(EVENT, "e84b1bfc-4e54-4728-90e3-10bfd34e9c13"),
    _entry<SagaAbandonedEvent>(EVENT, "1131f35e-b596-4a6e-a8c4-b24ead6e3fc6"),
    _entry<SagaCancelAccepted>(EVENT, "41617afe-5ab2-4385-bdc3-84d98a30c7f0") with {
      // IEphemeralEvent carries a bare [Ephemeral]: the defaults.
      Ephemeral = new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow),
    },
    _entry<SagaCanceledEvent>(EVENT, "157619bb-a579-40aa-9736-8cbb7d6340ed"),
    _entry<SagaClosedEvent>(EVENT, "6c1f0e9a-4b7d-4e2a-9f35-8d0b2c7e5a41"),
    _entry<SagaCommittedEvent>(EVENT, null),
    _entry<SagaCompletionStalledEvent>(EVENT, null) with {
      // Rows and messages stored under the name the stall had before it was renamed still resolve (see the initializer).
      FormerNames = ["Whizbang.Sagas.SagaCompletionAbandonedEvent"],
    },
    _entry<SagaCompletionWatchdogTickEvent>(EVENT, null),
    _entry<SagaContinuationRequestedEvent>(EVENT, null),
    _entry<SagaEventBase>(EVENT, null),
    _entry<SagaReclaimDueEvent>(EVENT, "f85a2e45-24cf-4d3f-97b0-1e0525272d13"),
    _entry<SagaRolledBackEvent>(EVENT, null),
  ];

  /// <summary>The one instance; the catalog holds no state of its own.</summary>
  public static SagasMessageTypeCatalog Instance { get; } = new();

  private SagasMessageTypeCatalog() { }

  /// <inheritdoc />
  public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => _all;

  private static MessageTypeCatalogEntry _entry<TMessage>(string kind, string? pinnedId) where TMessage : IMessage =>
    new(typeof(TMessage), TypeNameFormatter.FormatClrTypeName(typeof(TMessage)), kind, pinnedId);
}
