// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707 // Test method names can contain underscores

using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Issue #2654: every concurrency DECREASE applied to a running session processor leaves the
/// surplus receiver managers in the SDK's orphan list (Azure.Messaging.ServiceBus 7.21.0
/// <c>ServiceBusProcessor._orphanedReceiverManagers</c>), which only <c>CloseAsync</c> reads and
/// nothing clears. These tests drive repeated grow/shrink cycles and count the orphans each
/// processor instance holds as the sum of the decreases applied to it: shrinks must come only from
/// the periodic sweep, never from a session event, and no processor may keep accumulating them
/// for its whole life.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AzureServiceBusTransport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AsbAcceptorGovernor.cs</code-under-test>
[Timeout(30_000)]
public class AsbAcceptorOrphanedReceiverTests {
  private static readonly TimeSpan _window = TimeSpan.FromSeconds(30);
  private const int FLOOR = 4;
  private const int CEILING = 200;

  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time)
      _createTransport() {
    var (transport, client, time, _) = _createTransport(null);
    return (transport, client, time);
  }

  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time, RecordingTransportLogger Logger)
      _createTransport(Action<AzureServiceBusOptions>? configure, AsbAcceptorMetrics? metrics = null) {
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = false,
      EnableSessions = true,
      AcceptorFloor = FLOOR,
      MaxConcurrentSessions = CEILING,
      AcceptorEvaluationInterval = _window,
    };
    configure?.Invoke(options);
    var client = new RaisableServiceBusClient();
    var time = new SweepOnlyClock();
    var logger = new RecordingTransportLogger();
    var transport = new AzureServiceBusTransport(
      client, new JsonSerializerOptions(), options, logger, timeProvider: time, acceptorMetrics: metrics);
    return (transport, client, time, logger);
  }

  private static Task<ISubscription> _subscribeBatchAsync(AzureServiceBusTransport transport, string topic = "inbox") =>
    transport.SubscribeBatchAsync(
      (_, ct) => Task.CompletedTask,
      new TransportDestination(topic) { RoutingKey = "orphan-sub" },
      new TransportBatchOptions());

  /// <summary>
  /// A transport whose pool steps down on the first quiet sweep and which recycles a processor
  /// past two orphans: growing 4 -> 8 and stepping 8 -> 6 -> 5 orphans three receivers.
  /// </summary>
  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time, RecordingTransportLogger Logger)
      _createRecyclingTransport(AsbAcceptorMetrics? metrics = null, int budget = 2) =>
    _createTransport(o => {
      o.AcceptorShrinkHoldTime = TimeSpan.Zero;
      o.AcceptorOrphanBudget = budget;
    }, metrics);

  private static async Task _openAsync(RaisableSessionProcessor processor, int count) {
    for (var i = 0; i < count; i++) {
      await processor.RaiseSessionInitializingAsync(_sessionEventArgs());
    }
  }

  private static async Task _closeAsync(RaisableSessionProcessor processor, int count) {
    for (var i = 0; i < count; i++) {
      await processor.RaiseSessionClosingAsync(_sessionEventArgs());
    }
  }

  /// <summary>Grows the pool 4 -> 8 with a burst that then closes, leaving no session held.</summary>
  private static async Task _burstToEightAsync(RaisableServiceBusClient client) {
    await _openAsync(client.LastSessionProcessor!, 4);
    await _closeAsync(client.LastSessionProcessor!, 4);
  }

  /// <summary>Two quiet sweeps: 8 -> 6 -> 5, three receivers orphaned on the processor.</summary>
  private static async Task _stepDownTwiceAsync(AzureServiceBusTransport transport, FakeTimeProvider time) {
    for (var i = 0; i < 2; i++) {
      time.Advance(_window);
      await transport.EvaluateAcceptorGovernorsAsync();
    }
  }

  private static ProcessErrorEventArgs _serviceBusyErrorArgs() =>
    new(new ServiceBusException("throttled", ServiceBusFailureReason.ServiceBusy),
      ServiceBusErrorSource.Receive, "unit-test.servicebus.windows.net", "inbox", CancellationToken.None);

  private static ProcessSessionEventArgs _sessionEventArgs() =>
    new(new RecordingTransportSessionReceiver(), CancellationToken.None);

  /// <summary>
  /// The orphans each processor instance holds: the sum of every concurrency decrease observed on
  /// it. Sampled after every event and sweep, keyed by the processor so a recycled processor
  /// starts from zero.
  /// </summary>
  private sealed class OrphanLedger {
    private readonly ConditionalWeakTable<RaisableSessionProcessor, StrongBox<int>> _orphans = [];
    private RaisableSessionProcessor? _last;
    private int _lastConcurrency;

    public int MostHeldByOneProcessor { get; private set; }

    /// <summary>Records the live processor's concurrency; returns true when it fell since the last sample.</summary>
    public bool Sample(RaisableServiceBusClient client) {
      var processor = client.LastSessionProcessor!;
      var concurrency = processor.MaxConcurrentSessions;
      var fell = false;
      if (ReferenceEquals(processor, _last) && concurrency < _lastConcurrency) {
        var held = _orphans.GetOrCreateValue(processor);
        held.Value += _lastConcurrency - concurrency;
        MostHeldByOneProcessor = Math.Max(MostHeldByOneProcessor, held.Value);
        fell = true;
      }
      _last = processor;
      _lastConcurrency = concurrency;
      return fell;
    }
  }

  [Test]
  public async Task RepeatedGrowShrinkCycles_SessionEventsNeverShrinkThePoolAsync() {
    var (transport, client, time) = _createTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var ledger = new OrphanLedger();
    ledger.Sample(client);
    var shrinksFromSessionEvents = 0;

    for (var cycle = 0; cycle < 4; cycle++) {
      // Burst: 20 sessions fill the pool 4 -> 8 -> 16 -> 32.
      for (var i = 0; i < 20; i++) {
        await client.LastSessionProcessor!.RaiseSessionInitializingAsync(_sessionEventArgs());
        ledger.Sample(client);
      }
      // The burst idles out: all but one close, the quiet window elapses, the last one closes.
      for (var i = 0; i < 19; i++) {
        await client.LastSessionProcessor!.RaiseSessionClosingAsync(_sessionEventArgs());
        shrinksFromSessionEvents += ledger.Sample(client) ? 1 : 0;
      }
      time.Advance(_window);
      await client.LastSessionProcessor!.RaiseSessionClosingAsync(_sessionEventArgs());
      shrinksFromSessionEvents += ledger.Sample(client) ? 1 : 0;

      // Only the sweep may hand the surplus back.
      for (var sweep = 0; sweep < 100 && client.LastSessionProcessor!.MaxConcurrentSessions > FLOOR; sweep++) {
        time.Advance(_window);
        await transport.EvaluateAcceptorGovernorsAsync();
        ledger.Sample(client);
      }
    }

    await Assert.That(shrinksFromSessionEvents).IsEqualTo(0)
      .Because("a session event may grow the pool but never shrink it: every shrink orphans receivers in the SDK, "
        + "and session closes arrive in bursts that would shrink the pool again on every burst");
  }

  [Test]
  public async Task RepeatedGrowShrinkCycles_NoProcessorAccumulatesOrphansBeyondTheBudgetAsync() {
    var (transport, client, time) = _createTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var ledger = new OrphanLedger();
    ledger.Sample(client);

    for (var cycle = 0; cycle < 6; cycle++) {
      // A burst to the ceiling (4 -> 8 -> ... -> 200), then every session closes.
      for (var i = 0; i < CEILING; i++) {
        await client.LastSessionProcessor!.RaiseSessionInitializingAsync(_sessionEventArgs());
        ledger.Sample(client);
      }
      for (var i = 0; i < CEILING; i++) {
        await client.LastSessionProcessor!.RaiseSessionClosingAsync(_sessionEventArgs());
        ledger.Sample(client);
      }
      // Quiet: the sweep walks the pool back to the floor.
      for (var sweep = 0; sweep < 200 && client.LastSessionProcessor!.MaxConcurrentSessions > FLOOR; sweep++) {
        time.Advance(_window);
        await transport.EvaluateAcceptorGovernorsAsync();
        ledger.Sample(client);
      }
      await Assert.That(client.LastSessionProcessor!.MaxConcurrentSessions).IsEqualTo(FLOOR);
    }

    // Six descents from 200 to 4 orphan 1,176 receivers. The default budget is 500, and one
    // shrink step from the ceiling is at most a quarter of it (50), so a processor that is
    // recycled once it passes the budget never holds more than 550.
    await Assert.That(ledger.MostHeldByOneProcessor).IsLessThanOrEqualTo(550)
      .Because("the SDK frees orphaned receivers only when the processor closes, so a processor past its budget "
        + "must be recycled at a quiet moment, or the orphans grow for the life of the process");
  }

  [Test]
  public async Task Sweep_QuietShorterThanTheHoldTime_KeepsThePoolAsync() {
    var (transport, client, time) = _createTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    await _burstToEightAsync(client); // quiet from here

    var sizes = new List<int>();
    for (var i = 0; i < 10; i++) {
      time.Advance(_window);
      await transport.EvaluateAcceptorGovernorsAsync();
      sizes.Add(client.LastSessionProcessor!.MaxConcurrentSessions);
    }

    await Assert.That(sizes.Take(9).All(size => size == 8)).IsTrue()
      .Because("the pool holds through a lull shorter than AcceptorShrinkHoldTime (5 minutes by default), so a burst "
        + "that comes back finds it still there and nothing is orphaned");
    await Assert.That(sizes[9]).IsEqualTo(6)
      .Because("once the quiet has held for the hold time, the sweep steps the pool down by a quarter");
  }

  [Test]
  public async Task Recycle_PastTheBudget_ReplacesTheProcessorAtTheSameSizeAndClosesTheOldAsync() {
    var (transport, client, time, logger) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var original = client.LastSessionProcessor!;
    await _burstToEightAsync(client);

    await _stepDownTwiceAsync(transport, time);

    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(2)
      .Because("three orphans pass a budget of two, and the sweep that orphaned them found no session held");
    var replacement = client.CreatedSessionProcessors[1];
    await Assert.That(replacement.CreatedWithMaxConcurrentSessions).IsEqualTo(5)
      .Because("the replacement takes over at the pool size the governor holds, not at the floor");
    await Assert.That(replacement.StartProcessingAsyncCallCount).IsEqualTo(1);
    await Assert.That(original.CloseCallCount).IsEqualTo(1)
      .Because("closing the old processor is what releases its orphaned receivers");
    await Assert.That(logger.Contains(LogLevel.Information, "recycled the session processor for inbox/")).IsTrue();

    // The replacement carries the governor's hooks: a burst on it grows it, and that growth is applied to it.
    await _openAsync(replacement, 5);
    await Assert.That(replacement.MaxConcurrentSessions).IsEqualTo(10);
    await Assert.That(transport.OrphanedReceiverCounts()[0].OrphanedReceivers).IsEqualTo(0)
      .Because("the count is per processor, and the replacement has orphaned nothing yet");
  }

  [Test]
  public async Task Recycle_WhilePausedOrASessionIsHeld_WaitsForAQuietMomentAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    var subscription = await _subscribeBatchAsync(transport);
    var processor = client.LastSessionProcessor!;
    await _burstToEightAsync(client);

    await subscription.PauseAsync();
    await _stepDownTwiceAsync(transport, time);
    var whilePaused = client.CreatedSessionProcessors.Count;

    await subscription.ResumeAsync();
    await _openAsync(processor, 1);
    await transport.EvaluateAcceptorGovernorsAsync();
    var whileHeld = client.CreatedSessionProcessors.Count;

    await _closeAsync(processor, 1);
    await transport.EvaluateAcceptorGovernorsAsync();

    await Assert.That(whilePaused).IsEqualTo(1)
      .Because("a paused subscription stays stopped: a recycle would start a processor it has stood down");
    await Assert.That(whileHeld).IsEqualTo(1)
      .Because("closing the processor while a session is held would hand that session back to the broker mid-stream");
    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(2)
      .Because("the first quiet sweep after the session closed recycles the processor");
  }

  [Test]
  public async Task Recycle_DuringAThrottlePause_WaitsForThePauseToEndAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var processor = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    processor.Stopped += () => stopped.TrySetResult();

    // The pause waits on the transport's clock, whose timers never fire here, so it stays in progress.
    await processor.RaiseErrorAsync(_serviceBusyErrorArgs());
    await stopped.Task;
    await _stepDownTwiceAsync(transport, time);

    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(1)
      .Because("a replacement started mid-pause would accept against the throttle, and the pause would later restart "
        + "the processor it replaced");
    await transport.DisposeAsync();
  }

  [Test]
  public async Task Recycle_DuringAnUnavailableEntityRetry_WaitsForTheRetryToEndAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var processor = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    processor.Stopped += () => stopped.TrySetResult();

    // The retry waits on the transport's clock, whose timers never fire here, so it stays in progress (#3118).
    await processor.RaiseErrorAsync(new ProcessErrorEventArgs(
      new ServiceBusException("missing", ServiceBusFailureReason.MessagingEntityNotFound),
      ServiceBusErrorSource.AcceptSession, "unit-test.servicebus.windows.net", "inbox", CancellationToken.None));
    await stopped.Task;
    await _stepDownTwiceAsync(transport, time);

    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(1)
      .Because("a replacement started mid-retry would spin on the missing entity the retry is holding back from");
    await transport.DisposeAsync();
  }

  [Test]
  public async Task Recycle_BudgetZero_NeverRecyclesAsync() {
    var (transport, client, time, _) = _createRecyclingTransport(budget: 0);
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    await _burstToEightAsync(client);

    await _stepDownTwiceAsync(transport, time);

    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(1)
      .Because("a budget of zero or less turns recycling off");
    await Assert.That(transport.OrphanedReceiverCounts()[0].OrphanedReceivers).IsEqualTo(3)
      .Because("the count is still kept, so the gauge shows what recycling would have released");
  }

  [Test]
  public async Task Recycle_AfterTheTransportIsDisposed_DoesNotRecycleAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    var subscription = await _subscribeBatchAsync(transport);
    await _burstToEightAsync(client);
    await subscription.PauseAsync();
    await _stepDownTwiceAsync(transport, time);
    await subscription.ResumeAsync();

    await transport.DisposeAsync();
    await transport.EvaluateAcceptorGovernorsAsync();

    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(1)
      .Because("a disposed transport starts no processor");
  }

  [Test]
  public async Task Recycle_PausedWhileTheReplacementIsMade_KeepsTheCurrentProcessorAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    var subscription = await _subscribeBatchAsync(transport);
    var original = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    client.SessionProcessorCreated = created => _ = subscription.PauseAsync();

    await _stepDownTwiceAsync(transport, time);

    var replacement = client.CreatedSessionProcessors[1];
    await Assert.That(replacement.StartProcessingAsyncCallCount).IsEqualTo(0)
      .Because("the subscription was paused before the replacement could take over");
    await Assert.That(replacement.CloseCallCount).IsEqualTo(1)
      .Because("a replacement that never took over is closed, not left behind");
    await Assert.That(original.CloseCallCount).IsEqualTo(0);
    await Assert.That(transport.OrphanedReceiverCounts()[0].OrphanedReceivers).IsEqualTo(3);
  }

  [Test]
  public async Task Recycle_ReplacementFailsToStart_KeepsTheCurrentProcessorAndRetriesOnTheNextSweepAsync() {
    var (transport, client, time, logger) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var original = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    client.SessionProcessorCreated = p => p.StartProcessingException = new InvalidOperationException("start failed");

    await _stepDownTwiceAsync(transport, time);
    var failed = client.CreatedSessionProcessors[1];
    client.SessionProcessorCreated = null;
    time.Advance(_window);
    await transport.EvaluateAcceptorGovernorsAsync();

    await Assert.That(logger.Contains(LogLevel.Warning, "could not recycle the session processor for inbox/")).IsTrue();
    await Assert.That(failed.CloseCallCount).IsEqualTo(1);
    await Assert.That(client.CreatedSessionProcessors.Count).IsEqualTo(3)
      .Because("the orphans are still over the budget, so the next quiet sweep tries again");
    await Assert.That(client.CreatedSessionProcessors[2].StartProcessingAsyncCallCount).IsEqualTo(1);
    await Assert.That(original.CloseCallCount).IsEqualTo(1);
  }

  [Test]
  public async Task Recycle_ReplacementCannotBeCreated_LogsAndKeepsTheCurrentProcessorAsync() {
    var (transport, client, time, logger) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var original = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    client.SessionProcessorCreated = _ => throw new InvalidOperationException("create failed");

    await _stepDownTwiceAsync(transport, time);

    await Assert.That(logger.Contains(LogLevel.Warning, "could not recycle the session processor for inbox/")).IsTrue();
    await Assert.That(original.CloseCallCount).IsEqualTo(0);
    await Assert.That(transport.OrphanedReceiverCounts()[0].OrphanedReceivers).IsEqualTo(3);
  }

  [Test]
  public async Task Recycle_FailedReplacementAlsoFailsToClose_LogsBothAsync() {
    var (transport, client, time, logger) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    await _burstToEightAsync(client);
    client.SessionProcessorCreated = p => {
      p.StartProcessingException = new InvalidOperationException("start failed");
      p.CloseException = new InvalidOperationException("close failed");
    };

    await _stepDownTwiceAsync(transport, time);

    await Assert.That(logger.Contains(LogLevel.Warning, "could not recycle the session processor for inbox/")).IsTrue();
    await Assert.That(logger.Contains(LogLevel.Warning, "that never took over failed to close")).IsTrue();
  }

  [Test]
  public async Task Recycle_ReplacedProcessorFailsToClose_TheReplacementStillTakesOverAsync() {
    var (transport, client, time, logger) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    client.LastSessionProcessor!.CloseException = new InvalidOperationException("close failed");
    await _burstToEightAsync(client);

    await _stepDownTwiceAsync(transport, time);

    await Assert.That(logger.Contains(LogLevel.Warning, "Replaced Service Bus session processor failed to close")).IsTrue();
    await Assert.That(logger.Contains(LogLevel.Information, "recycled the session processor for inbox/")).IsTrue()
      .Because("the replacement already holds the subscription when the old one fails to close");
    await Assert.That(transport.OrphanedReceiverCounts()[0].OrphanedReceivers).IsEqualTo(0);
  }

  [Test]
  public async Task Recycle_PoolGrowsWhileTheReplacementStarts_TheReplacementCatchesUpAsync() {
    var (transport, client, time, _) = _createRecyclingTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    var original = client.LastSessionProcessor!;
    await _burstToEightAsync(client);
    client.SessionProcessorCreated = p => p.Started += () => {
      // A burst the old processor accepts while the replacement starts fills the 5-slot pool, growing it to 10.
      _openAsync(original, 5).GetAwaiter().GetResult();
    };

    await _stepDownTwiceAsync(transport, time);

    var replacement = client.CreatedSessionProcessors[1];
    await Assert.That(replacement.CreatedWithMaxConcurrentSessions).IsEqualTo(5);
    await Assert.That(replacement.MaxConcurrentSessions).IsEqualTo(10)
      .Because("growth decided while the replacement started was applied to the old processor; the replacement "
        + "must catch up to it or the pool runs short until the next growth");
  }

  [Test]
  public async Task OrphanedReceiversGauge_ReportsTheLiveProcessorsCountAsync() {
    await using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var metrics = new AsbAcceptorMetrics(new WhizbangMetrics(provider.GetRequiredService<IMeterFactory>()));
    var (transport, client, time, _) = _createRecyclingTransport(metrics, budget: 3);
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport, "gauge-inbox");
    await _burstToEightAsync(client);
    await _stepDownTwiceAsync(transport, time);

    var (orphanedBefore, recyclesBefore) = _collect();
    time.Advance(_window);
    await transport.EvaluateAcceptorGovernorsAsync(); // 5 -> 4: four orphans pass the budget of three
    var (orphanedAfter, recyclesAfter) = _collect();
    await transport.DisposeAsync();
    var (orphanedAfterDispose, _) = _collect();

    await Assert.That(orphanedBefore).IsEqualTo(3);
    await Assert.That(recyclesBefore).IsEqualTo(0);
    await Assert.That(orphanedAfter).IsEqualTo(0)
      .Because("the gauge reports the live processor, and the replacement has orphaned nothing");
    await Assert.That(recyclesAfter).IsEqualTo(1);
    await Assert.That(orphanedAfterDispose).IsNull()
      .Because("a disposed transport leaves the gauge");
  }

  /// <summary>The gauge and counter readings for the "gauge-inbox" topic at one collection.</summary>
  private static (int? Orphaned, long Recycles) _collect() {
    int? orphaned = null;
    long recycles = 0;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (instrument.Meter.Name == AsbAcceptorMetrics.METER_NAME) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => {
      if (instrument.Name == "whizbang.transport.asb.orphaned_receivers" && _isGaugeTopic(tags)) {
        orphaned = value;
      }
    });
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => {
      if (instrument.Name == "whizbang.transport.asb.processor_recycles" && _isGaugeTopic(tags)) {
        recycles += value;
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return (orphaned, recycles);
  }

  /// <summary>
  /// Adding the acceptor metrics parameter must not remove the constructor published before it: a
  /// consumer compiled against that signature binds to it by its exact parameter list, so it stays,
  /// and a transport built through it governs its pool as any other.
  /// </summary>
  [Test]
  public async Task ThePreviouslyPublishedConstructor_StillBuildsAWorkingTransportAsync() {
    Type[] published = [
      typeof(ServiceBusClient), typeof(JsonSerializerOptions), typeof(AzureServiceBusOptions),
      typeof(ILogger<AzureServiceBusTransport>), typeof(IServiceBusAdminClient),
      typeof(Whizbang.Core.Messaging.IReceptorRegistry), typeof(Whizbang.Core.Perspectives.IPerspectiveRunnerRegistry),
      typeof(Whizbang.Core.Messaging.IRawReceptorRegistry), typeof(Whizbang.Core.Messaging.IMessageTypeBinder),
      typeof(Whizbang.Core.Routing.IMessageDiscardPolicy), typeof(IReadOnlySet<string>), typeof(TimeProvider),
      typeof(Whizbang.Core.Routing.IPoisonMessageDetector), typeof(Whizbang.Core.Security.ReceptorInterceptorPipeline),
    ];
    var constructor = typeof(AzureServiceBusTransport).GetConstructor(published);
    await Assert.That(constructor).IsNotNull()
      .Because("a consumer compiled against the earlier package calls this exact constructor");

    var client = new RaisableServiceBusClient();
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = false,
      EnableSessions = true,
      AcceptorFloor = FLOOR,
      MaxConcurrentSessions = CEILING,
    };
    var transport = (AzureServiceBusTransport)constructor!.Invoke([
      client, new JsonSerializerOptions(), options, null, null, null, null, null, null, null, null,
      new SweepOnlyClock(), null, null,
    ]);
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    await client.LastSessionProcessor!.RaiseSessionInitializingAsync(_sessionEventArgs());

    await Assert.That(transport.OrphanedReceiverCounts().Count).IsEqualTo(1)
      .Because("the earlier constructor builds the same governed transport, only without acceptor metrics");
  }

  private static bool _isGaugeTopic(ReadOnlySpan<KeyValuePair<string, object?>> tags) {
    foreach (var tag in tags) {
      if (tag.Key == "topic" && (string?)tag.Value == "gauge-inbox") {
        return true;
      }
    }
    return false;
  }
}
