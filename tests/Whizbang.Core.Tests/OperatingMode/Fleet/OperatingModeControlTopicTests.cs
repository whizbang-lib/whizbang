// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: the control topic is exempt from the messaging Hold, decided on the payload's own type, except on a broker
/// that belongs to another environment.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeControlTopicTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");

  private static RequestOperatingModeChange _request() =>
    new(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1", Guid.NewGuid(), 1, null);

  private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
  };

  private static string _envelopeTypeOf<T>() => TypeNameFormatter.Format(typeof(MessageEnvelope<T>));

  [Test]
  public async Task ControlExemption_IsDecidedOnThePayloadsRealType_NotItsWrapperAsync() {
    var json = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["text"] = "hello" });

    // The payload object's own type.
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(_request()), null)).IsTrue();
    // A payload carried as JSON: the type its envelope names.
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(json), _envelopeTypeOf<RequestOperatingModeChange>())).IsTrue();
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(json), _envelopeTypeOf<OperatingModeChanged>())).IsTrue();
    // A data-plane message wrapped the same way does not pass.
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(json), _envelopeTypeOf<OperatingModeDataMessage>())).IsFalse();
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(json), null)).IsFalse();
    // An object payload is judged by itself, whatever the envelope type claims.
    await Assert.That(OperatingModeControlTopic.IsControlMessage(_envelope(new OperatingModeDataMessage("x")), _envelopeTypeOf<RequestOperatingModeChange>())).IsFalse();
    await Assert.That(() => OperatingModeControlTopic.IsControlMessage(null!, null)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task PayloadTypeOf_ReadsTheInnerType_AndEveryControlTypeIsRegisteredAsControlPlaneAsync() {
    await Assert.That(OperatingModeControlTopic.PayloadTypeOf(_envelopeTypeOf<EnvironmentRebound>())).IsEqualTo(typeof(EnvironmentRebound));
    await Assert.That(OperatingModeControlTopic.PayloadTypeOf(TypeNameFormatter.Format(typeof(OperatingModeChangeRejected))))
      .IsEqualTo(typeof(OperatingModeChangeRejected));
    await Assert.That(OperatingModeControlTopic.PayloadTypeOf(" ")).IsNull();
    await Assert.That(OperatingModeControlTopic.PayloadTypeOf(_envelopeTypeOf<OperatingModeDataMessage>())).IsNull();
    await Assert.That(OperatingModeControlTopic.MessageTypes).Count().IsEqualTo(6);
    foreach (var type in OperatingModeControlTopic.MessageTypes) {
      await Assert.That(ControlPlaneTypeRegistry.IsControlPlane(TypeNameFormatter.Format(type))).IsTrue();
    }
  }

  [Test]
  public async Task Destinations_PublishCarriesTheSessionAndSubject_SubscribeIsOnePerServiceAsync() {
    var publish = OperatingModeControlTopic.PublishDestination(_request(), "billing");
    await Assert.That(publish.Address).IsEqualTo(OperatingModeControlTopic.NAME);
    await Assert.That(publish.RoutingKey).IsEqualTo("whizbang.core.operatingmode.fleet.requestoperatingmodechange");
    await Assert.That(publish.Metadata!["StreamId"].GetString()).IsEqualTo(OperatingModeEventStreams.For("billing").ToString());

    var subscribe = OperatingModeControlTopic.SubscribeDestination("billing");
    await Assert.That(subscribe.Address).IsEqualTo(OperatingModeControlTopic.NAME);
    await Assert.That(subscribe.RoutingKey).IsEqualTo("#");
    await Assert.That(subscribe.Metadata!["SubscriberName"].GetString()).IsEqualTo("billing");
    await Assert.That(() => OperatingModeControlTopic.PublishDestination(null!, "billing")).Throws<ArgumentNullException>();
    await Assert.That(() => OperatingModeControlTopic.SubscribeDestination(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ControlTopic_IsConsumedWhileMessagingIsHeld_NotOnAForeignBrokerAsync() {
    // Isolated with no fenced broker: relay and consume are held, the control topic is not.
    var held = new RecordingTransport();
    var guard = new OperatingModeTransportGuard(held, Engines.Build(TestOptionsMonitor.Of(ISOLATED)));
    var control = OperatingModeControlTopic.SubscribeDestination("billing");

    _ = await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, control, new TransportBatchOptions());
    await guard.PublishAsync(_envelope(_request()), OperatingModeControlTopic.PublishDestination(_request(), "billing"));
    await Assert.That(held.Calls).IsEquivalentTo(["subscribe:" + OperatingModeControlTopic.NAME, "publish:" + OperatingModeControlTopic.NAME],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);

    // Anything else on the control topic, and a control message anywhere else, is held like any other.
    await Assert.That(async () => await guard.PublishAsync(_envelope(new OperatingModeDataMessage("x")), control)).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.PublishAsync(null!, control)).Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.PublishAsync(_envelope(_request()), new TransportDestination("orders")))
      .Throws<CapabilityHeldException>();
    await Assert.That(async () => await guard.SubscribeBatchAsync((_, _) => Task.CompletedTask, new TransportDestination("orders"), new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();

    // A broker another environment owns: nothing is consumed, the control topic included.
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var foreignEngine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(bindings, new FakeBrokerMarker { Marker = Guid.NewGuid() }));
    var foreign = new RecordingTransport();
    var foreignGuard = new OperatingModeTransportGuard(foreign, foreignEngine);

    var refused = await Assert.That(async () => await foreignGuard.SubscribeBatchAsync((_, _) => Task.CompletedTask, control, new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();
    await Assert.That(refused!.Message).Contains("belongs to another environment");
    await Assert.That(foreign.Calls).IsEmpty();
    await Assert.That(foreignEngine.Current.BrokerForeign).IsTrue();
    await Assert.That(foreignEngine.Current.ControlPlaneAllowed).IsFalse();
  }

  [Test]
  public async Task ControlTopic_OnARestoredCopy_IsClosedUnlessTheBrokerIsTheCopysOwnAsync() {
    var sourceBroker = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
      Host = "db.restored",
    };
    var onSource = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(sourceBroker, new FakeBrokerMarker { Marker = _bound }));
    var onSourceState = await onSource.EnsureResolvedAsync();
    await Assert.That(onSourceState.BrokerForeign).IsTrue();

    var ownBroker = new FakeBindingStore { Binding = sourceBroker.Binding, Host = "db.restored" };
    var onOwn = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(ownBroker, new FakeBrokerMarker()));
    var onOwnState = await onOwn.EnsureResolvedAsync();
    await Assert.That(onOwnState.BrokerForeign).IsFalse();
    await Assert.That(onOwnState.ControlPlaneAllowed).IsTrue();
  }

  [Test]
  public async Task ControlTopic_WaitsForResolution_AndIsHeldWhenResolutionFailsAsync() {
    var bindings = new FakeBindingStore { AlwaysFail = new InvalidOperationException("database down") };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(bindings, new FakeBrokerMarker()));
    var guard = new OperatingModeTransportGuard(new RecordingTransport(), engine);
    await Assert.That(engine.Current.ControlPlaneAllowed).IsFalse();

    var held = await Assert.That(async () => await guard.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, OperatingModeControlTopic.SubscribeDestination("billing"), new TransportBatchOptions()))
      .Throws<CapabilityHeldException>();
    await Assert.That(held!.Message).Contains("not resolved yet");

    // Once it resolves, the control topic opens.
    bindings.AlwaysFail = null;
    var inner = new RecordingTransport();
    var resolving = new OperatingModeTransportGuard(inner, engine);
    _ = await resolving.SubscribeBatchAsync((_, _) => Task.CompletedTask, OperatingModeControlTopic.SubscribeDestination("billing"), new TransportBatchOptions());
    await Assert.That(inner.Calls).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ControlTopic_OnAProtectedNamespace_IsClosedAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a", new ProtectedNamespace("bus.example", "production")),
      new FakeOperatingStateStore(), Engines.Fence(bindings, new FakeBrokerMarker { Marker = _bound }));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.BrokerForeign).IsTrue();
    await Assert.That(state.ControlPlaneAllowed).IsFalse();
  }

  /// <summary>Records each call with its address; every call succeeds.</summary>
  internal sealed class RecordingTransport : ITransport {
    public List<string> Calls { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      Calls.Add("publish:" + destination.Address);
      return Task.CompletedTask;
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      Calls.Add("subscribe:" + destination.Address);
      return Task.FromResult<ISubscription>(null!);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      throw new NotSupportedException();
  }
}

/// <summary>A data-plane message, for the exemption tests.</summary>
internal sealed record OperatingModeDataMessage(string Text) : ICommand;
