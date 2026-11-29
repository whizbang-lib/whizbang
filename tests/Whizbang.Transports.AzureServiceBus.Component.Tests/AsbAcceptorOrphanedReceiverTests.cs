// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707 // Test method names can contain underscores

using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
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
    var options = new AzureServiceBusOptions {
      AutoProvisionInfrastructure = false,
      EnableSessions = true,
      AcceptorFloor = FLOOR,
      MaxConcurrentSessions = CEILING,
      AcceptorEvaluationInterval = _window,
    };
    var client = new RaisableServiceBusClient();
    var time = new SweepOnlyClock();
    var transport = new AzureServiceBusTransport(
      client, new JsonSerializerOptions(), options, new RecordingTransportLogger(), timeProvider: time);
    return (transport, client, time);
  }

  /// <summary>
  /// A fake clock whose timers never fire, so the transport's periodic evaluation loop never runs
  /// beside the test's own sweeps: every evaluation in these tests is one the test made, and a
  /// decrease seen after a session event was made by that event.
  /// </summary>
  private sealed class SweepOnlyClock : FakeTimeProvider {
    private readonly FakeTimeProvider _frozen = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
      _frozen.CreateTimer(callback, state, dueTime, period);
  }

  private static Task<ISubscription> _subscribeBatchAsync(AzureServiceBusTransport transport) =>
    transport.SubscribeBatchAsync(
      (_, ct) => Task.CompletedTask,
      new TransportDestination("inbox") { RoutingKey = "orphan-sub" },
      new TransportBatchOptions());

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
        transport.EvaluateAcceptorGovernors();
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
        transport.EvaluateAcceptorGovernors();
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
}
