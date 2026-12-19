// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;

[assembly: WhizbangTurnkeyPackage(typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer))]

namespace Whizbang.Sagas.Generated;

/// <summary>
/// Auto-registration coordinator for Whizbang.Sagas's <see cref="SagasJsonContext"/>.
/// Mirrors the per-event registration pattern that
/// <c>Whizbang.Generators.MessageJsonContextGenerator</c> emits on the consumer
/// side — each event gets bare-type JsonTypeInfo (via <see cref="SagasJsonContext"/>),
/// envelope-wrapper JsonTypeInfo (via <see cref="SagasJsonContext"/>), wire-name
/// lookup (via <see cref="JsonContextRegistry.RegisterTypeName"/>), and polymorphic
/// dispatch registrations (via <see cref="JsonContextRegistry.RegisterDerivedType"/>).
/// Without all four layers a framework-published event can't round-trip through
/// the publish ↔ outbox ↔ transport ↔ consumer ↔ receptor pipeline.
/// </summary>
/// <remarks>
/// Any new framework-published runtime event added to
/// <see cref="SagasJsonContext"/> MUST also be added to the wire-name lookup and
/// polymorphic dispatch registrations here, and to <see cref="SagasMessageTypeCatalog"/>, which this initializer
/// registers as the assembly's message-type catalog (#2766).
/// </remarks>
public static class SagasJsonContextInitializer {
  private const string SAGAS_ASSEMBLY = "Whizbang.Sagas";
  private static int _initialized;

  /// <summary>
  /// Ensures <see cref="SagasJsonContext"/>, its type-name mappings, and <see cref="SagasMessageTypeCatalog"/>
  /// are registered with Whizbang's global registries. Safe to call multiple times; invoked automatically by
  /// consumer assemblies compiled with <c>Whizbang.Generators</c> via <see cref="WhizbangTurnkeyPackageAttribute"/>.
  /// </summary>
  public static void Register() => _ensureInitialized();

  // CA2255: Intentional use of ModuleInitializer in library code for AOT-compatible JSON context registration.
#pragma warning disable CA2255
  [ModuleInitializer]
#pragma warning restore CA2255
  public static void Initialize() => _ensureInitialized();

  private static void _ensureInitialized() {
    if (Interlocked.Exchange(ref _initialized, 1) != 0) {
      return;
    }

    // Register the JsonContext itself (carries bare + envelope JsonTypeInfo via the
    // [JsonSerializable] attributes on SagasJsonContext).
    JsonContextRegistry.RegisterContext(SagasJsonContext.Default);
    // #2766: the framework's own message types join the host's message-type catalog, as a generated assembly's do, so the
    // receive path derives their flags and the audit resolves them. Named by this assembly, which records no service facts
    // and so is part of every host's scope.
    ServiceRegistrationCallbacks.RegisterMessageTypeCatalog(SAGAS_ASSEMBLY, static services =>
      services.AddSingleton<IMessageTypeCatalog>(SagasMessageTypeCatalog.Instance));

    _registerEventRoutes<SagaCompletionWatchdogTickEvent>("Whizbang.Sagas.SagaCompletionWatchdogTickEvent");
    _registerEventRoutes<SagaCompletionStalledEvent>("Whizbang.Sagas.SagaCompletionStalledEvent");
    // The stall event's former name, from when the stall limit was called abandonment: rows stored under it, and
    // messages in flight under it during a rolling deploy, still load as the renamed type.
    _registerFormerName<SagaCompletionStalledEvent>("Whizbang.Sagas.SagaCompletionAbandonedEvent, Whizbang.Sagas");
    // Published when a finished saga declared a continuation; it crosses the outbox, the transport and
    // the inbox like the tick, so an unregistered name left the continuation unresolvable on arrival.
    _registerEventRoutes<SagaContinuationRequestedEvent>("Whizbang.Sagas.SagaContinuationRequestedEvent");
    // The outcome signals cross the same boundaries; a rollback that does not resolve on arrival is a
    // rollback nobody receives.
    _registerEventRoutes<SagaCommittedEvent>("Whizbang.Sagas.SagaCommittedEvent");
    _registerEventRoutes<SagaRolledBackEvent>("Whizbang.Sagas.SagaRolledBackEvent");
    // The closing event crosses the same boundaries; a closing event that does not resolve on arrival is a
    // run whose books no projection records.
    _registerEventRoutes<SagaClosedEvent>("Whizbang.Sagas.SagaClosedEvent");
    // The cancel decides a run's ending on its stream; a projection that cannot resolve it never records the cancel.
    _registerEventRoutes<SagaCanceledEvent>("Whizbang.Sagas.SagaCanceledEvent");
    // The abandonment decides a run's ending on its stream, and the deadline that causes it crosses the outbox, the
    // transport and the inbox like the watchdog tick.
    _registerEventRoutes<SagaAbandonedEvent>("Whizbang.Sagas.SagaAbandonedEvent");
    _registerEventRoutes<SagaAbandonDeadlineEvent>("Whizbang.Sagas.SagaAbandonDeadlineEvent");
    // The reclaim trigger crosses the same boundaries as the deadline: one that does not resolve on arrival is a closed
    // run whose progress is never reclaimed.
    _registerEventRoutes<SagaReclaimDueEvent>("Whizbang.Sagas.SagaReclaimDueEvent");
    // The cross-service cancel and its answer: a command that does not resolve on arrival is a cancel nobody receives.
    _registerEventRoutes<SagaCancelAccepted>("Whizbang.Sagas.SagaCancelAccepted");
    _registerCommandRoutes<CancelSagaCommand>("Whizbang.Sagas.CancelSagaCommand");
  }

  /// <summary>Wire-name lookup (bare + MessageEnvelope) and polymorphic dispatch for a framework command, as for an event.</summary>
  private static void _registerCommandRoutes<TCommand>(string fullName) where TCommand : class, ICommand {
    JsonContextRegistry.RegisterTypeName(TypeNameFormatter.Format(typeof(TCommand)), typeof(TCommand), SagasJsonContext.Default);
    JsonContextRegistry.RegisterTypeName(
      TypeNameFormatter.Format(typeof(Whizbang.Core.Observability.MessageEnvelope<TCommand>)),
      typeof(Whizbang.Core.Observability.MessageEnvelope<TCommand>),
      SagasJsonContext.Default);
    JsonContextRegistry.RegisterDerivedType<ICommand, TCommand>(fullName);
    JsonContextRegistry.RegisterDerivedType<IMessage, TCommand>(fullName);
  }

  /// <summary>
  /// Registers a framework event's former type name as an alias of the event, bare and in its envelope, as the
  /// pinned-type ledger's former names are registered for a consumer's own events.
  /// </summary>
  private static void _registerFormerName<TEvent>(string formerQualifiedName) where TEvent : class, IEvent {
    var normalizedFormerName = EventTypeMatchingHelper.NormalizeTypeName(formerQualifiedName);
    JsonContextRegistry.RegisterTypeName(normalizedFormerName, typeof(TEvent), SagasJsonContext.Default);
    JsonContextRegistry.RegisterTypeName(
      EnvelopeTypeNameHelper.Format(normalizedFormerName),
      typeof(Whizbang.Core.Observability.MessageEnvelope<TEvent>), SagasJsonContext.Default);
  }

  /// <summary>
  /// Wire-name lookup + polymorphic dispatch registration for a single framework-published
  /// event type. Mirrors the per-event block <c>MessageJsonContextGenerator</c> emits for
  /// consumer events.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Wire-name lookup: every <c>GetTypeInfoByName</c> call site
  /// (<c>Dispatcher._serializeToJsonEnvelope</c>, <c>TransportConsumerWorker.PublishBulk</c>,
  /// <c>ServiceBusConsumerWorker</c>, <c>JsonLifecycleMessageDeserializer</c>,
  /// <c>EnvelopeSerializer</c>, <c>BodyClaimRehydrator</c>) passes an
  /// assembly-qualified type name; the registry strips Version/Culture/PublicKeyToken via
  /// <c>EventTypeMatchingHelper.NormalizeTypeName</c>, so the short "Full.Name, Asm" form
  /// matches every variant.
  /// </para>
  /// <para>
  /// Polymorphic dispatch: <c>GetPolymorphicTypeInfo&lt;TBase&gt;</c> builds a
  /// <c>JsonTypeInfo&lt;TBase&gt;</c> that knows about each registered derived type as a
  /// polymorphic alternative — required for reads of <c>MessageEnvelope&lt;IEvent&gt;</c>
  /// or <c>MessageEnvelope&lt;IMessage&gt;</c> (event-store polymorphic reads, certain
  /// lifecycle paths). Discriminator matches the consumer-side generator convention
  /// (full namespace-qualified type name, no assembly).
  /// </para>
  /// </remarks>
  private static void _registerEventRoutes<TEvent>(string fullName) where TEvent : class, IEvent {
    JsonContextRegistry.RegisterTypeName(
      // Shared formatter derives "FullName, AssemblyName" from the type itself rather than
      // hardcoding the assembly — canonical '+'-nested form, consistent with every other wire key.
      TypeNameFormatter.Format(typeof(TEvent)),
      typeof(TEvent),
      SagasJsonContext.Default);
    JsonContextRegistry.RegisterTypeName(
      TypeNameFormatter.Format(typeof(Whizbang.Core.Observability.MessageEnvelope<TEvent>)),
      typeof(Whizbang.Core.Observability.MessageEnvelope<TEvent>),
      SagasJsonContext.Default);
    JsonContextRegistry.RegisterDerivedType<IEvent, TEvent>(fullName);
    JsonContextRegistry.RegisterDerivedType<IMessage, TEvent>(fullName);
  }
}
