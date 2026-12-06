// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Transports;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// RabbitMQ has no broker-side exclusion (#2835): an event queue is bound to everything on its exchange, and excluded
/// event types are discarded at the receive boundary. The transport says so, so the transport consumer reports it and
/// nobody reads an exclusion on RabbitMQ as a broker saving.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/RabbitMQBrokerExclusionSupport.cs</code-under-test>
/// <code-under-test>src/Whizbang.Transports.RabbitMQ/ServiceCollectionExtensions.cs</code-under-test>
public class RabbitMQBrokerExclusionSupportTests {
  [Test]
  public async Task WhyExclusionCannotApply_AnyExclusion_IsTransportHasNoBrokerExclusionAsync() {
    var support = new RabbitMQBrokerExclusionSupport(new RabbitMQOptions());

    await Assert.That(support.WhyExclusionCannotApply(["myapp.orders.events.orderpinged"]))
      .IsEqualTo(BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion);
  }

  [Test]
  public async Task WhyExclusionCannotApply_Nothing_IsNullAsync() {
    await Assert.That(new RabbitMQBrokerExclusionSupport(new RabbitMQOptions()).WhyExclusionCannotApply([])).IsNull();
  }

  [Test]
  public async Task SubscriptionNameFor_IsTheQueueTheTransportBindsAsync() {
    var support = new RabbitMQBrokerExclusionSupport(new RabbitMQOptions());

    await Assert.That(support.TransportName).IsEqualTo("RabbitMQ");
    await Assert.That(support.SubscriptionNameFor("OrderService", "myapp.orders.events"))
      .IsEqualTo("OrderService-myapp.orders.events");
  }

  [Test]
  public async Task SubscriptionNameFor_DefaultQueueName_IsThatQueueAsync() {
    var support = new RabbitMQBrokerExclusionSupport(new RabbitMQOptions { DefaultQueueName = "shared-queue" });

    await Assert.That(support.SubscriptionNameFor("OrderService", "myapp.orders.events")).IsEqualTo("shared-queue");
  }

  [Test]
  public async Task AddRabbitMQTransport_RegistersItsExclusionSupportAsync() {
    var services = new ServiceCollection();
    services.AddRabbitMQTransport("amqp://guest:guest@broker.example:5672/", options => options.DefaultQueueName = "configured-queue");

    var support = services.BuildServiceProvider().GetRequiredService<IBrokerExclusionSupport>();

    await Assert.That(support).IsTypeOf<RabbitMQBrokerExclusionSupport>();
    await Assert.That(support.SubscriptionNameFor("OrderService", "t")).IsEqualTo("configured-queue")
      .Because("the support reads the transport's bound options");
  }
}
