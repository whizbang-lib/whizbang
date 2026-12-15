// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// A throttled namespace must not be answered with work that adds to the throttle (#2826). A <c>ServiceBusy</c>
/// processor error is throttling, handled by the throttle pause, never a lost connection: it asks for no recovery and
/// makes no management-plane call. A re-subscribe skips the management plane for an entity this transport already
/// provisioned, and provisions again once the entity is reported missing.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AzureServiceBusTransport.cs</code-under-test>
[Timeout(10_000)]
public class AzureServiceBusThrottleRecoveryTests {
  private const string TOPIC = "throttle-orders";

  [Test]
  [Arguments(ServiceBusErrorSource.Receive)]
  [Arguments(ServiceBusErrorSource.AcceptSession)]
  public async Task ServiceBusyOnASessionProcessor_InvokesNoRecovery_MakesNoAdminCalls_AndPausesAcceptsAsync(
      ServiceBusErrorSource source, CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: true);
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions(), cancellationToken);
    var recoveries = 0;
    transport.SetRecoveryHandler(_ => { Interlocked.Increment(ref recoveries); return Task.CompletedTask; });
    var processor = client.LastSessionProcessor!;
    var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    processor.Stopped += () => stopped.TrySetResult();
    var adminCallsBefore = admin.ManagementOpCount;

    await processor.RaiseErrorAsync(_error(ServiceBusFailureReason.ServiceBusy, source));
    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

    await Assert.That(recoveries).IsEqualTo(0)
      .Because("re-subscribing cannot help a throttled namespace and only adds load to it");
    await Assert.That(admin.ManagementOpCount).IsEqualTo(adminCallsBefore)
      .Because("a management call counts against the same namespace throttle");
    await Assert.That(processor.StopProcessingAsyncCallCount).IsEqualTo(1)
      .Because("the throttle pause stops accepting until the namespace has had time to recover");
  }

  [Test]
  public async Task ServiceBusyOnANonSessionProcessor_InvokesNoRecovery_AndMakesNoAdminCallsAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions(), cancellationToken);
    var recoveries = 0;
    transport.SetRecoveryHandler(_ => { Interlocked.Increment(ref recoveries); return Task.CompletedTask; });
    var adminCallsBefore = admin.ManagementOpCount;

    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.ServiceBusy));

    await Assert.That(recoveries).IsEqualTo(0);
    await Assert.That(admin.ManagementOpCount).IsEqualTo(adminCallsBefore);
  }

  [Test]
  [Arguments(ServiceBusFailureReason.ServiceCommunicationProblem)]
  [Arguments(ServiceBusFailureReason.ServiceTimeout)]
  public async Task ConnectionLevelErrors_StillInvokeRecoveryAsync(ServiceBusFailureReason reason, CancellationToken cancellationToken) {
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, new RecordingProvisioningAdminClient(), sessions: false);
    await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, _destination(), new TransportBatchOptions(), cancellationToken);
    var recoveries = 0;
    transport.SetRecoveryHandler(_ => { Interlocked.Increment(ref recoveries); return Task.CompletedTask; });

    await client.LastProcessor!.RaiseErrorAsync(_error(reason));

    await Assert.That(recoveries).IsEqualTo(1);
  }

  [Test]
  public async Task ServiceBusy_IsCountedPerTopicAndSubscriptionAsync(CancellationToken cancellationToken) {
    const string topic = "throttle-counted";
    await using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = provider.GetRequiredService<IMeterFactory>();
    var metrics = new AsbAcceptorMetrics(new WhizbangMetrics(factory));
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, new RecordingProvisioningAdminClient(), sessions: false, metrics);
    await transport.SubscribeBatchAsync(
      (_, _) => Task.CompletedTask, _destination(topic), new TransportBatchOptions(), cancellationToken);
    long throttled = 0;
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == "whizbang.transport.asb.receive_throttled") {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "topic" && Equals(tag.Value, topic)) {
          Interlocked.Add(ref throttled, value);
        }
      }
    });
    listener.Start();

    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.ServiceBusy));
    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.ServiceBusy));
    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.ServiceCommunicationProblem));
    // The counter is observable: one collection reports its running total per series.
    listener.RecordObservableInstruments();

    await Assert.That(Interlocked.Read(ref throttled)).IsEqualTo(2)
      .Because("each throttled receive is counted, and a connection error is not throttling");
  }

  // ========================================
  // Provisioning is not repeated for an entity this transport already provisioned
  // ========================================

  [Test]
  public async Task Resubscribe_AfterASuccessfulProvisioning_MakesNoAdminCallsAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var destination = _destination(metadata: ("RoutingPatterns", """["orders.#"]"""));

    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);
    var adminCallsAfterFirst = admin.ManagementOpCount;
    await Assert.That(adminCallsAfterFirst).IsGreaterThan(0).Because("precondition: the first subscribe provisions");
    first.Dispose();

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.ManagementOpCount).IsEqualTo(adminCallsAfterFirst)
      .Because("the topic, subscription and rules this transport provisioned are not checked again on a re-subscribe");
  }

  [Test]
  public async Task Resubscribe_AfterTheEntityWasReportedMissing_ProvisionsItAgainAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var destination = _destination();
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);
    var (topic, subscription, _, _) = admin.CreatedSubscriptions.Single();

    // Deleted out of band: the processor reports the entity missing.
    admin.ExistingSubscriptions.Remove((topic, subscription));
    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.MessagingEntityNotFound));
    first.Dispose();

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedSubscriptions.Count(c => c.Topic == topic && c.Subscription == subscription)).IsEqualTo(2)
      .Because("an entity reported missing is provisioned again, so a deleted subscription is recreated");
  }

  [Test]
  public async Task Resubscribe_AfterAnEntityWasReportedMissing_ProvisionsOnlyThatEntityAgainAsync(CancellationToken cancellationToken) {
    // #3122: the missing entity is matched by topic AND subscription. A subscription on the same topic and the same
    // subscriber on another topic stay remembered, so re-subscribing them makes no admin calls.
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var sameTopic = _destination(subscriber: "BillingService");
    var otherTopic = _destination(topic: "throttle-invoices");
    var missing = _destination();
    (await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, sameTopic, new TransportBatchOptions(), cancellationToken)).Dispose();
    (await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, otherTopic, new TransportBatchOptions(), cancellationToken)).Dispose();
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, missing, new TransportBatchOptions(), cancellationToken);
    var (topic, subscription, _, _) = admin.CreatedSubscriptions[^1];
    await Assert.That(admin.CreatedSubscriptions).Count().IsEqualTo(3).Because("precondition: each of the three is provisioned once");

    admin.ExistingSubscriptions.Remove((topic, subscription));
    await client.LastProcessor!.RaiseErrorAsync(_error(ServiceBusFailureReason.MessagingEntityNotFound));
    first.Dispose();
    var callsBeforeTheOthers = admin.ManagementOpCount;
    (await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, sameTopic, new TransportBatchOptions(), cancellationToken)).Dispose();
    (await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, otherTopic, new TransportBatchOptions(), cancellationToken)).Dispose();

    await Assert.That(admin.ManagementOpCount).IsEqualTo(callsBeforeTheOthers)
      .Because("only the entity reported missing is forgotten: the others are still known to be provisioned");

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, missing, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedSubscriptions.Count(c => c.Topic == topic && c.Subscription == subscription)).IsEqualTo(2)
      .Because("the entity reported missing is provisioned again on its next subscribe");
    await Assert.That(admin.CreatedSubscriptions).Count().IsEqualTo(4);
  }

  [Test]
  public async Task Resubscribe_AfterARuleConvergenceFailed_ConvergesAgainAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient { CreateRuleException = new InvalidOperationException("throttled") };
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var destination = _destination(metadata: ("RoutingPatterns", """["orders.#"]"""));
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);
    first.Dispose();
    admin.CreateRuleException = null;

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedRules).Count().IsEqualTo(1)
      .Because("a convergence that failed and was logged is not remembered as done, so the next subscribe tries again");
  }

  [Test]
  public async Task Resubscribe_AfterAnExclusionRuleFailed_ConvergesAgainAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient { CreateRuleException = new InvalidOperationException("throttled") };
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var destination = _destination(metadata: (TransportSubscriptionBuilder.ExcludedEventSubjectsMetadataKey, """["orders.pinged"]"""));
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);
    first.Dispose();
    admin.CreateRuleException = null;

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedRules.Count(r => r.Options.Name == ServiceBusEntityProvisioning.EXCLUDED_EVENT_TYPES_RULE_NAME))
      .IsEqualTo(1);
  }

  [Test]
  public async Task Resubscribe_AfterACorrelationFilterFailed_AppliesItAgainAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient { CreateRuleException = new InvalidOperationException("throttled") };
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var destination = _destination(metadata: ("DestinationFilter", "\"orders-service\""));
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);
    first.Dispose();
    admin.CreateRuleException = null;

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask, destination, new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedRules.Count(r => r.Options.Name == "DestinationFilter")).IsEqualTo(1);
  }

  [Test]
  public async Task Subscribe_SameEntityWithDifferentFilters_ProvisionsEachAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask,
      _destination(metadata: ("RoutingPatterns", """["orders.#"]""")), new TransportBatchOptions(), cancellationToken);
    first.Dispose();

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask,
      _destination(metadata: ("RoutingPatterns", """["billing.#"]""")), new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.CreatedRules).Count().IsEqualTo(2)
      .Because("a change of filter is converged, not skipped as already provisioned");
  }

  [Test]
  public async Task Subscribe_SameEntityWithADifferentBrokerFilteringMode_ConvergesAgainAsync(CancellationToken cancellationToken) {
    var admin = new RecordingProvisioningAdminClient();
    var client = new RaisableServiceBusClient();
    await using var transport = _transport(client, admin, sessions: false);
    var first = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask,
      _destination(metadata: (TransportSubscriptionBuilder.BrokerFilteringModeMetadataKey, "\"Exclude\"")),
      new TransportBatchOptions(), cancellationToken);
    first.Dispose();
    var adminCallsBefore = admin.ManagementOpCount;

    using var second = await transport.SubscribeBatchAsync((_, _) => Task.CompletedTask,
      _destination(metadata: (TransportSubscriptionBuilder.BrokerFilteringModeMetadataKey, "\"ReceiveEverything\"")),
      new TransportBatchOptions(), cancellationToken);

    await Assert.That(admin.ManagementOpCount).IsGreaterThan(adminCallsBefore)
      .Because("the broker filtering mode is part of what a subscription converges on (#2835), so a change of mode is not skipped as already provisioned");
  }

  // ========================================
  // Helpers
  // ========================================

  private static AzureServiceBusTransport _transport(
      RaisableServiceBusClient client,
      RecordingProvisioningAdminClient admin,
      bool sessions,
      AsbAcceptorMetrics? metrics = null) =>
    new(
      client,
      AsbTransportTestData.CombinedOptions,
      new AzureServiceBusOptions {
        AutoProvisionInfrastructure = true,
        EnableSessions = sessions,
        EnableAdaptiveAcceptors = false,
        EnableReceiveLivenessWatchdog = false,
      },
      new RecordingTransportLogger(),
      admin,
      timeProvider: new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)),
      acceptorMetrics: metrics);

  private static TransportDestination _destination(
      string topic = TOPIC, (string Key, string Json)? metadata = null, string subscriber = "OrderService") {
    var values = new Dictionary<string, JsonElement> { ["SubscriberName"] = _json($"\"{subscriber}\"") };
    if (metadata is { } entry) {
      values[entry.Key] = _json(entry.Json);
    }
    return new TransportDestination(topic, "#", values);
  }

  private static ProcessErrorEventArgs _error(ServiceBusFailureReason reason, ServiceBusErrorSource source = ServiceBusErrorSource.Receive) =>
    new(new ServiceBusException("namespace error", reason), source, "unit-test.servicebus.windows.net", TOPIC, CancellationToken.None);

  private static JsonElement _json(string raw) {
    using var doc = JsonDocument.Parse(raw);
    return doc.RootElement.Clone();
  }
}
