// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707 // Test method names can contain underscores

using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// Transport-side wiring of the adaptive session acceptors: session processors are created at
/// the floor (not the MaxConcurrentSessions ceiling), the governor's grow/decay decisions are
/// applied to the RUNNING processor via the SDK's dynamic UpdateConcurrency, evaluations run on
/// session initialize/close events plus a periodic tick, and disabling the feature reproduces
/// today's standing-concurrency behavior exactly. All time flows through FakeTimeProvider and
/// session demand is driven by raising the SDK's session lifecycle events — no broker, no sleeps.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AzureServiceBusTransport.cs</code-under-test>
[Timeout(10_000)]
public class AsbAcceptorAdaptiveWiringTests {
  private static readonly TimeSpan _window = TimeSpan.FromSeconds(30);
  private static readonly int[] _quarterSteps = [6, 5, 4];

  private static (AzureServiceBusTransport Transport, RaisableServiceBusClient Client, FakeTimeProvider Time, RecordingTransportLogger Logger)
      _createTransport(Action<AzureServiceBusOptions>? configure = null, FakeTimeProvider? clock = null) {
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = false,
      EnableSessions = true,
      AcceptorFloor = 4,
      MaxConcurrentSessions = 200,
      AcceptorEvaluationInterval = _window,
      AcceptorShrinkHoldTime = _window,
    };
    configure?.Invoke(options);
    var client = new RaisableServiceBusClient();
    var time = clock ?? new FakeTimeProvider();
    var logger = new RecordingTransportLogger();
    var transport = new AzureServiceBusTransport(
      client, new JsonSerializerOptions(), options, logger, timeProvider: time);
    return (transport, client, time, logger);
  }

  private static Task<ISubscription> _subscribeBatchAsync(AzureServiceBusTransport transport, string topic = "inbox") =>
    transport.SubscribeBatchAsync(
      (_, ct) => Task.CompletedTask,
      new TransportDestination(topic) { RoutingKey = "adaptive-sub" },
      new TransportBatchOptions());

  private static ProcessSessionEventArgs _sessionEventArgs() =>
    new(new RecordingTransportSessionReceiver(), CancellationToken.None);

  private static async Task _raiseSessionInitializingAsync(RaisableServiceBusClient client, int count) {
    for (var i = 0; i < count; i++) {
      await client.LastSessionProcessor!.RaiseSessionInitializingAsync(_sessionEventArgs());
    }
  }

  private static async Task _raiseSessionClosingAsync(RaisableServiceBusClient client, int count) {
    for (var i = 0; i < count; i++) {
      await client.LastSessionProcessor!.RaiseSessionClosingAsync(_sessionEventArgs());
    }
  }

  [Test]
  public async Task SubscribeBatch_AdaptiveDefault_CreatesTheSessionProcessorAtTheFloorAsync() {
    var (transport, client, _, _) = _createTransport();
    await transport.InitializeAsync();

    await _subscribeBatchAsync(transport);

    await Assert.That(client.LastSessionProcessorOptions!.MaxConcurrentSessions).IsEqualTo(4)
      .Because("adaptive mode starts the acceptor pool at the floor — the 200-slot ceiling is potential, not a standing army");
  }

  [Test]
  public async Task Subscribe_NonBatchSessionPath_AlsoStartsAtTheFloorAsync() {
    var (transport, client, _, _) = _createTransport();
    await transport.InitializeAsync();

    await transport.SubscribeAsync(
      (_, _, _) => Task.CompletedTask,
      new TransportDestination("inbox") { RoutingKey = "adaptive-sub" });

    await Assert.That(client.LastSessionProcessorOptions!.MaxConcurrentSessions).IsEqualTo(4)
      .Because("both session subscribe paths must govern acceptors — a floor on only one path leaves the other a standing army");
  }

  [Test]
  public async Task SubscribeBatch_FloorAboveTheCeiling_UsesTheCeilingAsync() {
    var (transport, client, _, _) = _createTransport(o => o.MaxConcurrentSessions = 2);
    await transport.InitializeAsync();

    await _subscribeBatchAsync(transport);

    await Assert.That(client.LastSessionProcessorOptions!.MaxConcurrentSessions).IsEqualTo(2)
      .Because("MaxConcurrentSessions stays the hard ceiling even against the configured floor");
  }

  [Test]
  public async Task SubscribeBatch_AdaptiveDisabled_KeepsTodaysStandingConcurrencyAsync() {
    var (transport, client, time, _) = _createTransport(o => o.EnableAdaptiveAcceptors = false);
    await transport.InitializeAsync();

    await _subscribeBatchAsync(transport);
    var processor = client.LastSessionProcessor!;
    var initialConcurrency = processor.MaxConcurrentSessions;

    // Session churn + elapsed windows must not touch concurrency when the feature is off.
    await _raiseSessionInitializingAsync(client, 5);
    time.Advance(_window + _window);
    await _raiseSessionClosingAsync(client, 5);

    await Assert.That(client.LastSessionProcessorOptions!.MaxConcurrentSessions).IsEqualTo(200)
      .Because("disabled adaptive acceptors must reproduce today's behavior exactly: a fixed MaxConcurrentSessions standing pool");
    await Assert.That(processor.MaxConcurrentSessions).IsEqualTo(initialConcurrency)
      .Because("no governor may be attached when the feature is disabled");
  }

  [Test]
  public async Task SessionAccept_FillingThePool_GrowsTheRunningProcessorImmediatelyAsync() {
    // Issue #710: the accept that fills the last slot resizes the running processor in the same
    // callback, so the session already queueing behind the cap gets a slot without waiting a window.
    var (transport, client, _, _) = _createTransport();
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);

    await _raiseSessionInitializingAsync(client, 4); // 4 of 4 — no clock movement at all

    await Assert.That(client.LastSessionProcessor!.MaxConcurrentSessions).IsEqualTo(8)
      .Because("a full pool grows at once — every session past the cap is a stream whose first message waits");
  }

  [Test]
  public async Task SessionPressure_BelowFull_SustainedForOneWindow_GrowsTheRunningProcessorAsync() {
    var (transport, client, time, _) = _createTransport(o => o.AcceptorFloor = 16);
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);

    // 13 active sessions on 16 slots = 81% occupancy — pressure stamped at t0, slots still free.
    await _raiseSessionInitializingAsync(client, 13);
    time.Advance(_window);
    // The next session event (14 of 16, still not full) evaluates with the pressure window elapsed.
    await _raiseSessionInitializingAsync(client, 1);

    await Assert.That(client.LastSessionProcessor!.MaxConcurrentSessions).IsEqualTo(32)
      .Because("sustained pressure doubles the RUNNING processor's concurrency via UpdateConcurrency — no stop/recreate");
  }

  [Test]
  public async Task QuietHold_TheSweepStepsTheRunningProcessorDownToTheFloorAsync() {
    var (transport, client, time, _) = _createTransport(clock: new SweepOnlyClock());
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);

    // Grow to 8 first.
    await _raiseSessionInitializingAsync(client, 4);
    time.Advance(_window);
    await _raiseSessionInitializingAsync(client, 1);

    // Then go quiet: every session closes, and only the sweep steps the pool down, a quarter per window.
    await _raiseSessionClosingAsync(client, 5);
    var afterCloses = client.LastSessionProcessor!.MaxConcurrentSessions;
    var steps = new List<int>();
    for (var i = 0; i < 3; i++) {
      time.Advance(_window);
      await transport.EvaluateAcceptorGovernorsAsync();
      steps.Add(client.LastSessionProcessor!.MaxConcurrentSessions);
    }

    await Assert.That(afterCloses).IsEqualTo(8)
      .Because("a session close never shrinks the pool: every shrink orphans receivers in the SDK (#2654)");
    await Assert.That(steps).IsEquivalentTo(_quarterSteps)
      .Because("a quiet pool steps down by a quarter per sweep to the floor, so idle receive cost still trends to the floor");
  }

  [Test]
  public async Task SessionClosing_WithSiblingSessionsStillHeld_NeverShrinksTheRunningProcessorAsync() {
    // Issue #937: sessions accepted in one burst idle out together. Shrinking the processor from
    // the first one's close hook cancels acceptors while their siblings drain their receive links,
    // and the SDK reports each canceled drain as an Error on a healthy, idle subscription.
    var (transport, client, time, _) = _createTransport(clock: new SweepOnlyClock());
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);
    await _raiseSessionInitializingAsync(client, 4);
    time.Advance(_window);
    await _raiseSessionInitializingAsync(client, 1); // 5 held on 8 slots

    await _raiseSessionClosingAsync(client, 4); // 1 held — quiet stamped
    time.Advance(_window);
    await transport.EvaluateAcceptorGovernorsAsync(); // the periodic sweep, window elapsed, 1 session held
    var whileHeld = client.LastSessionProcessor!.MaxConcurrentSessions;
    await _raiseSessionClosingAsync(client, 1);
    var afterLastClose = client.LastSessionProcessor!.MaxConcurrentSessions;
    await transport.EvaluateAcceptorGovernorsAsync();

    await Assert.That(whileHeld).IsEqualTo(8)
      .Because("no scale-down may land while a session is held — that session can be mid-drain after its idle timeout");
    await Assert.That(afterLastClose).IsEqualTo(8)
      .Because("the close of the last session does not shrink the pool either: only the sweep does (#2654)");
    await Assert.That(client.LastSessionProcessor!.MaxConcurrentSessions).IsEqualTo(6)
      .Because("the deferred decay applies at the first sweep after the last held session has closed");
  }

  [Test]
  public async Task PeriodicTick_EvaluatesWithoutAnySessionActivityAsync() {
    var (transport, client, time, logger) = _createTransport(o => o.AcceptorFloor = 16);
    await transport.InitializeAsync();
    await _subscribeBatchAsync(transport);

    var grown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    logger.MessageLogged += (_, message) => {
      if (message.Contains("Adaptive acceptors", StringComparison.Ordinal)) {
        grown.TrySetResult();
      }
    };

    // Pressure stamped by the 13th initialize (13 of 16, slots still free); then NOTHING else
    // happens — only the periodic tick can observe the elapsed window (a near-capacity pool
    // with no session churn).
    await _raiseSessionInitializingAsync(client, 13);
    time.Advance(_window);

    await grown.Task;
    await Assert.That(client.LastSessionProcessor!.MaxConcurrentSessions).IsEqualTo(32)
      .Because("the periodic tick is what lets a near-saturated-but-quiet pool grow — session events alone would never re-evaluate");

    await transport.DisposeAsync();
  }

  [Test]
  public async Task Dispose_WhileTheEvaluationLoopWaitsForItsNextTick_EndsTheLoopAsync(CancellationToken cancellationToken) {
    // Stopping disposes the loop's timer, which ends the pending wait with false: the loop's own exit. A loop that
    // ignored that outcome would spin on it forever, and DisposeAsync, which waits for the loop, would never return.
    var (transport, _, time, _) = _createTransport();
    await transport.InitializeAsync(cancellationToken);
    await _subscribeBatchAsync(transport);
    time.Advance(_window);

    await transport.DisposeAsync().AsTask().WaitAsync(cancellationToken);

    await Assert.That(transport.AcceptorEvaluationLoop).IsNotNull()
      .Because("precondition: the governed session subscription started the evaluation loop");
    await Assert.That(transport.AcceptorEvaluationLoop!.IsCompletedSuccessfully).IsTrue()
      .Because("the evaluation loop ended on its own exit when the transport stopped");
  }
}
