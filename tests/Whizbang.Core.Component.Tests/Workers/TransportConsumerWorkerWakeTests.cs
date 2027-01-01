// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Tests.Workers.WakeOnWork;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers.WakeOnWork {
  /// <summary>An event the receiving service consumes.</summary>
  internal sealed class WakeTestEvent : IEvent;
}

namespace Whizbang.Core.Tests.Workers {
  /// <summary>
  /// A delivery wakes the claim loop only when its store made work the receiving instance could claim now (#2958).
  /// </summary>
  /// <remarks>
  /// The consumer woke the claim loop after every stored delivery. A delivery settled on receive (no local consumer), one
  /// made of duplicates and, with ownership by map, one stored in another instance's partitions make no such work, and on
  /// a quiet service those wakes were about two thirds of all claims, every one of them empty. The store rings the
  /// partition's owner for a new stream itself, and the owner's pull source finds the work if that ring is lost, so the
  /// receiver's own wake is needed only for work it can take.
  /// </remarks>
  /// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerWorker.cs</code-under-test>
  [NotInParallel("WhizbangBackgroundServiceTests")]
  public class TransportConsumerWorkerWakeTests {
    private static readonly Guid _receiver = Guid.Parse("0198f5d2-0000-7000-8000-0000000000a2");

    [Test]
    public async Task ADeliveryThatMadeNoWorkForTheInstance_DoesNotWakeTheClaimLoopAsync() {
      var coordinator = new ReportingCoordinator(_ => 0);

      var wakes = await _deliverAsync(coordinator, _envelope(), _envelope());

      await Assert.That(wakes).IsEqualTo(0)
        .Because("the store reported nothing this instance could claim, so a claim would find nothing to take");
    }

    [Test]
    public async Task ADeliveryThatMadeWorkForTheInstance_WakesTheClaimLoopOnceAsync() {
      var coordinator = new ReportingCoordinator(_ => 1);

      var wakes = await _deliverAsync(coordinator, _envelope(), _envelope(), _envelope());

      await Assert.That(wakes).IsEqualTo(1)
        .Because("one claimable row among the delivery's rows is work to claim promptly, and one wake serves the whole delivery");
    }

    [Test]
    public async Task AStoreThatCannotSay_WakesTheClaimLoopAsBeforeAsync() {
      var coordinator = new NoOpWorkCoordinator();

      var wakes = await _deliverAsync(coordinator, _envelope());

      await Assert.That(wakes).IsEqualTo(1)
        .Because("a coordinator that does not count claimable work reports null, which is treated as work");
    }

    [Test]
    public async Task TheStore_CountsTheReceivingInstancesWork_AndReadsNoObservationsWithoutADetectorAsync() {
      var coordinator = new ReportingCoordinator(_ => 1);

      _ = await _deliverAsync(coordinator, _envelope());

      await Assert.That(coordinator.Calls).Count().IsEqualTo(1);
      await Assert.That(coordinator.Calls[0].InstanceId).IsEqualTo(_receiver)
        .Because("claimable work is counted for the instance that would wake, the receiver");
      await Assert.That(coordinator.Calls[0].ReadObservations).IsFalse()
        .Because("with no poison detector wired nothing reads the redelivery observations");
    }

    [Test]
    public async Task AnIsolatedDelivery_WhoseStoredPartsMadeNoWork_DoesNotWakeTheClaimLoopAsync() {
      var refused = _envelope();
      var coordinator = new ReportingCoordinator(_ => 0) { RefusesRow = m => m.MessageId == refused.MessageId.Value };

      var wakes = await _deliverAsync(coordinator, _envelope(), refused, _envelope());

      await Assert.That(coordinator.StoreInboxAttemptSizes.Count).IsGreaterThan(1).Because("precondition: the store refused a message, so the delivery was split");
      await Assert.That(wakes).IsEqualTo(0).Because("no part the store took made work for this instance");
    }

    [Test]
    public async Task AnIsolatedDelivery_OneOfWhosePartsMadeWork_WakesTheClaimLoopOnceAsync() {
      var refused = _envelope();
      var claimable = _envelope();
      var coordinator = new ReportingCoordinator(part => part.Any(m => m.MessageId == claimable.MessageId.Value) ? 1 : 0) {
        RefusesRow = m => m.MessageId == refused.MessageId.Value,
      };

      var wakes = await _deliverAsync(coordinator, refused, _envelope(), claimable, _envelope());

      await Assert.That(wakes).IsEqualTo(1);
    }

    [Test]
    public async Task AnIsolatedDelivery_OneOfWhosePartsCannotSay_WakesTheClaimLoopAsync() {
      var refused = _envelope();
      var unknown = _envelope();
      var coordinator = new ReportingCoordinator(part => part.Any(m => m.MessageId == unknown.MessageId.Value) ? null : 0) {
        RefusesRow = m => m.MessageId == refused.MessageId.Value,
      };

      var wakes = await _deliverAsync(coordinator, unknown, _envelope(), refused, _envelope());

      await Assert.That(wakes).IsEqualTo(1).Because("a part whose store cannot say is treated as work");
    }

    // ===== Helpers =====

    private static string _envelopeType() =>
      EnvelopeTypeNameHelper.Format(typeof(WakeTestEvent).FullName + ", " + typeof(WakeTestEvent).Assembly.GetName().Name);

    private static MessageEnvelope<JsonElement> _envelope() => new() {
      MessageId = MessageId.From(TrackedGuid.New()),
      Payload = JsonElement.Parse("{}"),
      Hops = [new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero),
        ServiceInstance = new ServiceInstanceInfo {
          ServiceName = "SenderService", InstanceId = Guid.Parse("0198f5d2-0000-7000-8000-000000000001"), HostName = "host", ProcessId = 1,
        },
      }],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    };

    /// <summary>Delivers one batch to a consumer worker storing through <paramref name="coordinator"/>; returns the claim-loop wakes.</summary>
    private static async Task<int> _deliverAsync(IWorkCoordinator coordinator, params MessageEnvelope<JsonElement>[] envelopes) {
      var transport = new HandingTransport();
      var options = new TransportConsumerOptions();
      options.Destinations.Add(new TransportDestination("wake-topic"));
      var services = new ServiceCollection();
      services.TryAddWhizbangDefaults();
      services.AddScoped(_ => coordinator);
      services.AddSingleton<IEventTypeProvider>(new FixedEventTypeProvider());
      services.AddWhizbangMessageSecurity(opts => opts.AllowAnonymous = true);
      await using var provider = services.BuildServiceProvider();

      var writer = new WorkChannelWriter();
      var wakes = 0;
      writer.OnNewWorkAvailable += () => Interlocked.Increment(ref wakes);
      var worker = new TransportConsumerWorker(
        transport: transport,
        options: options,
        resilienceOptions: new SubscriptionResilienceOptions(),
        scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
        jsonOptions: new JsonSerializerOptions(),
        orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
        metrics: null,
        logger: NullLogger<TransportConsumerWorker>.Instance,
        serviceInstanceProvider: new ServiceInstanceProvider(_receiver, "ReceiverService", "host", 1),
        routingOptions: Options.Create(new RoutingOptions()),
        workChannelWriter: writer,
        claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
        receptorRegistry: new ConsumingRegistry(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        controlClass: Options.Create(new ControlClassOptions()));

      using var cts = new CancellationTokenSource();
      await worker.StartAsync(cts.Token);
      try {
        await transport.Subscribed.WaitAsync(TimeSpan.FromSeconds(10));
        await transport.HandAsync([.. envelopes.Select(e => new TransportMessage(e, _envelopeType()))]);
      } finally {
        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
      }
      return Volatile.Read(ref wakes);
    }

    /// <summary>A coordinator that stores as the no-op coordinator does and reports the work each store call made.</summary>
    private sealed class ReportingCoordinator(Func<InboxMessage[], int?> workFor) : NoOpWorkCoordinator, IWorkCoordinator {
      public List<(Guid InstanceId, bool ReadObservations)> Calls { get; } = [];

      async Task<InboxStoreReport> IWorkCoordinator.StoreInboxMessagesForInstanceAsync(
          InboxMessage[] messages, int partitionCount, Guid instanceId, bool readObservations, CancellationToken cancellationToken) {
        lock (Calls) {
          Calls.Add((instanceId, readObservations));
        }
        await StoreInboxMessagesAsync(messages, partitionCount, cancellationToken);
        return new InboxStoreReport([], workFor(messages));
      }
    }

    private sealed class ConsumingRegistry : IReceptorRegistryQuery {
      public bool HasReceptors(LifecycleStage stage, string messageType) => false;
      public bool HasInboxHandler(string messageType) => true;
      public bool HasAnyConsumer(string messageType) => true;
    }

    private sealed class FixedEventTypeProvider : IEventTypeProvider {
      public IReadOnlyList<Type> GetEventTypes() => [typeof(WakeTestEvent)];
    }

    private sealed class HandingTransport : ITransport {
      private Func<IReadOnlyList<TransportMessage>, CancellationToken, Task>? _handler;
      private readonly TaskCompletionSource _subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
      public Task Subscribed => _subscribed.Task;
      public bool IsInitialized => true;
      public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;
      public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null,
          ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
      public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
          TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) {
        _handler = batchHandler;
        _subscribed.TrySetResult();
        return Task.FromResult<ISubscription>(new Subscription());
      }
      public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination,
          CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull =>
        throw new NotSupportedException();
      public Task HandAsync(IReadOnlyList<TransportMessage> batch) => _handler!(batch, CancellationToken.None);

      private sealed class Subscription : ISubscription {
        public bool IsActive => true;
#pragma warning disable CS0067
        public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public void Dispose() { }
      }
    }
  }
}
