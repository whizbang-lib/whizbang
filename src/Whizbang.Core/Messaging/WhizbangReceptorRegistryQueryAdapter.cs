// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Default <see cref="IReceptorRegistryQuery"/> — delegates to the source-generated
/// <c>Whizbang.Core.Generated.WhizbangReceptorRegistryQuery</c> static class. AOT-safe;
/// no reflection.
/// </summary>
/// <remarks>
/// Consumers are listed by current names. A name that finds nothing is asked again by the name its type has now, because
/// a service not yet released since a rename still sends the former one. Only the workers that read stored or received
/// names ask this adapter; a message handled in process never does. Registered as a singleton by
/// <c>WorkerPipelineExtensions.AddWhizbangWorkers</c>.
/// </remarks>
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
    IReceptorRegistry runtimeRegistry, Whizbang.Core.ServiceAssemblyScope? scope = null,
    MessageUpcasterPipeline? upcasters = null) : IReceptorRegistryQuery {
  // Null unless a converter changes a type, so a service without one is asked nothing more.
  private readonly MessageUpcasterPipeline? _upcasters = upcasters is { HasTypeChanges: true } ? upcasters : null;

  private readonly Whizbang.Core.Generated.ScopedReceptorRegistryQuery? _scoped =
    scope is { IsScoped: true } ? new(scope) : null;

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryFormerNameTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryRepresentedTests.cs</tests>
  public bool HasReceptors(LifecycleStage stage, string messageType)
    => _hasReceptors(stage, messageType)
       || (StoredTypeResolver.TryGetCurrentName(messageType, out var current) && _hasReceptors(stage, current))
       || _anyStandIn(messageType, stage, static (query, at, name) => query._hasReceptors(at, name));

  private bool _hasReceptors(LifecycleStage stage, string messageType)
    => _declaresReceptors(stage, messageType)
       || (_upcasters is not null && _madeFrom(_upcasters, messageType).Any(made => _declaresReceptors(stage, made)));

  private bool _declaresReceptors(LifecycleStage stage, string messageType)
    => _scoped?.HasReceptors(stage, messageType) ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasReceptors(stage, messageType);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryFormerNameTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryRepresentedTests.cs</tests>
  public bool HasInboxHandler(string messageType)
    => _hasInboxHandler(messageType)
       || (StoredTypeResolver.TryGetCurrentName(messageType, out var current) && _hasInboxHandler(current))
       || _anyStandIn(messageType, default, static (query, _, name) => query._hasInboxHandler(name));

  private bool _hasInboxHandler(string messageType)
    => _declaresInboxHandler(messageType) || (_upcasters is not null && _madeFrom(_upcasters, messageType).Any(_declaresInboxHandler));

  private bool _declaresInboxHandler(string messageType)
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
    return _hasAnyConsumer(payloadType)
      || (StoredTypeResolver.TryGetCurrentName(payloadType, out var current) && _hasAnyConsumer(current))
      || _anyStandIn(payloadType, default, static (query, _, name) => query._hasAnyConsumer(name));
  }

  private bool _hasAnyConsumer(string payloadType)
    => _consumesItself(payloadType) || (_upcasters is not null && _madeFrom(_upcasters, payloadType).Any(_consumesItself));

  // An event a converter reads is consumed when something it can become is (#2837).
  private static IReadOnlyList<string> _madeFrom(MessageUpcasterPipeline upcasters, string payloadType)
    => upcasters.TypeNamesMadeFrom(EventTypeMatchingHelper.NormalizeTypeName(payloadType));

  private bool _consumesItself(string payloadType)
    => (_scoped?.HasAnyConsumer(payloadType) ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.HasAnyConsumer(payloadType))
       || runtimeRegistry.HasRuntimeConsumerFor(payloadType);

  /// <inheritdoc />
  /// <remarks>Runtime-registered receptors (the control-plane surface) are NOT enumerated
  /// here — they register after startup and carry no compile-time namespace/kind metadata;
  /// the predicate surface (<see cref="HasAnyConsumer"/>) still covers them at the discard
  /// gates.</remarks>
  public IReadOnlyList<HandledMessageInfo> GetHandledMessages() {
    var handled = _handledAsDeclared();
    return _upcasters is null ? handled : [.. handled, .. _upcasters.SourcesOfHandled(handled)];
  }

  private IReadOnlyList<HandledMessageInfo> _handledAsDeclared()
    => _scoped?.GetHandledMessages() ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetHandledMessages();

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/WhizbangReceptorRegistryQueryAdapterTests.cs:GetConsumedMessages_DelegatesToGeneratedStaticAsync</tests>
  public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() {
    var consumed = _consumedAsDeclared();
    return _upcasters is null
      ? consumed
      : [.. consumed, .. _convertedInto(_upcasters, consumed, areEvents: true), .. _convertedInto(_upcasters, consumed, areEvents: false)];
  }

  private static IEnumerable<ConsumedMessageInfo> _convertedInto(MessageUpcasterPipeline upcasters, IReadOnlyList<ConsumedMessageInfo> consumed, bool areEvents) =>
    upcasters.ExtraInputTypeNamesFor([.. consumed.Where(c => c.IsEvent == areEvents).Select(static c => c.TypeName)])
      .Select(name => new ConsumedMessageInfo(name, areEvents));

  private IReadOnlyList<ConsumedMessageInfo> _consumedAsDeclared()
    => _scoped?.GetConsumedMessages() ?? Whizbang.Core.Generated.WhizbangReceptorRegistryQuery.GetConsumedMessages();

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryConsumedMessagesTests.cs:Adapter_FindConsumedMessage_ReadsTheGeneratedRegistryAsync</tests>
  public ConsumedMessageInfo? FindConsumedMessage(string messageType)
    => _findConsumedMessage(messageType)
       ?? (StoredTypeResolver.TryGetCurrentName(messageType, out var current) ? _findConsumedMessage(current) : null)
       ?? _findConsumedStandIn(messageType)
       ?? _findConverted(messageType);

  private ConsumedMessageInfo? _findConverted(string messageType) {
    var name = EventTypeMatchingHelper.NormalizeTypeName(messageType);
    var made = _upcasters is null ? null : _madeFrom(_upcasters, name).Select(_findConsumedMessage).FirstOrDefault(static c => c is not null);
    return made is null ? null : made with { TypeName = name };
  }

  // Which of them reads the message is known only once its payload is, so one being consumed is enough to keep it.
  private ConsumedMessageInfo? _findConsumedStandIn(string messageType) {
    foreach (var standIn in StoredTypeResolver.StandInsOf(messageType)) {
      if (_findConsumedMessage(TypeNameFormatter.Format(standIn.Type)) is { } consumed) {
        return consumed;
      }
    }
    return null;
  }

  private bool _anyStandIn(string messageType, LifecycleStage stage, Func<WhizbangReceptorRegistryQueryAdapter, LifecycleStage, string, bool> isWanted) {
    var standIns = StoredTypeResolver.StandInsOf(messageType);
    return standIns.Count > 0 && _isAnyWanted(standIns, stage, isWanted);
  }

  // On its own, so a message nothing represents, which is nearly every one, allocates nothing for the question.
  private bool _isAnyWanted(IReadOnlyList<MessageRepresentation> standIns, LifecycleStage stage, Func<WhizbangReceptorRegistryQueryAdapter, LifecycleStage, string, bool> isWanted) =>
    standIns.Any(standIn => isWanted(this, stage, TypeNameFormatter.Format(standIn.Type)));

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
