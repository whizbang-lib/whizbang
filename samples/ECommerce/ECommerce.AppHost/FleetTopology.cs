// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace ECommerce.AppHost;

/// <summary>
/// The messaging topology of the six services: every topic a service publishes to or subscribes to, and which
/// service subscribes to which. The AppHost declares its brokers from this one table, so the Azure Service Bus
/// emulator (which cannot create an entity on demand) starts with exactly the entities the services use, and the
/// RabbitMQ declarations describe the same thing.
/// </summary>
/// <remarks>
/// The names are the ones Whizbang's routing derives, not names chosen here: events are published to the topic of
/// their namespace, commands to <c>inbox.</c> plus their namespace, and each subscribing service has one
/// subscription per topic, named after the service. A test compares the table with the contracts' namespaces.
/// </remarks>
public static class FleetTopology {
  /// <summary>Where every service publishes its events: the topic of the contracts' event namespace.</summary>
  public static FleetTopic Events { get; } = new("events", "ecommerce.contracts.events");

  /// <summary>Where commands are sent: the inbox of the contracts' command namespace, shared by the services that handle one.</summary>
  public static FleetTopic Commands { get; } = new("commands", "inbox.ecommerce.contracts.commands");

  /// <summary>The inbox every consuming service subscribes to for Whizbang's own broadcast commands.</summary>
  public static FleetTopic BroadcastInbox { get; } = new("broadcast", "inbox.whizbang");

  /// <summary>The legacy catch-all inbox, kept by the notification worker only (KeepSharedInbox, the mid-migration shape).</summary>
  public static FleetTopic SharedInbox { get; } = new("shared-inbox", "inbox");

  /// <summary>Perspective coordination between the instances of a service.</summary>
  public static FleetTopic Perspectives { get; } = new("perspectives", "whizbang.core.perspectives");

  /// <summary>Messages addressed to one instance or one service.</summary>
  public static FleetTopic AddressedDelivery { get; } = new("addressed", "whizbang.addressed-delivery");

  /// <summary>Operating mode changes, which every service follows.</summary>
  public static FleetTopic OperatingMode { get; } = new("mode", "whizbang.operating-mode");

  /// <summary>The services, with the topics each one subscribes to.</summary>
  public static IReadOnlyList<FleetService> Services { get; } = [
    // Registers no transport consumer: it publishes the order's event and holds only what every service holds.
    new("order", "ECommerce.OrderService.API", [AddressedDelivery, OperatingMode]),
    _consumer("inventory", "ECommerce.InventoryWorker", handlesCommands: true),
    _consumer("payment", "ECommerce.PaymentWorker", handlesCommands: true),
    _consumer("shipping", "ECommerce.ShippingWorker", handlesCommands: true),
    _consumer("notification", "ECommerce.NotificationWorker", handlesCommands: true, SharedInbox),
    // Perspectives only: it reads the events and handles no command.
    _consumer("bff", "ECommerce.BFF.API", handlesCommands: false),
  ];

  /// <summary>Topics that are published to and that no service of this fleet subscribes to: Whizbang's own events.</summary>
  public static IReadOnlyList<FleetTopic> PublishOnlyTopics { get; } = [
    new("core", "whizbang.core"),
    new("core-addressing", "whizbang.core.addressing"),
    new("core-events-system", "whizbang.core.events.system"),
    new("core-locks", "whizbang.core.locks"),
    new("core-messaging", "whizbang.core.messaging"),
    new("core-minting", "whizbang.core.minting"),
    new("core-operatingmode-fleet", "whizbang.core.operatingmode.fleet"),
    new("core-runrequests", "whizbang.core.runrequests"),
    new("core-systemevents", "whizbang.core.systemevents"),
    new("core-systemevents-security", "whizbang.core.systemevents.security"),
  ];

  /// <summary>The control inbox of one service: commands addressed to that service alone.</summary>
  public static FleetTopic ControlInboxOf(string serviceKey, string serviceName) =>
    new($"control-{serviceKey}", $"inbox.whizbang.service.{serviceName.ToLowerInvariant()}");

  // A service with a transport consumer: the events, its own control inbox, the broadcast inbox and the topics
  // every service holds; the command inbox when it handles a command.
  private static FleetService _consumer(string key, string name, bool handlesCommands, params FleetTopic[] more) => new(key, name, [
    Events,
    .. handlesCommands ? [Commands] : Array.Empty<FleetTopic>(),
    BroadcastInbox,
    ControlInboxOf(key, name),
    Perspectives,
    AddressedDelivery,
    OperatingMode,
    .. more,
  ]);

  /// <summary>Every topic of the fleet: the ones a service subscribes to, then the ones that are only published to.</summary>
  public static IReadOnlyList<FleetTopic> Topics { get; } = [
    .. Services.SelectMany(static service => service.Subscriptions).Distinct(),
    .. PublishOnlyTopics,
  ];

  /// <summary>The services subscribed to <paramref name="topic"/>.</summary>
  public static IEnumerable<FleetService> SubscribersOf(FleetTopic topic) =>
    Services.Where(service => service.Subscriptions.Contains(topic));

  /// <summary>The Aspire resource name of <paramref name="topic"/>: letters, digits and hyphens only.</summary>
  public static string ResourceNameOf(FleetTopic topic) => $"topic-{topic.Key}";

  /// <summary>The Aspire resource name of <paramref name="service"/>'s subscription to <paramref name="topic"/>.</summary>
  public static string ResourceNameOf(FleetService service, FleetTopic topic) => $"sub-{service.Key}-{topic.Key}";
}

/// <summary>A topic (an exchange on RabbitMQ).</summary>
/// <param name="Key">A short name for Aspire resource names: letters, digits and hyphens.</param>
/// <param name="Name">The topic's name at the broker.</param>
public sealed record FleetTopic(string Key, string Name);

/// <summary>A service and the topics it subscribes to.</summary>
/// <param name="Key">A short name for Aspire resource names: letters, digits and hyphens.</param>
/// <param name="Name">The service's name, which is its assembly's: subscriptions are named after it.</param>
/// <param name="Subscriptions">The topics the service subscribes to.</param>
public sealed record FleetService(string Key, string Name, IReadOnlyList<FleetTopic> Subscriptions);
