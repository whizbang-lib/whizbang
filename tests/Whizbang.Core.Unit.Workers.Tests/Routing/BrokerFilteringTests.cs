// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.HealthChecks;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Tests.Routing.ExcludedEventFixtures;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;

#pragma warning disable CA1707 // Test method naming uses underscores by convention

namespace Whizbang.Core.Tests.Routing;

/// <summary>
/// Broker filtering (#2835): the mode an event subscription is converged on, the fallback to receiving every event when
/// its exclusions cannot be applied at the broker, and how that fallback is made visible (health check, counter, log) or
/// turned into a startup failure. Before this, an exclusion over Azure Service Bus's 1,024-character filter limit was
/// skipped at subscribe time and the subscription silently kept delivering everything.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Routing/TransportSubscriptionBuilder.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Transports/BrokerFilteringStatus.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/HealthChecks/BrokerFilteringHealthCheck.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerBuilderExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/TransportConsumerOptionsBinder.cs</code-under-test>
public class BrokerFilteringTests {
  private const string FIXTURE_TOPIC = "whizbang.core.tests.routing.excludedeventfixtures";
  private const string OTHER_TOPIC = "myapp.other.events";
  private const string SERVICE = "OrderService";

  // ========================================
  // OPTIONS
  // ========================================

  [Test]
  public async Task Options_ByDefault_ExcludeAndFallBackRatherThanFailAsync() {
    var options = new BrokerFilteringOptions();

    await Assert.That(options.Mode).IsEqualTo(BrokerFilteringMode.Exclude)
      .Because("the default keeps the exclusion behavior that shipped with #2175");
    await Assert.That(options.FailStartupWhenExclusionCannotApply).IsFalse();
  }

  [Test]
  public async Task TransportBrokerFiltering_SectionsDiffer_EachTransportSeesItsOwnAsync() {
    // The key is per transport, so a host running both must not get whichever section was bound last for both.
    var services = _consumerServices(new Dictionary<string, string?> {
      ["Whizbang:Transports:AzureServiceBus:BrokerFiltering:Mode"] = "ReceiveEverything",
      ["Whizbang:Transports:RabbitMQ:BrokerFiltering:FailStartupWhenExclusionCannotApply"] = "true",
    });
    TransportConfigurationSection.Register(services, "RabbitMQ");

    var filtering = services.BuildServiceProvider().GetRequiredService<TransportBrokerFiltering>();

    var serviceBus = filtering.For("AzureServiceBus");
    var rabbit = filtering.For("RabbitMQ");
    await Assert.That(serviceBus.Mode).IsEqualTo(BrokerFilteringMode.ReceiveEverything);
    await Assert.That(serviceBus.FailStartupWhenExclusionCannotApply).IsFalse();
    await Assert.That(rabbit.Mode).IsEqualTo(BrokerFilteringMode.Exclude);
    await Assert.That(rabbit.FailStartupWhenExclusionCannotApply).IsTrue();
  }

  [Test]
  public async Task TransportBrokerFiltering_NoSectionOrNoTransport_KeepsTheCodeValuesAsync() {
    var services = _consumerServices(
      before: s => s.AddSingleton(new BrokerFilteringOptions { Mode = BrokerFilteringMode.ReceiveEverything }));

    var filtering = services.BuildServiceProvider().GetRequiredService<TransportBrokerFiltering>();

    await Assert.That(filtering.For("AzureServiceBus").Mode).IsEqualTo(BrokerFilteringMode.ReceiveEverything)
      .Because("an unconfigured key keeps the value set in code");
    await Assert.That(filtering.For(null).Mode).IsEqualTo(BrokerFilteringMode.ReceiveEverything);
    await Assert.That(filtering.For("AzureServiceBus")).IsNotSameReferenceAs(filtering.For("RabbitMQ"))
      .Because("each transport binds a copy of the code values, never the shared instance");
  }

  [Test]
  [Arguments("AzureServiceBus", true)]
  [Arguments("RabbitMQ", false)]
  public async Task AddTransportConsumer_TwoTransportSections_TheConsumerUsesItsOwnTransportsAsync(string transport, bool fails) {
    // Only the Service Bus section asks to fail startup. The RabbitMQ section is registered last, which is the one a
    // shared object bound from every section would have ended up with.
    var services = _consumerServices(
      new Dictionary<string, string?> {
        ["Whizbang:Transports:AzureServiceBus:BrokerFiltering:FailStartupWhenExclusionCannotApply"] = "true",
        ["Whizbang:Transports:RabbitMQ:BrokerFiltering:FailStartupWhenExclusionCannotApply"] = "false",
      },
      routing: r => r.ExcludeEventType<NoisyEvent>());
    TransportConfigurationSection.Register(services, "RabbitMQ");
    services.AddSingleton<IBrokerExclusionSupport>(new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong, transport));
    var provider = services.BuildServiceProvider();

    if (fails) {
      await Assert.That(() => provider.GetRequiredService<TransportConsumerOptions>()).Throws<InvalidOperationException>();
    } else {
      var destination = provider.GetRequiredService<TransportConsumerOptions>().Destinations.Single(d => d.Address == FIXTURE_TOPIC);
      await Assert.That(_modeOf(destination)).IsEqualTo("ReceiveEverything");
    }
  }

  // ========================================
  // DESTINATIONS
  // ========================================

  [Test]
  public async Task BuildEventDestinations_ExclusionApplies_KeepsTheSubjectsAndCarriesExcludeAsync() {
    var support = new FakeSupport(reason: null);
    var status = new BrokerFilteringStatus();

    var destination = _fixture(_builder(new RoutingOptions().ExcludeEventType<NoisyEvent>(), support: support, status: status));

    await Assert.That(_excludedOf(destination)).IsEquivalentTo([EventSubject.For(typeof(NoisyEvent))]);
    await Assert.That(_modeOf(destination)).IsEqualTo("Exclude");
    await Assert.That(support.Checks).IsEqualTo(1);
    await Assert.That(status.GetNotApplied()).IsEmpty();
  }

  [Test]
  public async Task BuildEventDestinations_NoExclusionSupport_HandsTheSubjectsToTheTransportAsync() {
    var destination = _fixture(_builder(new RoutingOptions().ExcludeEventType<NoisyEvent>()));

    await Assert.That(_excludedOf(destination)).IsEquivalentTo([EventSubject.For(typeof(NoisyEvent))]);
    await Assert.That(_modeOf(destination)).IsEqualTo("Exclude");
  }

  [Test]
  public async Task BuildEventDestinations_NothingExcluded_CarriesTheConfiguredModeAndAsksNothingAsync() {
    var support = new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong);
    var status = new BrokerFilteringStatus();

    var destinations = _builder(new RoutingOptions(), support: support, status: status).BuildEventDestinations();

    foreach (var destination in destinations) {
      await Assert.That(_modeOf(destination)).IsEqualTo("Exclude");
      await Assert.That(_excludedOf(destination)).IsEmpty();
    }
    await Assert.That(support.Checks).IsEqualTo(0).Because("a subscription that excludes nothing has nothing to check");
    await Assert.That(status.GetNotApplied()).IsEmpty();
  }

  [Test]
  public async Task BuildEventDestinations_ReceiveEverything_CarriesNoSubjectsAsync() {
    var support = new FakeSupport(reason: null);
    var status = new BrokerFilteringStatus();
    var filtering = new BrokerFilteringOptions { Mode = BrokerFilteringMode.ReceiveEverything };

    var destination = _fixture(_builder(
      new RoutingOptions().ExcludeEventType<NoisyEvent>(), support: support, status: status, filtering: filtering));

    await Assert.That(_excludedOf(destination)).IsEmpty()
      .Because("ReceiveEverything converges the subscription on its match-all rule; the receive boundary filters");
    await Assert.That(_modeOf(destination)).IsEqualTo("ReceiveEverything");
    await Assert.That(support.Checks).IsEqualTo(0);
    await Assert.That(status.GetNotApplied()).IsEmpty().Because("receiving everything was asked for, so nothing fell back");
  }

  [Test]
  public async Task BuildEventDestinations_FilterTooLong_FallsBackToReceiveEverythingAsync() {
    var support = new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong);
    var status = new BrokerFilteringStatus();
    var logger = new RecordingRoutingLogger();

    var destination = _fixture(_builder(
      new RoutingOptions().ExcludeEventType<NoisyEvent>().ExcludeEventType<ChattyEvent>(),
      support: support, status: status, logger: logger));

    await Assert.That(_excludedOf(destination)).IsEmpty()
      .Because("no partial rule: a subscription whose exclusion cannot apply receives everything, explicitly");
    await Assert.That(_modeOf(destination)).IsEqualTo("ReceiveEverything");
    var entry = status.GetNotApplied().Single();
    await Assert.That(entry.Transport).IsEqualTo("Fake");
    await Assert.That(entry.Topic).IsEqualTo(FIXTURE_TOPIC);
    await Assert.That(entry.Subscription).IsEqualTo($"{SERVICE}~{FIXTURE_TOPIC}");
    await Assert.That(entry.Reason).IsEqualTo(BrokerExclusionNotAppliedReason.FilterTooLong);
    await Assert.That(entry.ExcludedCount).IsEqualTo(2);
    await Assert.That(entry.IsDegraded).IsTrue();
    await Assert.That(logger.Has(LogLevel.Warning, "FilterTooLong")).IsTrue();
    await Assert.That(logger.Has(LogLevel.Warning, FIXTURE_TOPIC)).IsTrue();
  }

  [Test]
  public async Task BuildEventDestinations_AbsorbedTopicWithNoTransportKnown_FallsBackAsync() {
    var status = new BrokerFilteringStatus();
    var logger = new RecordingRoutingLogger();

    // No transport support registered: the transport and subscription are named as well as they can be.
    var destination = _fixture(_builder(
      new RoutingOptions().AbsorbNamespaces(FIXTURE_TOPIC).ExcludeEventType<NoisyEvent>(),
      status: status, logger: logger));

    await Assert.That(_excludedOf(destination)).IsEmpty()
      .Because("every event on an absorbed namespace is stored, so none of them is excluded at the broker");
    await Assert.That(_modeOf(destination)).IsEqualTo("ReceiveEverything");
    var entry = status.GetNotApplied().Single();
    await Assert.That(entry.Reason).IsEqualTo(BrokerExclusionNotAppliedReason.AbsorbedNamespace);
    await Assert.That(entry.Transport).IsEqualTo("unknown");
    await Assert.That(entry.Subscription).IsEqualTo(SERVICE);
    await Assert.That(logger.Has(LogLevel.Warning, "AbsorbedNamespace")).IsTrue();
  }

  [Test]
  public async Task BuildEventDestinations_AbsorbedTopicOnATransportThatExcludes_IsAbsorbedNamespaceAsync() {
    var status = new BrokerFilteringStatus();

    _ = _fixture(_builder(
      new RoutingOptions().AbsorbNamespaces(FIXTURE_TOPIC).ExcludeEventType<NoisyEvent>(),
      support: new FakeSupport(reason: null), status: status));

    await Assert.That(status.GetNotApplied().Single().Reason).IsEqualTo(BrokerExclusionNotAppliedReason.AbsorbedNamespace);
  }

  [Test]
  public async Task BuildEventDestinations_AbsorbedTopicOnATransportWithoutBrokerExclusion_IsReportedAsSuchAsync() {
    // RabbitMQ never excludes at the broker, absorbed namespace or not: it is Healthy, logged at Information, and never
    // fails startup, whatever the topic.
    var status = new BrokerFilteringStatus();
    var logger = new RecordingRoutingLogger();
    var builder = _builder(
      new RoutingOptions().AbsorbNamespaces(FIXTURE_TOPIC).ExcludeEventType<NoisyEvent>(),
      support: new FakeSupport(BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion, "RabbitMQ"),
      status: status, logger: logger,
      filtering: new BrokerFilteringOptions { FailStartupWhenExclusionCannotApply = true });

    var destination = _fixture(builder);

    await Assert.That(_excludedOf(destination)).IsEmpty();
    var entry = status.GetNotApplied().Single();
    await Assert.That(entry.Reason).IsEqualTo(BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion);
    await Assert.That(entry.IsDegraded).IsFalse();
    await Assert.That(logger.Has(LogLevel.Information, "TransportHasNoBrokerExclusion")).IsTrue();
    await Assert.That(logger.Has(LogLevel.Warning, "AbsorbedNamespace")).IsFalse();
  }

  [Test]
  public async Task BuildEventDestinations_TransportHasNoBrokerExclusion_IsRecordedAsInformationAsync() {
    var status = new BrokerFilteringStatus();
    var logger = new RecordingRoutingLogger();
    var filtering = new BrokerFilteringOptions { FailStartupWhenExclusionCannotApply = true };

    var destination = _fixture(_builder(
      new RoutingOptions().ExcludeEventType<NoisyEvent>(),
      support: new FakeSupport(BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion),
      status: status, logger: logger, filtering: filtering));

    await Assert.That(_excludedOf(destination)).IsEmpty();
    await Assert.That(_modeOf(destination)).IsEqualTo("ReceiveEverything");
    var entry = status.GetNotApplied().Single();
    await Assert.That(entry.IsDegraded).IsFalse()
      .Because("a transport that never filters at the broker is working as designed, and never fails startup");
    await Assert.That(logger.Has(LogLevel.Information, "TransportHasNoBrokerExclusion")).IsTrue();
    await Assert.That(logger.Has(LogLevel.Warning, "TransportHasNoBrokerExclusion")).IsFalse();
  }

  [Test]
  public async Task BuildEventDestinations_FailStartup_FilterTooLong_ThrowsNamingTheTopicAndReasonAsync() {
    var status = new BrokerFilteringStatus();
    var builder = _builder(
      new RoutingOptions().ExcludeEventType<NoisyEvent>(),
      support: new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong),
      status: status,
      filtering: new BrokerFilteringOptions { FailStartupWhenExclusionCannotApply = true });

    var thrown = await Assert.That(() => builder.BuildEventDestinations()).Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(FIXTURE_TOPIC);
    await Assert.That(thrown.Message).Contains("FilterTooLong");
    await Assert.That(thrown.Message).Contains("Whizbang:Transports:Fake:BrokerFiltering:FailStartupWhenExclusionCannotApply");
    await Assert.That(status.GetNotApplied().Count).IsEqualTo(1).Because("the failure is still recorded before startup fails");
  }

  [Test]
  public async Task BuildEventDestinations_FailStartup_AbsorbedTopicWithNoTransportKnown_ThrowsAsync() {
    // A builder composed without a transport's support or a status record still refuses to start when asked to.
    var builder = _builder(
      new RoutingOptions().AbsorbNamespaces(FIXTURE_TOPIC).ExcludeEventType<NoisyEvent>(),
      filtering: new BrokerFilteringOptions { FailStartupWhenExclusionCannotApply = true });

    var thrown = await Assert.That(() => builder.BuildEventDestinations()).Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("AbsorbedNamespace");
    await Assert.That(thrown.Message).Contains("Whizbang:Transports:<transport>:BrokerFiltering:FailStartupWhenExclusionCannotApply");
  }

  // ========================================
  // STATUS AND COUNTER
  // ========================================

  [Test]
  public async Task RecordNotApplied_CountsEachSubscriptionTagged_AndKeepsTheLatestEntryAsync() {
    await using var provider = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = provider.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    var metrics = new TransportMetrics(new WhizbangMetrics(factory));
    using var collector = new MetricCollector<long>(factory, TransportMetrics.METER_NAME, "whizbang.transport.exclusion_not_applied");
    var status = new BrokerFilteringStatus(metrics);

    status.RecordNotApplied(new BrokerFilteringStatus.Entry("AzureServiceBus", "t1", "s1", BrokerExclusionNotAppliedReason.FilterTooLong, 60));
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("AzureServiceBus", "t1", "s1", BrokerExclusionNotAppliedReason.FilterTooLong, 61));
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("RabbitMQ", "t2", "s2", BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion, 1));
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("AzureServiceBus", "t3", "s3", BrokerExclusionNotAppliedReason.AbsorbedNamespace, 1));

    await Assert.That(status.GetNotApplied().Count).IsEqualTo(3).Because("one entry per subscription; a rebuild replaces it");
    await Assert.That(status.GetNotApplied().Single(e => e.Topic == "t1").ExcludedCount).IsEqualTo(61);
    collector.RecordObservableInstruments();
    var tags = collector.GetMeasurementSnapshot()
      .Where(m => m.Value > 0)
      .Select(m => $"{m.Tags["transport"]}|{m.Tags["topic"]}|{m.Tags["subscription"]}|{m.Tags["reason"]}={m.Value}")
      .Order(StringComparer.Ordinal)
      .ToArray();
    await Assert.That(tags).IsEquivalentTo([
      "AzureServiceBus|t1|s1|filter_too_long=2",
      "AzureServiceBus|t3|s3|absorbed_namespace=1",
      "RabbitMQ|t2|s2|transport_has_no_broker_exclusion=1",
    ]);
  }

  [Test]
  public async Task RecordNotApplied_WithoutMetrics_StillRecordsAsync() {
    var status = new BrokerFilteringStatus();

    status.RecordNotApplied(new BrokerFilteringStatus.Entry("AzureServiceBus", "t", "s", BrokerExclusionNotAppliedReason.FilterTooLong, 2));

    await Assert.That(status.GetNotApplied().Count).IsEqualTo(1);
  }

  // ========================================
  // HEALTH
  // ========================================

  [Test]
  public async Task Health_NothingRecorded_IsHealthyAsync() {
    var result = await new BrokerFilteringHealthCheck(new BrokerFilteringStatus()).CheckHealthAsync(new HealthCheckContext());

    await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
    await Assert.That(result.Data).IsEmpty();
  }

  [Test]
  public async Task Health_TransportWithoutBrokerExclusion_IsHealthyAndListsItAsync() {
    var status = new BrokerFilteringStatus();
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("RabbitMQ", "orders", "svc-orders", BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion, 3));

    var result = await new BrokerFilteringHealthCheck(status).CheckHealthAsync(new HealthCheckContext());

    await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy);
    await Assert.That(result.Description!).Contains("receive boundary");
    await Assert.That((string)result.Data["RabbitMQ:orders/svc-orders"]).Contains("TransportHasNoBrokerExclusion");
  }

  [Test]
  public async Task Health_ExclusionFellBack_IsDegradedNamingTopicSubscriptionAndReasonAsync() {
    var status = new BrokerFilteringStatus();
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("AzureServiceBus", "orders", "svc-orders", BrokerExclusionNotAppliedReason.FilterTooLong, 60));
    status.RecordNotApplied(new BrokerFilteringStatus.Entry("RabbitMQ", "jobs", "svc-jobs", BrokerExclusionNotAppliedReason.TransportHasNoBrokerExclusion, 1));

    var result = await new BrokerFilteringHealthCheck(status).CheckHealthAsync(new HealthCheckContext());

    await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
    await Assert.That(result.Description!).Contains("orders/svc-orders");
    await Assert.That(result.Description!).Contains("FilterTooLong");
    await Assert.That(result.Description!).DoesNotContain("jobs/svc-jobs");
    await Assert.That((string)result.Data["AzureServiceBus:orders/svc-orders"]).Contains("60");
    await Assert.That(result.Data.ContainsKey("RabbitMQ:jobs/svc-jobs")).IsTrue();
  }

  // ========================================
  // COMPOSITION
  // ========================================

  [Test]
  public async Task AddTransportConsumer_RegistersTheBrokerFilteringHealthCheckOnceAsync() {
    var services = _consumerServices();
    services.AddWhizbang().AddTransportConsumer();

    var registrations = services.BuildServiceProvider()
      .GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
      .Where(r => r.Name == BrokerFilteringHealthCheck.NAME)
      .ToList();

    await Assert.That(registrations.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AddTransportConsumer_TheBrokerFilteringCheck_ToleratesAnAbsentStatusAsync() {
    var registration = _consumerServices().BuildServiceProvider()
      .GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
      .Single(r => r.Name == BrokerFilteringHealthCheck.NAME);

    var result = await registration.Factory(new ServiceCollection().BuildServiceProvider())
      .CheckHealthAsync(new HealthCheckContext { Registration = registration });

    await Assert.That(result.Status).IsEqualTo(HealthStatus.Healthy)
      .Because("a partly composed host gets a check that reports, not one that throws");
  }

  [Test]
  public async Task AddTransportConsumer_ExclusionCannotApply_IsVisibleInTheHealthCheckAsync() {
    var services = _consumerServices(routing: r => r.ExcludeEventType<NoisyEvent>());
    services.AddSingleton<IBrokerExclusionSupport>(new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong));
    var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<TransportConsumerOptions>();
    var registration = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
      .Single(r => r.Name == BrokerFilteringHealthCheck.NAME);
    var result = await registration.Factory(provider).CheckHealthAsync(new HealthCheckContext { Registration = registration });

    var destination = options.Destinations.Single(d => d.Address == FIXTURE_TOPIC);
    await Assert.That(_excludedOf(destination)).IsEmpty();
    await Assert.That(result.Status).IsEqualTo(HealthStatus.Degraded);
    await Assert.That(result.Description!).Contains(FIXTURE_TOPIC);
  }

  [Test]
  public async Task AddTransportConsumer_FailStartupConfigured_FailsWhenTheConsumerOptionsResolveAsync() {
    var services = _consumerServices(
      new Dictionary<string, string?> {
        ["Whizbang:Transports:AzureServiceBus:BrokerFiltering:FailStartupWhenExclusionCannotApply"] = "true",
      },
      routing: r => r.ExcludeEventType<NoisyEvent>());
    // The consumer reads its own transport's section: the support names the transport the section is for.
    services.AddSingleton<IBrokerExclusionSupport>(
      new FakeSupport(BrokerExclusionNotAppliedReason.FilterTooLong, "AzureServiceBus"));
    var provider = services.BuildServiceProvider();

    var thrown = await Assert.That(() => provider.GetRequiredService<TransportConsumerOptions>())
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("FilterTooLong");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AddTransportSubscriptionBuilder_UsesTheRegisteredTransportsOwnSectionAsync(bool supportRegistered) {
    // The builder registration resolves broker filtering the way the transport consumer does: from the section of the
    // transport whose exclusion support is registered, and from the code values when none is.
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Transports:AzureServiceBus:BrokerFiltering:Mode"] = "ReceiveEverything",
    }).Build());
    services.AddLogging();
    services.AddWhizbang().WithRouting(r => r.ExcludeEventType<NoisyEvent>());
    services.AddTransportSubscriptionBuilder(SERVICE);
    services.AddSingleton<IEventNamespaceRegistry>(new FixedEventNamespaces([FIXTURE_TOPIC]));
    services.AddSingleton<IReceptorRegistryQuery>(new NothingConsumed());
    var support = new FakeSupport(reason: null, "AzureServiceBus");
    if (supportRegistered) {
      services.AddSingleton<IBrokerExclusionSupport>(support);
    }

    var builder = services.BuildServiceProvider().GetRequiredService<TransportSubscriptionBuilder>();

    await Assert.That(builder.ExclusionSupport).IsEqualTo(supportRegistered ? support : null);
    await Assert.That(builder.BrokerFiltering!.Mode)
      .IsEqualTo(supportRegistered ? BrokerFilteringMode.ReceiveEverything : BrokerFilteringMode.Exclude);
    await Assert.That(_modeOf(_fixture(builder)))
      .IsEqualTo(supportRegistered ? "ReceiveEverything" : "Exclude");
  }

  // ========================================
  // HELPERS
  // ========================================

  private static TransportDestination _fixture(TransportSubscriptionBuilder builder) =>
    builder.BuildEventDestinations().Single(d => d.Address == FIXTURE_TOPIC);

  private static TransportSubscriptionBuilder _builder(
      RoutingOptions options,
      IBrokerExclusionSupport? support = null,
      BrokerFilteringStatus? status = null,
      ILogger? logger = null,
      BrokerFilteringOptions? filtering = null) {
    var discovery = new EventSubscriptionDiscovery(Options.Create(options), new FixedEventNamespaces([FIXTURE_TOPIC, OTHER_TOPIC]));
    return new TransportSubscriptionBuilder(
      Options.Create(options), discovery, SERVICE, options.InboxStrategy, new NothingConsumed(),
      new FixedMessageCatalog(true, typeof(NoisyEvent), typeof(ChattyEvent)), logger) {
      BrokerFiltering = filtering,
      ExclusionSupport = support,
      FilteringStatus = status,
    };
  }

  private static ServiceCollection _consumerServices(
      Dictionary<string, string?>? configuration = null,
      Action<RoutingOptions>? routing = null,
      Action<IServiceCollection>? before = null) {
    var services = new ServiceCollection();
    before?.Invoke(services);
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build());
    services.AddLogging();
    TransportConfigurationSection.Register(services, "AzureServiceBus");
    services.AddWhizbang()
      .WithRouting(r => routing?.Invoke(r))
      .AddTransportConsumer();
    services.AddSingleton<IEventNamespaceRegistry>(new FixedEventNamespaces([FIXTURE_TOPIC]));
    services.AddSingleton<IReceptorRegistryQuery>(new NothingConsumed());
    return services;
  }

  private static string[] _excludedOf(TransportDestination destination) =>
    [.. destination.Metadata![TransportSubscriptionBuilder.ExcludedEventSubjectsMetadataKey].EnumerateArray()
      .Select(e => e.GetString()!)];

  private static string? _modeOf(TransportDestination destination) =>
    destination.Metadata!.TryGetValue(TransportSubscriptionBuilder.BrokerFilteringModeMetadataKey, out var mode)
      ? mode.GetString()
      : null;

  /// <summary>A transport's exclusion support answering one fixed reason, counting how often it was asked.</summary>
  private sealed class FakeSupport(BrokerExclusionNotAppliedReason? reason, string transportName = "Fake") : IBrokerExclusionSupport {
    public int Checks { get; private set; }

    public string TransportName => transportName;

    public string SubscriptionNameFor(string subscriberName, string topic) => $"{subscriberName}~{topic}";

    public BrokerExclusionNotAppliedReason? WhyExclusionCannotApply(IReadOnlyList<string> excludedSubjects) {
      Checks++;
      return reason;
    }
  }

  private sealed class FixedEventNamespaces(IEnumerable<string> namespaces) : IEventNamespaceRegistry {
    private readonly HashSet<string> _namespaces = new(namespaces, StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> GetPerspectiveEventNamespaces() => _namespaces;
    public IReadOnlySet<string> GetReceptorEventNamespaces() => new HashSet<string>();
    public IReadOnlySet<string> GetAllEventNamespaces() => _namespaces;
  }

  private sealed class NothingConsumed : IReceptorRegistryQuery {
    public bool HasReceptors(LifecycleStage stage, string messageType) => false;
    public bool HasInboxHandler(string messageType) => false;
    public bool HasAnyConsumer(string messageType) => false;
    public IReadOnlyList<HandledMessageInfo> GetHandledMessages() => [];
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() => [];
  }
}
