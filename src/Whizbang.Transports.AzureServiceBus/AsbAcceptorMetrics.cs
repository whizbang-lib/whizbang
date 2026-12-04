// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Whizbang.Core.Observability;

namespace Whizbang.Transports.AzureServiceBus;

/// <summary>
/// Makes the adaptive session acceptors' orphaned receivers observable. Meter name:
/// <c>Whizbang.Transports.AzureServiceBus</c>.
/// </summary>
/// <remarks>
/// <para>
/// Every concurrency decrease applied to a running session processor leaves the Service Bus SDK
/// holding the surplus receivers until that processor closes (issue #2654). The transport bounds
/// them by recycling a processor whose count passes
/// <see cref="AzureServiceBusOptions.AcceptorOrphanBudget"/>; these instruments show how close each
/// processor is to that budget and how often the recycle runs.
/// </para>
/// <list type="bullet">
///   <item><description><b>whizbang.transport.asb.orphaned_receivers</b>: an observable gauge, per
///   topic and subscription, of the receivers the live processor has orphaned. A level, because
///   the question is how much is held right now.</description></item>
///   <item><description><b>whizbang.transport.asb.processor_recycles</b>: a counter, per topic and
///   subscription, of processors recycled to release them. A steady rate is the budget doing its
///   job; a high one means the pool is oscillating.</description></item>
///   <item><description><b>whizbang.transport.asb.receive_throttled</b>: a counter, per topic and
///   subscription, of receives and session accepts the namespace refused as throttled
///   (<c>ServiceBusy</c>, 50009). Each is answered by the throttle pause, never by a connection recovery
///   (#2826); a steady rate means the namespace is over its throughput.</description></item>
/// </list>
/// </remarks>
/// <docs>messaging/transports/azure-service-bus#adaptive-acceptors</docs>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AsbAcceptorOrphanedReceiverTests.cs:OrphanedReceiversGauge_ReportsTheLiveProcessorsCountAsync</tests>
/// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorMetricsTests.cs</tests>
public sealed class AsbAcceptorMetrics {
  /// <summary>Meter name used by <see cref="AsbAcceptorMetrics"/>.</summary>
#pragma warning disable CA1707
  public const string METER_NAME = "Whizbang.Transports.AzureServiceBus";
#pragma warning restore CA1707

  private const string TOPIC_TAG = "topic";
  private const string SUBSCRIPTION_TAG = "subscription";

  private readonly ConcurrentDictionary<AzureServiceBusTransport, byte> _tracked = new();
  private readonly PassiveCounter<long> _recycles;
  private readonly PassiveCounter<long> _receiveThrottled;

  /// <summary>Creates the acceptor metrics over the supplied meter factory.</summary>
  /// <param name="whizbangMetrics">Meter factory holder.</param>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Tests/AsbAcceptorMetricsTests.cs:Constructor_NullMetrics_ThrowsAsync</tests>
  public AsbAcceptorMetrics(WhizbangMetrics whizbangMetrics) {
    ArgumentNullException.ThrowIfNull(whizbangMetrics);
    var meter = whizbangMetrics.MeterFactory.Create(METER_NAME);

    _ = meter.CreateObservableGauge(
      name: "whizbang.transport.asb.orphaned_receivers",
      observeValues: _observeOrphans,
      unit: "{receiver}",
      description: "Receivers a live session processor has orphaned by concurrency decreases; released when it is recycled.");

    _recycles = meter.CreatePassiveCounter<long>(
      name: "whizbang.transport.asb.processor_recycles",
      description: "Session processors recycled to release the receivers their concurrency decreases orphaned.");
    _receiveThrottled = meter.CreatePassiveCounter<long>(
      name: "whizbang.transport.asb.receive_throttled",
      description: "Receives and session accepts the namespace refused as throttled (ServiceBusy); answered by the throttle pause.");
  }

  /// <summary>Includes <paramref name="transport"/>'s session processors in the gauge.</summary>
  internal void Track(AzureServiceBusTransport transport) => _tracked[transport] = 0;

  /// <summary>Removes <paramref name="transport"/> from the gauge, when it is disposed.</summary>
  internal void Untrack(AzureServiceBusTransport transport) => _tracked.TryRemove(transport, out _);

  /// <summary>Counts one processor recycle on <paramref name="topic"/>/<paramref name="subscription"/>.</summary>
  internal void RecordRecycle(string topic, string subscription) =>
    _recycles.Add(1,
      new KeyValuePair<string, object?>(TOPIC_TAG, topic),
      new KeyValuePair<string, object?>(SUBSCRIPTION_TAG, subscription));

  /// <summary>Counts one throttled receive or session accept on <paramref name="topic"/>/<paramref name="subscription"/>.</summary>
  /// <tests>tests/Whizbang.Transports.AzureServiceBus.Component.Tests/AzureServiceBusThrottleRecoveryTests.cs:ServiceBusy_IsCountedPerTopicAndSubscriptionAsync</tests>
  internal void RecordReceiveThrottled(string topic, string subscription) =>
    _receiveThrottled.Add(1,
      new KeyValuePair<string, object?>(TOPIC_TAG, topic),
      new KeyValuePair<string, object?>(SUBSCRIPTION_TAG, subscription));

  private IEnumerable<Measurement<int>> _observeOrphans() {
    foreach (var transport in _tracked.Keys) {
      foreach (var (topic, subscription, orphaned) in transport.OrphanedReceiverCounts()) {
        yield return new Measurement<int>(orphaned,
          new KeyValuePair<string, object?>(TOPIC_TAG, topic),
          new KeyValuePair<string, object?>(SUBSCRIPTION_TAG, subscription));
      }
    }
  }
}
