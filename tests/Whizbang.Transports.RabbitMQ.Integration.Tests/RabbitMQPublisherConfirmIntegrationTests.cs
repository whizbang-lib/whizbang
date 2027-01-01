// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

#pragma warning disable CA1707 // Test method names use underscores by convention

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// A publish the broker did not store is reported as failed, so the outbox sends it again (#3369), against a real broker:
/// an exchange that is gone, a queue that refuses, a connection lost with the publish in flight, and a broker that never
/// answers.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQTransport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQChannelPool.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
[Timeout(90_000)]
public class RabbitMQPublisherConfirmIntegrationTests {
  private const string EXCHANGE = "confirm-tests";

  [Test]
  public async Task PublishAsync_ExchangeDeletedAfterItWasDeclared_FailsThenRecoversAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.Transport.PublishAsync(_envelope(), _to("any"), cancellationToken: cancellationToken);
    await broker.Admin.ExchangeDeleteAsync(EXCHANGE, cancellationToken: cancellationToken);

    await Assert.That(async () => await broker.Transport.PublishAsync(_envelope(), _to("any"), cancellationToken: cancellationToken))
      .Throws<InvalidOperationException>().Because("the broker dropped the message");

    // The retry declares the exchange again, so it reaches the broker.
    await broker.Transport.PublishAsync(_envelope(), _to("any"), cancellationToken: cancellationToken);
  }

  /// <summary>The channel closes under the batch, and sending each item by itself declares the exchange again.</summary>
  [Test]
  public async Task PublishBatchAsync_ExchangeDeletedAfterItWasDeclared_IsDeclaredAgainAndTheBatchSentAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    _ = await broker.Transport.PublishBatchAsync(_items("any"), _to("any"), cancellationToken);
    await broker.Admin.ExchangeDeleteAsync(EXCHANGE, cancellationToken: cancellationToken);

    var results = await broker.Transport.PublishBatchAsync(_items("any", "any", "any"), _to("any"), cancellationToken);

    await Assert.That(results.Count(r => r.Success)).IsEqualTo(3);
    await broker.Admin.ExchangeDeclarePassiveAsync(EXCHANGE, cancellationToken);
  }

  /// <summary>
  /// RabbitMQ answers a message whose CC header is not a list by closing the channel. Only that message fails; the others,
  /// of its stream and of another, are stored.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_AMessageTheBrokerClosesTheChannelFor_FailsAloneAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.QueueAsync("accepts", cancellationToken);
    var items = _items("accepts", "accepts", "accepts", "accepts", "accepts");
    items[2] = items[2] with { PerItemMetadata = new Dictionary<string, JsonElement> { ["CC"] = JsonElement.Parse("\"not a list\"") } };

    var results = await broker.Transport.PublishBatchAsync(items, _to("any"), cancellationToken);

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, true, false, true, true])).IsTrue();
    var stored = await _storedAsync(broker, "accepts", cancellationToken);
    await Assert.That(stored.Distinct().SequenceEqual(items.Where((_, i) => i != 2).Select(i => i.MessageId.ToString()))).IsTrue()
      .Because("a message is stored twice when the channel closed before its confirm; the inbox drops the copy");
  }

  /// <summary>
  /// A refused message fails alone. The rest of its own stream was sent with it and is stored, so its retry arrives after
  /// them, as it does for any item of a batch that fails; another stream is whole and in order.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_ARefusedMessage_LeavesOtherStreamsWholeAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.QueueAsync("a", cancellationToken);
    await broker.QueueAsync("b", cancellationToken);
    await broker.QueueAsync("refuses", cancellationToken, new Dictionary<string, object?> {
      ["x-max-length"] = 0,
      ["x-overflow"] = "reject-publish",
    });
    var items = _items("a", "b", "refuses", "b", "a", "b");

    var results = await broker.Transport.PublishBatchAsync(items, _to("any"), cancellationToken);

    await Assert.That(results.Select(r => r.Success).SequenceEqual([true, true, false, true, true, true])).IsTrue();
    await Assert.That((await _storedAsync(broker, "b", cancellationToken))
      .SequenceEqual([items[1].MessageId.ToString(), items[3].MessageId.ToString(), items[5].MessageId.ToString()])).IsTrue();
    await Assert.That((await _storedAsync(broker, "a", cancellationToken))
      .SequenceEqual([items[0].MessageId.ToString(), items[4].MessageId.ToString()])).IsTrue();
  }

  [Test]
  public async Task RefusedByAQueue_FailsOnTheSingleAndTheBulkPathAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.QueueAsync("accepts", cancellationToken);
    // A queue with room for nothing that refuses what does not fit: the broker answers its publishes with a nack.
    await broker.QueueAsync("refuses", cancellationToken, new Dictionary<string, object?> {
      ["x-max-length"] = 0,
      ["x-overflow"] = "reject-publish",
    });

    var results = await broker.Transport.PublishBatchAsync(_items("accepts", "refuses", "accepts"), _to("any"), cancellationToken);

    await Assert.That(results.Select(r => r.Success)).IsEquivalentTo([true, false, true]);
    await Assert.That(results[1].Success).IsFalse();
    await Assert.That(results[1].Reason).IsEqualTo(MessageFailureReason.TransportException);
    await Assert.That(async () => await broker.Transport.PublishAsync(_envelope(), _to("refuses"), cancellationToken: cancellationToken))
      .Throws<InvalidOperationException>();
  }

  /// <summary>
  /// Pins a decision (#3369): a message the broker refuses arrives after later ones of its stream. They were sent with it
  /// and are stored, and holding them back until it is confirmed would cost a round trip per message. Every message arrives
  /// once: only the refused one is sent again. Before publisher confirms it was recorded as sent and lost.
  /// </summary>
  [Test]
  public async Task RefusedMessageOfAStream_ArrivesAfterLaterOnesOnItsRetry_NoneLostNoneTwiceAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.QueueAsync("stream", cancellationToken);
    await broker.QueueAsync("full", cancellationToken, new Dictionary<string, object?> {
      ["x-max-length"] = 0,
      ["x-overflow"] = "reject-publish",
    });
    var stream = Guid.CreateVersion7();
    List<BulkPublishItem> items = [.. _items("stream", "full", "stream", "stream").Select(item => item with { StreamId = stream })];

    var first = await broker.Transport.PublishBatchAsync(items, _to("any"), cancellationToken);
    // The broker takes the refused message from here on, into the stream's own queue.
    await broker.Admin.QueueBindAsync("stream", EXCHANGE, "full", cancellationToken: cancellationToken);
    await broker.Admin.QueueUnbindAsync("full", EXCHANGE, "full", cancellationToken: cancellationToken);
    // What the outbox does next: it sends again what was reported as failed, and nothing else.
    var failed = first.Where(r => !r.Success).Select(r => r.MessageId).ToHashSet();
    var retry = await broker.Transport.PublishBatchAsync([.. items.Where(i => failed.Contains(i.MessageId))], _to("any"), cancellationToken);

    await Assert.That(first.Select(r => r.Success).SequenceEqual([true, false, true, true])).IsTrue();
    await Assert.That(retry.Single().Success).IsTrue();
    List<BulkPublishItem> arrival = [items[0], items[2], items[3], items[1]];
    await Assert.That((await _storedAsync(broker, "stream", cancellationToken))
      .SequenceEqual(arrival.Select(i => i.MessageId.ToString()))).IsTrue();
  }

  [Test]
  public async Task ConnectionLostWithPublishesInFlight_FailsThemAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken, interruptible: true);
    await broker.Transport.PublishAsync(_envelope(), _to("any"), cancellationToken: cancellationToken);
    broker.Link!.LoseAnswers();

    var publish = broker.Transport.PublishBatchAsync(_items("any", "any"), _to("any"), cancellationToken);
    await broker.Link.SentWhileAnswersAreLost.WaitAsync(cancellationToken);
    broker.Link.Cut();

    await Assert.That((await publish).Count(r => r.Success)).IsEqualTo(0);
  }

  [Test]
  public async Task BrokerNeverAnswers_FailsAtTheConfiguredLimitAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken, interruptible: true,
      new RabbitMQOptions { PublishConfirmTimeout = TimeSpan.FromMilliseconds(200) });
    await _confirmedOnceAsync(broker, cancellationToken);
    broker.Link!.LoseAnswers();

    var failure = await Assert.That(async () =>
      await broker.Transport.PublishAsync(_envelope(), _to("any"), cancellationToken: cancellationToken)).Throws<InvalidOperationException>();

    await Assert.That(failure!.InnerException).IsTypeOf<TimeoutException>();
  }

  /// <summary>
  /// The client's own limiter refuses a publish once 256 are pending on a channel, so a batch larger than that is stored
  /// whole only when the channel has none.
  /// </summary>
  [Test]
  public async Task PublishBatchAsync_LargeBatch_IsStoredWholeInOrderAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    await broker.QueueAsync("large", cancellationToken);
    var items = _items([.. Enumerable.Repeat("large", 600)]);

    var results = await broker.Transport.PublishBatchAsync(items, _to("any"), cancellationToken);

    await Assert.That(results.Count(r => r.Success)).IsEqualTo(600);
    var stored = await _storedAsync(broker, "large", cancellationToken);
    await Assert.That(stored.SequenceEqual(items.Select(i => i.MessageId.ToString()))).IsTrue();
  }

  /// <summary>
  /// Declares the exchange and opens the publish channel, so the next publish sends nothing but itself. A busy broker may
  /// miss the short limit here; that is this test's own setup, so it is asked until it has answered once.
  /// </summary>
  private static async Task _confirmedOnceAsync(Broker broker, CancellationToken cancellationToken) {
    while (!(await broker.Transport.PublishBatchAsync(_items("any"), _to("any"), cancellationToken)).Single().Success) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  /// <summary>Takes everything off a queue; the message ids in the order the broker held them.</summary>
  private static async Task<List<string?>> _storedAsync(Broker broker, string queue, CancellationToken cancellationToken) {
    var stored = new List<string?>();
    while (await broker.Admin.BasicGetAsync(queue, autoAck: true, cancellationToken) is { } message) {
      stored.Add(message.BasicProperties.MessageId);
    }
    return stored;
  }

  private static TransportDestination _to(string routingKey) => new(EXCHANGE, routingKey);

  private static List<BulkPublishItem> _items(params string[] routingKeys) =>
    [.. routingKeys.Select(key => (Key: key, Envelope: _envelope())).Select(item => new BulkPublishItem {
      Envelope = item.Envelope,
      EnvelopeType = typeof(MessageEnvelope<TestMessage>).AssemblyQualifiedName,
      MessageId = item.Envelope.MessageId.Value,
      RoutingKey = item.Key,
    })];

  private static MessageEnvelope<TestMessage> _envelope() => new() {
    MessageId = MessageId.New(),
    Payload = new TestMessage("confirm"),
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    Hops = [
      new MessageHop {
        Type = HopType.Current,
        Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        Topic = EXCHANGE,
        ServiceInstance = ServiceInstanceInfo.Unknown,
      }
    ],
  };

  private static async Task<Broker> _connectAsync(
      CancellationToken cancellationToken, bool interruptible = false, RabbitMQOptions? options = null) {
    var host = await SharedRabbitMqContainer.CreateVirtualHostAsync("publisher-confirms", cancellationToken: cancellationToken);
    var link = interruptible ? new InterruptibleBrokerLink(new Uri(host.ConnectionString)) : null;
    var admin = await new ConnectionFactory { Uri = new Uri(host.ConnectionString) }.CreateConnectionAsync(cancellationToken);
    // No recovery: a cut connection stays cut, so what happens to the publish is all the test sees.
    var connection = await new ConnectionFactory {
      Uri = link?.ConnectionString ?? new Uri(host.ConnectionString),
      AutomaticRecoveryEnabled = false,
    }.CreateConnectionAsync(cancellationToken);
    var transport = new RabbitMQTransport(connection, JsonContextRegistry.CreateCombinedOptions(),
      new RabbitMQChannelPool(connection, maxChannels: 2), options ?? new RabbitMQOptions());
    await transport.InitializeAsync(cancellationToken);
    return new Broker(host, link, admin, await admin.CreateChannelAsync(cancellationToken: cancellationToken), connection, transport);
  }

  /// <summary>One test's transport, a second connection to arrange the broker with, and the virtual host both use.</summary>
  private sealed record Broker(RabbitMqTestVirtualHost Host, InterruptibleBrokerLink? Link, IConnection AdminConnection,
      IChannel Admin, IConnection Connection, RabbitMQTransport Transport) : IAsyncDisposable {
    /// <summary>Declares a queue and binds it to the exchange by its own name.</summary>
    internal async Task QueueAsync(string name, CancellationToken cancellationToken, IDictionary<string, object?>? arguments = null) {
      await Admin.ExchangeDeclareAsync(EXCHANGE, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: cancellationToken);
      _ = await Admin.QueueDeclareAsync(name, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: cancellationToken);
      await Admin.QueueBindAsync(name, EXCHANGE, name, cancellationToken: cancellationToken);
    }

    public async ValueTask DisposeAsync() {
      await Transport.DisposeAsync();
      await Connection.DisposeAsync();
      await Admin.DisposeAsync();
      await AdminConnection.DisposeAsync();
      if (Link is not null) {
        await Link.DisposeAsync();
      }
      await Host.DisposeAsync();
    }
  }
}
