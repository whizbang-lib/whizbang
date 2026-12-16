// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Dapper;
using ECommerce.BFF.API.Generated;
using ECommerce.BFF.API.Lenses;
using ECommerce.Contracts.Generated;
using ECommerce.Integration.TestUtilities.Fixtures;
using ECommerce.InventoryWorker.Generated;
using ECommerce.InventoryWorker.Lenses;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Resilience;
using Whizbang.Core.Routing;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Lifecycle;
using Whizbang.Testing.Workers;
using Whizbang.Transports.AzureServiceBus;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Integration test fixture that creates PostgreSQL (TestContainers) and service hosts per-test.
/// ServiceBus emulator is pre-created and shared across tests via SharedFixtureSource.
/// All tests share the same topics (topic-00 and topic-01).
/// Message draining provides isolation between tests and test runs.
/// </summary>
public sealed class ServiceBusIntegrationFixture : IAsyncDisposable {
  private readonly string _serviceBusConnection;
  private readonly string _topicA = TOPIC_A;  // Generic topics (Azure Service Bus emulator compatibility)
  private readonly string _topicB = TOPIC_B;

  /// <summary>The first generic topic both hosts consume.</summary>
  public const string TOPIC_A = "topic-00";

  /// <summary>The second generic topic both hosts consume.</summary>
  public const string TOPIC_B = "topic-01";

  /// <summary>The inventory host's service name.</summary>
  public const string INVENTORY_SERVICE = "InventoryWorker";

  /// <summary>The BFF host's service name.</summary>
  public const string BFF_SERVICE = "BFF.API";

  /// <summary>The inventory host's consumer subscriptions (Address = topic, RoutingKey = subscription).</summary>
  public static IReadOnlyList<TransportDestination> InventoryConsumerDestinations(string topicA, string topicB) =>
    [new(Address: topicA, RoutingKey: "sub-00-b"), new(Address: topicB, RoutingKey: "sub-01-b")];

  /// <summary>The BFF host's consumer subscriptions (Address = topic, RoutingKey = subscription).</summary>
  public static IReadOnlyList<TransportDestination> BffConsumerDestinations(string topicA, string topicB) =>
    [new(Address: topicA, RoutingKey: "sub-00-a"), new(Address: topicB, RoutingKey: "sub-01-a")];

  /// <summary>
  /// Every Service Bus subscription the two hosts open: each host's consumer subscriptions and the control topics every
  /// Whizbang host subscribes to (the operating mode and addressed delivery). The emulator runs only the entities its
  /// configuration declares, so <c>EmulatorConfigurationTests</c> checks each of these is declared there (#3118).
  /// </summary>
  public static IReadOnlyList<TransportDestination> SubscribedDestinations => [
    .. InventoryConsumerDestinations(TOPIC_A, TOPIC_B),
    .. BffConsumerDestinations(TOPIC_A, TOPIC_B),
    Whizbang.Core.OperatingMode.Fleet.OperatingModeControlTopic.SubscribeDestination(INVENTORY_SERVICE),
    Whizbang.Core.OperatingMode.Fleet.OperatingModeControlTopic.SubscribeDestination(BFF_SERVICE),
    Whizbang.Core.Addressing.AddressedDeliveryControlTopic.SubscribeDestination(INVENTORY_SERVICE),
    Whizbang.Core.Addressing.AddressedDeliveryControlTopic.SubscribeDestination(BFF_SERVICE),
  ];
  private readonly int _batchIndex;
  private bool _isInitialized;
  private readonly ServiceBusClient _sharedServiceBusClient;  // Shared client for test operations
  private string? _fixtureDatabaseName;  // Unique database name for this fixture instance
  private string? _connectionString;  // Connection string pointing to the fixture's unique database

  // Per-test resources (created during InitializeAsync)
  private IHost? _inventoryHost;
  private IHost? _bffHost;
  private IServiceScope? _inventoryScope;
  private IServiceScope? _bffScope;

  /// <summary>
  /// Creates a new fixture instance that will create a unique database in SharedPostgresContainer and service hosts per-test.
  /// Uses a SHARED ServiceBusClient that all tests and hosts reuse (to stay under connection quota).
  /// </summary>
  /// <param name="serviceBusConnectionString">The ServiceBus connection string (from pre-created emulator)</param>
  /// <param name="sharedServiceBusClient">The SHARED ServiceBusClient that all hosts will reuse</param>
  /// <param name="batchIndex">The batch index for diagnostic logging (always 0)</param>
  public ServiceBusIntegrationFixture(
    string serviceBusConnectionString,
    ServiceBusClient sharedServiceBusClient,
    int batchIndex
  ) {
    _serviceBusConnection = serviceBusConnectionString;
    _sharedServiceBusClient = sharedServiceBusClient ?? throw new ArgumentNullException(nameof(sharedServiceBusClient));
    _batchIndex = batchIndex;

    Console.WriteLine($"[ServiceBusFixture] Using topics: {_topicA}, {_topicB}");
    Console.WriteLine("[ServiceBusFixture] Using SHARED ServiceBusClient (reused by all hosts)");
    Console.WriteLine("[ServiceBusFixture] Using SharedPostgresContainer for database");
  }

  /// <summary>
  /// Gets the IDispatcher instance for sending commands (from InventoryWorker host).
  /// The Dispatcher creates its own scope internally when publishing events.
  /// </summary>
  public IDispatcher Dispatcher => _inventoryHost?.Services.GetRequiredService<IDispatcher>()
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the InventoryWorker host for accessing services (used in lifecycle tests).
  /// </summary>
  public IHost InventoryHost => _inventoryHost
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the BFF host for accessing services (used in lifecycle tests).
  /// </summary>
  public IHost BffHost => _bffHost
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the IProductLens instance for querying product catalog (from InventoryWorker host).
  /// Resolves from a long-lived scope that persists for the lifetime of the fixture.
  /// </summary>
  public IProductLens InventoryProductLens => _inventoryScope?.ServiceProvider.GetRequiredService<IProductLens>()
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the IInventoryLens instance for querying inventory levels (from InventoryWorker host).
  /// Resolves from a long-lived scope that persists for the lifetime of the fixture.
  /// </summary>
  public IInventoryLens InventoryLens => _inventoryScope?.ServiceProvider.GetRequiredService<IInventoryLens>()
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the IProductCatalogLens instance for querying product catalog (from BFF host).
  /// Resolves from a long-lived scope that persists for the lifetime of the fixture.
  /// </summary>
  public IProductCatalogLens BffProductLens => _bffScope?.ServiceProvider.GetRequiredService<IProductCatalogLens>()
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the IInventoryLevelsLens instance for querying inventory levels (from BFF host).
  /// Resolves from a long-lived scope that persists for the lifetime of the fixture.
  /// </summary>
  public IInventoryLevelsLens BffInventoryLens => _bffScope?.ServiceProvider.GetRequiredService<IInventoryLevelsLens>()
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets the PostgreSQL connection string for direct database operations.
  /// </summary>
  public string ConnectionString => _connectionString
    ?? throw new InvalidOperationException("Fixture not initialized");

  /// <summary>
  /// Gets a logger instance for use in test scenarios.
  /// </summary>
  public ILogger<T> GetLogger<T>() {
    return _inventoryHost?.Services.GetRequiredService<ILogger<T>>()
      ?? throw new InvalidOperationException("Fixture not initialized");
  }

  /// <summary>
  /// Refreshes the lens scopes to get fresh DbContexts that can see committed perspective data.
  /// Call this after waiting for perspective completion but before reading from lenses.
  /// </summary>
  /// <remarks>
  /// EF Core DbContexts cache entities. When a perspective commits data in its own scope,
  /// the test's scope may still have stale cached data. This method disposes the existing
  /// scopes and creates fresh ones with new DbContext instances that will read committed data.
  /// </remarks>
  public void RefreshLensScopes() {
    // Dispose existing scopes
    _inventoryScope?.Dispose();
    _bffScope?.Dispose();

    // Create fresh scopes with new DbContext instances
    _inventoryScope = _inventoryHost!.Services.CreateScope();
    _bffScope = _bffHost!.Services.CreateScope();
  }

  /// <summary>
  /// Initializes the test fixture by creating PostgreSQL container (TestContainers) and service hosts.
  /// ServiceBus emulator is already pre-created via SharedFixtureSource.
  /// </summary>
  [RequiresDynamicCode("EF Core in tests may use dynamic code")]
  [RequiresUnreferencedCode("EF Core in tests may use unreferenced code")]
  public async Task InitializeAsync(CancellationToken cancellationToken = default) {
    if (_isInitialized) {
      return;
    }

    Console.WriteLine($"[ServiceBusFixture] Initializing for topics: {_topicA}, {_topicB}");

    // Initialize SharedPostgresContainer and create a unique database for this fixture
    Console.WriteLine("[ServiceBusFixture] Initializing SharedPostgresContainer...");
    await SharedPostgresContainer.InitializeAsync(cancellationToken);

    // Create a unique database for this fixture instance
    _fixtureDatabaseName = $"fixture_{Guid.NewGuid():N}";
    Console.WriteLine($"[ServiceBusFixture] Creating unique database: {_fixtureDatabaseName}");

    await using (var conn = new NpgsqlConnection(SharedPostgresContainer.ConnectionString)) {
      await conn.OpenAsync(cancellationToken);
      await conn.ExecuteAsync($"CREATE DATABASE \"{_fixtureDatabaseName}\"");
    }

    // Build connection string with the new database name
    var builder = new NpgsqlConnectionStringBuilder(SharedPostgresContainer.ConnectionString) {
      Database = _fixtureDatabaseName
    };
    _connectionString = builder.ConnectionString;

    await _waitForPostgresReadyAsync(_connectionString, cancellationToken);
    Console.WriteLine("[ServiceBusFixture] PostgreSQL ready.");

    // NOTE: Skip warmup - SharedFixtureSource already warmed up the emulator
    // No need for 2-second delay since emulator is already initialized

    // Drain stale messages from ServiceBus subscriptions
    Console.WriteLine("[ServiceBusFixture] Draining stale messages from subscriptions...");
    await _drainSubscriptionsAsync(cancellationToken);
    Console.WriteLine("[ServiceBusFixture] Subscriptions drained.");

    // Create service hosts (InventoryWorker + BFF)
    // IMPORTANT: Do NOT start hosts yet - schema must be initialized first!
    Console.WriteLine("[ServiceBusFixture] Creating service hosts...");
    _inventoryHost = _createInventoryHost(_connectionString, _serviceBusConnection, _topicA, _topicB);
    _bffHost = _createBffHost(_connectionString, _serviceBusConnection, _topicA, _topicB);

    // Initialize Whizbang database schema (create tables, functions, etc.)
    // CRITICAL: Must run BEFORE starting hosts, otherwise workers fail trying to call claim_work and the other work-coordinator functions
    Console.WriteLine("[ServiceBusFixture] Initializing database schema...");
    using (var initScope = _inventoryHost.Services.CreateScope()) {
      var inventoryDbContext = initScope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();
      var logger = initScope.ServiceProvider.GetRequiredService<ILogger<ServiceBusIntegrationFixture>>();
      await inventoryDbContext.EnsureWhizbangDatabaseInitializedAsync(logger, cancellationToken: cancellationToken);
    }
    using (var initScope = _bffHost.Services.CreateScope()) {
      var bffDbContext = initScope.ServiceProvider.GetRequiredService<ECommerce.BFF.API.BffDbContext>();
      var logger = initScope.ServiceProvider.GetRequiredService<ILogger<ServiceBusIntegrationFixture>>();
      await bffDbContext.EnsureWhizbangDatabaseInitializedAsync(logger, cancellationToken: cancellationToken);
    }
    Console.WriteLine("[ServiceBusFixture] Database schema initialized.");

    // Register message associations for perspective auto-checkpoint creation
    // CRITICAL: Must run AFTER schema initialization (tables exist) and BEFORE starting hosts (workers need associations)
    Console.WriteLine("[ServiceBusFixture] Registering message associations...");
    using (var initScope = _inventoryHost.Services.CreateScope()) {
      var inventoryDbContext = initScope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();
      var logger = initScope.ServiceProvider.GetRequiredService<ILogger<ServiceBusIntegrationFixture>>();

      await ECommerce.InventoryWorker.Generated.EFCorePerspectiveAssociationExtensions.RegisterPerspectiveAssociationsAsync(
        inventoryDbContext,
        "inventory",
        "ECommerce.InventoryWorker",
        logger,
        cancellationToken
      );

      Console.WriteLine("[ServiceBusFixture] InventoryWorker message associations registered (inventory schema)");
    }
    using (var initScope = _bffHost.Services.CreateScope()) {
      var bffDbContext = initScope.ServiceProvider.GetRequiredService<ECommerce.BFF.API.BffDbContext>();
      var logger = initScope.ServiceProvider.GetRequiredService<ILogger<ServiceBusIntegrationFixture>>();

      await ECommerce.BFF.API.Generated.EFCorePerspectiveAssociationExtensions.RegisterPerspectiveAssociationsAsync(
        bffDbContext,
        "bff",
        "ECommerce.BFF.API",
        logger,
        cancellationToken
      );

      Console.WriteLine("[ServiceBusFixture] BFF message associations registered (bff schema)");
    }
    Console.WriteLine("[ServiceBusFixture] Message associations registered.");

    // Start hosts AFTER schema is ready
    Console.WriteLine("[ServiceBusFixture] Starting service hosts...");
    await _inventoryHost.StartAsync(cancellationToken);
    await _bffHost.StartAsync(cancellationToken);
    Console.WriteLine("[ServiceBusFixture] Service hosts started.");

    // Wait for ServiceBusConsumerWorker to fully subscribe to topics
    // StartAsync returns before background services are fully initialized
    // This ensures consumer workers are ready to receive messages before tests run
    Console.WriteLine("[ServiceBusFixture] Waiting for consumer workers to subscribe...");
    await Task.Delay(3000, cancellationToken); // 3 seconds for subscription setup
    Console.WriteLine("[ServiceBusFixture] Consumer workers ready.");

    // Create long-lived scopes for lenses
    _inventoryScope = _inventoryHost.Services.CreateScope();
    _bffScope = _bffHost.Services.CreateScope();

    Console.WriteLine("[ServiceBusFixture] Service hosts ready.");

    // Clean up any stale data
    Console.WriteLine("[ServiceBusFixture] Cleaning database for test isolation...");
    await CleanupDatabaseAsync(cancellationToken);
    Console.WriteLine("[ServiceBusFixture] Database cleaned.");

    Console.WriteLine("[ServiceBusFixture] Ready for test execution!");

    _isInitialized = true;
  }

  /// <summary>
  /// Waits for PostgreSQL to be ready by attempting to connect until successful.
  /// </summary>
  private static async Task _waitForPostgresReadyAsync(string connectionString, CancellationToken cancellationToken = default) {
    const int maxAttempts = 30;
    var delay = TimeSpan.FromSeconds(1);

    for (var attempt = 1; attempt <= maxAttempts; attempt++) {
      try {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        Console.WriteLine($"[ServiceBusFixture] PostgreSQL ready after {attempt} attempt(s)");
        return;
      } catch (Npgsql.NpgsqlException) when (attempt < maxAttempts) {
        await Task.Delay(delay, cancellationToken);
      }
    }

    throw new InvalidOperationException($"PostgreSQL did not become ready after {maxAttempts} attempts");
  }

  /// <summary>
  /// Drains all messages from assigned subscriptions to ensure clean state for test.
  /// Critical for test isolation when using shared generic topics across test runs.
  /// Uses the shared ServiceBusClient to avoid creating extra connections.
  /// </summary>
  private async Task _drainSubscriptionsAsync(CancellationToken cancellationToken = default) {
    // Use shared client instead of creating a new one
    // This reduces connection count and avoids ConnectionsQuotaExceeded errors

    // Drain subscriptions for both BFF and InventoryWorker
    var subscriptions = new[] {
      (_topicA, "sub-00-a"),  // topic-00 subscription (BFF)
      (_topicB, "sub-01-a"),  // topic-01 subscription (BFF)
      (_topicA, "sub-00-b"),  // topic-00 subscription (InventoryWorker)
      (_topicB, "sub-01-b")   // topic-01 subscription (InventoryWorker)
    };

    foreach (var (topic, subscription) in subscriptions) {
      var receiver = _sharedServiceBusClient.CreateReceiver(topic, subscription);
      var drained = 0;
      var consecutiveEmptyPolls = 0;

      // Drain until we see 3 consecutive empty polls (ensures messages settle)
      while (consecutiveEmptyPolls < 3) {
        var message = await receiver.ReceiveMessageAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
        if (message == null) {
          consecutiveEmptyPolls++;
          await Task.Delay(50, cancellationToken);  // Brief pause between polls
          continue;
        }

        consecutiveEmptyPolls = 0;  // Reset counter when message found
        await receiver.CompleteMessageAsync(message, cancellationToken);
        drained++;

        // Safety limit - don't drain forever
        if (drained >= 200) {
          Console.WriteLine($"  [Drain] ⚠️  {topic}/{subscription}: Hit safety limit (200 messages)");
          break;
        }
      }

      await receiver.DisposeAsync();

      Console.WriteLine($"  [Drain] {topic}/{subscription}: {drained} messages drained");
    }
  }

  /// <summary>
  /// Creates the InventoryWorker host with generic topic subscriptions.
  /// </summary>
  private IHost _createInventoryHost(
    string postgresConnectionString,
    string serviceBusConnectionString,
    string topicA,
    string topicB
  ) {
    var builder = Host.CreateApplicationBuilder();

    // Add connection string to configuration for generated turnkey extensions
    // The generated code derives "inventory-db" from "InventoryDbContext"
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = postgresConnectionString
    });

    // Register service instance provider (unique instance ID per test)
    builder.Services.AddSingleton<IServiceInstanceProvider>(_ => new TestServiceInstanceProvider(Whizbang.Core.ValueObjects.TrackedGuid.New().Value, INVENTORY_SERVICE));

    // IMPORTANT: Explicitly call module initializers for test assemblies (may not run automatically)
    ECommerce.InventoryWorker.Generated.GeneratedModelRegistration.Initialize();
    ECommerce.Contracts.Generated.WhizbangIdConverterInitializer.Initialize();

    // Create JsonSerializerOptions from global registry using JsonContextRegistry.CreateCombinedOptions()
    // This combines ALL registered contexts including lens DTOs from source generator
    // DO NOT use WhizbangJsonContext.CreateOptions() - that hardcodes only 4 contexts and ignores the registry!
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

    // Register JsonSerializerOptions in DI for Azure Service Bus transport
    builder.Services.AddSingleton(jsonOptions);

    // CRITICAL: Register SHARED ServiceBusClient BEFORE calling AddAzureServiceBusTransport
    // This ensures AddAzureServiceBusTransport resolves the shared client instead of creating a new one
    // Keeps us under the emulator's connection quota (~25 connections)
    builder.Services.AddSingleton(_sharedServiceBusClient);
    Console.WriteLine("[InventoryHost] Registered SHARED ServiceBusClient in DI");

    // Register Azure Service Bus transport (will resolve shared client from DI)
    // Disable auto-provisioning since emulator has pre-created topics via Config-Named.json
    builder.Services.AddAzureServiceBusTransport(serviceBusConnectionString, opts => {
      opts.AutoProvisionInfrastructure = false;
      // Emulator config declares RequiresSession=false on every subscription; match that here.
      // With the default EnableSessions=true, the consumer would open a sessionful receiver and
      // the emulator would reject it with "sessionful receiver on an entity that does not require sessions".
      opts.EnableSessions = false;
    });

    // Register OrderedStreamProcessor for message ordering (required by ServiceBusConsumerWorker)
    builder.Services.AddSingleton<OrderedStreamProcessor>();

    // Turnkey registration (via .WithEFCore<T>().WithDriver.Postgres below) handles:
    // - NpgsqlDataSource creation with ConfigureJsonOptions + EnableDynamicJson
    // - AddDbContext<InventoryDbContext> with UseNpgsql
    // - IDbContextFactory<InventoryDbContext> singleton registration
    // Connection string is provided via config ("ConnectionStrings:db" above)
    _ = builder.Services
      .AddWhizbang()
      .WithEFCore<ECommerce.InventoryWorker.InventoryDbContext>()
      .WithDriver.Postgres;

    // Use Global scope for integration tests (no tenant filtering needed)
    // Without this, lens queries default to Tenant scope which requires IScopeContextAccessor.Current
    // to be set by middleware — but test scopes don't go through middleware.
    builder.Services.Configure<WhizbangCoreOptions>(o => o.DefaultQueryScope = QueryScope.Global);

    // Register Whizbang generated services
    ECommerce.InventoryWorker.Generated.DispatcherRegistrations.AddReceptors(builder.Services);
    ECommerce.InventoryWorker.Generated.DispatcherRegistrations.AddWhizbangLifecycleMessageDeserializer(builder.Services);
    builder.Services.AddSingleton<Whizbang.Core.Messaging.IEventTypeProvider, ECommerce.Contracts.ECommerceEventTypeProvider>();

    // The lifecycle stage helpers wait on this observer: it signals from ReceptorInvoker.OnReceptorFiredAsync, after
    // each receptor at a stage completes (#2581).
    ECommerce.Integration.TestUtilities.Fixtures.LifecycleStageFiringObserverServiceCollectionExtensions
      .AddLifecycleStageFiringObserver(builder.Services);

    // Configure security to allow anonymous messages for testing
    // This is required because lifecycle receptors in PerspectiveWorker need security context
    // and test events don't have TenantId/UserId in their hops
    builder.Services.Replace(ServiceDescriptor.Singleton(new Whizbang.Core.Security.MessageSecurityOptions { AllowAnonymous = true }));

    // Register perspective runners (generated by PerspectiveRunnerRegistryGenerator)
    ECommerce.InventoryWorker.Generated.PerspectiveRunnerRegistryExtensions.AddPerspectiveRunners(builder.Services);

    // Register concrete perspective types for runner resolution
    builder.Services.AddScoped<ECommerce.InventoryWorker.Perspectives.InventoryLevelsPerspective>();
    builder.Services.AddScoped<ECommerce.InventoryWorker.Perspectives.ProductCatalogPerspective>();

    // Register TopicRegistry to provide base topic names for events
    // Register as singleton INSTANCE instead of type registration
    var topicRegistryInstance = new ECommerce.Contracts.Generated.TopicRegistry();
    builder.Services.AddSingleton<Whizbang.Core.Routing.ITopicRegistry>(topicRegistryInstance);

    var testTopic = topicRegistryInstance.GetBaseTopic(typeof(ECommerce.Contracts.Events.ProductCreatedEvent));
    if (testTopic != "products") {
      throw new InvalidOperationException($"CRITICAL: TopicRegistry test failed - expected 'products', got '{testTopic}'");
    }

    // Register topic routing strategy for Azure Service Bus emulator compatibility
    // Maps all events to generic topics (topic-00, topic-01) instead of named topics (products, inventory)
    var routingStrategyInstance = new GenericTopicRoutingStrategy(topicCount: 2);
    builder.Services.AddSingleton<Whizbang.Core.Routing.ITopicRoutingStrategy>(routingStrategyInstance);

    var testRouted = routingStrategyInstance.ResolveTopic(typeof(ECommerce.Contracts.Events.ProductCreatedEvent), "products", null);
    if (!testRouted.StartsWith("topic-")) {
      throw new InvalidOperationException($"CRITICAL: GenericTopicRoutingStrategy test failed - expected 'topic-XX', got '{testRouted}'");
    }

    // Register dispatcher
    ECommerce.InventoryWorker.Generated.DispatcherRegistrations.AddWhizbangDispatcher(builder.Services);

    // Register lenses
    builder.Services.AddScoped<IProductLens, ProductLens>();
    builder.Services.AddScoped<IInventoryLens, InventoryLens>();

    // Register IMessagePublishStrategy for OutboxDrainWorker and OutboxPublishWorker
    builder.Services.AddSingleton<IMessagePublishStrategy>(sp =>
      new TransportPublishStrategy(
        transport: sp.GetRequiredService<ITransport>(),
        readinessCheck: new DefaultTransportReadinessCheck(),
        loggerFactory: NullLoggerFactory.Instance
      )
    );

    // InventoryWorker builds perspectives from local event store - no event topic subscriptions needed
    // Inbox subscription would be configured here if testing command routing, but
    // integration tests use direct receptor invocation instead

    // Register IWorkChannelWriter for communication between strategy and worker
    builder.Services.AddSingleton<IWorkChannelWriter, WorkChannelWriter>();

    // Register InstantCompletionStrategy for immediate perspective completion reporting (test optimization)
    // CRITICAL: Without this, PostPerspectiveInline lifecycle callbacks don't fire, breaking PerspectiveCompletionWaiter
    builder.Services.AddSingleton<IPerspectiveCompletionStrategy, InstantCompletionStrategy>();

    // Configure PerspectiveWorker with faster polling for integration tests
    builder.Services.Configure<PerspectiveWorkerOptions>(options => {
      options.PollingIntervalMilliseconds = 100;  // Fast polling for tests
      options.LeaseSeconds = 300;
      options.AbandonStaleInstanceThresholdSeconds = 600;
      options.DebugMode = true;  // DIAGNOSTIC: Enable checkpoint tracking
      options.PartitionCount = 10000;
      options.IdleThresholdPolls = 2;  // Require 2 empty polls to consider idle
    });

    // v0.502 default NotifyHealthyPollingIntervalMilliseconds=30_000 is production-tuned;
    // override in test fixture so the safety-net poll catches up promptly when NOTIFY
    // delivery doesn't align with cascade-write timing.
    // Centralized test-side timing overrides (ClaimWorker poll cadence,
    // BackupTickCoordinator wake cadence, SlidingWindow* MaxWait). See
    // TestWorkerTimingOverrides XML doc — PR #251 forensic for rationale.
    builder.Services.ApplyTestTimings();

    // Register background workers
    // AddWhizbang() hosts the perspective worker, starting at Accept commands.

    // Azure Service Bus consumer for InventoryWorker
    // CRITICAL: InventoryWorker MUST subscribe to receive its own published events to store them in local event store
    // Without this, events go to outbox → ServiceBus but never get stored to inventory.wh_event_store for perspectives
    // Using TransportConsumerWorker (generic) instead of ServiceBusConsumerWorker for consistent behavior with RabbitMQ
    var inventoryConsumerOptions = new TransportConsumerOptions();
    // For Azure Service Bus: Address = topic name, RoutingKey = subscription name
    foreach (var destination in InventoryConsumerDestinations(topicA, topicB)) {
      inventoryConsumerOptions.Destinations.Add(destination);
    }
    builder.Services.AddSingleton(inventoryConsumerOptions);
    // WHIZ502: this fixture hosts the consumer with test doubles (a permissive receptor query, default routing,
    // its own channel writer) in place of the registered ones, which AddTransportConsumer builds the worker from.
#pragma warning disable WHIZ502
    builder.Services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp =>
      new TransportConsumerWorker(
        transport: sp.GetRequiredService<ITransport>(),
        options: inventoryConsumerOptions,
        resilienceOptions: new SubscriptionResilienceOptions(),
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        jsonOptions: jsonOptions,
        orderedProcessor: sp.GetRequiredService<OrderedStreamProcessor>(),
        metrics: sp.GetService<TransportMetrics>(),
        logger: sp.GetRequiredService<ILogger<TransportConsumerWorker>>(),
        serviceInstanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        routingOptions: Options.Create(new RoutingOptions()),
        workChannelWriter: new WorkChannelWriter(),
        claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        controlClass: Options.Create(new ControlClassOptions()))
    );
#pragma warning restore WHIZ502

    // Register TaskCompletionSource<ProductCreatedEvent> for DistributeStageTestReceptor
    builder.Services.AddSingleton(new TaskCompletionSource<ECommerce.Contracts.Events.ProductCreatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously));

    // Logging
    var debugEnabled = Environment.GetEnvironmentVariable("WHIZBANG_DEBUG") == "true";
    builder.Services.AddLogging(logging => {
      logging.SetMinimumLevel(debugEnabled ? LogLevel.Debug : LogLevel.Information);
      logging.AddConsole();
      logging.AddProvider(HostLogs.ProviderFor("inventory"));
    });

    return builder.Build();
  }

  /// <summary>
  /// Creates the BFF host with generic topic subscriptions.
  /// </summary>
  private IHost _createBffHost(
    string postgresConnectionString,
    string serviceBusConnectionString,
    string topicA,
    string topicB
  ) {
    var builder = Host.CreateApplicationBuilder();

    // Add connection string to configuration for generated turnkey extensions
    // The generated code derives "bff-db" from "BffDbContext"
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = postgresConnectionString
    });

    // Register service instance provider (unique instance ID per test)
    builder.Services.AddSingleton<IServiceInstanceProvider>(_ => new TestServiceInstanceProvider(Whizbang.Core.ValueObjects.TrackedGuid.New().Value, BFF_SERVICE));

    // IMPORTANT: Explicitly call module initializers for test assemblies (may not run automatically)
    ECommerce.BFF.API.Generated.GeneratedModelRegistration.Initialize();
    ECommerce.Contracts.Generated.WhizbangIdConverterInitializer.Initialize();

    // Create JsonSerializerOptions from global registry using JsonContextRegistry.CreateCombinedOptions()
    // This combines ALL registered contexts including lens DTOs from source generator
    // DO NOT use WhizbangJsonContext.CreateOptions() - that hardcodes only 4 contexts and ignores the registry!
    var jsonOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

    // Register JsonSerializerOptions in DI for Azure Service Bus transport
    builder.Services.AddSingleton(jsonOptions);

    // CRITICAL: Register SHARED ServiceBusClient BEFORE calling AddAzureServiceBusTransport
    // This ensures AddAzureServiceBusTransport resolves the shared client instead of creating a new one
    // Keeps us under the emulator's connection quota (~25 connections)
    builder.Services.AddSingleton(_sharedServiceBusClient);
    Console.WriteLine("[BFFHost] Registered SHARED ServiceBusClient in DI");

    // Register Azure Service Bus transport (will resolve shared client from DI)
    // Disable auto-provisioning since emulator has pre-created topics via Config-Named.json
    builder.Services.AddAzureServiceBusTransport(serviceBusConnectionString, opts => {
      opts.AutoProvisionInfrastructure = false;
      // Emulator config declares RequiresSession=false on every subscription; match that here.
      // With the default EnableSessions=true, the consumer would open a sessionful receiver and
      // the emulator would reject it with "sessionful receiver on an entity that does not require sessions".
      opts.EnableSessions = false;
    });

    // Add trace store for observability
    builder.Services.AddSingleton<ITraceStore, InMemoryTraceStore>();

    // Register OrderedStreamProcessor for message ordering (required by ServiceBusConsumerWorker)
    builder.Services.AddSingleton<OrderedStreamProcessor>();

    // Turnkey registration (via .WithEFCore<T>().WithDriver.Postgres below) handles:
    // - NpgsqlDataSource creation with ConfigureJsonOptions + EnableDynamicJson
    // - AddDbContext<BffDbContext> with UseNpgsql
    // - IDbContextFactory<BffDbContext> singleton registration
    // Connection string is provided via config ("ConnectionStrings:db" above)
    _ = builder.Services
      .AddWhizbang()
      .WithEFCore<ECommerce.BFF.API.BffDbContext>()
      .WithDriver.Postgres;

    // Use Global scope for integration tests (no tenant filtering needed)
    // Without this, lens queries default to Tenant scope which requires IScopeContextAccessor.Current
    // to be set by middleware — but test scopes don't go through middleware.
    builder.Services.Configure<WhizbangCoreOptions>(o => o.DefaultQueryScope = QueryScope.Global);

    // Register dispatcher infrastructure (includes IReceptorInvoker needed for PostPerspectiveInline lifecycle callbacks)
    ECommerce.BFF.API.Generated.DispatcherRegistrations.AddWhizbangDispatcher(builder.Services);
    // Register lifecycle services for Distribute stage support
    ECommerce.BFF.API.Generated.DispatcherRegistrations.AddWhizbangLifecycleMessageDeserializer(builder.Services);
    builder.Services.AddSingleton<Whizbang.Core.Messaging.IEventTypeProvider, ECommerce.Contracts.ECommerceEventTypeProvider>();

    // The lifecycle stage helpers wait on this observer: it signals from ReceptorInvoker.OnReceptorFiredAsync, after
    // each receptor at a stage completes (#2581).
    ECommerce.Integration.TestUtilities.Fixtures.LifecycleStageFiringObserverServiceCollectionExtensions
      .AddLifecycleStageFiringObserver(builder.Services);

    // Configure security to allow anonymous messages for testing
    // This is required because lifecycle receptors in PerspectiveWorker need security context
    // and test events don't have TenantId/UserId in their hops
    builder.Services.Replace(ServiceDescriptor.Singleton(new Whizbang.Core.Security.MessageSecurityOptions { AllowAnonymous = true }));

    // Register TopicRegistry to provide base topic names for events
    var topicRegistryInstance = new ECommerce.Contracts.Generated.TopicRegistry();
    builder.Services.AddSingleton<Whizbang.Core.Routing.ITopicRegistry>(topicRegistryInstance);

    // Register GenericTopicRoutingStrategy for test topic routing
    // This distributes events across generic topics (topic-00, topic-01) for Azure Service Bus emulator compatibility
    var routingStrategyInstance = new GenericTopicRoutingStrategy(topicCount: 2);
    builder.Services.AddSingleton<Whizbang.Core.Routing.ITopicRoutingStrategy>(routingStrategyInstance);

    // Register SignalR (required by BFF lenses)
    builder.Services.AddSignalR();

    // Register perspective runners for AOT-compatible lookup (replaces reflection)
    ECommerce.BFF.API.Generated.PerspectiveRunnerRegistryExtensions.AddPerspectiveRunners(builder.Services);

    // NOTE: BFF.API has no command receptors, but AddWhizbangDispatcher is still required
    // for IReceptorInvoker registration (needed by PostPerspectiveInline lifecycle callbacks)

    // Register BFF perspectives manually (avoid ambiguity with InventoryWorker perspectives)
    // NEW: Converted perspectives - registered by AddPerspectiveRunners, just need scoped instances for runner resolution
    builder.Services.AddScoped<ECommerce.BFF.API.Perspectives.InventoryLevelsPerspective>();
    builder.Services.AddScoped<ECommerce.BFF.API.Perspectives.ProductCatalogPerspective>();

    // NOTE: ILensQuery<T> registrations are now auto-generated by EFCoreServiceRegistrationGenerator
    // in GeneratedModelRegistration.Initialize() for all discovered perspectives

    // Register lenses (readonly repositories)
    builder.Services.AddScoped<IProductCatalogLens, ProductCatalogLens>();
    builder.Services.AddScoped<IInventoryLevelsLens, InventoryLevelsLens>();

    // Register IMessagePublishStrategy for OutboxDrainWorker and OutboxPublishWorker
    builder.Services.AddSingleton<IMessagePublishStrategy>(sp =>
      new TransportPublishStrategy(
        transport: sp.GetRequiredService<ITransport>(),
        readinessCheck: new DefaultTransportReadinessCheck(),
        loggerFactory: NullLoggerFactory.Instance
      )
    );

    // Register IWorkChannelWriter for communication between strategy and worker
    builder.Services.AddSingleton<IWorkChannelWriter, WorkChannelWriter>();

    // Register InstantCompletionStrategy for immediate perspective completion reporting (test optimization)
    // CRITICAL: Without this, PostPerspectiveInline lifecycle callbacks don't fire, breaking PerspectiveCompletionWaiter
    builder.Services.AddSingleton<IPerspectiveCompletionStrategy, InstantCompletionStrategy>();

    // Configure PerspectiveWorker with faster polling for integration tests
    builder.Services.Configure<PerspectiveWorkerOptions>(options => {
      options.PollingIntervalMilliseconds = 100;  // Fast polling for tests
      options.LeaseSeconds = 300;
      options.AbandonStaleInstanceThresholdSeconds = 600;
      options.DebugMode = true;  // DIAGNOSTIC: Enable checkpoint tracking
      options.PartitionCount = 10000;
      options.IdleThresholdPolls = 2;  // Require 2 empty polls to consider idle
    });

    // Register background workers
    // AddWhizbang() hosts the perspective worker, starting at Accept commands.

    // Azure Service Bus consumer with generic topic subscriptions (emulator compatibility)
    // BFF subscribes to generic topics with generic subscriptions (sub-00-a, sub-01-a)
    // Using TransportConsumerWorker (generic) instead of ServiceBusConsumerWorker for consistent behavior with RabbitMQ
    var consumerOptions = new TransportConsumerOptions();
    // For Azure Service Bus: Address = topic name, RoutingKey = subscription name
    foreach (var destination in BffConsumerDestinations(topicA, topicB)) {
      consumerOptions.Destinations.Add(destination);
    }
    builder.Services.AddSingleton(consumerOptions);
    // WHIZ502: this fixture hosts the consumer with test doubles (a permissive receptor query, default routing,
    // its own channel writer) in place of the registered ones, which AddTransportConsumer builds the worker from.
#pragma warning disable WHIZ502
    builder.Services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp =>
      new TransportConsumerWorker(
        transport: sp.GetRequiredService<ITransport>(),
        options: consumerOptions,
        resilienceOptions: new SubscriptionResilienceOptions(),
        scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
        jsonOptions: jsonOptions,
        orderedProcessor: sp.GetRequiredService<OrderedStreamProcessor>(),
        metrics: sp.GetService<TransportMetrics>(),
        logger: sp.GetRequiredService<ILogger<TransportConsumerWorker>>(),
        serviceInstanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
        routingOptions: Options.Create(new RoutingOptions()),
        workChannelWriter: new WorkChannelWriter(),
        claimWorkerOptions: Options.Create(new ClaimWorkerOptions()),
        receptorRegistry: new PermissiveReceptorRegistryQuery(),
        runtimeReceptorRegistry: NullReceptorRegistry.Instance,
        ephemeralModeResolver: new EphemeralModeResolver(NullMessageTypeCatalog.Instance),
        eventMarkerResolver: new EventMarkerResolver(NullMessageTypeCatalog.Instance),
        controlClass: Options.Create(new ControlClassOptions()))
    );
#pragma warning restore WHIZ502

    // Register TaskCompletionSource<ProductCreatedEvent> for DistributeStageTestReceptor
    builder.Services.AddSingleton(new TaskCompletionSource<ECommerce.Contracts.Events.ProductCreatedEvent>(TaskCreationOptions.RunContinuationsAsynchronously));

    // Logging
    var bffDebugEnabled = Environment.GetEnvironmentVariable("WHIZBANG_DEBUG") == "true";
    builder.Services.AddLogging(logging => {
      logging.SetMinimumLevel(bffDebugEnabled ? LogLevel.Debug : LogLevel.Information);
      logging.AddConsole();
      logging.AddProvider(HostLogs.ProviderFor("bff"));
    });

    return builder.Build();
  }

  /// <summary>
  /// Waits for perspective processing to complete for a specific event type using lifecycle receptor synchronization.
  /// This eliminates race conditions by waiting for the actual perspective processing to complete instead of polling database tables.
  /// Uses PostPerspectiveInline lifecycle stage which guarantees perspective data is persisted before returning.
  /// </summary>
  /// <typeparam name="TEvent">The event type to wait for.</typeparam>
  /// <param name="inventoryPerspectives">Number of perspectives in InventoryWorker host expected to process this event.</param>
  /// <param name="bffPerspectives">Number of perspectives in BFF host expected to process this event.</param>
  /// <param name="timeoutMilliseconds">Maximum time to wait in milliseconds (default: 15000ms).</param>
  /// <exception cref="TimeoutException">Thrown if perspective processing doesn't complete within timeout.</exception>
  /// <remarks>
  /// <para>
  /// <strong>Recommended usage:</strong> Replace polling-based synchronization with this method for deterministic synchronization.
  /// </para>
  /// <para>
  /// <strong>Example:</strong>
  /// </para>
  /// <code>
  /// // ProductCreatedEvent is handled by 2 perspectives in each host
  /// await WaitForPerspectiveCompletionAsync&lt;ProductCreatedEvent&gt;(
  ///   inventoryPerspectives: 2,
  ///   bffPerspectives: 2,
  ///   timeoutMilliseconds: 15000
  /// );
  ///
  /// // InventoryRestockedEvent is handled by both InventoryWorker and BFF perspectives
  /// await WaitForPerspectiveCompletionAsync&lt;InventoryRestockedEvent&gt;(
  ///   inventoryPerspectives: 1,
  ///   bffPerspectives: 1,
  ///   timeoutMilliseconds: 15000
  /// );
  /// </code>
  /// </remarks>
  /// <docs>testing/lifecycle-synchronization</docs>
  public async Task WaitForPerspectiveCompletionAsync<TEvent>(
    int inventoryPerspectives,
    int bffPerspectives,
    int timeoutMilliseconds = 15000)
    where TEvent : IEvent {

    var totalPerspectives = inventoryPerspectives + bffPerspectives;
    Console.WriteLine($"[WaitForPerspective] Waiting for {typeof(TEvent).Name} processing (Inventory={inventoryPerspectives}, BFF={bffPerspectives}, Total={totalPerspectives}, timeout={timeoutMilliseconds}ms)");

    // CRITICAL: Use RunContinuationsAsynchronously to prevent deadlocks
    var inventoryCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var inventoryCompletedPerspectives = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();

    var bffCompletionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var bffCompletedPerspectives = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();

    var tasksToWait = new List<Task>();
    CountingPerspectiveReceptor<TEvent>? inventoryCountingReceptor = null;
    CountingPerspectiveReceptor<TEvent>? bffCountingReceptor = null;

    // Register receptor for InventoryHost if expecting perspectives
    if (inventoryPerspectives > 0) {
      inventoryCountingReceptor = new CountingPerspectiveReceptor<TEvent>(
        inventoryCompletionSource,
        inventoryCompletedPerspectives,
        inventoryPerspectives
      );

      var inventoryRegistry = _inventoryHost!.Services.GetRequiredService<IReceptorRegistry>();
      inventoryRegistry.Register<TEvent>(inventoryCountingReceptor, LifecycleStage.PostPerspectiveInline);
      tasksToWait.Add(inventoryCompletionSource.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMilliseconds)));
    } else {
      inventoryCompletionSource.SetResult(true);  // No perspectives expected, mark as complete
    }

    // Register receptor for BFFHost if expecting perspectives
    if (bffPerspectives > 0) {
      bffCountingReceptor = new CountingPerspectiveReceptor<TEvent>(
        bffCompletionSource,
        bffCompletedPerspectives,
        bffPerspectives
      );

      var bffRegistry = _bffHost!.Services.GetRequiredService<IReceptorRegistry>();
      bffRegistry.Register<TEvent>(bffCountingReceptor, LifecycleStage.PostPerspectiveInline);
      tasksToWait.Add(bffCompletionSource.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMilliseconds)));
    } else {
      bffCompletionSource.SetResult(true);  // No perspectives expected, mark as complete
    }

    try {
      // Wait for all expected perspectives to complete
      if (tasksToWait.Count > 0) {
        await Task.WhenAll(tasksToWait);
      }
      Console.WriteLine($"[WaitForPerspective] All {totalPerspectives} perspectives completed:");
      if (inventoryPerspectives > 0) {
        Console.WriteLine($"  Inventory ({inventoryPerspectives}): {string.Join(", ", inventoryCompletedPerspectives)}");
      }
      if (bffPerspectives > 0) {
        Console.WriteLine($"  BFF ({bffPerspectives}): {string.Join(", ", bffCompletedPerspectives)}");
      }
    } finally {
      // Unregister receptors
      if (inventoryCountingReceptor != null) {
        var inventoryRegistry = _inventoryHost!.Services.GetRequiredService<IReceptorRegistry>();
        inventoryRegistry.Unregister<TEvent>(inventoryCountingReceptor, LifecycleStage.PostPerspectiveInline);
      }
      if (bffCountingReceptor != null) {
        var bffRegistry = _bffHost!.Services.GetRequiredService<IReceptorRegistry>();
        bffRegistry.Unregister<TEvent>(bffCountingReceptor, LifecycleStage.PostPerspectiveInline);
      }
    }

    Console.WriteLine($"[WaitForPerspective] {typeof(TEvent).Name} processing complete!");
  }

  /// <summary>
  /// Creates a perspective completion waiter that registers receptors BEFORE sending commands.
  /// This avoids race conditions where perspectives complete before receptors are registered.
  /// </summary>
  /// <typeparam name="TEvent">The event type to wait for</typeparam>
  /// <param name="inventoryPerspectives">Number of perspectives expected in InventoryWorker host</param>
  /// <param name="bffPerspectives">Number of perspectives expected in BFF host</param>
  /// <returns>A waiter that can be used to wait for perspective completion</returns>
  /// <remarks>
  /// Usage:
  /// <code>
  /// // ProductCreatedEvent triggers 2 perspectives in each host
  /// using var waiter = fixture.CreatePerspectiveWaiter&lt;ProductCreatedEvent&gt;(
  ///   inventoryPerspectives: 2,
  ///   bffPerspectives: 2
  /// );
  /// await fixture.Dispatcher.SendAsync(command);
  /// await waiter.WaitAsync(timeout: 15000);
  /// </code>
  /// </remarks>
  /// <docs>testing/lifecycle-synchronization</docs>
  public PerspectiveCompletionWaiter<TEvent> CreatePerspectiveWaiter<TEvent>(
    int inventoryPerspectives,
    int bffPerspectives)
    where TEvent : IEvent {

    var inventoryRegistry = _inventoryHost!.Services.GetRequiredService<IReceptorRegistry>();
    var bffRegistry = _bffHost!.Services.GetRequiredService<IReceptorRegistry>();

    // DIAGNOSTIC: Log registry instances used by test waiter
    Console.WriteLine($"[Fixture DIAGNOSTIC] Creating waiter for {typeof(TEvent).Name}: InventoryRegistry={inventoryRegistry.GetHashCode()}, BffRegistry={bffRegistry.GetHashCode()}");

    return new PerspectiveCompletionWaiter<TEvent>(
      inventoryRegistry,
      bffRegistry,
      inventoryPerspectives,
      bffPerspectives
    );
  }

  /// <summary>
  /// Both hosts' recent log lines and every Service Bus entity a host was told is missing (#3113, #3118).
  /// </summary>
  public HostLogRecorder HostLogs { get; } = new(capacity: 20_000);

  /// <summary>
  /// Writes the hosts' recent log lines and a dump of both schemas' coordination state to
  /// <c>&lt;directory&gt;/&lt;test&gt;-diagnostics-&lt;time&gt;.log</c>, for a test that failed (#3113): the TRX keeps only the
  /// last megabyte of a test's output, which a broker error storm can fill on its own. CI uploads the file.
  /// </summary>
  /// <param name="testName">The failed test, which names the file.</param>
  /// <param name="directory">The directory to write to, created when missing.</param>
  /// <returns>The path written.</returns>
  public async Task<string> WriteFailureDiagnosticsAsync(string testName, string directory) {
    ArgumentException.ThrowIfNullOrWhiteSpace(testName);
    Directory.CreateDirectory(directory);
    var safeName = string.Concat(testName.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
    var path = Path.Combine(directory, $"{safeName}-diagnostics-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.log");
    var report = new System.Text.StringBuilder();
    report.AppendLine($"# {testName} failed; diagnostics written {DateTimeOffset.UtcNow:O}");
    report.AppendLine("## Coordination state");
    try {
      report.AppendLine(await _dumpCoordinationStateAsync());
    } catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException) {
      report.AppendLine($"(the coordination state could not be read: {ex.GetType().Name}: {ex.Message})");
    }
    report.AppendLine($"## Missing Service Bus entities: {string.Join(", ", HostLogs.MissingEntities)}");
    report.AppendLine("## Host log lines, oldest first");
    foreach (var line in HostLogs.Lines) {
      report.AppendLine(line);
    }
    await File.WriteAllTextAsync(path, report.ToString());
    return path;
  }

  private async Task<string> _dumpCoordinationStateAsync() {
    var dump = new System.Text.StringBuilder();
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    foreach (var schema in new[] { "inventory", "bff" }) {
      dump.AppendLine($"### {schema}");
      foreach (var (label, sql) in _coordinationQueries(schema)) {
        try {
          var rows = await connection.QueryAsync(sql);
          dump.AppendLine($"{label}:");
          foreach (IDictionary<string, object?> row in rows) {
            dump.AppendLine("  " + string.Join(" | ", row.Select(c => $"{c.Key}={c.Value}")));
          }
        } catch (PostgresException ex) {
          dump.AppendLine($"{label}: {ex.MessageText}");
        }
      }
    }
    return dump.ToString();
  }

  private static (string Label, string Sql)[] _coordinationQueries(string schema) => [
    ("instances", $"SELECT instance_id, lifecycle_phase, startup_stage, last_heartbeat_at FROM {schema}.wh_service_instances"),
    ("roles", $"SELECT role, holder_instance_id, epoch, lease_expires_at FROM {schema}.wh_role_assignments"),
    ("published map", $"SELECT epoch, revision, cardinality(members) AS members, lease_expires_at, {schema}.wh_partition_map_is_valid() AS valid FROM {schema}.wh_published_partition_assignment"),
    ("partition ownership", $"SELECT owner_instance_id, state, count(*) AS partitions FROM {schema}.wh_partition_ownership GROUP BY owner_instance_id, state"),
    ("queue counts", $"SELECT (SELECT count(*) FROM {schema}.wh_outbox WHERE processed_at IS NULL) AS outbox_unprocessed, (SELECT count(*) FROM {schema}.wh_inbox) AS inbox, (SELECT count(*) FROM {schema}.wh_event_store) AS events, (SELECT count(*) FROM {schema}.wh_event_store WHERE commit_sequence IS NULL) AS events_unstamped"),
    ("perspective events (first 50)", $"SELECT stream_id, perspective_name, status, instance_id, lease_expiry, attempts, scheduled_for, processed_at FROM {schema}.wh_perspective_events ORDER BY event_work_id LIMIT 50"),
    ("active streams (first 50)", $"SELECT stream_id, partition_number, assigned_instance_id, lease_expiry FROM {schema}.wh_active_streams LIMIT 50"),
  ];

  /// <summary>
  /// Cleans up all test data from the database (truncates all tables).
  /// Also drains Service Bus subscriptions to prevent cross-contamination.
  /// Call this between test classes to ensure isolation.
  /// Gracefully handles the case where the database container has already stopped.
  /// </summary>
  public async Task CleanupDatabaseAsync(CancellationToken cancellationToken = default) {
    if (!_isInitialized) {
      return;
    }

    // Wait for prior test's workers to drain in-flight work BEFORE truncate. Otherwise
    // a perspective worker mid-Apply against a row that gets truncated can still commit
    // a stray UPSERT into wh_per_*, then fire OnPerspectiveEventProcessed — the next
    // test's WaitForPerspectiveProcessingAsync handler sees those stale fires and
    // satisfies its count without the new command's events actually applying. Mirror
    // of RabbitMqIntegrationFixture.CleanupDatabaseAsync step 1.
    try {
      await WaitForWorkersIdleAsync(timeoutMilliseconds: 15000);
    } catch (TimeoutException) {
      Console.WriteLine("[ServiceBusFixture] Workers not idle before cleanup — proceeding with truncation");
    }

    // CRITICAL: Pause both hosts BEFORE draining to prevent competing consumers. The pause is the one run-control path
    // (#2045): the consumers' subscriptions pause, nothing is claimed, and the resume reopens both.
    Console.WriteLine("[ServiceBusFixture] Pausing both hosts before draining...");
    var inventoryRunControl = _inventoryHost!.Services.GetRequiredService<Whizbang.Core.RunControl.IWhizbangKillswitch>();
    var bffRunControl = _bffHost!.Services.GetRequiredService<Whizbang.Core.RunControl.IWhizbangKillswitch>();
    await inventoryRunControl.PauseAsync(cancellationToken);
    await bffRunControl.PauseAsync(cancellationToken);
    Console.WriteLine("[ServiceBusFixture] Both hosts paused.");

    // Drain Service Bus subscriptions to prevent cross-contamination between tests
    Console.WriteLine("[ServiceBusFixture] Draining subscriptions between tests...");
    await _drainSubscriptionsAsync(cancellationToken);
    Console.WriteLine("[ServiceBusFixture] Subscriptions drained.");

    // Truncate all Whizbang tables in the shared database while both hosts are still paused, then resume. Truncating
    // after the resume raced the hosts' own workers for the tables: the TRUNCATE deadlocked against a claim and was
    // retried, and the work tables and in-flight state were wiped under workers that had already resumed, which could
    // leave the next test's first messages unprocessed until its wait timed out. Paused, no worker claims, so nothing
    // races the truncation and the next test starts from empty tables and empty in-flight state.
    // Both InventoryWorker and BFF share the same database, so we only need to truncate once.
    // A deadlock is still retried, for a worker that is mid-statement when the pause lands.
    try {
      const int maxRetries = 3;
      for (var attempt = 1; attempt <= maxRetries; attempt++) {
        try {
          using var scope = _inventoryHost!.Services.CreateScope();
          var dbContext = scope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();

          // Each schema group gets its own DO block so that a missing table in one group
          // doesn't roll back truncations in other groups (PL/pgSQL EXCEPTION rolls back the
          // entire BEGIN...END block's savepoint).
          Console.WriteLine("[ServiceBusFixture] Truncating inventory infrastructure tables...");
          await dbContext.Database.ExecuteSqlRawAsync(@"
              DO $$ BEGIN
                TRUNCATE TABLE inventory.wh_event_store, inventory.wh_outbox, inventory.wh_inbox, inventory.wh_perspective_cursors, inventory.wh_perspective_events, inventory.wh_active_streams, inventory.wh_message_deduplication CASCADE;
              EXCEPTION WHEN undefined_table THEN NULL; END $$;
            ", cancellationToken);

          Console.WriteLine("[ServiceBusFixture] Clearing inventory read models...");
          await dbContext.Database.ExecuteSqlRawAsync(@"
              DO $$ BEGIN
                PERFORM inventory.wh_clear_read_models();
              EXCEPTION WHEN undefined_table THEN NULL; END $$;
            ", cancellationToken);

          Console.WriteLine("[ServiceBusFixture] Truncating BFF infrastructure tables...");
          await dbContext.Database.ExecuteSqlRawAsync(@"
              DO $$ BEGIN
                TRUNCATE TABLE bff.wh_event_store, bff.wh_outbox, bff.wh_inbox, bff.wh_perspective_cursors, bff.wh_perspective_events, bff.wh_active_streams, bff.wh_message_deduplication CASCADE;
              EXCEPTION WHEN undefined_table THEN NULL; END $$;
            ", cancellationToken);

          Console.WriteLine("[ServiceBusFixture] Clearing BFF read models...");
          await dbContext.Database.ExecuteSqlRawAsync(@"
              DO $$ BEGIN
                PERFORM bff.wh_clear_read_models();
              EXCEPTION WHEN undefined_table THEN NULL; END $$;
            ", cancellationToken);
          Console.WriteLine("[ServiceBusFixture] All tables truncated.");

          // Clear publisher in-flight state via the channel writer (the new path tracks in-flight
          // on IWorkChannelWriter directly; the legacy worker just exposed a wrapper).
          _inventoryHost!.Services.GetService<Whizbang.Core.Messaging.IWorkChannelWriter>()?.ClearInFlight();
          _bffHost!.Services.GetService<Whizbang.Core.Messaging.IWorkChannelWriter>()?.ClearInFlight();
          break; // Success
        } catch (Npgsql.PostgresException ex) when (ex.SqlState == "40P01" && attempt < maxRetries) {
          // 40P01 = deadlock_detected: workers still hold locks, retry after delay
          Console.WriteLine($"[ServiceBusFixture] Deadlock during cleanup (attempt {attempt}/{maxRetries}), retrying...");
          await Task.Delay(500 * attempt, cancellationToken);
        } catch (Npgsql.NpgsqlException ex) when (ex.Message.Contains("Failed to connect")) {
          Console.WriteLine("[ServiceBusFixture] Database cleanup skipped - container already stopped");
          break;
        }
      }
    } finally {
      // Resume both hosts only once the tables and the in-flight state are clean, and whatever the cleanup threw.
      await inventoryRunControl.ResumeAsync(cancellationToken);
      await bffRunControl.ResumeAsync(cancellationToken);
      Console.WriteLine("[ServiceBusFixture] Both hosts resumed.");
    }
  }

  /// <summary>
  /// DIAGNOSTIC: Query event types and message associations after events are written.
  /// Helps identify naming mismatches between event_type and message_type columns.
  /// </summary>
  public async Task DumpEventTypesAndAssociationsAsync(CancellationToken cancellationToken = default) {
    using var scope = _inventoryHost!.Services.GetRequiredService<IServiceScopeFactory>().CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();

    var output = new System.Text.StringBuilder();
    output.AppendLine("[DIAGNOSTIC] ===== EVENT TYPE DIAGNOSTIC =====");
    Console.WriteLine("[DIAGNOSTIC] ===== EVENT TYPE DIAGNOSTIC =====");

    // Use ADO.NET directly to avoid EF Core scalar query issues
    var connection = dbContext.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync(cancellationToken);
    }

    // Query actual event types in event store
    await using (var cmd = connection.CreateCommand()) {
      cmd.CommandText = "SELECT DISTINCT event_type FROM inventory.wh_event_store ORDER BY event_type LIMIT 20";
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
      var count = 0;
      while (await reader.ReadAsync(cancellationToken)) {
        var eventType = reader.GetString(0);
        output.AppendLine($"[DIAGNOSTIC]   event_type: '{eventType}'");
        Console.WriteLine($"[DIAGNOSTIC]   event_type: '{eventType}'");
        count++;
      }
      output.AppendLine($"[DIAGNOSTIC] Found {count} distinct event types in wh_event_store");
      Console.WriteLine($"[DIAGNOSTIC] Found {count} distinct event types in wh_event_store");
    }

    // Query registered message associations
    await using (var cmd = connection.CreateCommand()) {
      cmd.CommandText = "SELECT DISTINCT message_type, target_name FROM inventory.wh_message_associations ORDER BY message_type, target_name LIMIT 50";
      await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
      var count = 0;
      output.AppendLine("[DIAGNOSTIC] Registered message associations:");
      Console.WriteLine("[DIAGNOSTIC] Registered message associations:");
      while (await reader.ReadAsync(cancellationToken)) {
        var messageType = reader.GetString(0);
        var targetName = reader.GetString(1);
        output.AppendLine($"[DIAGNOSTIC]   message_type: '{messageType}' -> target: '{targetName}'");
        Console.WriteLine($"[DIAGNOSTIC]   message_type: '{messageType}' -> target: '{targetName}'");
        count++;
      }
      output.AppendLine($"[DIAGNOSTIC] Found {count} message associations");
      Console.WriteLine($"[DIAGNOSTIC] Found {count} message associations");
    }

    output.AppendLine("[DIAGNOSTIC] ================================");
    Console.WriteLine("[DIAGNOSTIC] ================================");
  }

  /// <summary>
  /// Dumps detailed comparison of event types vs associations to detect mismatches.
  /// </summary>
  public async Task DumpTypeNameComparisonAsync(string schemaName = "inventory", CancellationToken cancellationToken = default) {
    using var scope = _inventoryHost!.Services.GetRequiredService<IServiceScopeFactory>().CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();

    Console.WriteLine($"=== TYPE NAME COMPARISON ({schemaName}) ===");

    // Query event types from wh_event_store
    var sql = $"SELECT DISTINCT event_type FROM {schemaName}.wh_event_store ORDER BY event_type";
    var eventTypes = await dbContext.Database.SqlQueryRaw<string>(sql).ToListAsync(cancellationToken);

    // Query message types from wh_message_associations (perspectives only)
    var associationsQuery = $"SELECT DISTINCT message_type FROM {schemaName}.wh_message_associations WHERE association_type = 'perspective' ORDER BY message_type";
    var associations = await dbContext.Database.SqlQueryRaw<string>(associationsQuery).ToListAsync(cancellationToken);

    Console.WriteLine($"Event Types in wh_event_store ({eventTypes.Count}):");
    foreach (var et in eventTypes) {
      Console.WriteLine($"  - {et}");
    }

    Console.WriteLine($"Message Types in wh_message_associations ({associations.Count}):");
    foreach (var mt in associations) {
      Console.WriteLine($"  - {mt}");
    }

    // Detect mismatches
    var mismatches = associations
      .Where(a => !eventTypes.Contains(a) && eventTypes.Any(e => e.Contains(a.Replace("global::", ""))))
      .ToList();

    if (mismatches.Count > 0) {
      Console.WriteLine("=== DETECTED TYPE NAME MISMATCHES ===");
      foreach (var mismatch in mismatches) {
        Console.WriteLine($"Association has 'global::' prefix: {mismatch}");
      }
    }

    Console.WriteLine("=== END TYPE NAME COMPARISON ===");
  }

  /// <summary>
  /// Waits for all pending work (outbox, inbox, perspectives) to complete in BOTH schemas before shutdown.
  /// This prevents in-flight operations from being canceled mid-transaction.
  /// </summary>
  private async Task _waitForPendingWorkAsync(int timeoutMilliseconds = 5000) {
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var attempt = 0;
    var consecutiveEmptyChecks = 0;  // Track consecutive checks with 0 pending work

    while (stopwatch.ElapsedMilliseconds < timeoutMilliseconds) {
      attempt++;

      // Check inventory schema
      using var inventoryScope = _inventoryHost!.Services.CreateScope();
      var inventoryDbContext = inventoryScope.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();
      var inventoryConn = inventoryDbContext.Database.GetDbConnection();
      if (inventoryConn.State != System.Data.ConnectionState.Open) {
        await inventoryConn.OpenAsync();
      }

      await using var invCmd = inventoryConn.CreateCommand();
      invCmd.CommandText = @"
        SELECT
          (SELECT CAST(COUNT(*) AS INTEGER) FROM inventory.wh_outbox WHERE (status & 4) = 0) as outbox,
          (SELECT CAST(COUNT(*) AS INTEGER) FROM inventory.wh_inbox_state WHERE (status & 2) = 0) as inbox,
          (SELECT CAST(COUNT(*) AS INTEGER) FROM inventory.wh_perspective_cursors WHERE (status & 2) = 0 AND (status & 4) = 0) as perspectives";
      await using var invReader = await invCmd.ExecuteReaderAsync();
      await invReader.ReadAsync();
      var invOutbox = invReader.GetInt32(0);
      var invInbox = invReader.GetInt32(1);
      var invPerspectives = invReader.GetInt32(2);

      // Check BFF schema
      using var bffScope = _bffHost!.Services.CreateScope();
      var bffDbContext = bffScope.ServiceProvider.GetRequiredService<ECommerce.BFF.API.BffDbContext>();
      var bffConn = bffDbContext.Database.GetDbConnection();
      if (bffConn.State != System.Data.ConnectionState.Open) {
        await bffConn.OpenAsync();
      }

      await using var bffCmd = bffConn.CreateCommand();
      bffCmd.CommandText = @"
        SELECT
          (SELECT CAST(COUNT(*) AS INTEGER) FROM bff.wh_outbox WHERE (status & 4) = 0) as outbox,
          (SELECT CAST(COUNT(*) AS INTEGER) FROM bff.wh_inbox_state WHERE (status & 2) = 0) as inbox,
          (SELECT CAST(COUNT(*) AS INTEGER) FROM bff.wh_perspective_cursors WHERE (status & 2) = 0 AND (status & 4) = 0) as perspectives";
      await using var bffReader = await bffCmd.ExecuteReaderAsync();
      await bffReader.ReadAsync();
      var bffOutbox = bffReader.GetInt32(0);
      var bffInbox = bffReader.GetInt32(1);
      var bffPerspectives = bffReader.GetInt32(2);

      var totalPending = invOutbox + invInbox + invPerspectives + bffOutbox + bffInbox + bffPerspectives;

      // CRITICAL: Require 3 consecutive checks with 0 pending to prevent race conditions
      // Without this, work might complete momentarily (pending=0), we return immediately,
      // then event cascades trigger new work (e.g., perspective → outbox → ServiceBus → BFF)
      // and disposal happens while new work is in-flight, causing "Query was canceled" errors
      if (totalPending == 0) {
        consecutiveEmptyChecks++;
        if (consecutiveEmptyChecks >= 3) {
          Console.WriteLine($"[ServiceBusFixture] All pending work completed after {stopwatch.ElapsedMilliseconds}ms ({attempt} attempts, {consecutiveEmptyChecks} consecutive empty checks)");
          return;
        }
        // Still at 0, but need more checks to confirm system is truly idle
      } else {
        consecutiveEmptyChecks = 0;  // Reset counter when work is detected
      }

      if (attempt % 2 == 0 || consecutiveEmptyChecks > 0) {
        Console.WriteLine($"[ServiceBusFixture] Waiting for work: Inventory(O={invOutbox},I={invInbox},P={invPerspectives}), BFF(O={bffOutbox},I={bffInbox},P={bffPerspectives}) - {stopwatch.ElapsedMilliseconds}ms elapsed (empty checks: {consecutiveEmptyChecks}/3)");
      }

      await Task.Delay(200);  // Check every 200ms
    }

    Console.WriteLine($"[ServiceBusFixture] Warning: Pending work timeout after {timeoutMilliseconds}ms");
  }

  /// <summary>
  /// Performs SQL diagnostics for event and perspective checkpoint debugging.
  /// Queries inbox, event store, and perspective cursors for a specific event type.
  /// Controlled by WHIZBANG_DEBUG environment variable or debug parameter.
  /// </summary>
  /// <param name="eventTypeName">Simple event type name (e.g., "InventoryRestockedEvent")</param>
  /// <param name="logger">Logger for diagnostic output</param>
  /// <param name="forceDebug">Force debug output regardless of environment variable</param>
  /// <param name="cancellationToken">Cancellation token</param>
  public async Task DiagnoseEventFlowAsync(
    string eventTypeName,
    ILogger? logger = null,
    bool forceDebug = false,
    CancellationToken cancellationToken = default) {

    // Check if debug logging is enabled
    var debugEnabled = forceDebug || Environment.GetEnvironmentVariable("WHIZBANG_DEBUG") == "true";
    if (!debugEnabled || !_isInitialized) {
      return;
    }

    logger ??= GetLogger<ServiceBusIntegrationFixture>();

    var inventoryDbContext = _inventoryScope!.ServiceProvider.GetRequiredService<ECommerce.InventoryWorker.InventoryDbContext>();
    var bffDbContext = _bffScope!.ServiceProvider.GetRequiredService<ECommerce.BFF.API.BffDbContext>();

    // Get current instance IDs for comparison
    var inventoryInstanceProvider = _inventoryScope!.ServiceProvider.GetRequiredService<IServiceInstanceProvider>();
    var bffInstanceProvider = _bffScope!.ServiceProvider.GetRequiredService<IServiceInstanceProvider>();

    logger.LogInformation("[SQL Diagnostic] Inventory InstanceId: {InstanceId}, Service: {ServiceName}",
      inventoryInstanceProvider.InstanceId, inventoryInstanceProvider.ServiceName);
    logger.LogInformation("[SQL Diagnostic] BFF InstanceId: {InstanceId}, Service: {ServiceName}",
      bffInstanceProvider.InstanceId, bffInstanceProvider.ServiceName);
    logger.LogInformation("[SQL Diagnostic] Current UTC time: {Now}", DateTimeOffset.UtcNow);

    // Query 1: Check inbox for event
    // 162 split the inbox: message_type, stream_id, is_event and received_at describe the message
    // and stay on wh_inbox, while status is work state and moved to wh_inbox_state. A diagnostic
    // that reads both therefore joins both. LEFT JOIN rather than JOIN on purpose: a message row
    // with no state row would be a defect worth seeing here, not a row worth hiding.
    const string inboxQuery = @"
      SELECT
        i.message_id AS MessageId,
        i.message_type AS MessageType,
        i.stream_id AS StreamId,
        i.is_event AS IsEvent,
        s.status AS Status,
        i.received_at AS ReceivedAt
      FROM inventory.wh_inbox i
      LEFT JOIN inventory.wh_inbox_state s ON s.message_id = i.message_id
      WHERE i.message_type LIKE '%' || {0} || '%'
      ORDER BY i.received_at DESC
      LIMIT 5";

    var inboxResults = await inventoryDbContext.Database
      .SqlQueryRaw<InboxDiagnosticResult>(inboxQuery, eventTypeName)
      .ToListAsync(cancellationToken);

    logger.LogDebug("[SQL Diagnostic] Inbox results for {EventType}: {Count} messages found",
      eventTypeName, inboxResults.Count);

    foreach (var row in inboxResults) {
      logger.LogDebug("  - MessageId={MessageId}, StreamId={StreamId}, IsEvent={IsEvent}, Status={Status}, ReceivedAt={ReceivedAt}",
        row.MessageId, row.StreamId, row.IsEvent, row.Status, row.ReceivedAt);
    }

    // Query 2: Check event store for event
    const string eventStoreQuery = @"
      SELECT
        event_id AS EventId,
        stream_id AS StreamId,
        event_type AS EventType,
        version AS Version,
        created_at AS CreatedAt
      FROM inventory.wh_event_store
      WHERE event_type LIKE '%' || {0} || '%'
      ORDER BY created_at DESC
      LIMIT 5";

    var eventStoreResults = await inventoryDbContext.Database
      .SqlQueryRaw<EventStoreDiagnosticResult>(eventStoreQuery, eventTypeName)
      .ToListAsync(cancellationToken);

    logger.LogDebug("[SQL Diagnostic] Event store results for {EventType}: {Count} events found",
      eventTypeName, eventStoreResults.Count);

    foreach (var row in eventStoreResults) {
      logger.LogDebug("  - EventId={EventId}, StreamId={StreamId}, Version={Version}, CreatedAt={CreatedAt}",
        row.EventId, row.StreamId, row.Version, row.CreatedAt);
    }

    // Query 3: Check perspective cursors (should exist for streams that have events)
    if (eventStoreResults.Count > 0) {
      var streamIds = string.Join(", ", eventStoreResults.Select(e => $"'{e.StreamId}'"));
      var checkpointQuery = $@"
        SELECT
          perspective_name AS PerspectiveName,
          stream_id AS StreamId,
          last_event_id AS LastEventId,
          status AS Status
        FROM inventory.wh_perspective_cursors
        WHERE stream_id IN ({streamIds})
        ORDER BY perspective_name, stream_id";

      var checkpointResults = await inventoryDbContext.Database
        .SqlQueryRaw<CheckpointDiagnosticResult>(checkpointQuery)
        .ToListAsync(cancellationToken);

      logger.LogDebug("[SQL Diagnostic] Perspective checkpoints for streams with {EventType}: {Count} checkpoints found",
        eventTypeName, checkpointResults.Count);

      foreach (var row in checkpointResults) {
        logger.LogDebug("  - Perspective={PerspectiveName}, StreamId={StreamId}, LastEventId={LastEventId}, Status={Status}",
          row.PerspectiveName, row.StreamId, row.LastEventId, row.Status);
      }

      // Query 3.5: Check Inventory perspective_events
      var inventoryPerspectiveEventsQuery = $@"
        SELECT
          pe.event_work_id AS EventWorkId,
          pe.stream_id AS StreamId,
          pe.perspective_name AS PerspectiveName,
          pe.event_id AS EventId,
          pe.status AS Status,
          pe.instance_id AS InstanceId,
          pe.lease_expiry AS LeaseExpiry,
          pe.processed_at AS ProcessedAt,
          pe.attempts AS Attempts,
          pe.created_at AS CreatedAt
        FROM inventory.wh_perspective_events pe
        INNER JOIN inventory.wh_event_store es ON pe.event_id = es.event_id
        WHERE pe.stream_id IN ({streamIds})
          AND es.event_type LIKE '%' || {0} || '%'
        ORDER BY pe.created_at DESC
        LIMIT 10";

      var inventoryPerspectiveEventResults = await inventoryDbContext.Database
        .SqlQueryRaw<PerspectiveEventDiagnosticResult>(inventoryPerspectiveEventsQuery, eventTypeName)
        .ToListAsync(cancellationToken);

      logger.LogDebug("[SQL Diagnostic] Inventory perspective_events for {EventType}: {Count} events found",
        eventTypeName, inventoryPerspectiveEventResults.Count);

      foreach (var row in inventoryPerspectiveEventResults) {
        var isLeaseExpired = row.LeaseExpiry < DateTimeOffset.UtcNow;
        var isProcessed = row.ProcessedAt != null;
        var matchesInstanceId = row.InstanceId == inventoryInstanceProvider.InstanceId;

        logger.LogDebug("  - EventWorkId={EventWorkId}, Perspective={PerspectiveName}, Status={Status}",
          row.EventWorkId, row.PerspectiveName, row.Status);
        logger.LogDebug("    InstanceId={InstanceId} (matches={Matches}), LeaseExpiry={LeaseExpiry} (expired={Expired}), ProcessedAt={ProcessedAt} (processed={Processed})",
          row.InstanceId, matchesInstanceId, row.LeaseExpiry, isLeaseExpired, row.ProcessedAt, isProcessed);

        if (isProcessed) {
          logger.LogWarning("    ❌ Already processed");
        } else if (!matchesInstanceId) {
          logger.LogWarning("    ❌ InstanceId mismatch");
        } else if (isLeaseExpired) {
          logger.LogWarning("    ❌ Lease expired");
        } else {
          logger.LogInformation("    ✅ Should be claimable");
        }
      }
    }

    // Query 4: Check BFF schema as well
    const string bffEventStoreQuery = @"
      SELECT
        event_id AS EventId,
        stream_id AS StreamId,
        event_type AS EventType,
        version AS Version,
        created_at AS CreatedAt
      FROM bff.wh_event_store
      WHERE event_type LIKE '%' || {0} || '%'
      ORDER BY created_at DESC
      LIMIT 5";

    var bffEventStoreResults = await bffDbContext.Database
      .SqlQueryRaw<EventStoreDiagnosticResult>(bffEventStoreQuery, eventTypeName)
      .ToListAsync(cancellationToken);

    logger.LogDebug("[SQL Diagnostic] BFF event store results for {EventType}: {Count} events found",
      eventTypeName, bffEventStoreResults.Count);

    foreach (var row in bffEventStoreResults) {
      logger.LogDebug("  - EventId={EventId}, StreamId={StreamId}, Version={Version}, CreatedAt={CreatedAt}",
        row.EventId, row.StreamId, row.Version, row.CreatedAt);
    }

    // Query 5: Check BFF perspective cursors
    if (bffEventStoreResults.Count > 0) {
      var bffStreamIds = string.Join(", ", bffEventStoreResults.Select(e => $"'{e.StreamId}'"));
      var bffCheckpointQuery = $@"
        SELECT
          perspective_name AS PerspectiveName,
          stream_id AS StreamId,
          last_event_id AS LastEventId,
          status AS Status
        FROM bff.wh_perspective_cursors
        WHERE stream_id IN ({bffStreamIds})
        ORDER BY perspective_name, stream_id";

      var bffCheckpointResults = await bffDbContext.Database
        .SqlQueryRaw<CheckpointDiagnosticResult>(bffCheckpointQuery)
        .ToListAsync(cancellationToken);

      if (logger.IsEnabled(LogLevel.Debug)) {
        logger.LogDebug("[SQL Diagnostic] BFF perspective cursors for streams with {EventType}: {Count} checkpoints found",
          eventTypeName, bffCheckpointResults.Count);

        foreach (var row in bffCheckpointResults) {
          logger.LogDebug("  - Perspective={PerspectiveName}, StreamId={StreamId}, LastEventId={LastEventId}, Status={Status}",
            row.PerspectiveName, row.StreamId, row.LastEventId, row.Status);
        }
      }

      // Query 6: Check BFF perspective_events (THE CRITICAL QUERY!)
      // This shows us WHY PerspectiveWorker isn't claiming work
      var bffPerspectiveEventsQuery = $@"
        SELECT
          pe.event_work_id AS EventWorkId,
          pe.stream_id AS StreamId,
          pe.perspective_name AS PerspectiveName,
          pe.event_id AS EventId,
          pe.status AS Status,
          pe.instance_id AS InstanceId,
          pe.lease_expiry AS LeaseExpiry,
          pe.processed_at AS ProcessedAt,
          pe.attempts AS Attempts,
          pe.created_at AS CreatedAt
        FROM bff.wh_perspective_events pe
        INNER JOIN bff.wh_event_store es ON pe.event_id = es.event_id
        WHERE pe.stream_id IN ({bffStreamIds})
          AND es.event_type LIKE '%' || {0} || '%'
        ORDER BY pe.created_at DESC
        LIMIT 10";

      var bffPerspectiveEventResults = await bffDbContext.Database
        .SqlQueryRaw<PerspectiveEventDiagnosticResult>(bffPerspectiveEventsQuery, eventTypeName)
        .ToListAsync(cancellationToken);

      logger.LogInformation("[SQL Diagnostic] BFF perspective_events for {EventType}: {Count} events found",
        eventTypeName, bffPerspectiveEventResults.Count);

      foreach (var row in bffPerspectiveEventResults) {
        var isLeaseExpired = row.LeaseExpiry < DateTimeOffset.UtcNow;
        var isProcessed = row.ProcessedAt != null;
        var matchesInstanceId = row.InstanceId == bffInstanceProvider.InstanceId;

        logger.LogInformation("  - EventWorkId={EventWorkId}, Perspective={PerspectiveName}, Status={Status}",
          row.EventWorkId, row.PerspectiveName, row.Status);
        logger.LogInformation("    InstanceId={InstanceId} (matches={Matches}), LeaseExpiry={LeaseExpiry} (expired={Expired}), ProcessedAt={ProcessedAt} (processed={Processed})",
          row.InstanceId, matchesInstanceId, row.LeaseExpiry, isLeaseExpired, row.ProcessedAt, isProcessed);
        logger.LogInformation("    Attempts={Attempts}, CreatedAt={CreatedAt}",
          row.Attempts, row.CreatedAt);

        // Explain WHY this work isn't being claimed
        if (isProcessed) {
          logger.LogWarning("    ❌ NOT CLAIMABLE: Already processed at {ProcessedAt}", row.ProcessedAt);
        } else if (!matchesInstanceId) {
          logger.LogWarning("    ❌ NOT CLAIMABLE: InstanceId mismatch (expected {Expected}, got {Actual})",
            bffInstanceProvider.InstanceId, row.InstanceId);
        } else if (isLeaseExpired) {
          logger.LogWarning("    ❌ NOT CLAIMABLE: Lease expired (expiry={Expiry}, now={Now})",
            row.LeaseExpiry, DateTimeOffset.UtcNow);
        } else {
          logger.LogInformation("    ✅ SHOULD BE CLAIMABLE: All conditions met!");
        }
      }
    }
  }

  /// <summary>
  /// Waits for a message to be published via the outbox worker using the
  /// OnOutboxMessagePublished hook. Deterministic — fires directly from the worker's processing loop.
  /// </summary>
  public async Task<Guid> WaitForOutboxPublishAsync(int timeoutMilliseconds = 30000) {
    var tcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
    // Post-Phase-H: OutboxDrainWorker is the active publish path (OutboxPublishWorker
    // defaults disabled). Both expose OnOutboxMessagePublished; subscribe to whichever
    // is registered as IHostedService so the fixture works on either configuration.
    var hostedServices = InventoryHost.Services.GetHostedWorkers().ToList();
    var drainWorker = hostedServices.OfType<OutboxDrainWorker>().FirstOrDefault();
    var publishWorker = hostedServices.OfType<OutboxPublishWorker>().FirstOrDefault();
    if (drainWorker is null && publishWorker is null) {
      throw new InvalidOperationException("Neither OutboxDrainWorker nor OutboxPublishWorker registered on InventoryHost");
    }
    void handler(OutboxMessagePublishedEvent e) {
      tcs.TrySetResult(e.MessageId);
    }

    if (drainWorker is not null) {
      drainWorker.OnOutboxMessagePublished += handler;
    }
    if (publishWorker is not null) {
      publishWorker.OnOutboxMessagePublished += handler;
    }
    try {
      var effectiveTimeout = Whizbang.Testing.TestTimeouts.Scale(timeoutMilliseconds);
      return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeout));
    } finally {
      if (drainWorker is not null) {
        drainWorker.OnOutboxMessagePublished -= handler;
      }
      if (publishWorker is not null) {
        publishWorker.OnOutboxMessagePublished -= handler;
      }
    }
  }

  /// <summary>
  /// Waits until this fixture's perspective workers have applied
  /// <paramref name="expectedCompletions"/> events belonging to <paramref name="streamId"/>.
  /// </summary>
  /// <remarks>
  /// The stream filter is REQUIRED and no unfiltered wait exists, by design: the shared fixture's
  /// workers keep applying a previous test's in-flight events after that test ends, and an
  /// unfiltered counter let those stale fires satisfy the wait before this test's events were
  /// applied (the InventoryWorker_Perspectives_Materialize and UpdateProduct_PriceOnly flakes).
  /// See <see cref="PerspectiveProcessingWaiter"/> for the counting semantics (sums EventCount).
  /// </remarks>
  /// <param name="expectedCompletions">Total event applications on <paramref name="streamId"/> to wait for.</param>
  /// <param name="streamId">The stream whose events count (for product workflows, the ProductId).</param>
  /// <param name="timeoutMilliseconds">Caller-side wait timeout.</param>
  /// <param name="hostFilter">"inventory", "bff", or null for both.</param>
  public Task WaitForPerspectiveProcessingAsync(
      int expectedCompletions,
      Guid streamId,
      int timeoutMilliseconds = 30000,
      string? hostFilter = null) =>
    WaitForPerspectiveProcessingAsync(expectedCompletions, [streamId], timeoutMilliseconds, hostFilter);

  /// <summary>
  /// Waits until this fixture's perspective workers have applied
  /// <paramref name="expectedCompletions"/> events whose stream is in <paramref name="streamIds"/>,
  /// for tests that wait on events from several streams at once (seeding, batches).
  /// </summary>
  /// <remarks>
  /// The stream filter is REQUIRED and no unfiltered wait exists, by design: see the single-stream
  /// overload and <see cref="PerspectiveProcessingWaiter"/>.
  /// </remarks>
  /// <param name="expectedCompletions">Total event applications across all <paramref name="streamIds"/>.</param>
  /// <param name="streamIds">The streams whose events count; must not be empty.</param>
  /// <param name="timeoutMilliseconds">Caller-side wait timeout.</param>
  /// <param name="hostFilter">"inventory", "bff", or null for both.</param>
  public Task WaitForPerspectiveProcessingAsync(
      int expectedCompletions,
      IReadOnlyCollection<Guid> streamIds,
      int timeoutMilliseconds = 30000,
      string? hostFilter = null) {
    var workers = new List<PerspectiveWorker?>();
    if (hostFilter is null or "inventory") {
      workers.Add(InventoryHost.Services.GetHostedWorker<PerspectiveWorker>());
    }
    if (hostFilter is null or "bff") {
      workers.Add(BffHost.Services.GetHostedWorker<PerspectiveWorker>());
    }
    return PerspectiveProcessingWaiter.WaitAsync(workers, expectedCompletions, streamIds, timeoutMilliseconds);
  }

  /// <summary>
  /// Waits until, on every stream in <paramref name="streamIds"/>, each perspective in <paramref name="expectations"/> has
  /// applied its distinct events (#2237). Prefer it to the summed wait when a test reads every stream's rows afterward:
  /// reports that are not new applies cannot meet it, and a pair that is never applied fails it by name.
  /// </summary>
  /// <param name="streamIds">The streams whose rows the test reads; must not be empty.</param>
  /// <param name="expectations">What each perspective must apply per stream.</param>
  /// <param name="timeoutMilliseconds">Caller-side wait timeout, scaled by <see cref="Whizbang.Testing.TestTimeouts"/>.</param>
  /// <param name="hostFilter">"inventory", "bff", or null for both.</param>
  public async Task WaitForPerspectiveAppliesAsync(
      IReadOnlyCollection<Guid> streamIds,
      IReadOnlyList<PerspectiveApplyExpectation> expectations,
      int timeoutMilliseconds = 30000,
      string? hostFilter = null) {
    var sources = new List<IPerspectiveEventProcessedSource?>();
    if (hostFilter is null or "inventory") {
      sources.Add(PerspectiveWorkerEventSource.Of(InventoryHost.Services.GetHostedWorker<PerspectiveWorker>()));
    }
    if (hostFilter is null or "bff") {
      sources.Add(PerspectiveWorkerEventSource.Of(BffHost.Services.GetHostedWorker<PerspectiveWorker>()));
    }
    using var timeout = new CancellationTokenSource(
      TimeSpan.FromMilliseconds(Whizbang.Testing.TestTimeouts.Scale(timeoutMilliseconds)));
    await PerspectiveProcessingWaiter.WaitForAppliedAsync(sources, streamIds, expectations, timeout.Token);
  }

  /// <summary>
  /// Waits for all workers on both hosts to become idle using deterministic OnWorkProcessingIdle signals.
  /// </summary>
  public async Task WaitForWorkersIdleAsync(int timeoutMilliseconds = 15000) {
    // Phase H step 4b: the drain workers are the active outbox/inbox path; the legacy
    // publisher defaults to disabled and reports IsIdle=true instantly. Polling only it
    // (and PerspectiveWorker) made the fixture truncate while real drain work was
    // still in flight. Wait on every idle-capable worker per host.
    var waits = new List<Task>();

    void WireOnce<TWorker>(
        TWorker? w,
        Func<TWorker, bool> idleGetter,
        Action<TWorker, WorkProcessingIdleHandler> subscribe,
        Action<TWorker, WorkProcessingIdleHandler> unsubscribe)
      where TWorker : class {
      if (w is null) { return; }
      var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      waits.Add(tcs.Task);
      if (idleGetter(w)) { tcs.TrySetResult(true); return; }
      void Handler() { tcs.TrySetResult(true); unsubscribe(w, Handler); }
      subscribe(w, Handler);
      if (idleGetter(w)) { tcs.TrySetResult(true); }
    }

    void WireOutboxPublish(OutboxPublishWorker? w) => WireOnce(w, x => x.IsIdle, (x, h) => x.OnWorkProcessingIdle += h, (x, h) => x.OnWorkProcessingIdle -= h);
    void WireOutboxDrain(OutboxDrainWorker? w) => WireOnce(w, x => x.IsIdle, (x, h) => x.OnWorkProcessingIdle += h, (x, h) => x.OnWorkProcessingIdle -= h);
    void WireInboxDrain(InboxDrainWorker? w) => WireOnce(w, x => x.IsIdle, (x, h) => x.OnWorkProcessingIdle += h, (x, h) => x.OnWorkProcessingIdle -= h);
    void WirePerspective(PerspectiveWorker? w) => WireOnce(w, x => x.IsIdle, (x, h) => x.OnWorkProcessingIdle += h, (x, h) => x.OnWorkProcessingIdle -= h);

    var inventoryHostedServices = _inventoryHost!.Services.GetHostedWorkers().ToList();
    var bffHostedServices = _bffHost!.Services.GetHostedWorkers().ToList();

    WireOutboxPublish(inventoryHostedServices.OfType<OutboxPublishWorker>().FirstOrDefault());
    WireOutboxPublish(bffHostedServices.OfType<OutboxPublishWorker>().FirstOrDefault());
    WireOutboxDrain(inventoryHostedServices.OfType<OutboxDrainWorker>().FirstOrDefault());
    WireOutboxDrain(bffHostedServices.OfType<OutboxDrainWorker>().FirstOrDefault());
    WireInboxDrain(inventoryHostedServices.OfType<InboxDrainWorker>().FirstOrDefault());
    WireInboxDrain(bffHostedServices.OfType<InboxDrainWorker>().FirstOrDefault());
    WirePerspective(inventoryHostedServices.OfType<PerspectiveWorker>().FirstOrDefault());
    WirePerspective(bffHostedServices.OfType<PerspectiveWorker>().FirstOrDefault());

    if (waits.Count == 0) { return; }

    var effectiveTimeout = Whizbang.Testing.TestTimeouts.Scale(timeoutMilliseconds);
    await Task.WhenAll(waits).WaitAsync(TimeSpan.FromMilliseconds(effectiveTimeout));
  }

  /// <summary>
  /// Deterministic-progress variant of <see cref="WaitForPerspectiveProcessingAsync"/>.
  /// Fails fast with structured diagnostics (matched event count, cross-stream fires,
  /// idle ms vs threshold, ceiling) when no matching-stream perspective event has fired
  /// for <paramref name="noProgressIdleMs"/> (default 10 s). When events are flowing the
  /// helper stays patient up to <paramref name="absoluteTimeoutMs"/>. Mirror of the
  /// RabbitMqIntegrationFixture helper — distinguishes flake from genuine pipeline
  /// breakage immediately rather than running out the full configured timeout.
  /// </summary>
  public async Task WaitForPerspectiveProcessingDeterministicAsync(
      int expectedCompletions,
      Guid streamId,
      int noProgressIdleMs = 10000,
      int absoluteTimeoutMs = 60000,
      string? hostFilter = null) {
    var eventCount = 0;
    var observedStreamCount = 0;
    var lastProgressTicks = Environment.TickCount64;
    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var handlers = new List<(PerspectiveWorker worker, PerspectiveEventProcessedHandler handler)>();

    void WireWorker(PerspectiveWorker? worker) {
      if (worker is null) {
        return;
      }

      void handler(PerspectiveEventProcessedEvent e) {
        Interlocked.Increment(ref observedStreamCount);
        if (e.StreamId != streamId) {
          return;
        }
        Interlocked.Exchange(ref lastProgressTicks, Environment.TickCount64);
        var current = Interlocked.Add(ref eventCount, e.EventCount);
        if (current >= expectedCompletions) {
          tcs.TrySetResult(true);
        }
      }

      worker.OnPerspectiveEventProcessed += handler;
      handlers.Add((worker, handler));
    }

    if (hostFilter is null or "inventory") {
      WireWorker(InventoryHost.Services.GetHostedWorker<PerspectiveWorker>());
    }
    if (hostFilter is null or "bff") {
      WireWorker(BffHost.Services.GetHostedWorker<PerspectiveWorker>());
    }

    using var watchdogCts = new CancellationTokenSource();
    var watchdog = Task.Run(async () => {
      while (!tcs.Task.IsCompleted && !watchdogCts.IsCancellationRequested) {
        try { await Task.Delay(1000, watchdogCts.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        var idleMs = Environment.TickCount64 - Interlocked.Read(ref lastProgressTicks);
        if (idleMs > noProgressIdleMs) {
          tcs.TrySetException(new TimeoutException(
            $"Perspective processing stalled — got {Volatile.Read(ref eventCount)}/{expectedCompletions} matching events for stream {streamId:N} after observing {Volatile.Read(ref observedStreamCount)} cross-stream fires, idle for {idleMs}ms (no-progress threshold {noProgressIdleMs}ms, ceiling {absoluteTimeoutMs}ms)."));
          return;
        }
      }
    }, watchdogCts.Token);

    try {
      await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(Whizbang.Testing.TestTimeouts.Scale(absoluteTimeoutMs))).ConfigureAwait(false);
    } finally {
      watchdogCts.Cancel();
      foreach (var (worker, handler) in handlers) {
        worker.OnPerspectiveEventProcessed -= handler;
      }
    }
  }

  public async ValueTask DisposeAsync() {
    // CRITICAL: Wait for all pending work to complete before stopping hosts
    // This prevents in-flight perspective materialization from being canceled mid-transaction
    if (_isInitialized && _inventoryHost != null) {
      try {
        Console.WriteLine("[ServiceBusFixture] Waiting for pending work to complete before shutdown...");
        await _waitForPendingWorkAsync(timeoutMilliseconds: 5000);
        Console.WriteLine("[ServiceBusFixture] All pending work completed.");
      } catch (Exception ex) {
        Console.WriteLine($"[ServiceBusFixture] Warning: Pre-shutdown wait encountered error (non-critical): {ex.Message}");
      }
    }

    // Dispose scopes
    _inventoryScope?.Dispose();
    _bffScope?.Dispose();

    // Stop and dispose hosts (this will close ServiceBus processors/receivers)
    if (_inventoryHost != null) {
      await _inventoryHost.StopAsync(TimeSpan.FromSeconds(10));  // Increased timeout for graceful shutdown
      _inventoryHost.Dispose();
    }

    if (_bffHost != null) {
      await _bffHost.StopAsync(TimeSpan.FromSeconds(10));  // Increased timeout for graceful shutdown
      _bffHost.Dispose();
    }

    // CRITICAL: Wait for AMQP connections to fully close
    // ServiceBus processors dispose asynchronously, and connections need time to clean up
    // Without this delay, connections accumulate and exceed emulator quota (~25)
    Console.WriteLine("[ServiceBusFixture] Waiting for ServiceBus connections to close...");
    await Task.Delay(2000);  // 2 second delay for connection cleanup
    Console.WriteLine("[ServiceBusFixture] ServiceBus connections closed.");

    // Drop the fixture's unique database from SharedPostgresContainer
    // The container itself is NOT disposed - it's shared across all tests
    if (_fixtureDatabaseName != null) {
      try {
        await using var conn = new NpgsqlConnection(SharedPostgresContainer.ConnectionString);
        await conn.OpenAsync();
        // Terminate any remaining connections to the database before dropping
        await conn.ExecuteAsync($@"
          SELECT pg_terminate_backend(pid)
          FROM pg_stat_activity
          WHERE datname = '{_fixtureDatabaseName}' AND pid <> pg_backend_pid()");
        await conn.ExecuteAsync($"DROP DATABASE IF EXISTS \"{_fixtureDatabaseName}\"");
        Console.WriteLine($"[ServiceBusFixture] Dropped database: {_fixtureDatabaseName}");
      } catch (Exception ex) {
        Console.WriteLine($"[ServiceBusFixture] Warning: Failed to drop database {_fixtureDatabaseName}: {ex.Message}");
      }
    }

    // DO NOT dispose shared ServiceBusClient here - it's owned by SharedFixtureSource
    // and should only be disposed once when ALL tests complete
    // Stopping the hosts above closes all ServiceBus processors/receivers properly
  }
}
