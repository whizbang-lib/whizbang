// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using RabbitMQ.Client;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Testing.Containers;
using Whizbang.Transports.RabbitMQ.OperatingMode;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// #2712 on RabbitMQ, against a real broker: the environment fence's marker is a durable queue holding one message
/// whose body is the binding id, read without being consumed.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/OperatingMode/RabbitMqBindingMarker.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RabbitMQ")]
public sealed class RabbitMqBindingMarkerIntegrationTests {
  private static readonly Guid _bound = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly Guid _other = Guid.Parse("22222222-2222-4222-8222-222222222222");

  [Test]
  [Timeout(120000)]
  public async Task Fence_UnboundDatabase_BindsTheBroker_AndAnotherBindingIsForeign_OnRabbitMqAsync(CancellationToken cancellationToken) {
    await using var virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("binding-marker", cancellationToken: cancellationToken);
    var factory = new ConnectionFactory { Uri = new Uri(virtualHost.ConnectionString) };
    await using var connection = await factory.CreateConnectionAsync(cancellationToken);
    var marker = new RabbitMqBindingMarker(() => connection, "Broker.Example", "svc-" + Guid.CreateVersion7().ToString("N"));

    try {
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: false, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Absent);
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Claimed);
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Matches);
      await Assert.That(await marker.CheckAsync(_other, claimIfAbsent: true, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Foreign);

      // Reading never consumes the marker.
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: false, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Matches);

      // A rebind rewrites the marker under the new binding id; the old one is now foreign.
      await marker.WriteAsync(_other, cancellationToken);
      await Assert.That(await marker.CheckAsync(_other, claimIfAbsent: false, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Matches);
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: false, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Foreign);
      await Assert.That(marker.BrokerNamespace).IsEqualTo("broker.example");
    } finally {
      await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
      _ = await channel.QueueDeleteAsync(marker.QueueName, ifUnused: false, ifEmpty: false, cancellationToken: cancellationToken);
    }
  }

  [Test]
  [Timeout(120000)]
  public async Task Marker_AnEmptyQueueIsNoMarker_AndABodyThatIsNotABindingIsForeignAsync(CancellationToken cancellationToken) {
    await using var virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("binding-marker", cancellationToken: cancellationToken);
    var factory = new ConnectionFactory { Uri = new Uri(virtualHost.ConnectionString) };
    await using var connection = await factory.CreateConnectionAsync(cancellationToken);
    var marker = new RabbitMqBindingMarker(() => connection, "broker.example", "svc-" + Guid.CreateVersion7().ToString("N"));
    await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
    _ = await channel.QueueDeclareAsync(marker.QueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: cancellationToken);
    try {
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: false, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Absent);
      await channel.BasicPublishAsync(string.Empty, marker.QueueName, "not a binding"u8.ToArray(), cancellationToken);
      await Assert.That(await marker.CheckAsync(_bound, claimIfAbsent: true, cancellationToken)).IsEqualTo(BrokerMarkerCheck.Foreign);
    } finally {
      _ = await channel.QueueDeleteAsync(marker.QueueName, ifUnused: false, ifEmpty: false, cancellationToken: cancellationToken);
    }
  }

  [Test]
  public async Task Marker_RequiresItsArgumentsAsync() {
    await Assert.That(() => new RabbitMqBindingMarker(null!, "ns", "svc")).Throws<ArgumentNullException>();
    await Assert.That(() => new RabbitMqBindingMarker(() => null!, " ", "svc")).Throws<ArgumentException>();
    await Assert.That(() => new RabbitMqBindingMarker(() => null!, "ns", "")).Throws<ArgumentException>();
    await Assert.That(new RabbitMqBindingMarker(() => null!, "ns", "Orders").QueueName).IsEqualTo("whizbang.environment.orders");
  }
}
