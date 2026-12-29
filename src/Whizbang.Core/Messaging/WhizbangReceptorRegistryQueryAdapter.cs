// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default <see cref="IReceptorRegistryQuery"/> — delegates to the source-generated
/// <c>Whizbang.Core.Generated.WhizbangReceptorRegistryQuery</c> static class. AOT-safe;
/// no reflection.
/// </summary>
/// <remarks>Registered as a singleton by
/// <c>WorkerPipelineExtensions.AddWhizbangWorkers</c>.</remarks>
/// <docs>extending/internals/receptor-registry-query</docs>
/// <param name="runtimeRegistry">The runtime receptor registry; when supplied, runtime-registered
/// receptors (the control-plane surface) count as consumers at the discard gates.</param>
/// <param name="scope">
/// The host's service scope (#2243). When the host is scoped, only its own service's generated receptors count, so a
/// receptor another service in the process declares never makes this host consume, subscribe to or fire for a
/// message. <see langword="null"/> or unscoped: every loaded assembly's receptors count, as before.
/// </param>
/// <tests>tests/Whizbang.Core.Tests/ServiceScope/ScopedReceptorRegistryQueryTests.cs</tests>
public sealed class WhizbangReceptorRegistryQueryAdapter(
    IReceptorRegistry runtimeRegistry, Whizbang.Core.ServiceAssemblyScope? scope = null) : IReceptorRegistryQuery {
  private readonly Whizbang.Core.Generated.ScopedReceptorRegistryQuery? _scoped =
    scope is { IsScoped: true } ? new(scope) : null;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryFormerNameTests.cs</tests>
  public bool HasReceptors(LifecycleStage stage, string messageType)
    => _hasReceptors(stage, messageType) || (_tryGetCurrentName(messageType, out var current) && _hasReceptors(stage, current));

  private bool _hasReceptors(LifecycleStage stage, string messageType)
    => _scoped?.HasReceptors(stage, messageType) ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasReceptors(stage, messageType);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryFormerNameTests.cs</tests>
  public bool HasInboxHandler(string messageType)
    => _hasInboxHandler(messageType) || (_tryGetCurrentName(messageType, out var current) && _hasInboxHandler(current));

  private bool _hasInboxHandler(string messageType)
    => _scoped?.HasInboxHandler(messageType) ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasInboxHandler(messageType);

  /// <inheritdoc />
  /// <remarks>
  /// An envelope-wrapped name (<c>MessageEnvelope`1[[payload]]</c>) is answered for the payload it
  /// wraps. The envelope is a transport wrapper nothing consumes; a transport handing the gate its
  /// envelope type name, or a row recovered from dead-letter custody under it (#934), is asking
  /// about the payload.
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WhizbangReceptorRegistryQueryAdapterTests.cs:HasAnyConsumer_EnvelopeWrappedName_OfAStaticallyConsumedPayload_CountsAsConsumerAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WhizbangReceptorRegistryQueryAdapterTests.cs:HasAnyConsumer_EnvelopeWrappedName_OfARuntimeConsumedPayload_CountsAsConsumerAsync</tests>
  public bool HasAnyConsumer(string messageType) {
    var payloadType = EventTypeMatchingHelper.ExtractInnerPayloadTypeName(messageType);
    return _hasAnyConsumer(payloadType) || (_tryGetCurrentName(payloadType, out var current) && _hasAnyConsumer(current));
  }

  private bool _hasAnyConsumer(string payloadType)
    => (_scoped?.HasAnyConsumer(payloadType) ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasAnyConsumer(payloadType))
       || runtimeRegistry.HasRuntimeConsumerFor(payloadType);

  /// <summary>
  /// The name a message type has now, for a name it was registered under before it was renamed. A service not yet
  /// released since the rename still sends the former name, and consumers are listed by the current one.
  /// </summary>
  /// <remarks>
  /// Asked only after a name found nothing, so a name that is consumed here costs what it did. Only the workers that read
  /// stored or received names ask this adapter; a message handled in process never does.
  /// </remarks>
  private static bool _tryGetCurrentName(string messageType, [NotNullWhen(true)] out string? current) {
    current = Whizbang.Core.Serialization.JsonContextRegistry.TryGetTypeByName(messageType, out var type) ? TypeNameFormatter.Format(type) : null;
    return current is not null && !string.Equals(current, EventTypeMatchingHelper.NormalizeTypeName(messageType), StringComparison.Ordinal);
  }

  /// <inheritdoc />
  /// <remarks>Runtime-registered receptors (the control-plane surface) are NOT enumerated
  /// here — they register after startup and carry no compile-time namespace/kind metadata;
  /// the predicate surface (<see cref="HasAnyConsumer"/>) still covers them at the discard
  /// gates.</remarks>
  public IReadOnlyList<HandledMessageInfo> GetHandledMessages()
    => _scoped?.GetHandledMessages() ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetHandledMessages();

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WhizbangReceptorRegistryQueryAdapterTests.cs:GetConsumedMessages_DelegatesToGeneratedStaticAsync</tests>
  public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages()
    => _scoped?.GetConsumedMessages() ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetConsumedMessages();

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryConsumedMessagesTests.cs:Adapter_FindConsumedMessage_ReadsTheGeneratedRegistryAsync</tests>
  public ConsumedMessageInfo? FindConsumedMessage(string messageType)
    => _findConsumedMessage(messageType) ?? (_tryGetCurrentName(messageType, out var current) ? _findConsumedMessage(current) : null);

  private ConsumedMessageInfo? _findConsumedMessage(string messageType)
    => _scoped is null ? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.FindConsumedMessage(messageType) : _scoped.FindConsumedMessage(messageType);

  /// <inheritdoc />
  /// <remarks>A scoped host answers for its own service's collective handlers only (#2243).</remarks>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryHandledCollectiveTests.cs:Adapter_GetHandledCollectiveEventTypes_ReadsTheGeneratedRegistryAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/ServiceScope/ScopedReceptorRegistryQueryTests.cs:AScopedHost_AnswersForItsOwnServicesCollectiveHandlersOnlyAsync</tests>
  public IReadOnlyList<string>? GetHandledCollectiveEventTypes()
    => _scoped is null
      ? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetHandledCollectiveEventTypes()
      : _scoped.GetHandledCollectiveEventTypes();

  /// <inheritdoc />
  /// <remarks>A scoped host answers for its own service's receptors only (#2243), as for the consumed set.</remarks>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryWrittenMessagesTests.cs:Adapter_GetWrittenMessageTypes_ReadsTheGeneratedRegistryAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryWrittenMessagesTests.cs:AScopedHost_AnswersForItsOwnServicesWritesOnlyAsync</tests>
  public IReadOnlyList<string>? GetWrittenMessageTypes()
    => _scoped is null
      ? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetWrittenMessageTypes()
      : _scoped.GetWrittenMessageTypes();
}
