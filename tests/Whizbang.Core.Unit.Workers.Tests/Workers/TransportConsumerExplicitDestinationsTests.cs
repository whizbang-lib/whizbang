// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// <c>AddTransportConsumer(destinations)</c> (#3144): a host that names the destinations it consumes gets everything the
/// routed form wires (resilience options, cascader, receptor invoker, bound options, inbox channel, broker filtering and
/// its health check, the subscription health check, hosting at its startup stage and readiness), and subscribes to
/// exactly what it names. Hand-hosting the worker was the only way to name destinations before, and it skipped all of
/// that.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerBuilderExtensions.cs</code-under-test>
[Category("DependencyInjection")]
public class TransportConsumerExplicitDestinationsTests {

  private static readonly TransportDestination _products = new("products", "sub-products");
  private static readonly TransportDestination _orders = new("orders", "sub-orders");

  [Test]
  public async Task ExplicitDestinations_SubscribesToExactlyThoseEvenWithRoutingConfiguredAsync() {
    // WithRouting with the default inbox strategy derives a control inbox and the broadcast inbox, and owning a domain
    // derives more: none of them is a destination this host named.
    var services = _composition();
    var builder = new WhizbangBuilder(services);
    builder.WithRouting(routing => routing.OwnDomains("myapp.orders.commands"));

    builder.AddTransportConsumer([_products, _orders]);

    await using var provider = services.BuildServiceProvider();
    var options = provider.GetRequiredService<TransportConsumerOptions>();
    await Assert.That(options.Destinations).IsEquivalentTo([_products, _orders]);
  }

  [Test]
  public async Task ExplicitDestinations_WithoutRouting_ResolvesAsync() {
    // The routed form needs WithRouting to derive its destinations; this one derives none, so it does not.
    var services = _composition();

    new WhizbangBuilder(services).AddTransportConsumer([_products]);

    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetRequiredService<TransportConsumerOptions>().Destinations).IsEquivalentTo([_products]);
  }

  [Test]
  public async Task ExplicitDestinations_WiresEverythingTheWorkerNeeds_UnderContainerValidationAsync() {
    var services = _composition();

    new WhizbangBuilder(services).AddTransportConsumer([_products]);

    await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    var worker = provider.GetRequiredService<TransportConsumerWorker>();
    await Assert.That(provider.GetServices<IHostedService>().OfType<GatedHostedService>().Select(g => g.Service)).Contains(worker)
      .Because("the worker is hosted at its startup stage, the same instance the health check and readiness read");
    await Assert.That(provider.GetServices<IStartupReadinessContributor>()).Contains(worker);
    await Assert.That(provider.GetService<SubscriptionResilienceOptions>()).IsNotNull();
    await Assert.That(provider.GetService<IEventCascader>()).IsNotNull();
    await Assert.That(provider.GetService<MessageProcessingOptions>()).IsNotNull();
    await Assert.That(provider.GetService<TransportBatchOptions>()).IsNotNull();
    await Assert.That(provider.GetService<IInboxChannelWriter>()).IsNotNull();
    await Assert.That(provider.GetService<BrokerFilteringStatus>()).IsNotNull();
    using (var scope = provider.CreateScope()) {
      await Assert.That(scope.ServiceProvider.GetService<IReceptorInvoker>()).IsNotNull();
    }
    var checks = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations.Select(r => r.Name).ToList();
    await Assert.That(checks).Contains("subscriptions");
    await Assert.That(checks).Contains(Whizbang.Core.HealthChecks.BrokerFilteringHealthCheck.NAME);
  }

  [Test]
  public async Task ExplicitDestinations_DoesNotProvisionTheRoutedTopologyAsync() {
    // The topology manifest names the entities routing derives (inboxes, event subscriptions). Provisioning them for a
    // host that subscribes to none of them would leave subscriptions on the broker that collect messages nobody reads.
    var services = _composition();
    var builder = new WhizbangBuilder(services);
    builder.WithRouting(static _ => { });

    builder.AddTransportConsumer([_products]);

    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetService<TopologyManifest>()).IsNull();
  }

  [Test]
  public async Task ExplicitDestinations_AppliesTheConfiguration_AndAppendsAdditionalDestinationsAsync() {
    var services = _composition();
    var extra = new TransportDestination("shipping", "sub-shipping");

    new WhizbangBuilder(services).AddTransportConsumer([_products], config => {
      config.ResilienceOptions.InitialRetryAttempts = 17;
      config.AdditionalDestinations.Add(extra);
    });

    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetRequiredService<SubscriptionResilienceOptions>().InitialRetryAttempts).IsEqualTo(17);
    await Assert.That(provider.GetRequiredService<TransportConsumerOptions>().Destinations).IsEquivalentTo([_products, extra]);
  }

  [Test]
  public async Task ExplicitDestinations_AreCopiedWhenRegisteredAsync() {
    var services = _composition();
    var named = new List<TransportDestination> { _products };

    new WhizbangBuilder(services).AddTransportConsumer(named);
    named.Add(_orders);

    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetRequiredService<TransportConsumerOptions>().Destinations).IsEquivalentTo([_products]);
  }

  [Test]
  public async Task ExplicitDestinations_PerspectiveBuilder_SubscribesToExactlyThoseAndHostsTheWorkerAsync() {
    var services = _composition();
    new WhizbangBuilder(services).WithRouting(static _ => { });

    new WhizbangPerspectiveBuilder(services).AddTransportConsumer([_orders], config => config.ResilienceOptions.InitialRetryAttempts = 3);

    await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    await Assert.That(provider.GetRequiredService<TransportConsumerOptions>().Destinations).IsEquivalentTo([_orders]);
    await Assert.That(provider.GetRequiredService<SubscriptionResilienceOptions>().InitialRetryAttempts).IsEqualTo(3);
    var worker = provider.GetRequiredService<TransportConsumerWorker>();
    await Assert.That(provider.GetServices<IHostedService>().OfType<GatedHostedService>().Select(g => g.Service)).Contains(worker);
  }

  [Test]
  public async Task ExplicitDestinations_NullOrEmpty_IsRefusedAtRegistrationAsync() {
    var builder = new WhizbangBuilder(_composition());
    var perspectiveBuilder = new WhizbangPerspectiveBuilder(_composition());

    await Assert.That(() => builder.AddTransportConsumer((IEnumerable<TransportDestination>)null!)).Throws<ArgumentNullException>();
    await Assert.That(() => builder.AddTransportConsumer([])).Throws<ArgumentException>()
      .Because("a consumer that names no destination subscribes to nothing, which is never what was meant");
    await Assert.That(() => perspectiveBuilder.AddTransportConsumer((IEnumerable<TransportDestination>)null!)).Throws<ArgumentNullException>();
    await Assert.That(() => perspectiveBuilder.AddTransportConsumer([])).Throws<ArgumentException>();
    await Assert.That(() => ((WhizbangBuilder)null!).AddTransportConsumer([_products])).Throws<ArgumentNullException>();
    await Assert.That(() => ((WhizbangPerspectiveBuilder)null!).AddTransportConsumer([_products])).Throws<ArgumentNullException>();
  }

  private static ServiceCollection _composition() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider>(new TestServiceInstanceProvider());
    services.AddSingleton(new JsonSerializerOptions());
    services.AddSingleton<ISchemaReadyGate>(SchemaReadyGate.AlreadyReady());
    services.AddSingleton(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    services.AddSingleton<TransportMetrics>();
    services.AddSingleton<ITransport>(new InProcessTransport(new FakeTimeProvider()));
    return services;
  }
}
