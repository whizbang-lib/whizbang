// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.OperatingMode;
using Whizbang.Transports.RabbitMQ.OperatingMode;

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// #2712 on RabbitMQ, the moments a real broker cannot be made to produce on demand: another instance claiming the
/// marker between this one's write and its read-back, the marker queue vanishing in that moment, a broker that refuses
/// the passive declare for a reason other than "not found", and the registration that builds the marker.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/OperatingMode/RabbitMqBindingMarker.cs</code-under-test>
public class RabbitMqBindingMarkerTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly Guid _other = Guid.Parse("22222222-2222-4222-8222-222222222222");

  private static RabbitMqBindingMarker _marker(MarkerBroker broker) =>
    new(() => new FakeConnection(() => Task.FromResult<IChannel>(new MarkerChannel(broker))), "broker.example", "orders");

  [Test]
  public async Task AClaimRaceLostToAnotherBinding_IsForeignAsync() {
    // Another instance's marker lands first, between this instance's read and its write: the first marker counts.
    var broker = new MarkerBroker();
    broker.BeforePublish = queue => broker.Queues[queue].Add(System.Text.Encoding.UTF8.GetBytes(_other.ToString()));

    var check = await _marker(broker).CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None);

    await Assert.That(check).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task TheMarkerQueueRemovedAfterTheClaim_IsForeign_NotClaimedAsync() {
    // The claim cannot be read back: it is not this binding's, so the broker is not fenced to it.
    var broker = new MarkerBroker();
    broker.AfterPublish = queue => broker.Queues.Remove(queue);

    var check = await _marker(broker).CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None);

    await Assert.That(check).IsEqualTo(BrokerMarkerCheck.Foreign);
  }

  [Test]
  public async Task AClaimThatReadsBack_IsClaimed_AndTheNextCheckMatchesAsync() {
    var broker = new MarkerBroker();
    var marker = _marker(broker);

    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Matches);
    await Assert.That(await marker.CheckAsync(_other, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Foreign);
    await Assert.That(broker.Queues[marker.QueueName]).Count().IsEqualTo(1);
  }

  [Test]
  public async Task APassiveDeclareRefusedForAnotherReason_PropagatesAsync() {
    // 405 RESOURCE_LOCKED (another connection's exclusive queue) is not "no marker"; neither is an interruption that
    // carries no reason at all. Both reach the fence, which keeps the state unresolved and messaging held.
    var locked = new MarkerBroker {
      PassiveFailure = new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 405, "RESOURCE_LOCKED")),
    };
    var noReason = new MarkerBroker { PassiveFailure = new OperationInterruptedException() };

    await Assert.That(async () => await _marker(locked).CheckAsync(_bound, true, CancellationToken.None)).Throws<OperationInterruptedException>();
    await Assert.That(async () => await _marker(noReason).CheckAsync(_bound, true, CancellationToken.None)).Throws<OperationInterruptedException>();
  }

  [Test]
  public async Task RegisteredMarker_IsNamedForTheBrokerAndService_AndUsesTheContainersConnectionAsync() {
    var broker = new MarkerBroker();
    var services = new ServiceCollection();
    services.AddSingleton<IConnection>(new FakeConnection(() => Task.FromResult<IChannel>(new MarkerChannel(broker))));
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(
      new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:ServiceName"] = "Orders" }).Build()));
    services.AddRabbitMQTransport("amqp://guest:guest@Broker.Example:5672/tenant-vhost");
    await using var provider = services.BuildServiceProvider();

    var marker = (RabbitMqBindingMarker)provider.GetRequiredService<IEnvironmentBrokerMarker>();

    await Assert.That(marker.BrokerNamespace).IsEqualTo("broker.example/tenant-vhost");
    await Assert.That(marker.QueueName).IsEqualTo("whizbang.environment.orders");
    await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, CancellationToken.None)).IsEqualTo(BrokerMarkerCheck.Claimed);
    await Assert.That(broker.Queues.ContainsKey(marker.QueueName)).IsTrue();
  }

  [Test]
  public async Task RegisteredMarker_WithoutAServiceName_IsNamedServiceAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConnection>(new FakeConnection(() => Task.FromResult<IChannel>(new MarkerChannel(new MarkerBroker()))));
    services.AddRabbitMQTransport("amqp://guest:guest@broker.example:5672/");
    await using var provider = services.BuildServiceProvider();

    var marker = (RabbitMqBindingMarker)provider.GetRequiredService<IEnvironmentBrokerMarker>();

    await Assert.That(marker.BrokerNamespace).IsEqualTo("broker.example");
    await Assert.That(marker.QueueName).IsEqualTo("whizbang.environment.service");
  }
}

/// <summary>An in-memory broker holding the marker queues, with hooks around a publish.</summary>
internal sealed class MarkerBroker {
  public Dictionary<string, List<byte[]>> Queues { get; } = new(StringComparer.Ordinal);
  public Exception? PassiveFailure { get; set; }
  public Action<string>? BeforePublish { get; set; }
  public Action<string>? AfterPublish { get; set; }
}

/// <summary>A channel over a <see cref="MarkerBroker"/>: the declares, the read without consuming, and the publish.</summary>
internal sealed class MarkerChannel(MarkerBroker broker) : FakeChannel, IChannel {
  public new Task<QueueDeclareOk> QueueDeclarePassiveAsync(string queue, CancellationToken cancellationToken = default) {
    if (broker.PassiveFailure is { } failure) {
      throw failure;
    }
    if (!broker.Queues.TryGetValue(queue, out var messages)) {
      throw new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, $"NOT_FOUND - no queue '{queue}'"));
    }
    return Task.FromResult(new QueueDeclareOk(queue, (uint)messages.Count, 0));
  }

  public new Task<QueueDeclareOk> QueueDeclareAsync(string queue, bool durable, bool exclusive, bool autoDelete,
      IDictionary<string, object?>? arguments = null, bool passive = false, bool noWait = false, CancellationToken cancellationToken = default) {
    _ = broker.Queues.TryAdd(queue, []);
    return Task.FromResult(new QueueDeclareOk(queue, (uint)broker.Queues[queue].Count, 0));
  }

  public new Task<uint> QueuePurgeAsync(string queue, CancellationToken cancellationToken = default) {
    var purged = (uint)broker.Queues[queue].Count;
    broker.Queues[queue].Clear();
    return Task.FromResult(purged);
  }

  public new ValueTask BasicPublishAsync<TProperties>(string exchange, string routingKey, bool mandatory, TProperties basicProperties,
      ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) where TProperties : IReadOnlyBasicProperties, IAmqpHeader {
    broker.BeforePublish?.Invoke(routingKey);
    broker.Queues[routingKey].Add(body.ToArray());
    broker.AfterPublish?.Invoke(routingKey);
    return ValueTask.CompletedTask;
  }

  public new Task<BasicGetResult?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken = default) {
    var messages = broker.Queues[queue];
    return Task.FromResult(messages.Count == 0
      ? null
      : new BasicGetResult(1, false, string.Empty, queue, (uint)(messages.Count - 1), new BasicProperties(), messages[0]));
  }

  public new ValueTask BasicNackAsync(ulong deliveryTag, bool multiple, bool requeue, CancellationToken cancellationToken = default) =>
    ValueTask.CompletedTask;
}
