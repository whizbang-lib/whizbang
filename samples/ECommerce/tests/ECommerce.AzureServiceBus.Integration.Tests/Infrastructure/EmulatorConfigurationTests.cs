// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using ECommerce.Integration.Tests.Fixtures;
using Whizbang.Transports.AzureServiceBus;

namespace ECommerce.Integration.Tests.Infrastructure;

/// <summary>
/// The Service Bus emulator runs only the entities its configuration declares, and a host subscribed to one it lacks
/// spins its receive loop on "entity not found" for the whole run (#3118). Every subscription the fixture's hosts open
/// must therefore be declared in Config-Named.json.
/// </summary>
public class EmulatorConfigurationTests {
  [Test]
  public async Task EmulatorConfig_DeclaresEverySubscriptionTheHostsOpenAsync() {
    var declared = _declaredSubscriptions(Path.Combine(AppContext.BaseDirectory, "Config-Named.json"));

    var missing = ServiceBusIntegrationFixture.SubscribedDestinations
      .Select(d => $"{d.Address}/{_subscriptionNameOf(d)}")
      .Where(entity => !declared.Contains(entity))
      .ToList();

    await Assert.That(missing).IsEmpty()
      .Because("the emulator creates no entity on demand; declare each of these in Config-Named.json");
  }

  [Test]
  public async Task EmulatorConfig_TheControlTopicsAreAmongTheSubscriptionsCheckedAsync() {
    // The guard above means something only if the hosts' control-plane subscriptions are on its list.
    var topics = ServiceBusIntegrationFixture.SubscribedDestinations.Select(d => d.Address).ToHashSet(StringComparer.Ordinal);

    await Assert.That(topics).Contains(Whizbang.Core.OperatingMode.Fleet.OperatingModeControlTopic.NAME);
    await Assert.That(topics).Contains(Whizbang.Core.Addressing.AddressedDeliveryControlTopic.NAME);
  }

  // The name the transport derives: from SubscriberName metadata when present, else the routing key.
  private static string _subscriptionNameOf(Whizbang.Core.Transports.TransportDestination destination) =>
    destination.Metadata?.TryGetValue("SubscriberName", out var subscriber) == true && subscriber.ValueKind == JsonValueKind.String
      ? ServiceBusSubscriptionNameHelper.GenerateSubscriptionName(subscriber.GetString()!, destination.Address)
      : destination.RoutingKey!;

  private static HashSet<string> _declaredSubscriptions(string path) {
    using var config = JsonDocument.Parse(File.ReadAllText(path));
    var declared = new HashSet<string>(StringComparer.Ordinal);
    foreach (var space in config.RootElement.GetProperty("UserConfig").GetProperty("Namespaces").EnumerateArray()) {
      foreach (var topic in space.GetProperty("Topics").EnumerateArray()) {
        var topicName = topic.GetProperty("Name").GetString();
        foreach (var subscription in topic.GetProperty("Subscriptions").EnumerateArray()) {
          declared.Add($"{topicName}/{subscription.GetProperty("Name").GetString()}");
        }
      }
    }
    return declared;
  }
}
