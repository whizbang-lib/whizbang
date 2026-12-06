// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests;

/// <summary>
/// The broker facts addressed delivery (#2847) rests on, against a real Service Bus namespace: what the emulator cannot
/// show, because it does not apply correlation rules on application properties. Explicit: it runs only when asked for by
/// name, with the namespace's connection string in <c>WHIZBANG_SERVICEBUS_SPIKE_CONNECTION</c>. Every entity it creates
/// has a unique name and is deleted when the test ends.
/// </summary>
/// <docs>messaging/addressed-delivery#broker-facts</docs>
[Category("Integration")]
[Category("AzureServiceBusRealNamespace")]
[Explicit]
[NotInParallel("ServiceBusRealNamespace")]
[Timeout(300_000)]
public class AddressedDeliveryRealNamespaceSpikeTests {
  private const string CONNECTION_VARIABLE = "WHIZBANG_SERVICEBUS_SPIKE_CONNECTION";
  private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

  private static string? _connection() => Environment.GetEnvironmentVariable(CONNECTION_VARIABLE);

  [Test]
  public async Task CorrelationRules_OnBooleanDottedProperties_SelectExactlyTheAddressedAndBroadcastMessagesAsync(CancellationToken cancellationToken) {
    if (_connection() is not { Length: > 0 } connection) {
      Skip.Test(CONNECTION_VARIABLE + " is not set: this spike runs only against a real namespace");
      return;
    }
    var admin = new ServiceBusAdministrationClient(connection);
    var topic = "addressed-spike-" + Guid.NewGuid().ToString("N")[..12];
    var toSelf = new CreateRuleOptions("addressed-to-self", _correlation("whizbang.to.spike-svc"));
    var broadcastRule = new CreateRuleOptions("addressed-broadcast", _correlation("whizbang.broadcast"));
    var unstampedRule = new CreateRuleOptions("addressed-unstamped", new SqlRuleFilter("[whizbang.addressed] IS NULL"));
    await admin.CreateTopicAsync(topic, cancellationToken);
    try {
      await admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, "to-self"), toSelf, cancellationToken);
      await admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, "broadcast"), broadcastRule, cancellationToken);
      await admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, "unstamped"), unstampedRule, cancellationToken);
      await admin.CreateSubscriptionAsync(new CreateSubscriptionOptions(topic, "addressed"), toSelf, cancellationToken);
      await admin.CreateRuleAsync(topic, "addressed", broadcastRule, cancellationToken);
      await admin.CreateRuleAsync(topic, "addressed", unstampedRule, cancellationToken);
      await admin.CreateSubscriptionAsync(topic, "everything", cancellationToken);

      await using var client = new ServiceBusClient(connection);
      var ids = new Dictionary<string, string>();
      await using (var sender = client.CreateSender(topic)) {
        ids["to-self"] = await _sendAsync(sender, cancellationToken, ("whizbang.addressed", true), ("whizbang.to.spike-svc", true));
        ids["broadcast"] = await _sendAsync(sender, cancellationToken, ("whizbang.addressed", true), ("whizbang.broadcast", true));
        ids["to-other"] = await _sendAsync(sender, cancellationToken, ("whizbang.addressed", true), ("whizbang.to.other-svc", true));
        ids["unstamped"] = await _sendAsync(sender, cancellationToken);
        ids["string-true"] = await _sendAsync(sender, cancellationToken, ("whizbang.addressed", true), ("whizbang.to.spike-svc", "true"));
        ids["sentinel"] = await _sendAsync(sender, cancellationToken, ("whizbang.to.spike-svc", true), ("whizbang.broadcast", true));
      }
      var names = ids.ToDictionary(p => p.Value, p => p.Key);

      var received = new Dictionary<string, List<string>>();
      foreach (var subscription in new[] { "everything", "to-self", "broadcast", "unstamped", "addressed" }) {
        await using var receiver = client.CreateReceiver(topic, subscription);
        var (_, before) = await CorrelatedReceive.UntilAsync(receiver, ids["sentinel"], _budget, cancellationToken);
        received[subscription] = [.. before.Select(id => names[id])];
        Console.WriteLine($"[addressed-real] {subscription}: [{string.Join(", ", received[subscription])}]");
      }

      await Assert.That(received["everything"]).IsEquivalentTo(["to-self", "broadcast", "to-other", "unstamped", "string-true"]);
      await Assert.That(received["to-self"]).IsEquivalentTo(["to-self"]).Because("a correlation rule matches a dotted boolean property");
      await Assert.That(received["broadcast"]).IsEquivalentTo(["broadcast"]);
      await Assert.That(received["unstamped"]).IsEquivalentTo(["unstamped"]).Because("[whizbang.addressed] IS NULL admits only unstamped messages");
      await Assert.That(received["addressed"]).IsEquivalentTo(["to-self", "broadcast", "unstamped"])
        .Because("the design's subscription admits what is addressed to it, broadcast, or unstamped, and nothing else");
    } finally {
      await admin.DeleteTopicAsync(topic, CancellationToken.None);
    }
  }

  [Test]
  public async Task AHelloOnTheControlTopic_ReachesEveryService_AndADirectedReply_OnlyTheNewServicesInboxAsync(CancellationToken cancellationToken) {
    if (_connection() is not { Length: > 0 } connection) {
      Skip.Test(CONNECTION_VARIABLE + " is not set: this spike runs only against a real namespace");
      return;
    }
    var admin = new ServiceBusAdministrationClient(connection);
    var suffix = Guid.NewGuid().ToString("N")[..8];
    var control = "whizbang.addressed-delivery.spike-" + suffix;
    var newInbox = "inbox.whizbang.service.newsvc-" + suffix;
    var otherInbox = "inbox.whizbang.service.othersvc-" + suffix;
    foreach (var topic in new[] { control, newInbox, otherInbox }) {
      await admin.CreateTopicAsync(topic, cancellationToken);
    }
    try {
      await admin.CreateSubscriptionAsync(control, "newsvc", cancellationToken);
      await admin.CreateSubscriptionAsync(control, "othersvc", cancellationToken);
      await admin.CreateSubscriptionAsync(newInbox, "newsvc", cancellationToken);
      await admin.CreateSubscriptionAsync(otherInbox, "othersvc", cancellationToken);
      await using var client = new ServiceBusClient(connection);

      string hello;
      await using (var sender = client.CreateSender(control)) {
        hello = await _sendAsync(sender, cancellationToken, ("whizbang.addressed.hello", true));
      }
      string reply;
      string replySentinel;
      await using (var sender = client.CreateSender(newInbox)) {
        reply = await _sendAsync(sender, cancellationToken, ("whizbang.addressed.ack", true));
        replySentinel = await _sendAsync(sender, cancellationToken);
      }
      string otherSentinel;
      await using (var sender = client.CreateSender(otherInbox)) {
        otherSentinel = await _sendAsync(sender, cancellationToken);
      }

      await using var newControl = client.CreateReceiver(control, "newsvc");
      await using var otherControl = client.CreateReceiver(control, "othersvc");
      await using var newReceiver = client.CreateReceiver(newInbox, "newsvc");
      await using var otherReceiver = client.CreateReceiver(otherInbox, "othersvc");
      var (helloAtNew, _) = await CorrelatedReceive.UntilAsync(newControl, hello, _budget, cancellationToken);
      var (helloAtOther, _) = await CorrelatedReceive.UntilAsync(otherControl, hello, _budget, cancellationToken);
      var (_, beforeNewSentinel) = await CorrelatedReceive.UntilAsync(newReceiver, replySentinel, _budget, cancellationToken);
      var (_, beforeOtherSentinel) = await CorrelatedReceive.UntilAsync(otherReceiver, otherSentinel, _budget, cancellationToken);

      await Assert.That(helloAtNew.MessageId).IsEqualTo(hello);
      await Assert.That(helloAtOther.MessageId).IsEqualTo(hello).Because("every service's own subscription receives the hello");
      await Assert.That(beforeNewSentinel).IsEquivalentTo([reply]).Because("the directed reply reaches the new service's inbox");
      await Assert.That(beforeOtherSentinel).IsEmpty().Because("and no other service's");
    } finally {
      foreach (var topic in new[] { control, newInbox, otherInbox }) {
        await admin.DeleteTopicAsync(topic, CancellationToken.None);
      }
    }
  }

  [Test]
  public async Task Stamps_CostOnAStandardNamespaceAsync(CancellationToken cancellationToken) {
    if (_connection() is not { Length: > 0 } connection) {
      Skip.Test(CONNECTION_VARIABLE + " is not set: this spike runs only against a real namespace");
      return;
    }
    var admin = new ServiceBusAdministrationClient(connection);
    var topic = "addressed-spike-size-" + Guid.NewGuid().ToString("N")[..12];
    await admin.CreateTopicAsync(topic, cancellationToken);
    try {
      await using var client = new ServiceBusClient(connection);
      await using var sender = client.CreateSender(topic);
      var bare = await _sizeAsync(sender, _message(), cancellationToken);
      var marker = await _sizeAsync(sender, _message(("whizbang.addressed", true)), cancellationToken);
      var broadcast = await _sizeAsync(sender, _message(("whizbang.addressed", true), ("whizbang.broadcast", true)), cancellationToken);
      var three = await _sizeAsync(sender, _message(("whizbang.addressed", true), ("whizbang.to.order-service", true),
        ("whizbang.to.billing-service", true), ("whizbang.to.shipping-service", true)), cancellationToken);

      Console.WriteLine($"[addressed-real] bare={bare} marker=+{marker - bare} broadcast=+{broadcast - bare} three-recipients=+{three - bare}");
      await Assert.That(marker - bare).IsBetween(15, 40);
      await Assert.That(three - bare).IsBetween(60, 160);
    } finally {
      await admin.DeleteTopicAsync(topic, CancellationToken.None);
    }
  }

  private static CorrelationRuleFilter _correlation(string property) {
    var filter = new CorrelationRuleFilter();
    filter.ApplicationProperties[property] = true;
    return filter;
  }

  private static async Task<string> _sendAsync(ServiceBusSender sender, CancellationToken cancellationToken, params (string Name, object Value)[] stamps) {
    var message = _message(stamps);
    await sender.SendMessageAsync(message, cancellationToken);
    return message.MessageId;
  }

  private static ServiceBusMessage _message(params (string Name, object Value)[] stamps) {
    var message = new ServiceBusMessage("{\"probe\":true}") {
      MessageId = Guid.NewGuid().ToString(),
      Subject = "spike.addressed",
      ContentType = "application/json",
    };
    foreach (var (name, value) in stamps) {
      message.ApplicationProperties[name] = value;
    }
    return message;
  }

  private static async Task<long> _sizeAsync(ServiceBusSender sender, ServiceBusMessage message, CancellationToken cancellationToken) {
    using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
    if (!batch.TryAddMessage(message)) {
      throw new InvalidOperationException("the probe message did not fit an empty batch");
    }
    return batch.SizeInBytes;
  }
}
