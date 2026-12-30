// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Sagas;
using Whizbang.Sagas.Generated;

namespace Whizbang.Sagas.Tests.Generated;

/// <summary>
/// Full lock-in of Whizbang.Sagas's framework-owned JSON registration. The framework
/// publishes exactly one runtime type itself (<see cref="SagaCompletionWatchdogTickEvent"/>,
/// emitted by <c>BaseSagaService.InitiateSagaAsync</c> via
/// <see cref="Services.ISagaEventEmitter.PublishAsync{T}"/>). For a consumer-side
/// transport-backed round-trip to succeed, FOUR registrations are required — the same
/// pattern <c>Whizbang.Generators.MessageJsonContextGenerator</c> emits per event in
/// the consumer's MessageJsonContext:
///
/// <list type="number">
///   <item><c>[JsonSerializable(typeof(TEvent))]</c> — bare JsonTypeInfo</item>
///   <item><c>[JsonSerializable(typeof(MessageEnvelope&lt;TEvent&gt;))]</c> — wire envelope JsonTypeInfo</item>
///   <item><c>RegisterTypeName("Full.Name, Asm", typeof(TEvent), Ctx)</c> — wire-name lookup
///     (used by Dispatcher, TransportConsumer, ServiceBus, Lifecycle, EnvelopeSerializer)</item>
///   <item><c>RegisterDerivedType&lt;IEvent, TEvent&gt;</c> + <c>RegisterDerivedType&lt;IMessage, TEvent&gt;</c>
///     — polymorphic dispatch for envelope reads of base interfaces</item>
/// </list>
///
/// <para>Each test locks one layer. Production exposed gaps #2/#3/#4 in successive deploys
/// because earlier "surgical" patches only addressed one path at a time.
/// This suite is the comprehensive lock so we don't fix-and-rediscover again.</para>
/// </summary>
[Category("Unit")]
[Category("Saga")]
[Category("Serialization")]
public class SagasJsonContextTests {

  [Test]
  public async Task SagasJsonContext_ResolvesBareTickEventViaGetTypeInfoAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(SagaCompletionWatchdogTickEvent));

    await Assert.That(typeInfo).IsNotNull();
    await Assert.That(typeInfo!.Type).IsEqualTo(typeof(SagaCompletionWatchdogTickEvent));
  }

  [Test]
  public async Task SagasJsonContext_ResolvesMessageEnvelopeWrapperViaGetTypeInfoAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = options.GetTypeInfo(typeof(MessageEnvelope<SagaCompletionWatchdogTickEvent>));

    await Assert.That(typeInfo).IsNotNull();
    await Assert.That(typeInfo!.Type).IsEqualTo(typeof(MessageEnvelope<SagaCompletionWatchdogTickEvent>));
  }

  [Test]
  public async Task SagasJsonContext_ResolvesBareTickEventViaGetTypeInfoByNameAsync() {
    // The wire-name form that wh_outbox.message_type stores (no Version/Culture/PublicKeyToken).
    const string name = "Whizbang.Sagas.SagaCompletionWatchdogTickEvent, Whizbang.Sagas";
    var options = JsonContextRegistry.CreateCombinedOptions();

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(name, options);
    await Assert.That(typeInfo).IsNotNull();
  }

  [Test]
  public async Task SagasJsonContext_ResolvesBareTickEventViaGetTypeInfoByName_FullAssemblyQualifiedFormAsync() {
    // The exact form Dispatcher._serializeToJsonEnvelope passes (eventType.AssemblyQualifiedName)
    // and the lifecycle hooks read from wh_outbox.message_type at publish time. Includes
    // Version/Culture/PublicKeyToken — must round-trip through NormalizeTypeName to the
    // short-form registration. Without this layer, a consumer's lifecycle hooks logged
    // "Failed to resolve message type 'Whizbang.Sagas.SagaCompletionWatchdogTickEvent,
    // Whizbang.Sagas, Version=0.742.2.0, Culture=neutral, PublicKeyToken=null'" on every
    // outbox batch in production.
    var fullName = typeof(SagaCompletionWatchdogTickEvent).AssemblyQualifiedName!;
    var options = JsonContextRegistry.CreateCombinedOptions();

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(fullName, options);
    await Assert.That(typeInfo).IsNotNull();
  }

  [Test]
  public async Task SagasJsonContext_RegistersTickEventAsDerivedOfIEventAsync() {
    // The polymorphic dispatch path (GetPolymorphicTypeInfo<IEvent>) needs the framework's
    // own event to appear in the discovered derived-types set — otherwise reads of
    // MessageEnvelope<IEvent> from event store can't deserialize tick instances.
    var derivedTypes = JsonContextRegistry.GetRegisteredDerivedTypes<IEvent>().ToList();

    await Assert.That(derivedTypes).Contains(typeof(SagaCompletionWatchdogTickEvent));
  }

  [Test]
  public async Task SagasJsonContext_RegistersTickEventAsDerivedOfIMessageAsync() {
    // Mirror of the IEvent registration — every consumer-side event registers under
    // both bases, so the framework's own event must too.
    var derivedTypes = JsonContextRegistry.GetRegisteredDerivedTypes<IMessage>().ToList();

    await Assert.That(derivedTypes).Contains(typeof(SagaCompletionWatchdogTickEvent));
  }

  [Test]
  public async Task SagasJsonContext_RoundTripsSagaCompletionWatchdogTickEventAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var original = new SagaCompletionWatchdogTickEvent {
      SagaName = "BulkImport",
      EntityId = Guid.NewGuid(),
      StreamId = Guid.NewGuid(),
      RescheduleCount = 2,
    };

    var json = System.Text.Json.JsonSerializer.Serialize(original, options);
    var round = System.Text.Json.JsonSerializer.Deserialize<SagaCompletionWatchdogTickEvent>(json, options);

    await Assert.That(round).IsNotNull();
    await Assert.That(round!.SagaName).IsEqualTo(original.SagaName);
    await Assert.That(round.EntityId).IsEqualTo(original.EntityId);
    await Assert.That(round.StreamId).IsEqualTo(original.StreamId);
    await Assert.That(round.RescheduleCount).IsEqualTo(original.RescheduleCount);
  }

  // ── The continuation request (#1001) ─────────────────────────────────────
  //
  // Published by BaseSagaService.CompleteSagaAsync when a finished saga declared a continuation, so it
  // crosses the same outbox, transport and inbox boundaries as the tick, and needs the same four layers.

  private static SagaContinuationRequestedEvent _continuation() => new() {
    SagaName = "EnrichImport",
    EntityId = Guid.CreateVersion7(),
    StreamId = Guid.CreateVersion7(),
    ParentSagaName = "BulkImport",
    ParentSagaId = Guid.CreateVersion7(),
    ParentFinalStatus = SagaStatus.CompletedWithFailures,
  };

  /// <summary>
  /// The stored and wire forms of the continuation's type name both resolve: the short form the
  /// outbox and event store keep, and the assembly-qualified form the dispatcher and lifecycle pass.
  /// </summary>
  /// <param name="fullyQualified">Whether to ask with the assembly-qualified name.</param>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ContinuationRequest_ResolvesByItsWireNameAsync(bool fullyQualified) {
    var name = fullyQualified
      ? typeof(SagaContinuationRequestedEvent).AssemblyQualifiedName!
      : "Whizbang.Sagas.SagaContinuationRequestedEvent, Whizbang.Sagas";
    var options = JsonContextRegistry.CreateCombinedOptions();

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(name, options);

    await Assert.That(typeInfo).IsNotNull()
      .Because("a transport or the inbox resolves the payload by its stored name; unresolved, the continuation is never started");
    await Assert.That(typeInfo!.Type).IsEqualTo(typeof(SagaContinuationRequestedEvent));
  }

  /// <summary>The continuation is a derived type of both message bases, for polymorphic reads.</summary>
  [Test]
  public async Task ContinuationRequest_IsRegisteredAsADerivedTypeOfIEventAndIMessageAsync() {
    await Assert.That(JsonContextRegistry.GetRegisteredDerivedTypes<IEvent>()).Contains(typeof(SagaContinuationRequestedEvent));
    await Assert.That(JsonContextRegistry.GetRegisteredDerivedTypes<IMessage>()).Contains(typeof(SagaContinuationRequestedEvent));
  }

  /// <summary>
  /// A continuation serialized as the outbox stores it comes back, through its stored type name, with
  /// every field the continuation's receptor reads.
  /// </summary>
  [Test]
  public async Task ContinuationRequest_RoundTripsThroughItsStoredTypeNameAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var original = _continuation();

    var stored = System.Text.Json.JsonSerializer.SerializeToElement(original, options.GetTypeInfo(typeof(SagaContinuationRequestedEvent)));
    var typeInfo = JsonContextRegistry.GetTypeInfoByName(TypeNameFormatter.Format(typeof(SagaContinuationRequestedEvent)), options)!;
    var round = (SagaContinuationRequestedEvent?)System.Text.Json.JsonSerializer.Deserialize(stored, typeInfo);

    await Assert.That(round).IsNotNull();
    await Assert.That(round!.SagaName).IsEqualTo(original.SagaName);
    await Assert.That(round.EntityId).IsEqualTo(original.EntityId);
    await Assert.That(round.StreamId).IsEqualTo(original.StreamId);
    await Assert.That(round.ParentSagaName).IsEqualTo(original.ParentSagaName);
    await Assert.That(round.ParentSagaId).IsEqualTo(original.ParentSagaId);
    await Assert.That(round.ParentFinalStatus).IsEqualTo(original.ParentFinalStatus);
  }

  /// <summary>A continuation read back as an <see cref="IEvent"/>, as the event store reads it, keeps its type.</summary>
  [Test]
  public async Task ContinuationRequest_RoundTripsAsAnIEventAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var eventInfo = JsonContextRegistry.GetPolymorphicTypeInfo<IEvent>(options)!;
    var original = _continuation();

    var json = System.Text.Json.JsonSerializer.Serialize<IEvent>(original, eventInfo);
    var round = System.Text.Json.JsonSerializer.Deserialize(json, eventInfo);

    await Assert.That(round).IsTypeOf<SagaContinuationRequestedEvent>();
    await Assert.That(((SagaContinuationRequestedEvent)round!).ParentSagaId).IsEqualTo(original.ParentSagaId);
  }

  // ── The outcome signals ──────────────────────────────────────────────────
  //
  // Published by BaseSagaService when a run that signals its outcome ends, so they cross the outbox,
  // the transport and the inbox like the continuation request.

  /// <summary>Both signals resolve by their stored and assembly-qualified names.</summary>
  /// <param name="rolledBack">Which signal to resolve.</param>
  /// <param name="fullyQualified">Whether to ask with the assembly-qualified name.</param>
  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task OutcomeSignal_ResolvesByItsWireNameAsync(bool rolledBack, bool fullyQualified) {
    var type = rolledBack ? typeof(SagaRolledBackEvent) : typeof(SagaCommittedEvent);
    var name = fullyQualified ? type.AssemblyQualifiedName! : $"{type.FullName}, Whizbang.Sagas";
    var options = JsonContextRegistry.CreateCombinedOptions();

    var typeInfo = JsonContextRegistry.GetTypeInfoByName(name, options);

    await Assert.That(typeInfo).IsNotNull()
      .Because("an unresolvable signal is never delivered, and a rollback nobody receives undoes nothing");
    await Assert.That(typeInfo!.Type).IsEqualTo(type);
    await Assert.That(JsonContextRegistry.GetRegisteredDerivedTypes<IEvent>()).Contains(type);
    await Assert.That(JsonContextRegistry.GetRegisteredDerivedTypes<IMessage>()).Contains(type);
  }

  /// <summary>A rollback read back as an <see cref="IEvent"/> keeps its type and every field a compensator reads.</summary>
  [Test]
  public async Task Rollback_RoundTripsAsAnIEventAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var eventInfo = JsonContextRegistry.GetPolymorphicTypeInfo<IEvent>(options)!;
    var original = new SagaRolledBackEvent {
      SagaName = "ConfigurationRollout",
      EntityId = Guid.CreateVersion7(),
      StreamId = Guid.CreateVersion7(),
      FinalStatus = SagaStatus.Failed,
      Reason = "step-2 failed",
    };

    var json = System.Text.Json.JsonSerializer.Serialize<IEvent>(original, eventInfo);
    var round = System.Text.Json.JsonSerializer.Deserialize(json, eventInfo);

    await Assert.That(round).IsTypeOf<SagaRolledBackEvent>();
    var back = (SagaRolledBackEvent)round!;
    await Assert.That(back.SagaName).IsEqualTo(original.SagaName);
    await Assert.That(back.EntityId).IsEqualTo(original.EntityId);
    await Assert.That(back.StreamId).IsEqualTo(original.StreamId);
    await Assert.That(back.FinalStatus).IsEqualTo(SagaStatus.Failed);
    await Assert.That(back.Reason).IsEqualTo(original.Reason);
    await Assert.That(back.Outcome).IsEqualTo(SagaOutcome.Rollback);
  }

  /// <summary>A commit's status survives the round trip, and an explicit rollback's missing status stays missing.</summary>
  [Test]
  public async Task OutcomeSignal_StatusSurvivesTheRoundTripAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var eventInfo = JsonContextRegistry.GetPolymorphicTypeInfo<IEvent>(options)!;

    var commit = System.Text.Json.JsonSerializer.Deserialize(
      System.Text.Json.JsonSerializer.Serialize<IEvent>(new SagaCommittedEvent { FinalStatus = SagaStatus.Completed }, eventInfo), eventInfo);
    var cancel = System.Text.Json.JsonSerializer.Deserialize(
      System.Text.Json.JsonSerializer.Serialize<IEvent>(new SagaRolledBackEvent { Reason = "canceled" }, eventInfo), eventInfo);

    await Assert.That(((SagaCommittedEvent)commit!).FinalStatus).IsEqualTo(SagaStatus.Completed);
    await Assert.That(((SagaRolledBackEvent)cancel!).FinalStatus).IsNull();
  }

  [Test]
  [Arguments(typeof(SagaCompletionWatchdogTickEvent))]
  [Arguments(typeof(SagaCompletionStalledEvent))]
  [Arguments(typeof(SagaContinuationRequestedEvent))]
  [Arguments(typeof(SagaCommittedEvent))]
  [Arguments(typeof(SagaRolledBackEvent))]
  [Arguments(typeof(SagaClosedEvent))]
  [Arguments(typeof(SagaCanceledEvent))]
  [Arguments(typeof(SagaAbandonedEvent))]
  [Arguments(typeof(SagaAbandonDeadlineEvent))]
  [Arguments(typeof(SagaReclaimDueEvent))]
  [Arguments(typeof(SagaCancelAccepted))]
  [Arguments(typeof(CancelSagaCommand))]
  public async Task AllSagaFrameworkTypes_ResolveBothBareAndEnvelope_ViaRegistryAndBinderAsync(Type messageType) {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var binder = new Whizbang.Core.Messaging.MultiPassMessageTypeBinder();
    var envelopeType = typeof(MessageEnvelope<>).MakeGenericType(messageType);

    var bareWire = TypeNameFormatter.Format(messageType);
    var bareVersioned = TypeNameFormatter.AssemblyQualifiedName(messageType);
    var envWire = TypeNameFormatter.Format(envelopeType);
    var envFormattedWithVersionedInner = Whizbang.Core.Messaging.EnvelopeTypeNameHelper.Format(bareVersioned);
    var envVersioned = TypeNameFormatter.AssemblyQualifiedName(envelopeType);

    await Assert.That(JsonContextRegistry.GetTypeInfoByName(bareWire, options)?.Type).IsEqualTo(messageType);
    await Assert.That(JsonContextRegistry.GetTypeInfoByName(bareVersioned, options)?.Type).IsEqualTo(messageType);
    await Assert.That(JsonContextRegistry.GetTypeInfoByName(envWire, options)?.Type).IsEqualTo(envelopeType);
    await Assert.That(JsonContextRegistry.GetTypeInfoByName(envFormattedWithVersionedInner, options)?.Type).IsEqualTo(envelopeType);
    await Assert.That(JsonContextRegistry.GetTypeInfoByName(envVersioned, options)?.Type).IsEqualTo(envelopeType);

    await Assert.That(binder.Bind(bareWire)).IsEqualTo(messageType);
    await Assert.That(binder.Bind(bareVersioned)).IsEqualTo(messageType);
    await Assert.That(binder.Bind(envWire)).IsEqualTo(envelopeType);
    await Assert.That(binder.Bind(envFormattedWithVersionedInner)).IsEqualTo(envelopeType);
    await Assert.That(binder.Bind(envVersioned)).IsEqualTo(envelopeType);
  }

  [Test]
  public async Task SagasAssembly_DeclaresTurnkeyRegistrar_AndRegisterIsIdempotentAsync() {
    var attrs = typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer).Assembly
      .GetCustomAttributes(typeof(WhizbangTurnkeyPackageAttribute), inherit: false)
      .Cast<WhizbangTurnkeyPackageAttribute>()
      .ToList();

    await Assert.That(attrs.Any(a => a.Registrar == typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer))).IsTrue()
      .Because("a host referencing Whizbang.Sagas without calling a Sagas API first must still load and register SagasJsonContextInitializer via its generated ModuleInitializer");

    var registerMethod = typeof(Whizbang.Sagas.Generated.SagasJsonContextInitializer)
      .GetMethod("Register", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, Type.EmptyTypes);
    await Assert.That(registerMethod).IsNotNull();

    // Calling Register() multiple times must be idempotent and not duplicate registrations.
    var beforeCount = JsonContextRegistry.RegisteredCount;
    registerMethod!.Invoke(null, null);
    registerMethod.Invoke(null, null);
    await Assert.That(JsonContextRegistry.RegisteredCount).IsEqualTo(beforeCount);
  }

  /// <summary>
  /// <c>Initialize()</c>, the name earlier releases exposed, still puts the registration in place and, like
  /// <c>Register()</c>, adds nothing when called again (#3248).
  /// </summary>
  [Test]
  public async Task Initialize_TheEarlierName_LeavesTheRegistrationInPlace_AndAddsNothingWhenRepeatedAsync() {
    Whizbang.Sagas.Generated.SagasJsonContextInitializer.Initialize();
    var registered = JsonContextRegistry.RegisteredCount;

    Whizbang.Sagas.Generated.SagasJsonContextInitializer.Initialize();

    await Assert.That(JsonContextRegistry.RegisteredCount).IsEqualTo(registered)
      .Because("a repeated call registers nothing twice");
    var options = JsonContextRegistry.CreateCombinedOptions();
    await Assert.That(options.GetTypeInfo(typeof(SagaClosedEvent))).IsNotNull()
      .Because("after Initialize() the Sagas messages resolve through the combined options");
  }

  /// <summary>
  /// Every message the Sagas assembly declares resolves on receive, found by scanning the assembly rather than by reading
  /// a list (#3248): a message added to Sagas is registered by the build, so this fails only if the build stops
  /// registering one.
  /// </summary>
  [Test]
  public async Task EveryMessageTheSagasAssemblyDeclares_ResolvesOnReceive_BareEnvelopedAndPolymorphicallyAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var binder = new Whizbang.Core.Messaging.MultiPassMessageTypeBinder();
    var types = typeof(SagaClosedEvent).Assembly.GetExportedTypes()
      // The default saga event base is never sent as itself: a consumer's generated context owns it with its derived types.
      .Where(t => t is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } && typeof(IMessage).IsAssignableFrom(t)
        && t != typeof(SagaEventBase))
      .ToList();
    await Assert.That(types).Contains(typeof(SagaClosedEvent)).Because("the control: the scan finds the framework's own events");

    foreach (var type in types) {
      var envelopeType = typeof(MessageEnvelope<>).MakeGenericType(type);
      var kind = typeof(ICommand).IsAssignableFrom(type) ? typeof(ICommand) : typeof(IEvent);
      await Assert.That(binder.Bind(TypeNameFormatter.AssemblyQualifiedName(type))).IsEqualTo(type)
        .Because($"{type.Name}'s bare wire name resolves");
      await Assert.That(binder.Bind(TypeNameFormatter.AssemblyQualifiedName(envelopeType))).IsEqualTo(envelopeType)
        .Because($"{type.Name}'s envelope resolves by name (#3206)");
      await Assert.That(JsonContextRegistry.GetTypeInfoByName(TypeNameFormatter.Format(envelopeType), options)?.Type).IsEqualTo(envelopeType)
        .Because($"{type.Name}'s envelope has JSON metadata a receiver reads it with");
      var derived = kind == typeof(ICommand)
        ? JsonContextRegistry.GetRegisteredDerivedTypes<ICommand>()
        : JsonContextRegistry.GetRegisteredDerivedTypes<IEvent>();
      await Assert.That(derived).Contains(type).Because($"a MessageEnvelope<{kind.Name}> read routes to {type.Name}");
      await Assert.That(JsonContextRegistry.GetRegisteredDerivedTypes<IMessage>()).Contains(type);
    }
  }
}
