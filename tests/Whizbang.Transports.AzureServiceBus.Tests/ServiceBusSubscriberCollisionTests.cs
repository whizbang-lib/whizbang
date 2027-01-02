// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Contracts;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// #3539: a subscription name is not one to one with its subscriber, so two subscribers on one topic can resolve to one
/// subscription and each receive only part of its messages. Naming version 1 is kept (no subscription is renamed);
/// the provisioner records the subscriber on the subscription and reports a second one.
/// </summary>
/// <docs>messaging/transports/azure-service-bus#two-subscribers-one-subscription-name</docs>
public class ServiceBusSubscriberCollisionTests {
  private const string TOPIC = "inbox.myapp.orders.commands";

  // Two services whose names agree over the first 50 characters of "{subscriber}-{topic}".
  private const string FIRST = "a-service-with-a-name-long-enough-to-pass-the-limit-east";
  private const string SECOND = "a-service-with-a-name-long-enough-to-pass-the-limit-west";

  private static TopologyManifest _manifest(string serviceName) => TopologyManifestBuilder.Build(
    new SharedTopicOutboxStrategy(),
    new NamespaceInboxStrategy(),
    new InboxSubscriptionContext(
      serviceName,
      new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "myapp.orders.commands" },
      [new HandledMessageInfo("MyApp.Orders.Commands.CreateOrder", "myapp.orders.commands", MessageKind.Command)]),
    []);

  private static ServiceBusInfrastructureProvisioner _provisioner(
      RecordingProvisioningAdminClient adminClient, TopologyDriftState? driftState, ILogger<ServiceBusInfrastructureProvisioner>? logger = null) =>
    new(adminClient, logger ?? NullLogger<ServiceBusInfrastructureProvisioner>.Instance, null, driftState);

  [Test]
  public async Task TheTwoNames_GiveOneSubscriptionName_UnderNamingVersion1Async() {
    var first = TransportNames.AzureServiceBusSubscription(FIRST, TOPIC);

    await Assert.That(TransportNames.AzureServiceBusSubscription(SECOND, TOPIC)).IsEqualTo(first)
      .Because("precondition: this is the collision of #3539, which naming version 1 keeps so no subscription is renamed");
    await Assert.That(first.Length).IsEqualTo(TransportNames.AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH);
  }

  [Test]
  public async Task Provisioning_RecordsTheSubscriberOnItsSubscriptionAsync() {
    var adminClient = new RecordingProvisioningAdminClient();
    var drift = new TopologyDriftState();

    await _provisioner(adminClient, drift).ProvisionManifestAsync(_manifest(FIRST));

    var name = TransportNames.AzureServiceBusSubscription(FIRST, TOPIC);
    await Assert.That(adminClient.SubscriptionMetadata[(TOPIC, name)]).IsEqualTo("whizbang-subscriber:" + FIRST);
    await Assert.That(drift.HasDrift).IsFalse();
  }

  [Test]
  public async Task ASecondSubscriber_OnTheSameSubscriptionName_IsReported_AndStartUpContinuesAsync() {
    var adminClient = new RecordingProvisioningAdminClient();
    var drift = new TopologyDriftState();
    var logger = new RecordingLogger<ServiceBusInfrastructureProvisioner>();
    await _provisioner(adminClient, new TopologyDriftState()).ProvisionManifestAsync(_manifest(FIRST));

    await _provisioner(adminClient, drift, logger).ProvisionManifestAsync(_manifest(SECOND));

    var name = TransportNames.AzureServiceBusSubscription(SECOND, TOPIC);
    var finding = drift.Findings.Single(f => f.Entity == TOPIC);
    await Assert.That(finding.ObservedSubscription).IsEqualTo(name);
    await Assert.That(finding.Detail).Contains(FIRST).And.Contains(SECOND);
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Error && e.Message.Contains(FIRST, StringComparison.Ordinal))).IsGreaterThan(0);
    await Assert.That(adminClient.SubscriptionMetadata[(TOPIC, name)]).IsEqualTo("whizbang-subscriber:" + FIRST)
      .Because("the subscription keeps the subscriber it was first recorded for; the report names both");
  }

  [Test]
  public async Task TheSameSubscriber_StartingAgain_IsNotReported_AndWritesNothingAsync() {
    var adminClient = new RecordingProvisioningAdminClient();
    var drift = new TopologyDriftState();
    await _provisioner(adminClient, drift).ProvisionManifestAsync(_manifest(FIRST));
    var writes = adminClient.SubscriptionMetadataWriteCount;

    // Another instance of the same service (a new provisioner has no memory of the first).
    await _provisioner(adminClient, drift).ProvisionManifestAsync(_manifest(FIRST));

    await Assert.That(drift.HasDrift).IsFalse();
    await Assert.That(writes).IsGreaterThan(0).Because("precondition: the first start recorded the subscriber");
    await Assert.That(adminClient.SubscriptionMetadataWriteCount).IsEqualTo(writes);
  }

  /// <summary>
  /// The mixed-version case: instances of a release that records nothing created the subscription, and instances of
  /// this release start beside them. The subscription keeps its name, so both read the same one; the new instance
  /// records the subscriber and reports nothing.
  /// </summary>
  [Test]
  public async Task ASubscriptionAnEarlierReleaseCreated_KeepsItsName_AndIsRecordedForTheServiceAsync() {
    var name = TransportNames.AzureServiceBusSubscription(FIRST, TOPIC);
    var adminClient = new RecordingProvisioningAdminClient {
      ExistingTopics = { TOPIC },
      ExistingSubscriptions = { (TOPIC, name) },
    };
    var drift = new TopologyDriftState();

    await _provisioner(adminClient, drift).ProvisionManifestAsync(_manifest(FIRST));

    await Assert.That(adminClient.CreatedSubscriptions.Select(s => (s.Topic, s.Subscription))).DoesNotContain((TOPIC, name))
      .Because("the earlier release's instances and this one read the same subscription: nothing is renamed or created beside it");
    await Assert.That(adminClient.SubscriptionMetadata[(TOPIC, name)]).IsEqualTo("whizbang-subscriber:" + FIRST);
    await Assert.That(drift.HasDrift).IsFalse();
  }

  [Test]
  public async Task MetadataSomeoneElseWrote_IsLeftAsItIs_AndNothingIsReportedAsync() {
    var name = TransportNames.AzureServiceBusSubscription(FIRST, TOPIC);
    var adminClient = new RecordingProvisioningAdminClient {
      ExistingTopics = { TOPIC },
      ExistingSubscriptions = { (TOPIC, name) },
      SubscriptionMetadata = { [(TOPIC, name)] = "owned by the platform team" },
    };
    var drift = new TopologyDriftState();

    await _provisioner(adminClient, drift).ProvisionManifestAsync(_manifest(FIRST));

    await Assert.That(adminClient.SubscriptionMetadata[(TOPIC, name)]).IsEqualTo("owned by the platform team");
    await Assert.That(drift.HasDrift).IsFalse();
  }

  [Test]
  public async Task ASecondSubscriber_WithNoDriftState_IsStillLoggedAsync() {
    var adminClient = new RecordingProvisioningAdminClient();
    var logger = new RecordingLogger<ServiceBusInfrastructureProvisioner>();
    await _provisioner(adminClient, null).ProvisionManifestAsync(_manifest(FIRST));

    await _provisioner(adminClient, null, logger).ProvisionManifestAsync(_manifest(SECOND));

    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Error)).IsGreaterThan(0);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ACheckThatCannotReadOrWrite_IsSkipped_AndProvisioningCompletesAsync(bool readFails) {
    var failure = new RequestFailedException(429, "throttled");
    var adminClient = new RecordingProvisioningAdminClient {
      GetSubscriptionException = readFails ? failure : null,
      WriteSubscriptionMetadataException = readFails ? null : new NotSupportedException("no metadata"),
    };
    var drift = new TopologyDriftState();
    var logger = new RecordingLogger<ServiceBusInfrastructureProvisioner>();

    await _provisioner(adminClient, drift, logger).ProvisionManifestAsync(_manifest(FIRST));

    await Assert.That(adminClient.CreatedSubscriptions.Count).IsGreaterThan(0);
    await Assert.That(drift.HasDrift).IsFalse();
    await Assert.That(adminClient.SubscriptionMetadata).IsEmpty();
    await Assert.That(logger.Entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains("subscriber check", StringComparison.OrdinalIgnoreCase))).IsGreaterThan(0)
      .Because("a skipped check says what it skipped");
  }

  [Test]
  public async Task AFailureThatIsNotTheManagementPlanes_IsNotSwallowedAsync() {
    var adminClient = new RecordingProvisioningAdminClient {
      GetSubscriptionException = new InvalidOperationException("a defect, not a refused call"),
    };

    await Assert.That(() => _provisioner(adminClient, new TopologyDriftState()).ProvisionManifestAsync(_manifest(FIRST)))
      .Throws<InvalidOperationException>();
  }

  private sealed class RecordingLogger<T> : ILogger<T> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }
}
