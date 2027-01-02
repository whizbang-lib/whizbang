// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Contracts.Tests;

/// <summary>
/// #3539: every transport name comes from one function in the shared contracts. These tests state naming version 1,
/// name by name: the naming the library has always used.
/// </summary>
/// <docs>fundamentals/contracts/transport-names</docs>
[Category("Contracts")]
public class TransportNamesTests {
  [Test]
  public async Task TheFixedTopics_AreTheNamesTheLibraryHasAlwaysUsedAsync() {
    string[] names = [
      TransportNames.SHARED_INBOX_TOPIC,
      TransportNames.COMMAND_INBOX_TOPIC_PREFIX,
      TransportNames.SYSTEM_BROADCAST_TOPIC,
      TransportNames.CONTROL_BROADCAST_TOPIC,
      TransportNames.SERVICE_CONTROL_TOPIC_PREFIX,
      TransportNames.OPERATING_MODE_TOPIC,
    ];
    int[] limits = [TransportNames.AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH];

    await Assert.That(string.Join(' ', names)).IsEqualTo(
      "inbox inbox. inbox.whizbang inbox.whizbang.control inbox.whizbang.service. whizbang.operating-mode");
    await Assert.That(limits[0]).IsEqualTo(50);
  }

  [Test]
  public async Task TopicEntity_IsTheAddressInLowerCaseAsync() {
    await Assert.That(TransportNames.TopicEntity("MyApp.Orders.Events")).IsEqualTo("myapp.orders.events");
    await Assert.That(() => TransportNames.TopicEntity(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EventTopic_IsTheContractNamespaceInLowerCaseAsync() {
    await Assert.That(TransportNames.EventTopic("MyApp.Orders.Events")).IsEqualTo("myapp.orders.events");
    await Assert.That(() => TransportNames.EventTopic(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task CommandInboxTopic_IsInboxDotTheNamespaceInLowerCaseAsync() {
    await Assert.That(TransportNames.CommandInboxTopic("MyApp.Orders.Commands")).IsEqualTo("inbox.myapp.orders.commands");
    await Assert.That(() => TransportNames.CommandInboxTopic("")).Throws<ArgumentException>();
  }

  [Test]
  [Arguments("Orders", "orders")]
  [Arguments("  Order.Service-1_a  ", "order.service-1_a")]
  [Arguments("Order Service/West", "order-service-west")]
  public async Task NormalizeServiceName_TrimsLowersAndReplacesWhatAnEntityNameCannotCarryAsync(string name, string expected) {
    await Assert.That(TransportNames.NormalizeServiceName(name)).IsEqualTo(expected);
    await Assert.That(TransportNames.ServiceControlTopic(name)).IsEqualTo("inbox.whizbang.service." + expected);
  }

  [Test]
  public async Task NormalizeServiceName_RefusesAnEmptyNameAsync() {
    await Assert.That(() => TransportNames.NormalizeServiceName(" ")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.ServiceControlTopic(null!)).Throws<ArgumentException>();
  }

  [Test]
  [Arguments("order-service", "app.contracts.orders", "order-service-app.contracts.orders")]
  [Arguments("Order#Service", "App/Orders\\West,East*", "order-service-app-orders-west-east")]
  [Arguments("-a--b-", "c", "a-b-c")]
  public async Task AzureServiceBusSubscription_IsSubscriberDashTopic_SanitizedAsync(string subscriber, string topic, string expected) {
    await Assert.That(TransportNames.AzureServiceBusSubscription(subscriber, topic)).IsEqualTo(expected);
  }

  [Test]
  public async Task AzureServiceBusSubscription_AtTheLimit_IsNotCut_AndOverIt_IsCutToTheLimitAsync() {
    var subscriber = new string('s', 20);
    var atLimit = TransportNames.AzureServiceBusSubscription(subscriber, new string('t', 29));
    var over = TransportNames.AzureServiceBusSubscription(subscriber, new string('t', 30));

    await Assert.That(atLimit).IsEqualTo(subscriber + "-" + new string('t', 29));
    await Assert.That(atLimit.Length).IsEqualTo(TransportNames.AZURE_SERVICE_BUS_SUBSCRIPTION_MAX_LENGTH);
    await Assert.That(over).IsEqualTo(atLimit).Because("naming version 1 cuts at the limit and adds nothing");
  }

  [Test]
  public async Task AzureServiceBusSubscription_CutAtAHyphen_DoesNotEndWithItAsync() {
    // 49 characters, then the separator at position 50, then the topic.
    var name = TransportNames.AzureServiceBusSubscription(new string('s', 49), "topic");

    await Assert.That(name).IsEqualTo(new string('s', 49));
  }

  [Test]
  public async Task AzureServiceBusSubscription_RefusesAnEmptyNameAsync() {
    await Assert.That(() => TransportNames.AzureServiceBusSubscription(" ", "topic")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.AzureServiceBusSubscription("service", null!)).Throws<ArgumentException>();
  }

  [Test]
  public async Task RabbitMqQueue_IsSubscriberDashExchange_AsGivenAsync() {
    await Assert.That(TransportNames.RabbitMqQueue(null, "OrderService", "myapp.orders.events"))
      .IsEqualTo("OrderService-myapp.orders.events");
  }

  [Test]
  public async Task RabbitMqQueue_WithADefaultQueueName_IsThatName_WhoeverSubscribesAsync() {
    await Assert.That(TransportNames.RabbitMqQueue("shared-queue", "OrderService", "myapp.orders.events")).IsEqualTo("shared-queue");
    await Assert.That(TransportNames.RabbitMqQueue("shared-queue", null, "myapp.orders.events")).IsEqualTo("shared-queue");
  }

  [Test]
  public async Task RabbitMqQueue_NeedsAnExchange_AndASubscriberWhenNoDefaultIsSetAsync() {
    await Assert.That(() => TransportNames.RabbitMqQueue("shared-queue", "service", " ")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.RabbitMqQueue(null, null, "exchange")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.RabbitMqQueue(null, " ", "exchange")).Throws<ArgumentException>();
  }

  [Test]
  public async Task RabbitMqDeadLetterNames_AreBesideTheQueueAndTheExchangeAsync() {
    await Assert.That(TransportNames.RabbitMqDeadLetterQueue("orders-events")).IsEqualTo("orders-events.dlq");
    await Assert.That(TransportNames.RabbitMqDeadLetterExchange("events")).IsEqualTo("events.dlx.direct");
    await Assert.That(TransportNames.RabbitMqEarlierFanoutDeadLetterExchange("events")).IsEqualTo("events.dlx");
    await Assert.That(() => TransportNames.RabbitMqDeadLetterQueue("")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.RabbitMqDeadLetterExchange(" ")).Throws<ArgumentException>();
    await Assert.That(() => TransportNames.RabbitMqEarlierFanoutDeadLetterExchange(null!)).Throws<ArgumentException>();
  }
}
