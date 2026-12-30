// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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

  [Before(Test)]
  public Task SetupAsync() => SharedRabbitMqContainer.InitializeOrSkipAsync();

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

  [Test]
  public async Task PublishBatchAsync_ExchangeDeletedAfterItWasDeclared_FailsEveryItemThenRecoversAsync(CancellationToken cancellationToken) {
    await using var broker = await _connectAsync(cancellationToken);
    _ = await broker.Transport.PublishBatchAsync(_items("any"), _to("any"), cancellationToken);
    await broker.Admin.ExchangeDeleteAsync(EXCHANGE, cancellationToken: cancellationToken);

    var refused = await broker.Transport.PublishBatchAsync(_items("any", "any", "any"), _to("any"), cancellationToken);
    var retried = await broker.Transport.PublishBatchAsync(_items("any", "any", "any"), _to("any"), cancellationToken);

    await Assert.That(refused.Count(r => r.Success)).IsEqualTo(0);
    await Assert.That(retried.Count(r => r.Success)).IsEqualTo(3);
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
    var stored = new List<string?>();
    while (await broker.Admin.BasicGetAsync("large", autoAck: true, cancellationToken) is { } message) {
      stored.Add(message.BasicProperties.MessageId);
    }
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
        Timestamp = DateTimeOffset.UtcNow,
        Topic = EXCHANGE,
        ServiceInstance = ServiceInstanceInfo.Unknown,
      }
    ],
  };

  private static async Task<Broker> _connectAsync(
      CancellationToken cancellationToken, bool interruptible = false, RabbitMQOptions? options = null) {
    var host = await RabbitMqTestVirtualHost.CreateAsync($"whizbang-confirms-{Guid.CreateVersion7():N}", cancellationToken);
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
