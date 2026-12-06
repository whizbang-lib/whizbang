// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Testing.Async;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Connection recovery under a storm of connection errors (#2826): a throttled namespace raised an error on every
/// processor, each error rebuilt every subscription, and each rebuild added the load that kept the namespace throttled.
/// Recovery is now single-flight with a cooldown, leaves a destination that is already retrying to its own backoff, and
/// keeps each subscription's retry attempts.
/// </summary>
/// <remarks>
/// Every wait is on a signal the code under test raises (a subscribe call, a status change); every delay runs on a
/// <see cref="FakeTimeProvider"/> the test advances.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerWorker.cs</code-under-test>
[Category("Workers")]
[Timeout(20_000)]
public class TransportConsumerWorkerRecoveryStormTests {
  private static readonly TimeSpan _guard = TimeSpan.FromSeconds(10);
  private static readonly DateTimeOffset _start = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task ManySimultaneousConnectionErrors_RunExactlyOneRecovery_AndKeepEachSubscriptionsRetryAttemptsAsync(
      CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(_start);
    // The worker's timers are counted, so the clock is advanced only once both retry delays are on it (#2889).
    var timers = new CountingTimeProvider(clock);
    var heldRecoverySubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var billingSecondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var transport = new ScriptedRecoveryTransport {
      Behavior = async (address, call, ct) => {
        switch (address, call) {
          case (_, 1):
            throw new InvalidOperationException($"{address} is not reachable yet");
          case ("orders", 3):
            // The recovery's re-subscribe: held so the other errors arrive while it is in flight.
            await heldRecoverySubscribe.Task.WaitAsync(ct);
            break;
          case ("billing", 2):
            // Billing's own retry is still in progress when the errors arrive.
            await billingSecondAttempt.Task.WaitAsync(ct);
            break;
        }
        return new RecordedSubscription();
      },
    };
    using var meters = new MeterScope();
    var worker = _buildWorker(transport, ["orders", "billing"], _resilience(TimeSpan.FromSeconds(30)), timers, meters.Metrics);
    using var recorder = new SubscriptionStatusRecorder(worker);
    using var recoveries = meters.Collect("whizbang.transport.connection_recoveries");
    using var suppressed = meters.Collect("whizbang.transport.connection_recoveries_suppressed");

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await recorder.WhenDestinationsReachAsync(SubscriptionStatus.Recovering, destinations: 2).WaitAsync(_guard, cancellationToken);
    // A destination is Recovering before its retry delay is made, so the change says nothing about the timer. Advanced
    // before billing's delay is on the clock, that delay would be due one second after the advanced time, which this
    // test never reaches, and billing would never be subscribed again. No other timer is on the clock yet: the health
    // monitor starts once every destination has subscribed.
    await timers.Armed(2).WaitAsync(_guard, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(1));
    await recorder.WhenChangedToAsync(SubscriptionStatus.Healthy).WaitAsync(_guard, cancellationToken);
    await transport.WhenCalledAsync("billing", 2).WaitAsync(_guard, cancellationToken);

    var orders = _state(worker, "orders");
    var billing = _state(worker, "billing");
    await Assert.That(orders.AttemptCount).IsEqualTo(1).Because("precondition: orders failed once before it subscribed");
    await Assert.That(billing.AttemptCount).IsEqualTo(1).Because("precondition: billing failed once and is retrying");

    var first = transport.RaiseRecoveryAsync();
    await transport.WhenCalledAsync("orders", 3).WaitAsync(_guard, cancellationToken);
    var storm = Enumerable.Range(0, 9).Select(_ => transport.RaiseRecoveryAsync()).ToArray();

    await Task.WhenAll(storm).WaitAsync(_guard, cancellationToken);
    await Assert.That(first.IsCompleted).IsFalse()
      .Because("the nine errors returned while the first recovery was still re-subscribing, so none of them waited on it or ran one");

    heldRecoverySubscribe.SetResult();
    await first.WaitAsync(_guard, cancellationToken);

    await Assert.That(transport.CallsTo("orders")).IsEqualTo(3)
      .Because("ten connection errors ran one recovery, which re-subscribed orders once");
    await Assert.That(transport.CallsTo("billing")).IsEqualTo(2)
      .Because("billing had no live subscription to replace: its own retry owns it, and recovery leaves it alone");
    await Assert.That(orders.AttemptCount).IsEqualTo(1).Because("recovery keeps the subscription's retry attempts");
    await Assert.That(billing.AttemptCount).IsEqualTo(1).Because("recovery keeps the retrying subscription's attempts");
    await Assert.That(billing.Status).IsEqualTo(SubscriptionStatus.Recovering);
    var pending = recorder.Changes.Single(c => c.Status == SubscriptionStatus.Pending);
    await Assert.That(pending.Destination.Address).IsEqualTo("orders");
    await Assert.That(pending.AttemptCountAtRaise).IsEqualTo(1)
      .Because("recovery no longer resets the attempts before it re-subscribes");
    // Passive counters are observable: one collection reports each series' running total.
    recoveries.RecordObservableInstruments();
    suppressed.RecordObservableInstruments();
    await Assert.That(recoveries.GetMeasurementSnapshot().EvaluateAsCounter()).IsEqualTo(1);
    await Assert.That(suppressed.GetMeasurementSnapshot().EvaluateAsCounter()).IsEqualTo(9);
    await Assert.That(_reasons(suppressed.GetMeasurementSnapshot())).IsEqualTo("in_flight");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ConnectionErrorWithinTheCooldown_IsSuppressed_AndOneAfterTheCooldownRunsAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(_start);
    var transport = new ScriptedRecoveryTransport();
    using var meters = new MeterScope();
    var worker = _buildWorker(transport, ["orders"], _resilience(TimeSpan.FromSeconds(30)), clock, meters.Metrics);
    using var suppressed = meters.Collect("whizbang.transport.connection_recoveries_suppressed");

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.WaitForSubscriptionsReadyAsync(cancellationToken).WaitAsync(_guard, cancellationToken);

    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    await Assert.That(transport.CallsTo("orders")).IsEqualTo(2).Because("the first recovery runs");

    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    clock.Advance(TimeSpan.FromSeconds(29));
    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    await Assert.That(transport.CallsTo("orders")).IsEqualTo(2)
      .Because("an error just after a recovery, inside the cooldown, does not start another");

    clock.Advance(TimeSpan.FromSeconds(1));
    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    await Assert.That(transport.CallsTo("orders")).IsEqualTo(3).Because("once the cooldown has passed, a recovery runs again");

    suppressed.RecordObservableInstruments();
    var snapshot = suppressed.GetMeasurementSnapshot();
    await Assert.That(snapshot.EvaluateAsCounter()).IsEqualTo(2);
    await Assert.That(_reasons(snapshot)).IsEqualTo("cooldown");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ZeroCooldown_BackToBackRecoveries_BothRunAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(_start);
    var transport = new ScriptedRecoveryTransport();
    var worker = _buildWorker(transport, ["orders"], _resilience(TimeSpan.Zero), clock, metrics: null);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.WaitForSubscriptionsReadyAsync(cancellationToken).WaitAsync(_guard, cancellationToken);

    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);

    await Assert.That(transport.CallsTo("orders")).IsEqualTo(3)
      .Because("a zero cooldown keeps recovery single-flight only: sequential recoveries each run");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task WorkerWithoutMetrics_RecoveryInsideTheCooldown_IsStillSkippedAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(_start);
    var transport = new ScriptedRecoveryTransport();
    var worker = _buildWorker(transport, ["orders"], _resilience(TimeSpan.FromSeconds(30)), clock, metrics: null);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.WaitForSubscriptionsReadyAsync(cancellationToken).WaitAsync(_guard, cancellationToken);

    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);
    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);

    await Assert.That(transport.CallsTo("orders")).IsEqualTo(2)
      .Because("the cooldown does not depend on metrics being wired");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task RecoveryWhoseResubscribeFails_ReleasesTheSingleFlightAsync(CancellationToken cancellationToken) {
    var clock = new FakeTimeProvider(_start);
    var transport = new ScriptedRecoveryTransport {
      Behavior = (address, call, _) => call == 2
        ? throw new InvalidOperationException("re-subscribe refused")
        : Task.FromResult<ISubscription>(new RecordedSubscription()),
    };
    var resilience = _resilience(TimeSpan.Zero);
    resilience.InitialRetryAttempts = 1;
    resilience.InitialRetryDelay = TimeSpan.Zero;
    resilience.RetryIndefinitely = false;
    resilience.AllowPartialSubscriptions = false;
    var worker = _buildWorker(transport, ["orders"], resilience, clock, metrics: null);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await worker.WaitForSubscriptionsReadyAsync(cancellationToken).WaitAsync(_guard, cancellationToken);

    await Assert.That(async () => await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken))
      .Throws<InvalidOperationException>()
      .Because("the re-subscribe failed for good and partial subscriptions are not allowed");
    await transport.RaiseRecoveryAsync().WaitAsync(_guard, cancellationToken);

    await Assert.That(transport.CallsTo("orders")).IsEqualTo(3)
      .Because("the failed recovery released the single-flight, and the next one tried the failed subscription again");
    await Assert.That(_state(worker, "orders").Status).IsEqualTo(SubscriptionStatus.Healthy);

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  // ========================================
  // Helpers
  // ========================================

  private static SubscriptionResilienceOptions _resilience(TimeSpan cooldown) => new() {
    InitialRetryDelay = TimeSpan.FromSeconds(1),
    MaxRetryDelay = TimeSpan.FromMinutes(1),
    HealthCheckInterval = TimeSpan.FromHours(1),
    ConnectionRecoveryCooldown = cooldown,
  };

  /// <summary>The distinct <c>reason</c> tags of the series that counted anything (a passive counter also reports its
  /// untagged series, at zero).</summary>
  private static string _reasons(IReadOnlyList<CollectedMeasurement<long>> measurements) =>
    string.Join(",", measurements
      .Where(m => m.Value != 0)
      .Select(m => m.Tags.TryGetValue("reason", out var reason) ? reason as string : "<none>")
      .Distinct());

  private static SubscriptionState _state(TransportConsumerWorker worker, string address) =>
    worker.SubscriptionStates.Single(s => s.Key.Address == address).Value;

  private static TransportConsumerWorker _buildWorker(
      ITransport transport,
      string[] addresses,
      SubscriptionResilienceOptions resilience,
      TimeProvider clock,
      TransportMetrics? metrics) {
    var options = new TransportConsumerOptions();
    foreach (var address in addresses) {
      options.Destinations.Add(new TransportDestination(address));
    }
    var serviceProvider = new ServiceCollection().BuildServiceProvider();
    return new TransportConsumerWorker(
      transport: transport,
      options: options,
      resilienceOptions: resilience,
      scopeFactory: serviceProvider.GetRequiredService<IServiceScopeFactory>(),
      jsonOptions: new JsonSerializerOptions(),
      orderedProcessor: new OrderedStreamProcessor(logger: NullLogger<OrderedStreamProcessor>.Instance, parallelizeStreams: false),
      metrics: metrics,
      logger: NullLogger<TransportConsumerWorker>.Instance,
      serviceInstanceProvider: new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      routingOptions: Options.Create(new RoutingOptions()),
      workChannelWriter: new WorkChannelWriter(),
      claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      controlClass: Options.Create(new ControlClassOptions()),
      timeProvider: clock);
  }

  /// <summary>A meter factory of the test's own, so the collectors see only this worker's instruments.</summary>
  private sealed class MeterScope : IDisposable {
    private readonly ServiceProvider _provider = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public MeterScope() {
      Factory = _provider.GetRequiredService<IMeterFactory>();
      Metrics = new TransportMetrics(new WhizbangMetrics(Factory));
    }

    public IMeterFactory Factory { get; }

    public TransportMetrics Metrics { get; }

    public MetricCollector<long> Collect(string instrument) =>
      new(Factory, TransportMetrics.METER_NAME, instrument);

    public void Dispose() => _provider.Dispose();
  }

  /// <summary>
  /// A recoverable transport whose subscribe outcome is scripted per destination and call number, and which signals
  /// each call as it is made.
  /// </summary>
  private sealed class ScriptedRecoveryTransport : ITransport, ITransportWithRecovery {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _calls = [];
    private readonly List<(string Address, int Call, TaskCompletionSource Signal)> _waiters = [];
    private Func<CancellationToken, Task>? _recovery;

    public Func<string, int, CancellationToken, Task<ISubscription>> Behavior { get; init; } =
      (_, _, _) => Task.FromResult<ISubscription>(new RecordedSubscription());

    public bool IsInitialized => true;

    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe | TransportCapabilities.Reliable;

    public int CallsTo(string address) {
      lock (_gate) {
        return _calls.GetValueOrDefault(address);
      }
    }

    /// <summary>Completes once <paramref name="address"/> has been subscribed <paramref name="call"/> times.</summary>
    public Task WhenCalledAsync(string address, int call) {
      lock (_gate) {
        if (_calls.GetValueOrDefault(address) >= call) {
          return Task.CompletedTask;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add((address, call, signal));
        return signal.Task;
      }
    }

    /// <summary>What a transport does on a connection-level error: hands it to the consumer's recovery handler.</summary>
    public Task RaiseRecoveryAsync() => _recovery!(CancellationToken.None);

    public void SetRecoveryHandler(Func<CancellationToken, Task>? onRecovered) => _recovery = onRecovered;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PublishAsync(
      IMessageEnvelope envelope,
      TransportDestination destination,
      string? envelopeType = null,
      ReadOnlyMemory<byte>? preSerializedBytes = null,
      CancellationToken cancellationToken = default
    ) => Task.CompletedTask;

    public Task<ISubscription> SubscribeBatchAsync(
      Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
      TransportDestination destination,
      TransportBatchOptions batchOptions,
      CancellationToken cancellationToken = default
    ) {
      int call;
      List<TaskCompletionSource> ready = [];
      lock (_gate) {
        call = _calls[destination.Address] = _calls.GetValueOrDefault(destination.Address) + 1;
        for (var i = _waiters.Count - 1; i >= 0; i--) {
          if (_waiters[i].Address == destination.Address && _waiters[i].Call <= call) {
            ready.Add(_waiters[i].Signal);
            _waiters.RemoveAt(i);
          }
        }
      }
      foreach (var signal in ready) {
        signal.TrySetResult();
      }
      return Behavior(destination.Address, call, cancellationToken);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
      IMessageEnvelope requestEnvelope,
      TransportDestination destination,
      CancellationToken cancellationToken = default
    ) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
  }

  private sealed class RecordedSubscription : ISubscription {
    public bool IsActive { get; private set; } = true;

#pragma warning disable CS0067 // never raised: these subscriptions do not disconnect
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067

    public Task PauseAsync() {
      IsActive = false;
      return Task.CompletedTask;
    }

    public Task ResumeAsync() {
      IsActive = true;
      return Task.CompletedTask;
    }

    public void Dispose() => IsActive = false;
  }
}
