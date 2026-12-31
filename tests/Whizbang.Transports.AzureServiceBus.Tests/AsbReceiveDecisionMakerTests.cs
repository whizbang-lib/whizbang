// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// The receive decision's policy. A valid envelope the local service can't bind to a CLR type
/// (unknown JsonTypeInfo or shape rejection) is handed on as received to be stored (#1720), so
/// services that receive events from contracts assemblies they don't reference neither drop them
/// nor accumulate them in the broker DLQ. Only a body that is not a readable envelope is
/// dead-lettered at the broker, where the dead-letter drain gives it custody.
/// </summary>
public class AsbReceiveDecisionMakerTests {
  private static readonly JsonSerializerOptions _jsonOptions = new() {
    TypeInfoResolver = new DefaultJsonTypeInfoResolver()
  };

  private static Dictionary<string, object> _withEnvelopeType(string typeName) =>
    new() {
      [AsbMessageHeaderReader.ENVELOPE_TYPE_PROPERTY_KEY] = typeName,
    };

  [Test]
  public async Task Decide_NoEnvelopeTypeProperty_ReturnsDeadLetterAsync() {
    // Genuine broker-metadata failure — the message has no metadata to route on.
    // Dead-lettering at the broker is correct here; redelivery wouldn't help.
    var decider = new AsbReceiveDecisionMaker();
    var props = new Dictionary<string, object>();  // no EnvelopeType

    var decision = decider.Decide(props, "{}", _resolveAlwaysNull, _jsonOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingEnvelopeType");
  }

  [Test]
  public async Task Decide_UnregisteredEnvelopeType_BodyNotAnEnvelope_ReturnsDeadLetterAsync() {
    // A body that is only an id is not a readable envelope, so it cannot be stored: dead-lettered,
    // never acked and dropped (#1720). A valid envelope of the same type is handed on as received.
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[Unknown.Event, UnknownContracts]]");

    var decision = decider.Decide(props, """{"id":"00000000-0000-0000-0000-000000000000"}""", _resolveAlwaysNull, _jsonOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingJsonTypeInfo");
    await Assert.That(decision.EnvelopeTypeName).IsEqualTo("Whizbang.Core.Observability.MessageEnvelope`1[[Unknown.Event, UnknownContracts]]");
    await Assert.That(decision.Envelope).IsNull();
  }

  [Test]
  public async Task Decide_ResolverHitsButDeserializeReturnsNull_ReturnsDeadLetterAsync() {
    // JsonTypeInfo resolved but JsonSerializer.Deserialize returns null (e.g., body is just
    // "null"): not a readable envelope either, so it is dead-lettered (#1720).
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[Foo]]");
    var typeInfo = (JsonTypeInfo<MessageEnvelope<JsonElement>>)_jsonOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));

    var decision = decider.Decide(props, "null", (_, _) => typeInfo, _jsonOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("DeserializationFailed");
  }

  [Test]
  public async Task Decide_ResolverHitsAndDeserializeSucceeds_ReturnsProcessAsync() {
    // Round-trip a real envelope so we don't depend on hand-crafted JSON matching the
    // current envelope shape — the test is about the decision policy, not the envelope's
    // wire format. JsonContextRegistry's options are used so Vogen converters are wired.
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[JsonElement]]");
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = (JsonTypeInfo<MessageEnvelope<JsonElement>>)combinedOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));

    var envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = JsonElement.Parse("""{"Later":"kept"}"""),
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = (Guid)TrackedGuid.New(),
          ServiceName = "test",
          HostName = "test-host",
          ProcessId = 1,
        },
        Timestamp = DateTimeOffset.UtcNow,
      }],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Local, Source = MessageSource.Local },
    };
    var body = JsonSerializer.Serialize(envelope, typeInfo);

    var decision = decider.Decide(props, body, (_, _) => typeInfo, combinedOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process);
    await Assert.That(decision.Reason).IsEqualTo("Ok");
    await Assert.That(decision.Envelope).IsNotNull();
    await Assert.That(decision.ReceivedPayload!.Value.GetProperty("Later").GetString()).IsEqualTo("kept")
      .Because("the payload goes on as its sender wrote it, beside the typed envelope (#3389)");
  }

  private static JsonTypeInfo? _resolveAlwaysNull(string typeName, JsonSerializerOptions options) => null;

  // ============================================================
  // Slice 2 — receptor-registry filter at receive
  //
  // Even when the envelope deserializes successfully (typed inner CLR type IS registered),
  // some services receive events they have NO handler for (no IReceptor + no perspective Apply).
  // Production observation: thousands of stuck inbox rows for a handler that lives in a
  // different consumer service, not the one receiving the event. The dispatcher silently no-op'd; rows
  // accumulated forever. With this filter, those messages drop at receive instead of storing.
  // ============================================================

  [Test]
  public async Task Decide_IsClaimHeaderPresentWithNullValue_IsNotAClaim_ReturnsProcessAsync() {
    // AMQP application properties may carry a null. An is-claim header holding null says nothing
    // about a claim, so the envelope type is resolved as named and the message processes normally,
    // rather than being treated as a claim whose original body must be downloaded.
    var decider = new AsbReceiveDecisionMaker();
    const string envelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[JsonElement]]";
    var props = new Dictionary<string, object> {
      [AsbMessageHeaderReader.ENVELOPE_TYPE_PROPERTY_KEY] = envelopeType,
      [BodyOffloadPostSerializeHook.IS_CLAIM_METADATA_KEY] = null!,
    };
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var typeInfo = (JsonTypeInfo<MessageEnvelope<JsonElement>>)combinedOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    var body = JsonSerializer.Serialize(_makeEnvelope(), typeInfo);
    var requestedNames = new List<string>();

    var decision = decider.Decide(props, body, (name, _) => { requestedNames.Add(name); return typeInfo; }, combinedOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process);
    await Assert.That(requestedNames).Contains(envelopeType)
      .Because("a null is-claim header must leave the envelope type to resolve as named, not swap in the claim envelope");
  }

  [Test]
  public async Task Decide_PoisonVerdictWithoutDetail_DescribesTheQuarantineByItsReasonAsync() {
    // A detector may quarantine without a human-readable detail. The dead-letter description
    // must still say why, so it falls back to the verdict's reason rather than going blank.
    var decider = new AsbReceiveDecisionMaker();
    var detector = new StubPoisonDetector(
      new Whizbang.Core.Routing.PoisonVerdict(true, Whizbang.Core.Routing.PoisonQuarantineReason.MessageAgeExceeded));

    var decision = decider.Decide(
      new Dictionary<string, object>(), "{}", _resolveAlwaysNull, _jsonOptions,
      poisonDetector: detector);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Description).IsEqualTo(nameof(Whizbang.Core.Routing.PoisonQuarantineReason.MessageAgeExceeded));
  }

  // ============================================================
  // Body-offload (claim-check) — a message whose serialized body exceeds the transport limit is
  // offloaded: the wire payload becomes BodyClaimEnvelopePayload, the ORIGINAL type is carried in
  // whizbang.original-type, and TransportConsumerWorker rehydrates the real message downstream.
  //
  // REGRESSION observed in production: a large bulk status-update command silently did nothing. The
  // command exceeded ASB's 256 KB limit → offloaded. On receive, Decide's
  // since-removed no-consumer filter ran against the CLAIM payload type (BodyClaimEnvelopePayload),
  // which no service has a receptor for, and dropped the message before rehydration. Every offloaded
  // message died here. A claim must reach the handler, which rehydrates the real type downstream.
  // ============================================================

  [Test]
  public async Task Decide_OffloadedClaimMessage_OriginalHandledLocally_ReturnsProcessNotDropAsync() {
    var decider = new AsbReceiveDecisionMaker();
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var claimTypeInfo = (JsonTypeInfo<MessageEnvelope<BodyClaimEnvelopePayload>>)
      combinedOptions.GetTypeInfo(typeof(MessageEnvelope<BodyClaimEnvelopePayload>));

    var claim = new MessageBodyClaim(
      ProviderName: "test-store",
      StorageKey: "key-123",
      Size: 900_000,
      ContentHash: "sha256-deadbeef",
      ContentType: "application/json",
      UploadedAt: DateTimeOffset.UtcNow);
    const string originalEnvelopeType =
      "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.BigCommand, MyApp.Contracts]], Whizbang.Core";

    var envelope = new MessageEnvelope<BodyClaimEnvelopePayload> {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = new BodyClaimEnvelopePayload(claim, "application/json", originalEnvelopeType),
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = (Guid)TrackedGuid.New(),
          ServiceName = "test",
          HostName = "test-host",
          ProcessId = 1,
        },
        Timestamp = DateTimeOffset.UtcNow,
      }],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Local, Source = MessageSource.Local },
    };
    var body = JsonSerializer.Serialize(envelope, claimTypeInfo);

    // Faithful to the wire: is-claim arrives as an AMQP boolean (ToString() == "True"); ENVELOPE_TYPE
    // names the claim envelope; original-type carries the real type.
    var props = new Dictionary<string, object> {
      [AsbMessageHeaderReader.ENVELOPE_TYPE_PROPERTY_KEY] =
        "Whizbang.Core.Observability.MessageEnvelope`1[[Whizbang.Core.Offloads.BodyClaimEnvelopePayload, Whizbang.Core]], Whizbang.Core",
      [BodyOffloadPostSerializeHook.IS_CLAIM_METADATA_KEY] = true,
      [BodyOffloadPostSerializeHook.ORIGINAL_TYPE_METADATA_KEY] = originalEnvelopeType,
    };

    // Service consumes its real messages but has NO receptor for the internal claim type.

    var decision = decider.Decide(props, body, (_, _) => claimTypeInfo, combinedOptions);

    // Must Process so TransportConsumerWorker.MaybeRehydrateAsync can download + rehydrate the
    // original message.
    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process);
    await Assert.That(decision.Reason).IsEqualTo("Ok");
  }

  [Test]
  public async Task Decide_OffloadedClaimMessage_WithOriginalEnvelopeTypeAndBoolTrueClaim_ReturnsClaimEnvelopeAsync() {
    // Faithful to real wire: ENVELOPE_TYPE_PROPERTY stays as the ORIGINAL (possibly unregistered)
    // envelope type for routing/filter visibility, while whizbang.is-claim arrives as CLR bool true
    // (whose .ToString() is "True", capital T). Using real JsonContextRegistry.GetTypeInfoByName +
    // MultiPassMessageTypeBinder must still recognize the claim and deserialize as BodyClaimEnvelopePayload.
    var decider = new AsbReceiveDecisionMaker();
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var claimTypeInfo = (JsonTypeInfo<MessageEnvelope<BodyClaimEnvelopePayload>>)
      combinedOptions.GetTypeInfo(typeof(MessageEnvelope<BodyClaimEnvelopePayload>));

    var claim = new MessageBodyClaim(
      ProviderName: "test-store",
      StorageKey: "key-bool-true",
      Size: 900_000,
      ContentHash: "sha256-deadbeef",
      ContentType: "application/json",
      UploadedAt: new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
    const string originalEnvelopeType =
      "Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Commands.UnregisteredBigCommand, MyApp.Contracts]], Whizbang.Core";

    var envelope = new MessageEnvelope<BodyClaimEnvelopePayload> {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = new BodyClaimEnvelopePayload(claim, "application/json", originalEnvelopeType),
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = (Guid)TrackedGuid.New(),
          ServiceName = "test",
          HostName = "test-host",
          ProcessId = 1,
        },
        Timestamp = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero),
      }],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Local, Source = MessageSource.Local },
    };
    var body = JsonSerializer.Serialize(envelope, claimTypeInfo);

    var props = new Dictionary<string, object> {
      [AsbMessageHeaderReader.ENVELOPE_TYPE_PROPERTY_KEY] = originalEnvelopeType,
      [BodyOffloadPostSerializeHook.IS_CLAIM_METADATA_KEY] = true,
      [BodyOffloadPostSerializeHook.ORIGINAL_TYPE_METADATA_KEY] = originalEnvelopeType,
    };

    var decision = decider.Decide(
      props,
      body,
      Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName,
      combinedOptions,
      typeBinder: new MultiPassMessageTypeBinder());

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process);
    await Assert.That(decision.Reason).IsEqualTo(AsbReceiveReason.OK);
    await Assert.That(decision.Envelope?.Payload).IsTypeOf<BodyClaimEnvelopePayload>();
  }

  // ============================================================
  // Slice 4 — multi-pass type binder fallback when JsonContextRegistry misses
  //
  // JsonContextRegistry only knows types whose source-generated JsonTypeInfo was registered
  // via [ModuleInitializer]. When that misses but the type IS resolvable in the loaded
  // assemblies (e.g., assembly-rename case the registry can't follow), the binder cascade
  // resolves it and the decision maker re-attempts JsonTypeInfo via options.GetTypeInfo.
  // ============================================================

  [Test]
  public async Task Decide_RegistryMisses_BinderResolves_ReturnsProcessAsync() {
    // Force the registry-side lookup to miss; binder resolves via a permissive impl that
    // returns the MessageEnvelope<JsonElement> type directly. options.GetTypeInfo(type)
    // produces a typeInfo that successfully deserializes the body.
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var envelope = _makeEnvelope();
    const string envelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[JsonElement]], Whizbang.Core";
    var typeInfo = (JsonTypeInfo<MessageEnvelope<JsonElement>>)combinedOptions.GetTypeInfo(typeof(MessageEnvelope<JsonElement>));
    var body = JsonSerializer.Serialize(envelope, typeInfo);

    var decider = new AsbReceiveDecisionMaker();
    var binder = new FakeBinder(typeof(MessageEnvelope<JsonElement>));
    var props = _withEnvelopeType(envelopeType);

    var decision = decider.Decide(
      props, body,
      _resolveAlwaysNull,  // registry says no
      combinedOptions,
      rawReceptorRegistry: null,
      typeBinder: binder);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process);
    await Assert.That(decision.Reason).IsEqualTo("Ok");
    await Assert.That(decision.Envelope).IsNotNull();
  }

  [Test]
  public async Task Decide_RegistryMisses_BinderAlsoMisses_FallsThroughToDeadLetterAsync() {
    var decider = new AsbReceiveDecisionMaker();
    var binder = new FakeBinder(null);  // binder also misses
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[Unknown]]");

    var decision = decider.Decide(
      props, """{"p":{}}""",
      _resolveAlwaysNull, _jsonOptions, rawReceptorRegistry: null,
      typeBinder: binder);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingJsonTypeInfo");
  }

  private sealed class FakeBinder(Type? returnType) : IMessageTypeBinder {
    public Type? Bind(string assemblyQualifiedName) => returnType;
    public (Type? Type, MessageTypeBinderPass Pass) BindWithDiagnostics(string assemblyQualifiedName) =>
      (returnType, returnType is null ? MessageTypeBinderPass.Miss : MessageTypeBinderPass.TypeFullNameAcrossAssemblies);
  }

  // ============================================================
  // Slice 5 — opt-in raw JSON receptor wire-up
  //
  // When the typed JsonTypeInfo lookup misses but a raw receptor is registered for the
  // envelope's inner message type, the decision hands the envelope on as received and carries the
  // receptor; the transport invokes it with the "p" payload once the handler has stored the message
  // (#1720). A body that is not a readable envelope is dead-lettered either way.
  // ============================================================

  private sealed class FakeRawReceptor(string targetName) : Whizbang.Core.Messaging.IRawReceptor {
    public string TargetMessageTypeName { get; } = targetName;
    public Task HandleAsync(JsonElement payload, System.Threading.CancellationToken cancellationToken) => Task.CompletedTask;
  }

  [Test]
  public async Task Decide_TypeInfoMisses_NoRawReceptor_FallsThroughToDeadLetterAsync() {
    var rawRegistry = new Whizbang.Core.Messaging.RawReceptorRegistry([]);
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[Unknown.Type, UnknownAsm]]");

    var decision = decider.Decide(
      props, """{"p":{}}""", _resolveAlwaysNull, _jsonOptions,
      rawReceptorRegistry: rawRegistry);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingJsonTypeInfo");
  }

  [Test]
  public async Task Decide_TypeInfoMisses_RawReceptorButMalformedBody_FallsThroughToDeadLetterAsync() {
    var receptor = new FakeRawReceptor("MyApp.Foo, MyApp");
    var rawRegistry = new Whizbang.Core.Messaging.RawReceptorRegistry([receptor]);
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Core.Observability.MessageEnvelope`1[[MyApp.Foo, MyApp]]");

    var decision = decider.Decide(
      props, "not valid json{{{", _resolveAlwaysNull, _jsonOptions,
      rawReceptorRegistry: rawRegistry);

    // Not a readable envelope: dead-lettered, and no raw receptor is attached.
    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingJsonTypeInfo");
  }

  [Test]
  public async Task Decide_BinderBindsButOptionsCannotResolve_ReturnsDeadLetterInsteadOfThrowingAsync() {
    // The binder fallback resolves a LOADABLE type the serializer holds no metadata for.
    // STJ's GetTypeInfo throws NotSupportedException there — and an unguarded throw escapes
    // Decide, the transport abandons the delivery, and the broker redelivers the same
    // undeserializable message forever (observed live: every redelivery bundle in a fleet
    // looped at thousands of errors per hour). An unbindable message must degrade to the
    // same graceful ack-and-drop as a registry miss, never an abandon loop.
    var decider = new AsbReceiveDecisionMaker();
    var props = _withEnvelopeType("Whizbang.Transports.AzureServiceBus.Tests.AsbReceiveDecisionMakerTests+UnresolvableProbe, Whizbang.Transports.AzureServiceBus.Tests");
    var binder = new BindsToUnresolvableType();
    // Source-gen-shaped options with NO metadata for the probe — the production condition:
    // the type is loadable but no registered context can serve it, so GetTypeInfo throws.
    var barrenOptions = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine()
    };

    var decision = decider.Decide(
      props, """{"p":1}""", _resolveAlwaysNull, barrenOptions,
      rawReceptorRegistry: null,
      typeBinder: binder);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.DeadLetter);
    await Assert.That(decision.Reason).IsEqualTo("MissingJsonTypeInfo");
  }

  /// <summary>A loadable type deliberately absent from every registered JSON context.</summary>
  private sealed class UnresolvableProbe;

  private sealed class BindsToUnresolvableType : Whizbang.Core.Messaging.IMessageTypeBinder {
    public Type? Bind(string assemblyQualifiedName) => typeof(UnresolvableProbe);
    public (Type? Type, Whizbang.Core.Messaging.MessageTypeBinderPass Pass) BindWithDiagnostics(string assemblyQualifiedName) =>
      (typeof(UnresolvableProbe), Whizbang.Core.Messaging.MessageTypeBinderPass.ExactStrongName);
  }

  private static MessageEnvelope<JsonElement> _makeEnvelope() => new() {
    MessageId = MessageId.From((Guid)TrackedGuid.New()),
    Payload = JsonElement.Parse("{}"),
    Hops = [new MessageHop {
      Type = HopType.Current,
      ServiceInstance = new ServiceInstanceInfo {
        InstanceId = (Guid)TrackedGuid.New(),
        ServiceName = "test",
        HostName = "test-host",
        ProcessId = 1,
      },
      Timestamp = DateTimeOffset.UtcNow,
    }],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Local, Source = MessageSource.Local },
  };

  // ============================================================
  // Composites — a composite event (redelivery bundle, coalesced batch, audit composite) is
  // wire-only: NO service registers a receptor or perspective for the composite type itself; its
  // consumers are the INNER events, which only become addressable after the dispatch-seam fan-out.
  //
  // REGRESSION observed on a consumer fleet: every stream-integrity RedeliveryComposite served by
  // an origin was acked and dropped here as NoLocalConsumer, at EVERY service including the requester:
  // so repair deficits never closed and the repair drain re-requested forever (amplifying broker
  // ops-rate load). The worker-level no-consumer gates already exempt composites
  // (CompositeInboxFanout.IsCompositeWireType); this transport-level filter must too. The payload
  // is TYPED here (the envelope deserialized), so the marker interface is the authoritative check.
  // ============================================================

  [Test]
  public async Task Decide_CompositePayload_NoLocalConsumer_ReturnsProcessNotDropAsync() {
    var decider = new AsbReceiveDecisionMaker();
    var combinedOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
    var compositeTypeInfo = (JsonTypeInfo<MessageEnvelope<RedeliveryComposite>>)
      combinedOptions.GetTypeInfo(typeof(MessageEnvelope<RedeliveryComposite>));

    var streamId = (Guid)TrackedGuid.New();
    using var innerDoc = JsonDocument.Parse("""{"Name":"restored-by-repair"}""");
    var envelope = new MessageEnvelope<RedeliveryComposite> {
      MessageId = MessageId.From((Guid)TrackedGuid.New()),
      Payload = new RedeliveryComposite {
        StreamId = streamId,
        InnerPayloads = [innerDoc.RootElement.Clone()],
        InnerTypeNames = ["MyApp.Events.SomethingHappened, MyApp.Contracts"],
        InnerEventIds = [(Guid)TrackedGuid.New()],
        OriginServiceId = (Guid)TrackedGuid.New(),
        InnerCommitSequences = [42L],
      },
      Hops = [new MessageHop {
        Type = HopType.Current,
        ServiceInstance = new ServiceInstanceInfo {
          InstanceId = (Guid)TrackedGuid.New(),
          ServiceName = "origin-service",
          HostName = "origin-host",
          ProcessId = 1,
        },
        Timestamp = DateTimeOffset.UtcNow,
      }],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
      Target = "this-service",
    };
    var body = JsonSerializer.Serialize(envelope, compositeTypeInfo);
    var props = _withEnvelopeType(
      "Whizbang.Core.Observability.MessageEnvelope`1[[Whizbang.Core.Minting.RedeliveryComposite, Whizbang.Core]], Whizbang.Core");

    // Faithful to every real service: nothing consumes the composite type itself.

    var decision = decider.Decide(props, body, (_, _) => compositeTypeInfo, combinedOptions);

    await Assert.That(decision.Action).IsEqualTo(AsbReceiveAction.Process)
      .Because("a composite has no receptor anywhere by design — dropping it as NoLocalConsumer "
             + "silently discards the whole bundle before the dispatch seam can fan out its inner "
             + "events, which is exactly the repair-starvation regression this test pins");
    await Assert.That(decision.Reason).IsEqualTo("Ok");
  }

}

