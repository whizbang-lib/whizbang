// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.AppHost;
using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using Whizbang.Transports.AzureServiceBus;

namespace ECommerce.IntegrationTests;

/// <summary>
/// The topology the AppHost declares its brokers from (<see cref="FleetTopology"/>) is the one the services use:
/// events on the topic of the contracts' event namespace, commands on the inbox of the contracts' command namespace,
/// and no topic that nothing publishes to. The Azure Service Bus emulator has only what is declared, so a stale
/// name there means a service that cannot publish or subscribe.
/// </summary>
public class FleetTopologyTests {
  private static readonly string _eventsTopic = typeof(OrderCreatedEvent).Namespace!.ToLowerInvariant();
  private static readonly string _commandsTopic = "inbox." + typeof(CreateOrderCommand).Namespace!.ToLowerInvariant();

  [Test]
  public async Task EveryConsumingService_SubscribesToTheTopicTheContractsEventsArePublishedToAsync() {
    string[] consumers = [
      "ECommerce.InventoryWorker", "ECommerce.PaymentWorker", "ECommerce.ShippingWorker",
      "ECommerce.NotificationWorker", "ECommerce.BFF.API",
    ];

    var missing = consumers.Where(name => !_topicsOf(name).Contains(_eventsTopic)).ToList();

    await Assert.That(missing).IsEmpty()
      .Because($"events are published to the topic of their namespace, {_eventsTopic}");
  }

  [Test]
  public async Task EveryCommandHandlingService_SubscribesToTheInboxOfTheContractsCommandsAsync() {
    string[] handlers = [
      "ECommerce.InventoryWorker", "ECommerce.PaymentWorker", "ECommerce.ShippingWorker", "ECommerce.NotificationWorker",
    ];

    var missing = handlers.Where(name => !_topicsOf(name).Contains(_commandsTopic)).ToList();

    await Assert.That(missing).IsEmpty()
      .Because($"commands are sent to the inbox of their namespace, {_commandsTopic}");
    await Assert.That(_topicsOf("ECommerce.BFF.API")).DoesNotContain(_commandsTopic)
      .Because("the BFF handles no command");
  }

  [Test]
  public async Task NoTopic_IsANameNothingPublishesToAsync() {
    var stale = FleetTopology.Topics.Select(static topic => topic.Name)
      .Intersect(["orders", "products", "payments", "shipping"])
      .ToList();

    await Assert.That(stale).IsEmpty()
      .Because("those were the topics of an earlier routing: no service publishes to them");
  }

  [Test]
  public async Task TheSixServices_AreAllInTheTableAsync() {
    await Assert.That(FleetTopology.Services.Select(static service => service.Name)).IsEquivalentTo([
      "ECommerce.OrderService.API", "ECommerce.InventoryWorker", "ECommerce.PaymentWorker",
      "ECommerce.ShippingWorker", "ECommerce.NotificationWorker", "ECommerce.BFF.API",
    ]);
  }

  [Test]
  public async Task ServiceBusSubscriptionNames_AreDistinctOnEachTopicAsync() {
    var clashes = new List<string>();
    foreach (var topic in FleetTopology.Topics) {
      var names = FleetTopology.SubscribersOf(topic)
        .Select(service => ServiceBusSubscriptionNameHelper.GenerateSubscriptionName(service.Name, topic.Name))
        .ToList();
      if (names.Distinct().Count() != names.Count) {
        clashes.Add($"{topic.Name}: {string.Join(", ", names)}");
      }
    }

    await Assert.That(clashes).IsEmpty()
      .Because("a subscription name is cut at the broker's 50 characters: two services must not end up with the same one");
  }

  [Test]
  public async Task AspireResourceNames_AreValidAndDistinctAsync() {
    List<string> names = [
      .. FleetTopology.Topics.Select(FleetTopology.ResourceNameOf),
      .. FleetTopology.Topics.SelectMany(static topic =>
        FleetTopology.SubscribersOf(topic).Select(service => FleetTopology.ResourceNameOf(service, topic))),
    ];

    await Assert.That(names.Count).IsGreaterThan(FleetTopology.Services.Count)
      .Because("the checks below must have names to look at");
    await Assert.That(names.Distinct().Count()).IsEqualTo(names.Count);
    await Assert.That(names.Where(static name => !_isResourceName(name))).IsEmpty()
      .Because("an Aspire resource name is at most 64 letters, digits and single hyphens, starting with a letter");
  }

  private static List<string> _topicsOf(string serviceName) =>
    [.. FleetTopology.Services.Single(service => service.Name == serviceName).Subscriptions.Select(static topic => topic.Name)];

  private static bool _isResourceName(string name) =>
    name.Length is > 0 and <= 64
    && char.IsAsciiLetter(name[0])
    && name[^1] != '-'
    && !name.Contains("--", StringComparison.Ordinal)
    && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
