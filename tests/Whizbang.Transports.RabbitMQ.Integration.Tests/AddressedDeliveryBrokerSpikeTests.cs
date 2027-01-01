// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// The RabbitMQ facts addressed delivery (#2847) rests on, checked against a real broker with the raw client (phase 0 of
/// the design): a headers exchange bound to the per-namespace topic exchange with <c>#</c> receives everything published
/// to it, and a queue bound to the headers exchange with one <c>x-match = any</c> binding receives a message addressed to
/// it or broadcast, and nothing else. Header values are typed: a string "true" is not the boolean the binding names.
/// </summary>
/// <docs>messaging/addressed-delivery#broker-facts</docs>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
public sealed class AddressedDeliveryBrokerSpikeTests {
  [Test]
  [Timeout(120000)]
  public async Task HeadersExchangeBoundToTheTopicExchange_DeliversOnlyAddressedOrBroadcastMessagesAsync(CancellationToken cancellationToken) {
    await using var virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("addressed-spike", cancellationToken: cancellationToken);
    var factory = new ConnectionFactory { Uri = new Uri(virtualHost.ConnectionString) };
    await using var connection = await factory.CreateConnectionAsync(cancellationToken);
    await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
    var suffix = Guid.CreateVersion7().ToString("N");
    var topic = "spike.addressed." + suffix;
    var headers = topic + ".addressed";
    var queue = "spike-svc-" + suffix;

    try {
      await channel.ExchangeDeclareAsync(topic, ExchangeType.Topic, durable: false, autoDelete: false, cancellationToken: cancellationToken);
      await channel.ExchangeDeclareAsync(headers, ExchangeType.Headers, durable: false, autoDelete: false, cancellationToken: cancellationToken);
      await channel.ExchangeBindAsync(destination: headers, source: topic, routingKey: "#", cancellationToken: cancellationToken);
      _ = await channel.QueueDeclareAsync(queue, durable: false, exclusive: false, autoDelete: false, cancellationToken: cancellationToken);
      await channel.QueueBindAsync(queue, headers, routingKey: string.Empty, arguments: new Dictionary<string, object?> {
        ["x-match"] = "any",
        ["whizbang.to.spike-svc"] = true,
        ["whizbang.broadcast"] = true,
      }, cancellationToken: cancellationToken);

      var toSelf = await _publishAsync(channel, topic, ("whizbang.addressed", true), ("whizbang.to.spike-svc", true));
      var broadcast = await _publishAsync(channel, topic, ("whizbang.addressed", true), ("whizbang.broadcast", true));
      _ = await _publishAsync(channel, topic, ("whizbang.addressed", true), ("whizbang.to.other-svc", true));
      _ = await _publishAsync(channel, topic);
      _ = await _publishAsync(channel, topic, ("whizbang.addressed", true), ("whizbang.to.spike-svc", "true"));
      var sentinel = await _publishAsync(channel, topic, ("whizbang.broadcast", true));

      // Signal-based: the consumer completes on the sentinel, which every earlier message was routed ahead of.
      var received = new List<string>();
      var sentinelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var consumer = new global::RabbitMQ.Client.Events.AsyncEventingBasicConsumer(channel);
      consumer.ReceivedAsync += (_, delivery) => {
        var id = delivery.BasicProperties.MessageId!;
        if (id == sentinel) {
          sentinelSeen.TrySetResult();
        } else {
          received.Add(id);
        }
        return Task.CompletedTask;
      };
      _ = await channel.BasicConsumeAsync(queue, autoAck: true, consumer, cancellationToken);
      await sentinelSeen.Task.WaitAsync(cancellationToken);

      await Assert.That(received).IsEquivalentTo([toSelf, broadcast], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    } finally {
      _ = await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: cancellationToken);
      await channel.ExchangeDeleteAsync(headers, cancellationToken: cancellationToken);
      await channel.ExchangeDeleteAsync(topic, cancellationToken: cancellationToken);
    }
  }

  private static async Task<string> _publishAsync(IChannel channel, string exchange, params (string Name, object Value)[] stamps) {
    var id = Guid.CreateVersion7().ToString();
    var properties = new BasicProperties { MessageId = id, Headers = new Dictionary<string, object?>() };
    foreach (var (name, value) in stamps) {
      properties.Headers[name] = value;
    }
    await channel.BasicPublishAsync(exchange, "spike.addressed.event", mandatory: false, properties, "{}"u8.ToArray());
    return id;
  }
}
