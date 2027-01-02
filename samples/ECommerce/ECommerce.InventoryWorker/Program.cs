// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Generated;
using ECommerce.Contracts.Lenses;
using ECommerce.InventoryWorker;
using ECommerce.InventoryWorker.Generated;
using ECommerce.InventoryWorker.Lenses;
using ECommerce.InventoryWorker.Services;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
#if AZURESERVICEBUS
using Whizbang.Transports.AzureServiceBus;
#elif RABBITMQ
using Whizbang.Transports.RabbitMQ;
#endif

var builder = Host.CreateApplicationBuilder(args);

// Add service defaults (telemetry, health checks, service discovery)
builder.AddServiceDefaults();

// Get connection strings from Aspire configuration
// Note: PostgreSQL connection string "db" is resolved by .WithEFCore<InventoryDbContext>().WithDriver.Postgres

#if AZURESERVICEBUS
var serviceBusConnection = builder.Configuration.GetConnectionString("servicebus")
    ?? throw new InvalidOperationException("Azure Service Bus connection string 'servicebus' not found");

// Register Azure Service Bus transport
// Note: Transport uses JsonContextRegistry internally for serialization
builder.Services.AddAzureServiceBusTransport(serviceBusConnection);
builder.Services.AddAzureServiceBusHealthChecks();

#elif RABBITMQ
var rabbitMqConnection = builder.Configuration.GetConnectionString("rabbitmq")
    ?? throw new InvalidOperationException("RabbitMQ connection string 'rabbitmq' not found");

// Register RabbitMQ transport
builder.Services.AddRabbitMQTransport(rabbitMqConnection);
builder.Services.AddRabbitMQHealthChecks();

#endif

// Add trace store for observability
builder.Services.AddWhizbangInMemoryTraceStore();

// Register service instance provider (MUST be before workers that depend on it)
builder.Services.AddSingleton<IServiceInstanceProvider, ServiceInstanceProvider>();

// Register OrderedStreamProcessor for message ordering in ServiceBusConsumerWorker
builder.Services.AddSingleton<OrderedStreamProcessor>();

// Register unified Whizbang API with EF Core Postgres driver
// This automatically registers ALL infrastructure:
// - NpgsqlDataSource with JSON serialization configured
// - Pooled DbContext factory (HotChocolate parallel resolver safe)
// - Scoped DbContext for mutations/receptors
// - IInbox, IOutbox, IEventStore (using EF Core implementations)
// - IPerspectiveStore<T> and ILensQuery<T> for all discovered perspective models
// Source generator discovers ProductDto, InventoryLevelDto from perspective implementations
// WithRouting() configures message routing and AddTransportConsumer() auto-generates subscriptions.
// No Inbox/Outbox call: the DEFAULT topology is per-namespace command inboxes — this worker
// subscribes to one inbox.<contract-namespace> entity per command namespace its receptors handle
// (plus the system broadcast inbox), and never to a catch-all everyone else's traffic flows through.
_ = builder.Services
  .AddWhizbang()
  .WithRouting(routing => {
    // The events this worker reacts to need no SubscribeTo: the topic of every event namespace its receptors and
    // perspectives handle (ecommerce.contracts.events) is subscribed automatically.
    routing.OwnDomains("ecommerce.inventory.commands");
  })
  .WithEFCore<InventoryDbContext>()
  .WithDriver.Postgres
  .AddTransportConsumer();

// Register Whizbang generated services (from ECommerce.Contracts)
builder.Services.AddReceptors();

// Register generated perspective runners (ProductCatalogPerspective, InventoryLevelsPerspective)
// This registers IPerspectiveRunnerRegistry + all discovered IPerspectiveRunner implementations
builder.Services.AddPerspectiveRunners();

// Register perspective instances (needed by runners)
builder.Services.AddScoped<ECommerce.InventoryWorker.Perspectives.ProductCatalogPerspective>();
builder.Services.AddScoped<ECommerce.InventoryWorker.Perspectives.InventoryLevelsPerspective>();

// Register dispatcher for sending commands
builder.Services.AddWhizbangDispatcher();

builder.Services.AddWhizbangLifecycleMessageDeserializer();

// Register lenses (readonly repositories using EF Core ILensQuery)
builder.Services.AddScoped<IProductLens, ProductLens>();
builder.Services.AddScoped<IInventoryLens, InventoryLens>();

// Perspective worker - processes perspective checkpoints using IPerspectiveRunner instances
// Options configured via appsettings.json "PerspectiveWorker" section
builder.Services.AddOptions<PerspectiveWorkerOptions>()
  .Bind(builder.Configuration.GetSection("PerspectiveWorker"));

// Register event type provider for AOT-compatible polymorphic event deserialization
builder.Services.AddSingleton<IEventTypeProvider, ECommerce.Contracts.ECommerceEventTypeProvider>();

// AddWhizbang() hosts the perspective worker, starting at Accept commands.

builder.Services.AddWhizbangWorker<Worker>();

// Seeds the product catalog the first time the service starts (twelve products, each with a UUIDv7 id), so the
// catalog and the order flow have something to work on. Hosted with its start point, like every worker: it sends
// its commands once the service accepts commands.
builder.Services.AddScoped<ProductCatalogSeeder>();
builder.Services.AddWhizbangWorker<ProductSeedService>();

var host = builder.Build();

// Initialize database schema on startup
// Uses generated EnsureWhizbangDatabaseInitializedAsync() extension method
// Creates Inbox/Outbox/EventStore tables + PostgreSQL functions + PerspectiveRow<T> tables
using (var scope = host.Services.CreateScope()) {
  var dbContext = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
  var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
  await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger);
}

host.Run();
