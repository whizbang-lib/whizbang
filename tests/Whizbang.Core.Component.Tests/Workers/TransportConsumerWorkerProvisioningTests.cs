// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Testing.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Tests for TransportConsumerWorker infrastructure provisioning.
/// Verifies that owned domains are provisioned before subscriptions are created.
/// </summary>
public class TransportConsumerWorkerProvisioningTests {
  /// <summary>
  /// When a provisioner is registered and owned domains exist,
  /// provisioning should be called before subscriptions are created.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_WithProvisionerAndOwnedDomains_CallsProvisionerBeforeSubscriptionsAsync() {
    // Arrange
    var callOrder = new CallOrderRecorder();
    var provisioner = new TrackingProvisioner(callOrder);
    var transport = new TrackingTransport(callOrder);
    var ownedDomains = new HashSet<string> { "myapp.users", "myapp.orders" };

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
      new RoutingOptions().OwnDomains([.. ownedDomains])));
    var serviceProvider = services.BuildServiceProvider();

    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));

    var worker = _createWorker(transport, options, serviceProvider);

    // Act — wait on the subscription signal (the worker's last startup step), never a fixed delay:
    // under full-suite load a sleep-then-assert races the worker's ExecuteAsync and flakes.
    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    // Assert
    await Assert.That(provisioner.ProvisionedDomains).IsNotNull();
    await Assert.That(provisioner.ProvisionedDomains!.Count).IsEqualTo(2);
    await Assert.That(provisioner.ProvisionedDomains).Contains("myapp.users");
    await Assert.That(provisioner.ProvisionedDomains).Contains("myapp.orders");

    // Verify provisioning happened before subscriptions — recorded call order, not wall-clock
    // timestamps (same-tick DateTimeOffset stamps compare equal and flake an IsLessThan).
    await Assert.That(callOrder.IndexOf("provision")).IsGreaterThanOrEqualTo(0);
    await Assert.That(callOrder.IndexOf("subscribe")).IsGreaterThanOrEqualTo(0);
    await Assert.That(callOrder.IndexOf("provision")).IsLessThan(callOrder.IndexOf("subscribe"));
  }

  /// <summary>
  /// When no provisioner is registered, subscriptions should still be created.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_WithoutProvisioner_SkipsProvisioningAndSubscribesAsync() {
    // Arrange
    var transport = new TrackingTransport();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RoutingOptions()));
    var serviceProvider = services.BuildServiceProvider();

    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));

    var worker = _createWorker(transport, options, serviceProvider);

    // Act — signal-driven (see the ordering test): a fixed delay races ExecuteAsync under load.
    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    // Assert - subscriptions should still be created
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(1);
  }

  /// <summary>
  /// When owned domains is empty, provisioning should be skipped.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_WithEmptyOwnedDomains_SkipsProvisioningAsync() {
    // Arrange
    var provisioner = new TrackingProvisioner();
    var transport = new TrackingTransport();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RoutingOptions())); // Empty owned domains
    var serviceProvider = services.BuildServiceProvider();

    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));

    var worker = _createWorker(transport, options, serviceProvider);

    // Act — subscribing is the step AFTER the provisioning decision, so once the subscribe
    // signal fires the skip-provisioning assertion below is ordering-sound (no fixed delay).
    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    // Assert - provisioner should NOT have been called
    await Assert.That(provisioner.ProvisionedDomains).IsNull();
    // But subscriptions should still be created
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(1);
  }

  /// <summary>
  /// When a TopologyManifest is resolvable from DI, the worker additionally runs the
  /// manifest-driven DARK provisioning (phase 5) — before subscriptions are created.
  /// </summary>
  [Test]
  public async Task ExecuteAsync_WithManifestResolvable_CallsProvisionManifestBeforeSubscriptionsAsync() {
    // Arrange
    var callOrder = new CallOrderRecorder();
    var provisioner = new TrackingProvisioner(callOrder);
    var transport = new TrackingTransport(callOrder);
    var manifest = new Whizbang.Core.Routing.TopologyManifest("test-service", [], []);

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(manifest);
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RoutingOptions()));
    var serviceProvider = services.BuildServiceProvider();

    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));

    var worker = _createWorker(transport, options, serviceProvider);

    // Act — signal-driven (see the ordering test above)
    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    // Assert
    await Assert.That(provisioner.ProvisionedManifest).IsNotNull();
    await Assert.That(provisioner.ProvisionedManifest!.ServiceName).IsEqualTo("test-service");
    await Assert.That(callOrder.IndexOf("provision-manifest")).IsGreaterThanOrEqualTo(0);
    await Assert.That(callOrder.IndexOf("provision-manifest")).IsLessThan(callOrder.IndexOf("subscribe"))
      .Because("DARK provisioning must complete before the broker can deliver anything");
  }

  /// <summary>
  /// Without a manifest in DI, manifest provisioning is skipped — existing consumers see
  /// zero behavior change (owned-domain provisioning and subscriptions run as before).
  /// </summary>
  [Test]
  public async Task ExecuteAsync_NoManifestRegistered_SkipsManifestProvisioningAsync() {
    // Arrange
    var provisioner = new TrackingProvisioner();
    var transport = new TrackingTransport();

    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new RoutingOptions()));
    var serviceProvider = services.BuildServiceProvider();

    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));

    var worker = _createWorker(transport, options, serviceProvider);

    // Act
    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    // Assert
    await Assert.That(provisioner.ProvisionedManifest).IsNull();
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(1);
  }

  // ========================================
  // OPERATING MODE (#2712)
  // ========================================

  private static (Whizbang.Core.OperatingMode.IOperatingState State, IConfigurationRoot Configuration) _operatingState(string mode) {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:OperatingMode"] = mode }).Build();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    Whizbang.Core.OperatingMode.OperatingModeServiceCollectionExtensions.AddWhizbangOperatingState(services);
    return (services.BuildServiceProvider().GetRequiredService<Whizbang.Core.OperatingMode.IOperatingState>(), configuration);
  }

  /// <summary>
  /// Held, the consumer neither provisions nor subscribes: the transport sees no call until the capability returns. The
  /// release is recorded in the same call order, so anything before it would show.
  /// </summary>
  [Test]
  public async Task Consumer_UnderHold_NeitherProvisionsNorSubscribes_FakeTransportSeesZeroCallsAsync() {
    var callOrder = new CallOrderRecorder();
    var provisioner = new TrackingProvisioner(callOrder);
    var transport = new TrackingTransport(callOrder);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(Options.Create(new RoutingOptions().OwnDomains("myapp.users")));
    var serviceProvider = services.BuildServiceProvider();
    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));
    var (state, configuration) = _operatingState("Isolated");
    var worker = _createWorker(transport, options, serviceProvider, state);

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      // The release is recorded before it happens: a provision or subscribe recorded ahead of it was not held.
      callOrder.Record("released");
      configuration["Whizbang:OperatingMode"] = "Normal";
      configuration.Reload();
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(callOrder.IndexOf("released")).IsEqualTo(0);
    await Assert.That(callOrder.IndexOf("provision")).IsGreaterThan(0);
    await Assert.That(callOrder.IndexOf("subscribe")).IsGreaterThan(callOrder.IndexOf("provision"));
  }

  /// <summary>ReadOnly: consuming is allowed and provisioning is not, so the consumer subscribes to what exists.</summary>
  [Test]
  public async Task Consumer_ProvisioningNotAllowed_SubscribesWithoutProvisioningAsync() {
    var provisioner = new TrackingProvisioner();
    var transport = new TrackingTransport();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IInfrastructureProvisioner>(provisioner);
    services.AddSingleton(Options.Create(new RoutingOptions().OwnDomains("myapp.users")));
    var serviceProvider = services.BuildServiceProvider();
    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));
    var (state, _) = _operatingState("ReadOnly");
    var worker = _createWorker(transport, options, serviceProvider, state);

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await transport.FirstSubscribe.WaitAsync(TimeSpan.FromSeconds(10));
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(provisioner.ProvisionedDomains).IsNull();
    await Assert.That(transport.SubscribeCallCount).IsEqualTo(1);
  }

  /// <summary>A tightening after the consumer subscribed pauses its subscriptions; the loosening resumes them.</summary>
  [Test]
  public async Task Consumer_ATighteningPausesTheSubscriptions_TheLooseningResumesThemAsync() {
    var transport = new TrackingTransport();
    var serviceProvider = new ServiceCollection().TryAddWhizbangDefaults().BuildServiceProvider();
    var options = new TransportConsumerOptions();
    options.Destinations.Add(new TransportDestination("test-topic", "#"));
    var (state, _) = _operatingState("Normal");
    var worker = _createWorker(transport, options, serviceProvider, state);
    // Applied the way the engine applies it: through the consumer's registered gate. The provider only lets the gate
    // find the worker this test drives; nothing hosts it, so WHIZ502 (hosting outside AddTransportConsumer) does not apply.
#pragma warning disable WHIZ502
    var gate = new TransportConsumerWorkerGate(new ServiceCollection().AddSingleton(worker).BuildServiceProvider());
#pragma warning restore WHIZ502

    using var cts = new CancellationTokenSource();
    try {
      await worker.StartAsync(cts.Token);
      await worker.SubscriptionsReady.WaitAsync(TimeSpan.FromSeconds(10));
      var request = await ((Whizbang.Core.OperatingMode.IOperatingModeController)state).RequestAsync("Isolated", "drill", "operator-1");
      await gate.ApplyAsync(state.Current, CancellationToken.None);
      await Assert.That(transport.LastSubscription!.Paused).IsTrue();

      _ = await ((Whizbang.Core.OperatingMode.IOperatingModeController)state).ReleaseAsync(request.RequestId, "over", "operator-1");
      await gate.ApplyAsync(state.Current, CancellationToken.None);
      await Assert.That(transport.LastSubscription.Paused).IsFalse();
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
  }

  // ========================================
  // HELPER METHODS
  // ========================================

  private static TransportConsumerWorker _createWorker(
      ITransport transport,
      TransportConsumerOptions options,
      IServiceProvider serviceProvider,
      Whizbang.Core.OperatingMode.IOperatingState? operatingState = null) {
    var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();

    return new TransportConsumerWorker(
      transport: transport,
      options: options,
      resilienceOptions: new SubscriptionResilienceOptions(),
      scopeFactory: scopeFactory,
      jsonOptions: new JsonSerializerOptions(),
      orderedProcessor: new OrderedStreamProcessor(
        logger: NullLoggerFactory.Instance.CreateLogger<OrderedStreamProcessor>(),
        parallelizeStreams: false),
      metrics: null,
      logger: NullLoggerFactory.Instance.CreateLogger<TransportConsumerWorker>(),
      serviceInstanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      routingOptions: Options.Create(new RoutingOptions()),
      workChannelWriter: new WorkChannelWriter(),
      claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
      receptorRegistry: new PermissiveReceptorRegistryQuery(),
      runtimeReceptorRegistry: NullReceptorRegistry.Instance,
      ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
      eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
      controlClass: Options.Create(new ControlClassOptions())) {
      OperatingState = operatingState,
    };
  }

  // ========================================
  // TEST DOUBLES
  // ========================================

  /// <summary>Records the relative order of provisioning/subscription calls — wall-clock stamps
  /// can tie on the same tick and flake a strict less-than comparison.</summary>
  private sealed class CallOrderRecorder {
    private readonly List<string> _steps = [];
    public void Record(string step) {
      lock (_steps) {
        _steps.Add(step);
      }
    }
    public int IndexOf(string step) {
      lock (_steps) {
        return _steps.IndexOf(step);
      }
    }
  }

  /// <summary>
  /// Test double for IInfrastructureProvisioner that tracks calls.
  /// </summary>
  private sealed class TrackingProvisioner(CallOrderRecorder? callOrder = null) : IInfrastructureProvisioner {
    public IReadOnlySet<string>? ProvisionedDomains { get; private set; }
    public Whizbang.Core.Routing.TopologyManifest? ProvisionedManifest { get; private set; }

    public Task ProvisionOwnedDomainsAsync(
        IReadOnlySet<string> ownedDomains,
        CancellationToken cancellationToken = default) {
      callOrder?.Record("provision");
      ProvisionedDomains = ownedDomains;
      return Task.CompletedTask;
    }

    public Task ProvisionManifestAsync(
        Whizbang.Core.Routing.TopologyManifest manifest,
        CancellationToken cancellationToken = default) {
      callOrder?.Record("provision-manifest");
      ProvisionedManifest = manifest;
      return Task.CompletedTask;
    }
  }

  /// <summary>
  /// Test double for ITransport that tracks subscription calls.
  /// </summary>
  private sealed class TrackingTransport(CallOrderRecorder? callOrder = null) : ITransport {
    private readonly TaskCompletionSource _firstSubscribe = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;

    public int SubscribeCallCount { get; private set; }

    public NoOpSubscription? LastSubscription { get; private set; }

    /// <summary>Completes on the first subscription — the deterministic "worker reached its last
    /// startup step" signal the tests wait on instead of a fixed delay.</summary>
    public Task FirstSubscribe => _firstSubscribe.Task;

    public Task InitializeAsync(CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public Task PublishAsync(
        IMessageEnvelope envelope,
        TransportDestination destination,
        string? envelopeType = null,
        ReadOnlyMemory<byte>? preSerializedBytes = null,
        CancellationToken cancellationToken = default) {
      return Task.CompletedTask;
    }

    public Task<ISubscription> SubscribeBatchAsync(
        Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler,
        TransportDestination destination,
        TransportBatchOptions batchOptions,
        CancellationToken cancellationToken = default) {
      SubscribeCallCount++;
      callOrder?.Record("subscribe");
      _firstSubscribe.TrySetResult();
      LastSubscription = new NoOpSubscription();
      return Task.FromResult<ISubscription>(LastSubscription);
    }

    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(
        IMessageEnvelope requestEnvelope,
        TransportDestination destination,
        CancellationToken cancellationToken = default)
        where TRequest : notnull
        where TResponse : notnull {
      throw new NotImplementedException();
    }
  }

  private sealed class NoOpSubscription : ISubscription {
    public bool IsActive => true;

#pragma warning disable CS0067 // Event is required by interface but not used in test
    public event EventHandler<SubscriptionDisconnectedEventArgs>? OnDisconnected;
#pragma warning restore CS0067

    public bool Paused { get; private set; }

    public Task PauseAsync() {
      Paused = true;
      return Task.CompletedTask;
    }

    public Task ResumeAsync() {
      Paused = false;
      return Task.CompletedTask;
    }
    public void Dispose() { }
  }
}
