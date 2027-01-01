// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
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
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>An event the addressed-delivery component tests keep and publish.</summary>
public sealed record HandshakeProbePlaced([property: StreamId] Guid OrderId) : IEvent;

/// <summary>
/// #2847, the 2026-12-06 handshake end to end over the in-process transport: each service subscribes to the
/// addressed-delivery control topic, a starting service says hello, the other answers on the same topic addressed to it,
/// and each addresses what the other keeps; the loop sends a changed set at once (debounced) and rebuilds when a pending
/// shrink comes due, and never polls; the maintainer's acquisition says hello once the subscription is open.
/// </summary>
[Category("Addressing")]
public class AddressedDeliveryWorkerTests {
  private static readonly string _probe = TypeNameFormatter.Format(typeof(HandshakeProbePlaced));

  private sealed class Service : IDisposable {
    public required string Name { get; init; }
    public required ConsumerDirectory Directory { get; init; }
    public required AddressedDeliveryHandshake Handshake { get; init; }
    public required AddressedDeliveryWorker Worker { get; init; }
    public required TeeTransport Tee { get; init; }
    public required FakeTimeProvider Time { get; init; }
    public required Registry Registry { get; init; }
    public required AddressedDeliveryMetrics Metrics { get; init; }

    public void Dispose() {
      Worker.Dispose();
      Handshake.Dispose();
    }
  }

  private static Service _build(
      ITransport bus, string name, Func<KeepSet> keepSet, AddressedDeliveryOptions? options = null, IConsumerDirectoryStore? store = null,
      bool announcesAtStart = true, bool holdsTheRole = true, ILogger<AddressedDeliveryWorker>? logger = null,
      Whizbang.Core.RunControl.WhizbangRunPermit? permit = null) {
    options ??= new AddressedDeliveryOptions { ChangeDebounceSeconds = 0 };
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    store ??= new InMemoryConsumerDirectoryStore(time);
    var metrics = new AddressedDeliveryMetrics(new MeterFactory());
    var directory = new ConsumerDirectory(store, Options.Create(options), time, NullMessageTypeCatalog.Instance, metrics,
      NullLogger<ConsumerDirectory>.Instance);
    var tee = new TeeTransport(bus);
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), name, "host", 1);
    var transport = new AddressedStampingTransport(tee, directory);
    var handshake = new AddressedDeliveryHandshake(directory, store,
      new AddressedDeliveryTransportSender(transport, new EnvelopeSerializer(), instance, time), instance, keepSet, NullSignalBus.Instance,
      Options.Create(options), time, metrics, NullLogger<AddressedDeliveryHandshake>.Instance);
    var registry = new Registry();
    var worker = new AddressedDeliveryWorker(handshake, transport, new EnvelopeSerializer(), instance, registry, Options.Create(options), time,
      metrics, () => announcesAtStart, () => holdsTheRole, logger ?? NullLogger<AddressedDeliveryWorker>.Instance,
      permit ?? new Whizbang.Core.RunControl.WhizbangRunPermit());
    return new Service {
      Name = name,
      Directory = directory,
      Handshake = handshake,
      Worker = worker,
      Tee = tee,
      Time = time,
      Registry = registry,
      Metrics = metrics,
    };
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

  private static (Channel<AddressedDeliveryPass> Passes, SemaphoreSlim Waiting) _watch(AddressedDeliveryWorker worker) {
    var passes = Channel.CreateUnbounded<AddressedDeliveryPass>();
    var waiting = new SemaphoreSlim(0);
    worker.Passed += pass => passes.Writer.TryWrite(pass);
    worker.Waiting += () => waiting.Release();
    return (passes, waiting);
  }

  [Test]
  public async Task TwoServices_ShakeHandsOnTheirOwnTopic_AndEachAddressesWhatTheOtherKeepsAsync(CancellationToken cancellationToken) {
    var bus = new InProcessTransport();
    using var billing = _build(bus, "billing", () => KeepSet.Create([_probe], []));
    using var orders = _build(bus, "orders", () => KeepSet.Create(["Orders.Audited, Orders"], []));
    var (_, billingWaiting) = _watch(billing.Worker);
    await billing.Worker.StartAsync(cancellationToken);
    await billingWaiting.WaitAsync(cancellationToken);
    var learned = _whenAsync(orders.Directory, () => orders.Directory.RecipientsOf(_probe).Contains("billing"));
    var learnedBack = _whenAsync(billing.Directory, () => billing.Directory.RecipientsOf("Orders.Audited, Orders").Contains("orders"));

    await orders.Worker.StartAsync(cancellationToken);
    await learned.WaitAsync(cancellationToken);
    await learnedBack.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);
    await billing.Worker.StopAsync(cancellationToken);

    var hello = orders.Tee.Published.First(d => d.Address == AddressedDeliveryControlTopic.NAME).Metadata!;
    var reply = billing.Tee.Published.Last(d => d.Address == AddressedDeliveryControlTopic.NAME).Metadata!;
    await Assert.That(hello.ContainsKey(AddressedDeliveryHeaders.BROADCAST)).IsTrue();
    await Assert.That(reply.Keys).Contains("whizbang.to.orders").Because("a reply is addressed to its asker alone (C19)");
    await Assert.That(reply.ContainsKey(AddressedDeliveryHeaders.BROADCAST)).IsFalse()
      .Because("the stamping decorator leaves a message the handshake addressed as it is");
    await Assert.That(orders.Worker.Subscribed.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task HostedLoop_ARegistrationChange_SendsTheNewSet_AfterTheDebounce_AndNothingElseWakesItAsync(CancellationToken cancellationToken) {
    var set = KeepSet.Create([_probe], []);
    using var orders = _build(new InProcessTransport(), "orders", () => set,
      new AddressedDeliveryOptions { ChangeDebounceSeconds = 2 });
    var (passes, waiting) = _watch(orders.Worker);
    using var debouncing = new SemaphoreSlim(0);
    orders.Worker.Debouncing += () => debouncing.Release();

    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    var atStart = await passes.Reader.ReadAsync(cancellationToken);
    orders.Time.Advance(TimeSpan.FromDays(1));
    await Assert.That(passes.Reader.TryRead(out _)).IsFalse().Because("no timer runs: the loop waits for a change");

    set = KeepSet.Create([_probe, "Another.Type, Asm"], []);
    orders.Registry.Raise();
    await debouncing.WaitAsync(cancellationToken);
    orders.Time.Advance(TimeSpan.FromSeconds(2));
    await waiting.WaitAsync(cancellationToken);
    var onChange = await passes.Reader.ReadAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(atStart.Announced).IsTrue();
    await Assert.That(atStart.Set!.Generation).IsEqualTo(1);
    await Assert.That(onChange.Announced).IsFalse();
    await Assert.That(onChange.Set!.Generation).IsEqualTo(2);
    var keepSet = orders.Tee.Published.Count(d => d.Address == AddressedDeliveryControlTopic.NAME);
    await Assert.That(keepSet).IsEqualTo(2).Because("the hello at start and the changed set");
    await Assert.That(orders.Registry.Subscribers).IsEqualTo(0).Because("the loop detaches from the registry when it stops");
  }

  [Test]
  public async Task HostedLoop_APendingShrink_RebuildsWhenItIsDue_OnTheRoleHolderOnlyAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var dead = new HashSet<Guid>();
    var store = new InMemoryConsumerDirectoryStore(time, id => !dead.Contains(id));
    var gone = Guid.NewGuid();
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(gone, "orders", KeepSet.Create(["Old.Type, Asm"], []), 1), cancellationToken);
    _ = await store.BuildServiceKeepSetAsync("orders", TimeSpan.FromMinutes(15), cancellationToken);
    // The instance that kept Old.Type stops; a minute later the service's set is rebuilt without it.
    dead.Add(gone);
    time.Advance(TimeSpan.FromMinutes(1));
    using var holder = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []), store: store);
    using var other = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []), store: store, holdsTheRole: false);

    var pass = await holder.Worker.RunOnceAsync(announce: false, cancellationToken);
    var otherPass = await other.Worker.RunOnceAsync(announce: false, cancellationToken);

    await Assert.That(pass.NextShrinkIn.HasValue).IsTrue().Because("Old.Type is kept by no live instance and leaves after the dwell");
    await Assert.That(otherPass.NextShrinkIn).IsNull().Because("only the role holder arms the shrink");
  }

  [Test]
  public async Task HostedLoop_AShrinkComingDue_IsRebuiltByTheLoopAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var dead = new HashSet<Guid>();
    var store = new InMemoryConsumerDirectoryStore(time, id => !dead.Contains(id));
    var gone = Guid.NewGuid();
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(gone, "orders", KeepSet.Create(["Old.Type, Asm"], []), 1), cancellationToken);
    _ = await store.BuildServiceKeepSetAsync("orders", TimeSpan.FromMinutes(15), cancellationToken);
    // The instance that kept Old.Type stops; a minute later the service's set is rebuilt without it.
    dead.Add(gone);
    time.Advance(TimeSpan.FromMinutes(1));
    using var orders = _buildOn(time, store);
    var (passes, waiting) = _watch(orders.Worker);

    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    var first = await passes.Reader.ReadAsync(cancellationToken);
    time.Advance(first.NextShrinkIn!.Value);
    await waiting.WaitAsync(cancellationToken);
    var shrunk = await passes.Reader.ReadAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(first.Set!.KeepSet.Types).Contains("Old.Type, Asm");
    await Assert.That(shrunk.Set!.KeepSet.Types).DoesNotContain("Old.Type, Asm");
    await Assert.That(shrunk.NextShrinkIn).IsNull();
  }

  private static Service _buildOn(FakeTimeProvider time, IConsumerDirectoryStore store) {
    var options = new AddressedDeliveryOptions { ChangeDebounceSeconds = 0 };
    var metrics = new AddressedDeliveryMetrics(new MeterFactory());
    var directory = new ConsumerDirectory(store, Options.Create(options), time, NullMessageTypeCatalog.Instance, metrics,
      NullLogger<ConsumerDirectory>.Instance);
    var tee = new TeeTransport(new InProcessTransport());
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "orders", "host", 1);
    var handshake = new AddressedDeliveryHandshake(directory, store, new AddressedDeliveryTransportSender(tee, new EnvelopeSerializer(), instance, time),
      instance, () => KeepSet.Create([_probe], []), NullSignalBus.Instance, Options.Create(options), time, metrics,
      NullLogger<AddressedDeliveryHandshake>.Instance);
    var registry = new Registry();
    return new Service {
      Name = "orders",
      Directory = directory,
      Handshake = handshake,
      Tee = tee,
      Time = time,
      Registry = registry,
      Metrics = metrics,
      Worker = new AddressedDeliveryWorker(handshake, tee, new EnvelopeSerializer(), instance, registry, Options.Create(options), time, metrics,
        () => false, () => true, NullLogger<AddressedDeliveryWorker>.Instance, new Whizbang.Core.RunControl.WhizbangRunPermit()),
    };
  }

  [Test]
  public async Task HostedLoop_AFailedPass_IsReported_AndTriedAgainAfterTheHandshakeTimeoutAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new FailingOnceStore(new InMemoryConsumerDirectoryStore(time));
    using var orders = _buildOn(time, store);
    var (passes, waiting) = _watch(orders.Worker);
    var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    orders.Worker.PassFailed += ex => failed.TrySetResult(ex);

    await orders.Worker.StartAsync(cancellationToken);
    var failure = await failed.Task.WaitAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    time.Advance(new AddressedDeliveryOptions().HandshakeTimeout);
    await waiting.WaitAsync(cancellationToken);
    var retried = await passes.Reader.ReadAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(failure).IsTypeOf<InvalidOperationException>();
    await Assert.That(retried.Set!.Generation).IsEqualTo(1);
  }

  [Test]
  public async Task HostedLoop_TheSubscriptionObeysTheRunPermit_PausedWhileItIsClosed_AndResumedWhenItReopensAsync(
      CancellationToken cancellationToken) {
    // #2045: a paused, stood-down or stopping instance receives nothing on the control topic.
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty, permit: permit);
    var (_, waiting) = _watch(orders.Worker);
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, cancellationToken);
    await Assert.That(orders.Worker.IsReceiving).IsFalse().Because("not subscribed yet");

    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    var pausedAtStart = orders.Worker.IsReceiving;
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Running, cancellationToken);
    var resumed = orders.Worker.IsReceiving;
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Paused, cancellationToken);
    var paused = orders.Worker.IsReceiving;
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(pausedAtStart).IsFalse().Because("a subscription opened while the permit is closed starts paused");
    await Assert.That(resumed).IsTrue();
    await Assert.That(paused).IsFalse();
    await Assert.That(orders.Worker.RunPermit).IsSameReferenceAs(permit);
  }

  /// <summary>#2988: a subscribe waits while the datastore is unreachable, and a stop of the run permit does not wait for it.</summary>
  [Test]
  public async Task HostedLoop_ASubscribeThatIsWaiting_DoesNotHoldUpAStopOfTheRunPermitAsync(CancellationToken cancellationToken) {
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    var bus = new Whizbang.Core.Tests.OperatingMode.PendingSubscribeTransport();
    using var orders = _build(bus, "orders", () => KeepSet.Empty, permit: permit);
    await orders.Worker.StartAsync(cancellationToken);
    await bus.Attempted.WaitAsync(cancellationToken);

    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Stopped, cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(orders.Worker.IsReceiving).IsFalse();
  }

  [Test]
  public async Task HostedLoop_AStopDuringAPass_EndsTheLoopAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var store = new BlockingBuildStore(new InMemoryConsumerDirectoryStore(time));
    using var orders = _buildOn(time, store);

    await orders.Worker.StartAsync(cancellationToken);
    await store.Building.Task.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(orders.Worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue().Because("a stop mid-pass is the normal way out");
  }

  /// <summary>A store whose rebuild waits until it is canceled.</summary>
  private sealed class BlockingBuildStore(IConsumerDirectoryStore inner) : IConsumerDirectoryStore {
    private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Building { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) =>
      inner.RegisterInstanceKeepSetAsync(keepSet, cancellationToken);

    public async Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) {
      Building.TrySetResult();
      // Waits on the stop's cancellation signal alone: nothing completes this source, and no timer runs.
      await _never.Task.WaitAsync(cancellationToken);
      return await inner.BuildServiceKeepSetAsync(serviceName, shrinkDwell, cancellationToken);
    }

    public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
      inner.ReadKeepSetMembersAsync(serviceName, cancellationToken);

    public Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) => inner.RecordEntryAsync(entry, cancellationToken);

    public Task<HeldHashComparison> NoteHeardAsync(string serviceName, string kind, string keepSetHash, int protocolLevel,
        CancellationToken cancellationToken) =>
      inner.NoteHeardAsync(serviceName, kind, keepSetHash, protocolLevel, cancellationToken);

    public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) => inner.LoadAsync(cancellationToken);

    public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => inner.RetireAsync(serviceName, cancellationToken);
    public Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken) =>
      inner.RecordIntegrityLevelAsync(serviceName, level, cancellationToken);
  }

  [Test]
  public async Task HostedLoop_AStopDuringTheDebounce_EndsTheLoopAsync(CancellationToken cancellationToken) {
    using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty, new AddressedDeliveryOptions { ChangeDebounceSeconds = 30 });
    var (_, waiting) = _watch(orders.Worker);
    using var debouncing = new SemaphoreSlim(0);
    orders.Worker.Debouncing += () => debouncing.Release();
    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);

    orders.Registry.Raise();
    await debouncing.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(orders.Worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
  }

  [Test]
  public async Task HostedLoop_AStopWhileSubscribing_EndsTheLoop_AndCancelsTheSubscribedSignalAsync(CancellationToken cancellationToken) {
    var gate = new BlockingSubscribeTransport();
    using var orders = _build(gate, "orders", () => KeepSet.Empty);

    await orders.Worker.StartAsync(cancellationToken);
    await gate.Subscribing.Task.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    await Assert.That(orders.Worker.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(orders.Worker.Subscribed.IsCanceled).IsTrue();
  }

  [Test]
  public async Task HostedLoop_ASubscriptionThatFails_FailsTheSubscribedSignal_SoTheHelloDoesNotWaitForeverAsync(CancellationToken cancellationToken) {
    using var orders = _build(new FailingSubscribeTransport(), "orders", () => KeepSet.Empty);

    await orders.Worker.StartAsync(cancellationToken);

    await Assert.That(async () => await orders.Worker.Subscribed.WaitAsync(cancellationToken)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task HostedLoop_Disabled_NeitherSubscribesNorShakesHandsAsync(CancellationToken cancellationToken) {
    var tee = new InProcessTransport();
    using var orders = _build(tee, "orders", () => KeepSet.Create([_probe], []), new AddressedDeliveryOptions { Enabled = false });

    await orders.Worker.StartAsync(cancellationToken);
    await orders.Worker.ExecuteTask!.WaitAsync(cancellationToken);

    await Assert.That(orders.Tee.Published).IsEmpty();
    await Assert.That(orders.Worker.Subscribed.IsCompleted).IsFalse();
  }

  [Test]
  public async Task HandleBatch_ReadsEachHandshakeMessage_AndCountsAndDropsAnythingElseAsync(CancellationToken cancellationToken) {
    using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []));
    var hello = new AddressedDeliveryHello {
      StreamId = AddressedDeliveryControlTopic.StreamFor("billing"),
      Sender = "billing",
      ProtocolMin = 1,
      ProtocolMax = 1,
      KeepSetHash = "hb",
    };
    var serializer = new EnvelopeSerializer();
    var serialized = serializer.SerializeEnvelope(new MessageEnvelope<AddressedDeliveryHello> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = hello,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    });
    var unknown = new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var typed = new MessageEnvelope<AddressedDeliveryHello> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = hello with { Sender = "shipping" },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };
    var unreadable = new MessageEnvelope<JsonElement> {
      MessageId = new MessageId(TrackedGuid.New()),
      Payload = JsonElement.Parse("""{"StreamId":7}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };

    await orders.Worker.HandleBatchAsync([
      new TransportMessage(serialized.JsonEnvelope, serialized.EnvelopeType),
      new TransportMessage(typed, null),
      new TransportMessage(unknown, null),
      new TransportMessage(unknown, EnvelopeTypeNameHelper.Format("Unknown.Type, Unknown")),
      new TransportMessage(unreadable, serialized.EnvelopeType),
    ], cancellationToken);

    var replies = orders.Tee.Published.Where(d => d.Address == AddressedDeliveryControlTopic.NAME).ToList();
    await Assert.That(replies.Count(d => d.Metadata!.ContainsKey("whizbang.to.billing"))).IsEqualTo(1);
    await Assert.That(replies.Count(d => d.Metadata!.ContainsKey("whizbang.to.shipping"))).IsEqualTo(1);
    await Assert.That(orders.Metrics.ReceivedCount(AddressedDeliveryMetrics.OUTCOME_UNREADABLE)).IsEqualTo(3);
  }

  [Test]
  public async Task HelloOnAcquisition_WaitsForTheSubscription_ThenSaysHello_AndIsTheMaintainersAsync(CancellationToken cancellationToken) {
    using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Create([_probe], []), announcesAtStart: false);
    var hello = new AddressedDeliveryHelloOnAcquisition(orders.Worker, orders.Handshake, Options.Create(new AddressedDeliveryOptions()));
    var off = new AddressedDeliveryHelloOnAcquisition(orders.Worker, orders.Handshake, Options.Create(new AddressedDeliveryOptions { Enabled = false }));
    var (_, waiting) = _watch(orders.Worker);

    await off.OnAcquiredAsync(null!, cancellationToken);
    var acquiring = hello.OnAcquiredAsync(null!, cancellationToken).AsTask();
    await Assert.That(acquiring.IsCompleted).IsFalse().Because("a hello before the subscription exists would lose its replies");
    await orders.Worker.StartAsync(cancellationToken);
    await waiting.WaitAsync(cancellationToken);
    await acquiring.WaitAsync(cancellationToken);
    await orders.Worker.StopAsync(cancellationToken);

    var controlPublishes = orders.Tee.Published.Where(d => d.Address == AddressedDeliveryControlTopic.NAME).ToList();
    await Assert.That(hello.Role).IsEqualTo(StartupDuties.MAINTAINER);
    await Assert.That(controlPublishes).Count().IsEqualTo(1).Because("the loop said no hello at start; the acquisition did");
    await Assert.That(controlPublishes[0].Metadata!.ContainsKey(AddressedDeliveryHeaders.BROADCAST)).IsTrue();
  }

  [Test]
  public async Task Worker_RequiresEveryDependencyAsync() {
    using var orders = _build(new InProcessTransport(), "orders", () => KeepSet.Empty);
    var options = Options.Create(new AddressedDeliveryOptions());
    var time = new FakeTimeProvider();
    var instance = new ServiceInstanceProvider(Guid.NewGuid(), "orders", "host", 1);
    AddressedDeliveryWorker make(int skip) => new(
      skip == 0 ? null! : orders.Handshake, skip == 1 ? null! : new InProcessTransport(), skip == 2 ? null! : new EnvelopeSerializer(),
      skip == 3 ? null! : instance, skip == 4 ? null! : new Registry(), skip == 5 ? null! : options, skip == 6 ? null! : time,
      skip == 7 ? null! : orders.Metrics, skip == 8 ? null! : () => true, skip == 9 ? null! : () => true,
      skip == 10 ? null! : NullLogger<AddressedDeliveryWorker>.Instance, skip == 11 ? null! : new Whizbang.Core.RunControl.WhizbangRunPermit());
    for (var i = 0; i < 12; i++) {
      var skip = i;
      await Assert.That(() => make(skip)).Throws<ArgumentNullException>();
    }
  }

  [Test]
  public async Task TheRegisteredWorker_SaysHelloAtStartWithoutARoleElection_AndTheMaintainersHelloIsRegisteredAsync(CancellationToken cancellationToken) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangTransport(_ => new InProcessTransport());
    await using var provider = services.BuildServiceProvider();
    var worker = provider.GetRequiredService<AddressedDeliveryWorker>();
    var passed = new TaskCompletionSource<AddressedDeliveryPass>(TaskCreationOptions.RunContinuationsAsynchronously);
    worker.Passed += pass => passed.TrySetResult(pass);

    await worker.StartAsync(cancellationToken);
    var first = await passed.Task.WaitAsync(cancellationToken);
    await worker.StopAsync(cancellationToken);

    await Assert.That(first.Announced).IsTrue().Because("no role election decides who speaks for the service, so the instance does");
    await Assert.That(provider.GetServices<IDutyAcquisitionHandler>().OfType<AddressedDeliveryHelloOnAcquisition>()).Count().IsEqualTo(1);
  }

  [Test]
  public async Task Registration_SaysHelloAtStart_OnlyWhereNoRoleElectionManagesTheMaintainerAsync() {
    var bare = new ServiceCollection().BuildServiceProvider();
    var elected = new ServiceCollection();
    elected.AddSingleton(new DutyHolderWorker(NullDutyElector.Instance, NullPendingDutyWorkStore.Instance, [], [new MaintainerHandler()],
      Options.Create(new RoleAssignmentOptions()), NullLogger<DutyHolderWorker>.Instance, NullSignalBus.Instance));
    var notManaged = new ServiceCollection();
    notManaged.AddSingleton(new DutyHolderWorker(NullDutyElector.Instance, NullPendingDutyWorkStore.Instance, [], [],
      Options.Create(new RoleAssignmentOptions()), NullLogger<DutyHolderWorker>.Instance, NullSignalBus.Instance));

    await Assert.That(AddressedDeliveryServiceCollectionExtensions.ElectsTheMaintainer(bare)).IsFalse();
    await Assert.That(AddressedDeliveryServiceCollectionExtensions.ElectsTheMaintainer(elected.BuildServiceProvider())).IsTrue();
    await Assert.That(AddressedDeliveryServiceCollectionExtensions.ElectsTheMaintainer(notManaged.BuildServiceProvider())).IsFalse();
  }

  private sealed class MaintainerHandler : IDutyAcquisitionHandler {
    public string Role => StartupDuties.MAINTAINER;
    public ValueTask OnAcquiredAsync(IDutyGrant grant, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }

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

  /// <summary>A transport whose subscribe waits until the caller cancels, or fails at once.</summary>
  private class BlockingSubscribeTransport : ITransport {
    private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Subscribing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public virtual async Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
      Subscribing.TrySetResult();
      // Waits on the stop's cancellation signal alone: nothing completes this source, and no timer runs.
      await _never.Task.WaitAsync(cancellationToken);
      throw new InvalidOperationException("unreachable");
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
        CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  private sealed class FailingSubscribeTransport : BlockingSubscribeTransport {
    public override Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) =>
      throw new InvalidOperationException("the broker is unreachable");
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

  /// <summary>A store whose first rebuild fails.</summary>
  internal sealed class FailingOnceStore(IConsumerDirectoryStore inner) : IConsumerDirectoryStore {
    private int _builds;

    public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) =>
      inner.RegisterInstanceKeepSetAsync(keepSet, cancellationToken);

    public Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) =>
      Interlocked.Increment(ref _builds) == 1
        ? throw new InvalidOperationException("the database is unavailable")
        : inner.BuildServiceKeepSetAsync(serviceName, shrinkDwell, cancellationToken);

    public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
      inner.ReadKeepSetMembersAsync(serviceName, cancellationToken);

    public Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) => inner.RecordEntryAsync(entry, cancellationToken);

    public Task<HeldHashComparison> NoteHeardAsync(string serviceName, string kind, string keepSetHash, int protocolLevel,
        CancellationToken cancellationToken) =>
      inner.NoteHeardAsync(serviceName, kind, keepSetHash, protocolLevel, cancellationToken);

    public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) => inner.LoadAsync(cancellationToken);

    public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => inner.RetireAsync(serviceName, cancellationToken);
    public Task RecordIntegrityLevelAsync(string serviceName, int level, CancellationToken cancellationToken) =>
      inner.RecordIntegrityLevelAsync(serviceName, level, cancellationToken);
  }

  private sealed class MeterFactory : IMeterFactory {
    public Meter Create(MeterOptions options) => new(options);
    public void Dispose() { /* meters live as long as the test */ }
  }
}
