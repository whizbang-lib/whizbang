// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Routing;

#pragma warning disable CA1707 // Identifiers should not contain underscores (test method names use underscores by convention)

namespace Whizbang.Transports.RabbitMQ.Tests;

/// <summary>
/// Tests for the manifest-driven DARK provisioning path of
/// <see cref="RabbitMQInfrastructureProvisioner"/> (topology arc phase 5): exchange per
/// manifest topic, queue + binding per subscription (queue name <c>{service}-{exchange}</c> —
/// the transport's convention), idempotent via the per-process cache with declare-counters
/// asserted bounded, and the ownership drift probe (exchange exists without our queue) flagged
/// on owned command inboxes.
/// </summary>
public class RabbitMQInfrastructureProvisionerManifestTests {
  private const string SERVICE_NAME = "order-service";

  private static TopologyManifest _namespaceManifest() {
    var context = new InboxSubscriptionContext(
      SERVICE_NAME,
      new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "myapp.orders.commands" },
      [new HandledMessageInfo("MyApp.Orders.Commands.CreateOrder", "myapp.orders.commands", MessageKind.Command)]);
    return TopologyManifestBuilder.Build(
      new SharedTopicOutboxStrategy(), new NamespaceInboxStrategy(), context, []);
  }

  private static TopologyManifest _sharedDefaultManifest() {
    var context = new InboxSubscriptionContext(
      SERVICE_NAME,
      new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "myapp.orders.commands" },
      [new HandledMessageInfo("MyApp.Orders.Commands.CreateOrder", "myapp.orders.commands", MessageKind.Command)]);
    return TopologyManifestBuilder.Build(
      new SharedTopicOutboxStrategy(), new SharedTopicInboxStrategy(), context, []);
  }

  private static (RabbitMQInfrastructureProvisioner Provisioner, FakeChannel Channel, TopologyDriftState Drift)
      _fixture(RabbitMQOptions? options = null, FakeChannel? channel = null) {
    var fakeChannel = channel ?? new FakeChannel();
    var connection = new FakeConnection(() => Task.FromResult<IChannel>(fakeChannel));
    var channelPool = new RabbitMQChannelPool(connection, maxChannels: 10);
    var driftState = new TopologyDriftState();
    var provisioner = new RabbitMQInfrastructureProvisioner(
      channelPool,
      NullLogger<RabbitMQInfrastructureProvisioner>.Instance,
      options,
      driftState);
    return (provisioner, fakeChannel, driftState);
  }

  [Test]
  public async Task ProvisionManifest_PublishOnlyCommandInboxEntities_AreNeverDeclaredByThePublisherAsync() {
    // Phase 6: a publisher whose manifest names a FLIPPED command inbox as a publish
    // destination must NOT declare the exchange — only the handling service does (dark
    // provisioning). A publisher-declared, bindingless inbox exchange would turn
    // "no subscriber provisioned" into a silent broker-side drop instead of the loud
    // UnroutableDestinationException the flip guarantees.
    var (provisioner, channel, _) = _fixture();
    var routingOptions = new RoutingOptions()
      .RouteCommandNamespaceToInbox(typeof(TestMessage).Namespace!);
    var context = new InboxSubscriptionContext(
      SERVICE_NAME, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);
    var manifest = TopologyManifestBuilder.Build(
      new NamespaceOutboxStrategy(routingOptions),
      new SharedTopicInboxStrategy(),
      context,
      [
        new MessageTypeCatalogEntry(typeof(TestMessage), typeof(TestMessage).FullName!, "command", null),
        new MessageTypeCatalogEntry(typeof(TestMessage), typeof(TestMessage).FullName!, "event", null)
      ]);
    var flippedEntity = CommandInboxNaming.TopicFor(typeof(TestMessage).Namespace!);

    await provisioner.ProvisionManifestAsync(manifest);

    await Assert.That(manifest.PublishDestinations.Select(d => d.Address)).Contains(flippedEntity)
      .Because("precondition: the manifest really does name the flipped entity as a publish destination");
    await Assert.That(channel.DeclaredExchanges.Select(e => e.Exchange)).DoesNotContain(flippedEntity);
    // Everything else still provisions exactly as before (event exchange + subscription exchange).
    await Assert.That(channel.DeclaredExchanges.Select(e => e.Exchange))
      .Contains(typeof(TestMessage).Namespace!.ToLowerInvariant());
    await Assert.That(channel.DeclaredExchanges.Select(e => e.Exchange)).Contains("inbox");
  }

  [Test]
  public async Task ProvisionManifest_DeclaresExchangeQueueAndBindingPerSubscriptionAsync() {
    // Arrange
    var (provisioner, channel, _) = _fixture();

    // Act
    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    // Assert - per-namespace inbox: exchange + "{service}-{exchange}" queue + binding
    await Assert.That(channel.DeclaredExchanges.Select(e => e.Exchange))
      .Contains("inbox.myapp.orders.commands");
    await Assert.That(channel.ExistingQueues)
      .Contains($"{SERVICE_NAME}-inbox.myapp.orders.commands");
    await Assert.That(channel.QueueBindings.Select(b => (b.Queue, b.Exchange)))
      .Contains(($"{SERVICE_NAME}-inbox.myapp.orders.commands", "inbox.myapp.orders.commands"));
    // ...and the system broadcast inbox binds its routing patterns
    await Assert.That(channel.QueueBindings
        .Where(b => b.Exchange == "inbox.whizbang")
        .Select(b => b.RoutingKey))
      .Contains("whizbang.core.minting.#");
  }

  /// <summary>
  /// #3539: with <see cref="RabbitMQOptions.DefaultQueueName"/> set, the transport consumes that queue for every
  /// exchange, so the provisioner must declare and bind that queue. It used to declare <c>{service}-{exchange}</c>
  /// whatever the option said: a bound queue nobody consumed, and the consumed queue left to the transport.
  /// </summary>
  [Test]
  public async Task ProvisionManifest_WithADefaultQueueName_DeclaresTheQueueTheTransportConsumesAsync() {
    const string defaultQueue = "orders-queue";
    var options = new RabbitMQOptions { DefaultQueueName = defaultQueue };
    var (provisioner, channel, _) = _fixture(options);
    var manifest = _namespaceManifest();

    await provisioner.ProvisionManifestAsync(manifest);

    foreach (var exchange in manifest.Subscriptions.Select(s => s.Topic)) {
      var consumed = Whizbang.Contracts.TransportNames.RabbitMqQueue(options.DefaultQueueName, SERVICE_NAME, exchange);
      await Assert.That(consumed).IsEqualTo(defaultQueue).Because("precondition: the transport consumes the default queue");
      await Assert.That(channel.QueueBindings.Select(b => (b.Queue, b.Exchange))).Contains((consumed, exchange))
        .Because($"the queue consumed from {exchange} is the queue provisioned for it");
    }
    await Assert.That(channel.ExistingQueues.Where(q => q.StartsWith(SERVICE_NAME + "-", StringComparison.Ordinal) && !q.EndsWith(".dlq", StringComparison.Ordinal))).IsEmpty()
      .Because("no queue is declared under a name the transport does not consume");
  }

  [Test]
  public async Task ProvisionManifest_QueueArguments_MatchTransportConventionAsync() {
    // Args parity lock: the transport declares subscription queues with the dead-letter
    // exchange argument (AutoDeclareDeadLetterExchange default true) — a DARK-provisioned
    // queue with DIFFERENT args would make the later subscribe-time declare fail with
    // PRECONDITION_FAILED. Shared code path, locked here.
    var (provisioner, channel, _) = _fixture();

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    var queueName = $"{SERVICE_NAME}-inbox.myapp.orders.commands";
    var arguments = channel.QueueDeclareArgumentsByQueue[queueName];
    await Assert.That(arguments!.ContainsKey("x-dead-letter-exchange")).IsTrue();
    await Assert.That((string)arguments["x-dead-letter-exchange"]!)
      .IsEqualTo("inbox.myapp.orders.commands.dlx.direct");
    await Assert.That((string)arguments["x-dead-letter-routing-key"]!)
      .IsEqualTo($"{queueName}.dlq")
      .Because("each queue dead-letters on its own DLQ's key, so no other subscriber's DLQ receives it (#2421)");
  }

  [Test]
  public async Task ProvisionManifest_SecondCall_PerformsZeroDeclaresAsync() {
    // Idempotence lock: re-provisioning the same manifest must hit the existence cache.
    var (provisioner, channel, _) = _fixture();
    var manifest = _namespaceManifest();

    await provisioner.ProvisionManifestAsync(manifest);
    var declaresAfterFirstBoot = channel.TotalDeclareOpCount;

    await provisioner.ProvisionManifestAsync(manifest);

    await Assert.That(channel.TotalDeclareOpCount).IsEqualTo(declaresAfterFirstBoot)
      .Because("re-provisioning the same manifest must not touch the broker");
  }

  [Test]
  public async Task ProvisionManifest_BootDeclareCount_BoundedAsync() {
    // Boot budget lock: declares stay linear in entity count — per subscription at most
    // 1 exchange (+1 DLX exchange) + 1 queue (+1 DLQ queue) + bindings (patterns + 1 DLQ),
    // plus 2 passive probes per owned command inbox, plus 1 exchange per publish destination.
    var (provisioner, channel, _) = _fixture();
    var manifest = _namespaceManifest();

    await provisioner.ProvisionManifestAsync(manifest);

    var subscriptionCount = manifest.Subscriptions.Count;
    var patternBindings = manifest.Subscriptions.Sum(s =>
      s.Metadata?.TryGetValue("RoutingPatterns", out var p) == true && p is IReadOnlyList<string> list
        ? Math.Max(list.Count, 1)
        : 1);
    var ownedInboxCount = manifest.Subscriptions.Count(s =>
      s.Metadata?.ContainsKey(NamespaceInboxStrategy.OwnedCommandInboxMetadataKey) == true);
    var publishTopics = manifest.PublishDestinations.Select(d => d.Address).Distinct().Count();
    var budget = publishTopics
      + (subscriptionCount * 2 * 2)      // exchange + DLX, queue + DLQ
      + patternBindings + subscriptionCount // pattern bindings + DLQ binding
      + (ownedInboxCount * 2);           // passive probe pair
    await Assert.That(channel.TotalDeclareOpCount).IsLessThanOrEqualTo(budget)
      .Because($"boot declares must stay within {budget} for {subscriptionCount} subscriptions");
  }

  [Test]
  public async Task ProvisionManifest_ExplicitPatterns_UnbindTheLegacyMatchAllBindingAsync() {
    // #2089: a command inbox queue declared before its type filter was bound with '#', and binding the exact types
    // beside it changes nothing: the queue keeps receiving every command. Explicit patterns remove the '#' binding.
    var channel = new FakeChannel();
    var (provisioner, _, _) = _fixture(channel: channel);

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    var queue = $"{SERVICE_NAME}-inbox.myapp.orders.commands";
    await Assert.That(channel.QueueUnbindings).Contains((queue, "inbox.myapp.orders.commands", "#"));
    await Assert.That(channel.QueueBindings).DoesNotContain((queue, "inbox.myapp.orders.commands", "#"));
  }

  [Test]
  public async Task ProvisionManifest_MatchAllSubscription_KeepsItsMatchAllBindingAsync() {
    // The service's own control inbox has no filter: its '#' binding is the subscription, never unbound.
    var channel = new FakeChannel();
    var (provisioner, _, _) = _fixture(channel: channel);

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    var control = "inbox.whizbang.service." + SERVICE_NAME.ToLowerInvariant();
    await Assert.That(channel.QueueBindings.Any(b => b.Exchange == control && b.RoutingKey == "#")).IsTrue();
    await Assert.That(channel.QueueUnbindings.Any(u => u.Exchange == control)).IsFalse();
  }

  [Test]
  public async Task ProvisionManifest_CommandInboxExchangeExistsWithoutOurQueue_IsNotDriftAsync() {
    // #2089: command inbox subscriptions bind exactly the command types each service handles, so a second service
    // handling some commands of the namespace legitimately declares the exchange first. AMQP cannot list another
    // queue's bindings, so "the exchange already existed" cannot tell a type-filtered subscriber from a match-all one,
    // and it is no longer drift: it is logged, never recorded, and health is not degraded on it.
    var channel = new FakeChannel {
      ExistingExchanges = { "inbox.myapp.orders.commands" }
    };
    var (provisioner, _, driftState) = _fixture(channel: channel);

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    await Assert.That(driftState.HasDrift).IsFalse();
  }

  [Test]
  public async Task ProvisionManifest_OwnedInboxExchangeAndOurQueueExist_NoDriftAsync() {
    // A previous boot of THIS service created both — not drift.
    var channel = new FakeChannel {
      ExistingExchanges = { "inbox.myapp.orders.commands" },
      ExistingQueues = { $"{SERVICE_NAME}-inbox.myapp.orders.commands" }
    };
    var (provisioner, _, driftState) = _fixture(channel: channel);

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    await Assert.That(driftState.HasDrift).IsFalse();
  }

  [Test]
  public async Task ProvisionManifest_FreshEntities_NoDriftAsync() {
    // First boot ever: nothing exists — the probe must not flag the normal path.
    var (provisioner, _, driftState) = _fixture();

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    await Assert.That(driftState.HasDrift).IsFalse();
  }

  [Test]
  public async Task ProvisionManifest_SharedEntities_NeverDriftProbedAsync() {
    // The shared inbox and system broadcast inbox legitimately pre-exist with other services'
    // queues — only owned per-namespace command inboxes are probed.
    var channel = new FakeChannel {
      ExistingExchanges = { "inbox", "inbox.whizbang" }
    };
    var (provisioner, _, driftState) = _fixture(channel: channel);

    await provisioner.ProvisionManifestAsync(_namespaceManifest());

    await Assert.That(driftState.HasDrift).IsFalse()
      .Because("pre-existing shared entities are the normal topology, not an ownership violation");
  }

  [Test]
  public async Task ProvisionManifest_DefaultSharedStrategy_DeclaresExactlyTodaysEntitiesAsync() {
    // DARK guarantee: an existing consumer on the DEFAULT shared strategy gets ZERO new
    // entities — the shared inbox exchange/queue/bindings (+DLX/DLQ) and publish exchanges.
    var (provisioner, channel, _) = _fixture();

    await provisioner.ProvisionManifestAsync(_sharedDefaultManifest());

    var exchanges = channel.DeclaredExchanges.Select(e => e.Exchange).Distinct().ToList();
    foreach (var exchange in exchanges) {
      await Assert.That(exchange.StartsWith("inbox.", StringComparison.Ordinal)
          && !exchange.StartsWith("inbox.dlx", StringComparison.Ordinal)).IsFalse()
        .Because($"'{exchange}' — zero new (namespace-shaped) entities for existing consumers");
    }
    await Assert.That(exchanges).Contains("inbox");
    await Assert.That(channel.ExistingQueues).Contains($"{SERVICE_NAME}-inbox");
  }

  [Test]
  public async Task ProvisionManifest_RetirementManifest_SharedInboxReceivesZeroDeclaresAsync() {
    // Phase 7: under full flip + retirement the manifest carries zero shared-inbox
    // references, so the provisioner never touches the legacy entity — no exchange declare
    // (not even its DLX), no queue, no binding. The per-namespace inbox and the system
    // broadcast inbox still provision exactly as phase 5 shipped them.
    var (provisioner, channel, _) = _fixture();
    var options = new RoutingOptions().RouteAllCommandNamespacesToInbox().RetireSharedInbox();
    var context = new InboxSubscriptionContext(
      SERVICE_NAME,
      new HashSet<string>(StringComparer.OrdinalIgnoreCase),
      [new HandledMessageInfo("MyApp.Orders.Commands.CreateOrder", "myapp.orders.commands", MessageKind.Command)]);
    var manifest = TopologyManifestBuilder.Build(
      new NamespaceOutboxStrategy(options), new NamespaceInboxStrategy(options), context, []);

    await provisioner.ProvisionManifestAsync(manifest);

    var exchanges = channel.DeclaredExchanges.Select(e => e.Exchange).Distinct().ToList();
    await Assert.That(exchanges).Contains("inbox.myapp.orders.commands");
    await Assert.That(exchanges).Contains("inbox.whizbang");
    await Assert.That(exchanges).DoesNotContain("inbox")
      .Because("retirement means ZERO broker declares on the legacy shared exchange");
    await Assert.That(exchanges).DoesNotContain("inbox.dlx")
      .Because("no dead-letter shadow of the retired entity either");
    await Assert.That(channel.ExistingQueues).DoesNotContain($"{SERVICE_NAME}-inbox")
      .Because("no queue may recreate the catch-all after retirement");
    await Assert.That(channel.QueueBindings.Select(b => b.Exchange)).DoesNotContain("inbox");
  }

  [Test]
  public async Task ProvisionManifest_NullManifest_ThrowsArgumentNullExceptionAsync() {
    var (provisioner, _, _) = _fixture();

    await Assert.That(() => provisioner.ProvisionManifestAsync(null!))
      .Throws<ArgumentNullException>();
  }
}
