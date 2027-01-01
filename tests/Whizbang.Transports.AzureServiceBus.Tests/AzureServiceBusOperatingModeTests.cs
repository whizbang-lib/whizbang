// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Transports;
using Whizbang.Transports.AzureServiceBus.OperatingMode;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// #2712 on Azure Service Bus: the broker marker (one Whizbang-owned topic per service whose metadata names the
/// binding), the namespace a connection string names, and the protected-namespace refusal before any client exists.
/// </summary>
public class AzureServiceBusOperatingModeTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly Guid _other = Guid.Parse("22222222-2222-4222-8222-222222222222");

  private static (AzureServiceBusBindingMarker Marker, MarkerAdminClient Admin) _marker(string service = "Orders Service") {
    var admin = new MarkerAdminClient();
    return (new AzureServiceBusBindingMarker(() => admin, "Bus.Example.servicebus.windows.net", service), admin);
  }

  [Test]
  public async Task Marker_IsOneTopicPerService_NamedForItAsync() {
    var (marker, _) = _marker("Orders Service/v2");

    await Assert.That(marker.TopicName).IsEqualTo("whizbang-environment.orders-service-v2");
    await Assert.That(marker.BrokerNamespace).IsEqualTo("bus.example.servicebus.windows.net");
  }

  [Test]
  public async Task Fence_UnboundDatabase_BindsTheDatabaseAndTheBroker_OnServiceBusAsync() {
    var (marker, admin) = _marker();

    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: false, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Absent);
    await Assert.That(admin.Metadata).IsEmpty();
    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(admin.Metadata[marker.TopicName]).IsEqualTo(AzureServiceBusBindingMarker.METADATA_PREFIX + _bound);
    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(await marker.CheckAsync(_other, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task Marker_AClaimRaceLostToAnotherBinding_IsForeignAsync() {
    var (marker, admin) = _marker();
    admin.ClaimRace = AzureServiceBusBindingMarker.METADATA_PREFIX + _other;

    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  [Arguments("not a marker")]
  [Arguments("whizbang-binding:not-a-guid")]
  public async Task Marker_MetadataThatIsNotAMarker_IsForeign_FailingClosedAsync(string metadata) {
    var (marker, admin) = _marker();
    admin.Metadata[marker.TopicName] = metadata;

    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task Marker_WithoutAnAdminClient_OrRights_IsUnverifiableAsync() {
    var withoutAdmin = new AzureServiceBusBindingMarker(() => null, "bus.example", "svc");
    await Assert.That(await withoutAdmin.CheckAsync(_bound, true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Unverifiable);
    await Assert.That(async () => await withoutAdmin.WriteAsync(_bound, CancellationToken.None)).Throws<InvalidOperationException>();

    foreach (var failure in new Exception[] {
        new NotSupportedException(), new UnauthorizedAccessException(),
        new ServiceBusException("down", ServiceBusFailureReason.ServiceCommunicationProblem) }) {
      var (marker, admin) = _marker();
      admin.Throw = failure;
      await Assert.That(await marker.CheckAsync(_bound, true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Unverifiable);
    }

    var (other, otherAdmin) = _marker();
    otherAdmin.Throw = new ServiceBusException("gone", ServiceBusFailureReason.MessagingEntityNotFound);
    await Assert.That(async () => await other.CheckAsync(_bound, true, CancellationToken.None)).Throws<ServiceBusException>();

    // Any other failure is not a missing right or a broken link: it propagates rather than reading as unverifiable.
    var (failing, failingAdmin) = _marker();
    failingAdmin.Throw = new InvalidOperationException("the admin client is disposed");
    await Assert.That(async () => await failing.CheckAsync(_bound, true, CancellationToken.None)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task RebindEnvironment_GeneratesANewBindingId_TheMarkerIsRewrittenAsync() {
    var (marker, admin) = _marker();
    admin.Metadata[marker.TopicName] = AzureServiceBusBindingMarker.METADATA_PREFIX + _bound;

    await marker.WriteAsync(_other, CancellationToken.None);

    await Assert.That(await marker.CheckAsync(_other, false, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(await marker.CheckAsync(_bound, false, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task Marker_RequiresItsArgumentsAsync() {
    await Assert.That(() => new AzureServiceBusBindingMarker(null!, "ns", "svc")).Throws<ArgumentNullException>();
    await Assert.That(() => new AzureServiceBusBindingMarker(() => null, " ", "svc")).Throws<ArgumentException>();
    await Assert.That(() => new AzureServiceBusBindingMarker(() => null, "ns", "")).Throws<ArgumentException>();
  }

  [Test]
  public async Task NamespaceOf_ReadsTheFullyQualifiedNamespaceAsync() {
    await Assert.That(ServiceCollectionExtensions.NamespaceOf(
      "Endpoint=sb://Prod-Bus.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=a2V5")).IsEqualTo("prod-bus.servicebus.windows.net");
    await Assert.That(ServiceCollectionExtensions.NamespaceOf("not a connection string")).IsNull();
    // A connection string without an endpoint names no namespace.
    await Assert.That(ServiceCollectionExtensions.NamespaceOf("SharedAccessKeyName=k;SharedAccessKey=a2V5")).IsNull();
  }

  [Test]
  public async Task RegisteredMarker_IsNamedForTheService_AndChecksThroughTheContainersAdminClientAsync() {
    var admin = new MarkerAdminClient();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IServiceBusAdminClient>(admin);
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(new Whizbang.Core.Observability.ServiceInstanceProvider(
      new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:ServiceName"] = "Orders" }).Build()));
    services.AddAzureServiceBusTransport("Endpoint=sb://Orders-Bus.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=a2V5");
    await using var provider = services.BuildServiceProvider();

    var marker = (AzureServiceBusBindingMarker)provider.GetRequiredService<IEnvironmentBrokerMarker>();

    await Assert.That(marker.TopicName).IsEqualTo("whizbang-environment.orders");
    await Assert.That(marker.BrokerNamespace).IsEqualTo("orders-bus.servicebus.windows.net");
    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(admin.Metadata[marker.TopicName]).IsEqualTo(AzureServiceBusBindingMarker.METADATA_PREFIX + _bound);
  }

  [Test]
  public async Task RegisteredMarker_ForAConnectionStringWithoutANamespace_IsUnknownAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddAzureServiceBusTransport("SharedAccessKeyName=k;SharedAccessKey=a2V5");
    await using var provider = services.BuildServiceProvider();

    var marker = provider.GetRequiredService<IEnvironmentBrokerMarker>();

    await Assert.That(marker.BrokerNamespace).IsEqualTo("unknown");
    await Assert.That(((AzureServiceBusBindingMarker)marker).TopicName).IsEqualTo("whizbang-environment.service");
  }

  [Test]
  public async Task ProtectedNamespace_OwnerConnectsInAnyMode_OtherEnvironmentsAndRestoredCopiesNeverConnectAsync() {
    // The transport registration refuses before it creates a client: resolving the transport throws, nothing connected.
    const string connectionString = "Endpoint=sb://production-bus.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=a2V5";
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:EnvironmentId"] = "staging",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Namespace"] = "production-bus.servicebus.windows.net",
      ["Whizbang:EnvironmentFence:ProtectedNamespaces:0:Owner"] = "production",
    }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddLogging();
    services.AddAzureServiceBusTransport(connectionString);
    await using var provider = services.BuildServiceProvider();

    var refused = await Assert.That(() => provider.GetRequiredService<ServiceBusClient>()).Throws<ProtectedNamespaceException>();
    await Assert.That(() => provider.GetRequiredService<ITransport>()).Throws<ProtectedNamespaceException>();

    await Assert.That(refused!.Message).Contains("WHIZ706");
    await Assert.That(provider.GetRequiredService<IEnvironmentBrokerMarker>().BrokerNamespace).IsEqualTo("production-bus.servicebus.windows.net");
  }
}

internal sealed class MarkerAdminClient : IServiceBusAdminClient {
  public Dictionary<string, string> Metadata { get; } = new(StringComparer.Ordinal);
  public Exception? Throw { get; set; }
  public string? ClaimRace { get; set; }

  public Task<string?> GetTopicUserMetadataAsync(string topicName, CancellationToken cancellationToken = default) {
    if (Throw is { } failure) {
      throw failure;
    }
    return Task.FromResult(Metadata.TryGetValue(topicName, out var metadata) ? metadata : null);
  }

  public Task WriteTopicUserMetadataAsync(string topicName, string userMetadata, CancellationToken cancellationToken = default) {
    Metadata[topicName] = ClaimRace ?? userMetadata;
    return Task.CompletedTask;
  }

  public Task<NamespaceProperties> GetNamespacePropertiesAsync(CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task<bool> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task CreateTopicAsync(string topicName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task<bool> SubscriptionExistsAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task CreateSubscriptionAsync(
      string topicName, string subscriptionName, int maxDeliveryCount, TimeSpan lockDuration,
      CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task CreateSubscriptionAsync(
      string topicName, string subscriptionName, bool requiresSession, int maxDeliveryCount,
      TimeSpan lockDuration, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task UpdateSubscriptionLockDurationAsync(
      string topicName, string subscriptionName, TimeSpan lockDuration,
      CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task<SubscriptionProperties> GetSubscriptionAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task DeleteSubscriptionAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task<long> GetSubscriptionActiveMessageCountAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public IAsyncEnumerable<RuleProperties> GetRulesAsync(
      string topicName, string subscriptionName, CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task DeleteRuleAsync(
      string topicName, string subscriptionName, string ruleName,
      CancellationToken cancellationToken = default)
      => throw new NotImplementedException();

  public Task CreateRuleAsync(
      string topicName, string subscriptionName, CreateRuleOptions options,
      CancellationToken cancellationToken = default)
      => throw new NotImplementedException();
}

