// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.RunControl;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode.Fleet;

/// <summary>
/// #2713: the control topic's sender and receiver, over the in-process transport: a fleet request a service sends is
/// applied by every service subscribed, and every event is recorded in the fleet-state view.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeControlTopicWorkerTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");

  private sealed class Service : IAsyncDisposable {
    public required OperatingStateEngine Engine { get; init; }
    public required OperatingModeControlTopicChannel Channel { get; init; }
    public required OperatingModeControlTopicWorker Worker { get; init; }
    public required SignalingFleetStore Fleet { get; init; }

    public async ValueTask DisposeAsync() {
      await Worker.StopAsync(CancellationToken.None);
      Worker.Dispose();
      await Channel.DisposeAsync();
      Engine.Dispose();
    }
  }

  /// <summary>The in-memory view, signaling each record.</summary>
  internal sealed class SignalingFleetStore : IOperatingFleetStore {
    private readonly InMemoryOperatingFleetStore _inner = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waits = [];
    private int _recorded;

    public async Task RecordAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
      await _inner.RecordAsync(operatingModeEvent, cancellationToken);
      lock (_waits) {
        _recorded++;
        foreach (var wait in _waits.Where(w => w.Count <= _recorded).ToList()) {
          _waits.Remove(wait);
          wait.Signal.TrySetResult();
        }
      }
    }

    public Task WhenRecordedAsync(int count) {
      lock (_waits) {
        if (_recorded >= count) {
          return Task.CompletedTask;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waits.Add((count, signal));
        return signal.Task;
      }
    }

    public Task<IReadOnlyList<OperatingFleetInstance>> ReadInstancesAsync(CancellationToken cancellationToken) =>
      _inner.ReadInstancesAsync(cancellationToken);

    public Task<OperatingFleetRequest?> ReadRequestAsync(Guid requestId, CancellationToken cancellationToken) =>
      _inner.ReadRequestAsync(requestId, cancellationToken);
  }

  /// <summary>A logger that reports when the worker says it waits for the control plane (its event 1).</summary>
  private sealed class WaitingLogger : ILogger<OperatingModeControlTopicWorker> {
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the worker has caught a failed resolution and logged that it is pending.</summary>
    public TaskCompletionSource ResolutionPending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (eventId.Id == 1) {
        Waiting.TrySetResult();
      }
      if (eventId.Id == 4) {
        ResolutionPending.TrySetResult();
      }
    }
  }

  private static Service _build(ITransport bus, string name, OperatingStateEngine? given = null, WhizbangRunPermit? permit = null,
      ILogger<OperatingModeControlTopicWorker>? logger = null) {
    var fleet = new SignalingFleetStore();
    OperatingModeIdentity identity() => new(name, Engines.InstanceOf(name));
    OperatingModeControlTopicChannel? channel = null;
    var engine = given ?? Engines.Build(service: name, channel: new Deferred(() => channel!));
    var transport = new OperatingModeTransportGuard(bus, engine);
    channel = new OperatingModeControlTopicChannel(transport, new EnvelopeSerializer(), identity,
      new ServiceInstanceProvider(Engines.InstanceOf(name), name, "host", 1), new FakeTimeProvider(DateTimeOffset.UnixEpoch),
      NullLogger<OperatingModeControlTopicChannel>.Instance);
    var worker = new OperatingModeControlTopicWorker(transport, engine, fleet, new EnvelopeSerializer(), identity, permit ?? new WhizbangRunPermit(),
      logger ?? NullLogger<OperatingModeControlTopicWorker>.Instance);
    return new Service { Engine = engine, Channel = channel, Worker = worker, Fleet = fleet };
  }

  private sealed class Deferred(Func<IOperatingModeControlChannel> channel) : IOperatingModeControlChannel {
    public Task PublishAsync(RequestOperatingModeChange request, CancellationToken cancellationToken) =>
      channel().PublishAsync(request, cancellationToken);
  }

  private static async Task _startAsync(OperatingModeControlTopicWorker worker) {
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.Subscribed += () => subscribed.TrySetResult();
    await worker.StartAsync(CancellationToken.None);
    await subscribed.Task;
  }

  [Test]
  public async Task AFleetRequest_SentByOneService_IsAppliedByEveryServiceOnTheTopicAsync() {
    var bus = new InProcessTransport();
    await using var billing = _build(bus, "billing");
    await using var orders = _build(bus, "orders");
    await _startAsync(billing.Worker);
    await _startAsync(orders.Worker);
    var isolated = orders.Engine.WatchAsync().GetAsyncEnumerator();
    var next = isolated.MoveNextAsync();

    var result = await billing.Engine.RequestFleetAsync(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1");
    _ = await next;

    await Assert.That(result.Published).IsTrue();
    await Assert.That(isolated.Current.Mode).IsEqualTo(ISOLATED);
    await Assert.That(orders.Worker.IsReceiving).IsTrue();
    await isolated.DisposeAsync();
  }

  [Test]
  public async Task Events_PublishedByOneService_AreRecordedInTheOthersFleetViewAsync() {
    var bus = new InProcessTransport();
    await using var billing = _build(bus, "billing");
    await using var orders = _build(bus, "orders");
    await _startAsync(orders.Worker);
    var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var recorded = 0;
    billing.Channel.EventHandled += (_, _) => {
      if (Interlocked.Increment(ref recorded) == 2) {
        handled.TrySetResult();
      }
    };

    await billing.Channel.OnEventAsync(_changed("billing"), CancellationToken.None);
    await billing.Channel.OnEventAsync(_changed("billing") with { OccurredAt = DateTimeOffset.UnixEpoch.AddMinutes(1), To = ISOLATED },
      CancellationToken.None);
    await handled.Task;
    await orders.Fleet.WhenRecordedAsync(2);
    var instances = (await new OperatingFleetState(orders.Fleet).GetAsync()).Instances;

    await Assert.That(instances.Single().Service).IsEqualTo("billing");
    await Assert.That(instances.Single().Mode).IsEqualTo(ISOLATED);
  }

  private static OperatingModeChanged _changed(string service) => new() {
    StreamId = OperatingModeEventStreams.For(service),
    Service = service,
    Instance = Engines.InstanceOf(service),
    OccurredAt = DateTimeOffset.UnixEpoch,
    To = NORMAL,
    Source = OperatingStateSource.Configuration,
    Reason = "configured",
    Actor = "configuration",
    EffectiveCapabilities = [],
  };

  [Test]
  public async Task HandleAsync_TypedPayloads_AreAppliedAndRecorded_AndAnythingElseIsIgnoredAsync() {
    await using var billing = _build(new InProcessTransport(), "billing");
    var request = new RequestOperatingModeChange(ISOLATED, OperatingModeScope.AllServices, "incident", "operator-1", Guid.NewGuid(), 5, null);

    await billing.Worker.HandleAsync([
      new TransportMessage(_envelope(request), null),
      new TransportMessage(_envelope(_changed("orders")), null),
      new TransportMessage(_envelope("not a control message"), null),
      new TransportMessage(_envelope(System.Text.Json.JsonSerializer.SerializeToElement(1)), "Some.Type, Some.Assembly"),
      // JSON under a control type that does not read as it is dropped, not retried.
      new TransportMessage(_envelope<object>(System.Text.Json.JsonSerializer.SerializeToElement("[")),
        TypeNameFormatter.Format(typeof(MessageEnvelope<RequestOperatingModeChange>))),
    ], CancellationToken.None);

    await Assert.That(billing.Engine.Mode).IsEqualTo(ISOLATED);
    await Assert.That((await billing.Fleet.ReadInstancesAsync(CancellationToken.None)).Single().Service).IsEqualTo("orders");
  }

  private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
  };

  [Test]
  public async Task OnAForeignBroker_TheWorkerWaits_AndSubscribesOnceTheBrokerIsRebound_AndPausesWhenItClosesAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_bound, new EnvironmentIdentity("db.example", "app", "bus.example", "env-a"), DateTimeOffset.UnixEpoch, "first"),
    };
    var marker = new FakeBrokerMarker { Marker = Guid.NewGuid() };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(), Engines.Fence(bindings, marker));
    var logger = new WaitingLogger();
    await using var billing = _build(new InProcessTransport(), "billing", engine, logger: logger);
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    billing.Worker.Subscribed += () => subscribed.TrySetResult();

    // Before the worker subscribes, a gate transition changes nothing.
    await billing.Worker.ApplyAsync(engine.Current, CancellationToken.None);
    await billing.Worker.StartAsync(CancellationToken.None);
    _ = await engine.EnsureResolvedAsync();
    await Assert.That(engine.Current.ControlPlaneAllowed).IsFalse();
    // The worker has found the control plane closed and waits for the transition that opens it.
    await logger.Waiting.Task;
    await Assert.That(billing.Worker.IsReceiving).IsFalse();

    _ = await engine.RebindEnvironmentAsync("promoted", "operator-1");
    await subscribed.Task;
    await Assert.That(billing.Worker.IsReceiving).IsTrue();

    // A state that closes the control plane pauses the subscription; one that opens it resumes it.
    var foreignEngine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(),
      Engines.Fence(new FakeBindingStore { Binding = bindings.Binding }, new FakeBrokerMarker { Marker = Guid.NewGuid() }));
    var foreign = await foreignEngine.EnsureResolvedAsync();
    await billing.Worker.ApplyAsync(foreign, CancellationToken.None);
    await Assert.That(billing.Worker.IsReceiving).IsFalse();
    await billing.Worker.ApplyAsync(engine.Current, CancellationToken.None);
    await Assert.That(billing.Worker.IsReceiving).IsTrue();
    await Assert.That(async () => await billing.Worker.ApplyAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task WhileTheStateCannotBeResolved_TheWorkerWaits_AndSubscribesOnceItIsAsync() {
    var bindings = new FakeBindingStore { AlwaysFail = new InvalidOperationException("database down") };
    var engine = Engines.Build(TestOptionsMonitor.Of(NORMAL, "env-a"), new FakeOperatingStateStore(), Engines.Fence(bindings, new FakeBrokerMarker()));
    var logger = new WaitingLogger();
    await using var billing = _build(new InProcessTransport(), "billing", engine, logger: logger);
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    billing.Worker.Subscribed += () => subscribed.TrySetResult();

    await billing.Worker.StartAsync(CancellationToken.None);
    // The worker has caught the failed resolution. Waiting for a read to start instead let the test clear the failure
    // before that read checked it, so the read succeeded and the worker never saw a failure.
    await logger.ResolutionPending.Task;
    await Assert.That(billing.Worker.IsReceiving).IsFalse();
    bindings.AlwaysFail = null;
    _ = await engine.EnsureResolvedAsync();
    await subscribed.Task;

    await Assert.That(billing.Worker.IsReceiving).IsTrue();
  }

  [Test]
  public async Task AClosedRunPermit_PausesTheControlTopic_AndReopeningResumesItAsync() {
    var permit = new WhizbangRunPermit();
    await using var billing = _build(new InProcessTransport(), "billing", permit: permit);
    await _startAsync(billing.Worker);
    await Assert.That(billing.Worker.IsReceiving).IsTrue();

    await permit.ChangeAsync(RunState.Paused, CancellationToken.None);
    await Assert.That(billing.Worker.IsReceiving).IsFalse();
    await permit.ChangeAsync(RunState.Running, CancellationToken.None);
    await Assert.That(billing.Worker.IsReceiving).IsTrue();
  }

  /// <summary>
  /// #2988: a subscribe waits while the datastore is unreachable, and the transition that ends that wait goes through this
  /// worker's gate: neither it nor a stop of the run permit may wait for the subscribe.
  /// </summary>
  [Test]
  public async Task ASubscribeThatIsWaiting_HoldsUpNeitherATransitionNorAStopAsync() {
    var permit = new WhizbangRunPermit();
    var bus = new PendingSubscribeTransport();
    await using var billing = _build(bus, "billing", permit: permit);
    await billing.Worker.StartAsync(CancellationToken.None);
    await bus.Attempted;

    await billing.Worker.ApplyAsync(billing.Engine.Current, CancellationToken.None);
    await permit.ChangeAsync(RunState.Stopped, CancellationToken.None);
    await billing.Worker.StopAsync(CancellationToken.None);

    await Assert.That(billing.Worker.IsReceiving).IsFalse();
  }

  [Test]
  public async Task APermitClosedBeforeTheSubscriptionOpens_KeepsItPausedAsync() {
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Paused, CancellationToken.None);
    await using var billing = _build(new InProcessTransport(), "billing", permit: permit);

    await _startAsync(billing.Worker);

    await Assert.That(billing.Worker.IsReceiving).IsFalse();
  }
}
