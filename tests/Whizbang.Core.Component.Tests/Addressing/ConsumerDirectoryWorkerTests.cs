// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.RunControl;
using Whizbang.Core.Signals;
using Whizbang.Core.Tests.OperatingMode;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>An event the consumer-directory component tests advertise and publish.</summary>
public sealed record DirectoryProbePlaced([property: StreamId] Guid OrderId) : IEvent;

/// <summary>
/// #2847: the consumer directory end to end, over the in-process transport: a service's advertisement travels the
/// control topic and every service addresses that service's types to it (D4); the worker's loop advertises at start,
/// at once on a runtime registration change (F10), and on every interval; a peer's signal reloads the directory; a
/// failed cycle is reported and retried.
/// </summary>
[Category("Addressing")]
public class ConsumerDirectoryWorkerTests {
  private static readonly string _probe = TypeNameFormatter.Format(typeof(DirectoryProbePlaced));

  private sealed class Service : IAsyncDisposable {
    public required ConsumerDirectory Directory { get; init; }
    public required ConsumerDirectoryWorker Worker { get; init; }
    public required OperatingModeControlTopicWorker ControlWorker { get; init; }
    public required OperatingModeTransportGuard Transport { get; init; }
    public required TeeTransport Tee { get; init; }
    public required OperatingStateEngine Engine { get; init; }
    public required FakeTimeProvider Time { get; init; }
    public required Registry Registry { get; init; }

    public async ValueTask DisposeAsync() {
      await ControlWorker.StopAsync(CancellationToken.None);
      ControlWorker.Dispose();
      await Worker.StopAsync(CancellationToken.None);
      Worker.Dispose();
      Engine.Dispose();
    }
  }

  private static Service _build(
      ITransport bus, string name, Func<KeepSet> keepSet, AddressedDeliveryOptions? options = null, IConsumerDirectoryStore? store = null,
      ISignalBus? signals = null, WhizbangRunPermit? permit = null, ILogger<ConsumerDirectoryWorker>? logger = null) {
    options ??= new AddressedDeliveryOptions { ChangeDebounceSeconds = 0 };
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    store ??= new InMemoryConsumerDirectoryStore(time);
    var metrics = new AddressedDeliveryMetrics(new MeterFactory());
    var directory = new ConsumerDirectory(store, Options.Create(options), time, NullMessageTypeCatalog.Instance, metrics,
      NullLogger<ConsumerDirectory>.Instance, signals ?? NullSignalBus.Instance);
    var engine = Engines.Build(service: name);
    var tee = new TeeTransport(bus);
    var transport = new OperatingModeTransportGuard(new AddressedStampingTransport(tee, directory), engine);
    var instance = new ServiceInstanceProvider(Engines.InstanceOf(name), name, "host", 1);
    var registry = new Registry();
    var control = new OperatingModeControlTopicWorker(transport, engine, new InMemoryOperatingFleetStore(), new EnvelopeSerializer(),
      () => new OperatingModeIdentity(name, Engines.InstanceOf(name)), new WhizbangRunPermit(),
      NullLogger<OperatingModeControlTopicWorker>.Instance,
      [new ConsumerDirectoryControlHandler(directory, signals ?? NullSignalBus.Instance)]);
    var worker = new ConsumerDirectoryWorker(directory, store, transport, new EnvelopeSerializer(), instance, Options.Create(options), keepSet,
      registry, signals ?? NullSignalBus.Instance, time, metrics, logger ?? NullLogger<ConsumerDirectoryWorker>.Instance,
      permit ?? new WhizbangRunPermit());
    return new Service {
      Directory = directory,
      Worker = worker,
      ControlWorker = control,
      Transport = transport,
      Tee = tee,
      Engine = engine,
      Time = time,
      Registry = registry,
    };
  }

  private static async Task _subscribeAsync(OperatingModeControlTopicWorker worker) {
    var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.Subscribed += () => subscribed.TrySetResult();
    await worker.StartAsync(CancellationToken.None);
    await subscribed.Task;
  }

  private static Task _whenAsync(ConsumerDirectory directory, Func<bool> condition) {
    var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void onChanged() {
      if (condition()) {
        reached.TrySetResult();
      }
    }
    directory.Changed += onChanged;
    if (condition()) {
      reached.TrySetResult();
    }
    return reached.Task.ContinueWith(_ => directory.Changed -= onChanged, TaskScheduler.Default);
  }

  [Test]
  public async Task TwoServices_OnTheControlTopic_EachAddressesWhatTheOtherAdvertisesAsync(CancellationToken cancellationToken) {
    var bus = new InProcessTransport();
    await using var billing = _build(bus, "billing", () => KeepSet.Create([_probe], []));
    await using var orders = _build(bus, "orders", () => KeepSet.Empty);
    await _subscribeAsync(billing.ControlWorker);
    await _subscribeAsync(orders.ControlWorker);
    await orders.Directory.ReloadAsync(cancellationToken);
    var learned = _whenAsync(orders.Directory, () => orders.Directory.RecipientsOf(_probe).Contains("billing"));

    _ = await billing.Worker.RunOnceAsync(force: false, cancellationToken);
    await learned.WaitAsync(cancellationToken);

    // Orders now addresses the probe to billing on every publish path: here the transport directly.
    await orders.Transport.PublishAsync(_envelope(), new TransportDestination("whizbang.core.tests.addressing"), EnvelopeTypeNameHelper.Format(_probe),
      cancellationToken: cancellationToken);
    var stamps = orders.Tee.Published.Single(d => d.Address == "whizbang.core.tests.addressing").Metadata!;

    await Assert.That(orders.Directory.State).IsEqualTo(ConsumerDirectoryState.Settled);
    await Assert.That(stamps.Keys).IsEquivalentTo([AddressedDeliveryHeaders.MARKER, "whizbang.to.billing"]);
    await Assert.That(stamps["whizbang.to.billing"].ValueKind).IsEqualTo(JsonValueKind.True);
    // The advertisement itself is framework traffic: stamped broadcast.
    var advertised = billing.Tee.Published.Single(d => d.Address == OperatingModeControlTopic.NAME).Metadata!;
    await Assert.That(advertised.ContainsKey(AddressedDeliveryHeaders.BROADCAST)).IsTrue();
  }

  [Test]
  public async Task ControlWorker_AnUnreadableOrUnclaimedMessage_IsIgnoredAsync(CancellationToken cancellationToken) {
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty);
    var json = new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };

    await orders.ControlWorker.HandleAsync([
      new TransportMessage(json, null),
      new TransportMessage(json, " "),
      new TransportMessage(json, EnvelopeTypeNameHelper.Format("Unknown.Type, Unknown")),
    ], cancellationToken);

    await Assert.That(orders.Directory.Report().Services).IsEmpty();
  }

  [Test]
  public async Task HostedLoop_AdvertisesAtStart_OnARegistrationChange_AndOnEachIntervalAsync(CancellationToken cancellationToken) {
    var set = KeepSet.Create([_probe], []);
    await using var orders = _build(new InProcessTransport(), "orders", () => set);
    var cycles = Channel.CreateUnbounded<ConsumerDirectoryCycle>();
    using var waiting = new SemaphoreSlim(0);
    orders.Worker.Cycled += cycle => cycles.Writer.TryWrite(cycle);
    orders.Worker.Waiting += () => waiting.Release();

    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    var atStart = await cycles.Reader.ReadAsync(cancellationToken);

    set = KeepSet.Create([_probe, "Another.Type, Asm"], []);
    orders.Registry.Raise();
    await waiting.WaitAsync(cancellationToken);
    var onChange = await cycles.Reader.ReadAsync(cancellationToken);

    orders.Time.Advance(new AddressedDeliveryOptions().AdvertiseInterval);
    await waiting.WaitAsync(cancellationToken);
    var onInterval = await cycles.Reader.ReadAsync(cancellationToken);

    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(atStart.Published!.Generation).IsEqualTo(1);
    await Assert.That(onChange.KeepSetChanged).IsTrue();
    await Assert.That(onChange.Published!.Generation).IsEqualTo(2);
    await Assert.That(onInterval.KeepSetChanged).IsFalse();
    await Assert.That(onInterval.Published!.Generation).IsEqualTo(2);
    await Assert.That(orders.Registry.Subscribers).IsEqualTo(0).Because("the loop detaches from the registry when it stops");
  }

  [Test]
  public async Task HostedLoop_APeersSignal_ReloadsTheDirectoryAsync(CancellationToken cancellationToken) {
    var signals = new LoopbackSignalBus();
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    var store = new InMemoryConsumerDirectoryStore(time);
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty, store: store, signals: signals);
    using var waiting = new SemaphoreSlim(0);
    orders.Worker.Waiting += () => waiting.Release();
    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    // A peer instance stored an entry and signaled.
    _ = await store.RecordAdvertisementAsync(new ConsumerDirectoryAdvertisement {
      StreamId = ConsumerDirectoryAdvertisement.StreamFor("billing"),
      ServiceName = "billing",
      Generation = 1,
      Types = [_probe],
    }, cancellationToken);
    var reloaded = _whenAsync(orders.Directory, () => orders.Directory.RecipientsOf(_probe).Contains("billing"));

    await signals.PublishAsync(new ConsumerDirectoryChangedSignal(), cancellationToken: cancellationToken);
    await reloaded.WaitAsync(cancellationToken);

    await Assert.That(orders.Directory.RecipientsOf(_probe)).IsEquivalentTo(["billing"]);
  }

  [Test]
  public async Task HostedLoop_AFailedCycle_IsReported_AndTheNextIntervalTriesAgainAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    var store = new FailingOnceStore(new InMemoryConsumerDirectoryStore(time));
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []), store: store);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cycled = new TaskCompletionSource<ConsumerDirectoryCycle>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var waiting = new SemaphoreSlim(0);
    orders.Worker.CycleFailed += ex => failed.TrySetResult(ex);
    orders.Worker.Cycled += cycle => cycled.TrySetResult(cycle);
    orders.Worker.Waiting += () => waiting.Release();

    await orders.Worker.StartAsync(cancellationToken);
    var failure = await failed.Task.WaitAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    orders.Time.Advance(new AddressedDeliveryOptions().AdvertiseInterval);
    var retried = await cycled.Task.WaitAsync(cancellationToken);

    await Assert.That(failure).IsTypeOf<InvalidOperationException>();
    await Assert.That(retried.Published).IsNotNull();
  }

  [Test]
  public async Task HostedLoop_ClaimsOnlyInsideAHoldOfTheRunPermitAsync(CancellationToken cancellationToken) {
    // #2045: a paused instance neither claims the window nor advertises; it does once the permit reopens.
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Paused, cancellationToken);
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []), permit: permit);
    var cycled = new TaskCompletionSource<ConsumerDirectoryCycle>(TaskCreationOptions.RunContinuationsAsynchronously);
    orders.Worker.Cycled += cycle => cycled.TrySetResult(cycle);

    await orders.Worker.StartAsync(cancellationToken);
    var beforeResume = cycled.Task.IsCompleted;
    await permit.ChangeAsync(RunState.Running, cancellationToken);
    var cycle = await cycled.Task.WaitAsync(cancellationToken);

    await Assert.That(beforeResume).IsFalse();
    await Assert.That(cycle.Published).IsNotNull();
    await Assert.That(orders.Worker.RunPermit).IsSameReferenceAs(permit);
  }

  [Test]
  public async Task HostedLoop_AStopDuringTheDebounce_EndsTheLoopAsync(CancellationToken cancellationToken) {
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []),
      new AddressedDeliveryOptions { ChangeDebounceSeconds = 2 });
    using var waiting = new SemaphoreSlim(0);
    var debouncing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    orders.Worker.Waiting += () => waiting.Release();
    orders.Worker.Debouncing += () => debouncing.TrySetResult();
    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);

    orders.Registry.Raise();
    await debouncing.Task.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);
    await orders.Worker.ExecuteTask!.WaitAsync(cancellationToken);

    await Assert.That(orders.Registry.Subscribers).IsEqualTo(0);
  }

  [Test]
  public async Task HostedLoop_AStopWhileThePermitIsClosed_EndsTheLoopAsync(CancellationToken cancellationToken) {
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Paused, cancellationToken);
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty, permit: permit);
    var cycled = false;
    orders.Worker.Cycled += _ => cycled = true;

    await orders.Worker.StartAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);
    await orders.Worker.ExecuteTask!.WaitAsync(cancellationToken);

    await Assert.That(cycled).IsFalse();
    await Assert.That(orders.Registry.Subscribers).IsEqualTo(0);
  }

  [Test]
  public async Task HostedLoop_AFailedCycleWithNoListener_IsStillRetriedAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []),
      store: new FailingOnceStore(new InMemoryConsumerDirectoryStore(time)));
    var cycled = new TaskCompletionSource<ConsumerDirectoryCycle>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var waiting = new SemaphoreSlim(0);
    orders.Worker.Waiting += () => waiting.Release();

    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    orders.Worker.Cycled += cycle => cycled.TrySetResult(cycle);
    orders.Time.Advance(new AddressedDeliveryOptions().AdvertiseInterval);

    await Assert.That((await cycled.Task.WaitAsync(cancellationToken)).Published).IsNotNull();
  }

  [Test]
  public async Task HostedLoop_AReloadAfterAPeersSignalThatFails_IsLoggedAsync(CancellationToken cancellationToken) {
    var signals = new LoopbackSignalBus();
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    var store = new FailingLoadStore(new InMemoryConsumerDirectoryStore(time));
    var logger = new SignalingLogger(wantedEventId: 7);
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty, store: store, signals: signals, logger: logger);
    using var waiting = new SemaphoreSlim(0);
    orders.Worker.Waiting += () => waiting.Release();
    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);

    store.FailLoads = true;
    await signals.PublishAsync(new ConsumerDirectoryChangedSignal(), cancellationToken: cancellationToken);

    await Assert.That(await logger.Logged.Task.WaitAsync(cancellationToken)).IsTypeOf<InvalidOperationException>();
  }

  [Test]
  public async Task HostedLoop_Disabled_NeitherAdvertisesNorStampsAsync(CancellationToken cancellationToken) {
    await using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []),
      new AddressedDeliveryOptions { Enabled = false });
    var cycled = false;
    orders.Worker.Cycled += _ => cycled = true;

    await orders.Worker.StartAsync(cancellationToken);
    await orders.Worker.ExecuteTask!.WaitAsync(cancellationToken);

    await Assert.That(cycled).IsFalse();
    await Assert.That(orders.Registry.Subscribers).IsEqualTo(0);
  }

  private static MessageEnvelope<DirectoryProbePlaced> _envelope() => new() {
    MessageId = new MessageId(TrackedGuid.New()),
    Payload = new DirectoryProbePlaced(Guid.Empty),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
  };

  /// <summary>Passes everything to the bus, recording each publish's destination.</summary>
  internal sealed class TeeTransport(ITransport inner) : ITransport {
    private readonly List<TransportDestination> _published = [];

    public IReadOnlyList<TransportDestination> Published {
      get {
        lock (_published) {
          return [.. _published];
        }
      }
    }

    public bool IsInitialized => inner.IsInitialized;
    public TransportCapabilities Capabilities => inner.Capabilities;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      lock (_published) {
        _published.Add(destination);
      }
      return inner.PublishAsync(envelope, destination, envelopeType, preSerializedBytes, cancellationToken);
    }

    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      inner.SubscribeBatchAsync(batchHandler, destination, batchOptions, cancellationToken);

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
      inner.SendAsync<TRequest, TResponse>(requestEnvelope, destination, cancellationToken);
  }

  /// <summary>A runtime registry whose change the test raises, counting its subscribers.</summary>
  internal sealed class Registry : IReceptorRegistry {
    private Action? _changed;

    public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

    public event Action? RuntimeRegistrationsChanged {
      add => _changed += value;
      remove => _changed -= value;
    }

    public void Raise() => _changed?.Invoke();

    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => throw new NotSupportedException();
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }

  /// <summary>A signal bus that delivers to this process's own subscribers, as a configured bus delivers to every instance.</summary>
  internal sealed class LoopbackSignalBus : ISignalBus {
    private readonly List<Func<ConsumerDirectoryChangedSignal, ValueTask>> _handlers = [];

    public async ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
        where TSignal : ISignal {
      List<Func<ConsumerDirectoryChangedSignal, ValueTask>> handlers;
      lock (_handlers) {
        handlers = [.. _handlers];
      }
      foreach (var handler in handlers) {
        await handler((ConsumerDirectoryChangedSignal)(object)signal);
      }
    }

    public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
      var typed = (Func<ConsumerDirectoryChangedSignal, ValueTask>)(object)handler;
      lock (_handlers) {
        _handlers.Add(typed);
      }
      return new Subscription(() => {
        lock (_handlers) {
          _handlers.Remove(typed);
        }
      });
    }

    private sealed class Subscription(Action dispose) : ISignalSubscription {
      public void Dispose() => dispose();
    }
  }

  /// <summary>A store whose first claim fails.</summary>
  internal sealed class FailingOnceStore(IConsumerDirectoryStore inner) : IConsumerDirectoryStore {
    private int _claims;

    public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) =>
      inner.RegisterInstanceKeepSetAsync(keepSet, cancellationToken);

    public Task<ServiceKeepSetEntry?> ClaimAdvertisementAsync(string serviceName, TimeSpan interval, TimeSpan shrinkDwell, bool force,
        CancellationToken cancellationToken) =>
      Interlocked.Increment(ref _claims) == 1
        ? throw new InvalidOperationException("the database is unavailable")
        : inner.ClaimAdvertisementAsync(serviceName, interval, shrinkDwell, force, cancellationToken);

    public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
      inner.ReadKeepSetMembersAsync(serviceName, cancellationToken);

    public Task<bool> RecordAdvertisementAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) =>
      inner.RecordAdvertisementAsync(advertisement, cancellationToken);

    public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) => inner.LoadAsync(cancellationToken);

    public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => inner.RetireAsync(serviceName, cancellationToken);

    public Task<IReadOnlyList<string>> RetireSilentAsync(TimeSpan silentFor, CancellationToken cancellationToken) =>
      inner.RetireSilentAsync(silentFor, cancellationToken);
  }

  /// <summary>A store whose loads fail once the test says so.</summary>
  internal sealed class FailingLoadStore(IConsumerDirectoryStore inner) : IConsumerDirectoryStore {
    public bool FailLoads { get; set; }

    public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) =>
      inner.RegisterInstanceKeepSetAsync(keepSet, cancellationToken);

    public Task<ServiceKeepSetEntry?> ClaimAdvertisementAsync(string serviceName, TimeSpan interval, TimeSpan shrinkDwell, bool force,
        CancellationToken cancellationToken) =>
      inner.ClaimAdvertisementAsync(serviceName, interval, shrinkDwell, force, cancellationToken);

    public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
      inner.ReadKeepSetMembersAsync(serviceName, cancellationToken);

    public Task<bool> RecordAdvertisementAsync(ConsumerDirectoryAdvertisement advertisement, CancellationToken cancellationToken) =>
      inner.RecordAdvertisementAsync(advertisement, cancellationToken);

    public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) =>
      FailLoads ? throw new InvalidOperationException("the database is unavailable") : inner.LoadAsync(cancellationToken);

    public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => inner.RetireAsync(serviceName, cancellationToken);

    public Task<IReadOnlyList<string>> RetireSilentAsync(TimeSpan silentFor, CancellationToken cancellationToken) =>
      inner.RetireSilentAsync(silentFor, cancellationToken);
  }

  /// <summary>A logger that completes when an entry of one event id is written, with its exception.</summary>
  internal sealed class SignalingLogger(int wantedEventId) : ILogger<ConsumerDirectoryWorker> {
    public TaskCompletionSource<Exception?> Logged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (eventId.Id == wantedEventId) {
        Logged.TrySetResult(exception);
      }
    }
  }

  private sealed class MeterFactory : IMeterFactory {
    public Meter Create(MeterOptions options) => new(options);
    public void Dispose() { /* meters live as long as the test */ }
  }
}
