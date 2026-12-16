// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using ECommerce.BFF.API;
using ECommerce.BFF.API.Generated;
using ECommerce.BFF.API.Hubs;
using ECommerce.BFF.API.Lenses;
using ECommerce.BFF.API.Perspectives;
using ECommerce.Contracts.Events;
using ECommerce.Contracts.Generated;
using ECommerce.Contracts.Lenses;
using ECommerce_BFF_API;
using FastEndpoints;
using FastEndpoints.OpenApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Routing;
using Whizbang.Core.Startup;
using Whizbang.Core.Transports;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.EFCore.Postgres.Generated;
#if AZURESERVICEBUS
using Whizbang.Transports.AzureServiceBus;
#elif RABBITMQ
using Whizbang.Transports.RabbitMQ;
#endif

// Names the GraphQL types registration HotChocolate's source generator writes: AddBffTypes().
[assembly: HotChocolate.Module("BffTypes")]

var builder = WebApplication.CreateBuilder(args);

// Configure detailed console logging for WorkCoordinator
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => {
  options.SingleLine = true;
  options.TimestampFormat = "[HH:mm:ss] ";
  options.IncludeScopes = true;
});
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Debug);

// Add service defaults (telemetry, health checks, service discovery)
builder.AddServiceDefaults();

// A native AOT publish runs the app once on the JIT to export the OpenAPI document (ExportOpenApiDocsOnPublish in the
// project file). That run maps the endpoints, describes them and exits. Aspire supplies no configuration to it, so
// placeholder connection strings stand in for the real ones; nothing connects to them, because the run starts no
// background service (see before builder.Build()).
if (builder.IsExportMode()) {
  builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
    ["ConnectionStrings:db"] = "Host=localhost",
    ["ConnectionStrings:servicebus"] = "Endpoint=sb://localhost/;SharedAccessKeyName=export;SharedAccessKey=export",
    ["ConnectionStrings:rabbitmq"] = "amqp://localhost",
  });
}

var angularUrl = builder.Configuration["services:ui:http:0"]
    ?? builder.Configuration.GetConnectionString("ui")
    ?? "http://localhost:4200";  // Fallback for local development without Aspire

// Get connection strings from Aspire configuration
// Note: PostgreSQL connection string "db" is resolved by .WithEFCore<BffDbContext>().WithDriver.Postgres

#if AZURESERVICEBUS
var serviceBusConnection = builder.Configuration.GetConnectionString("servicebus")
    ?? throw new InvalidOperationException("Azure Service Bus connection string 'servicebus' not found");

#elif RABBITMQ
var rabbitMqConnection = builder.Configuration.GetConnectionString("rabbitmq")
    ?? throw new InvalidOperationException("RabbitMQ connection string 'rabbitmq' not found");

#endif

// Register combined JsonSerializerOptions in DI container for transport consumer worker
builder.Services.AddSingleton(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

// Register transport
#if AZURESERVICEBUS
// Note: Transport creates JsonSerializerOptions from registry (now includes ECommerce.Contracts converters)
builder.Services.AddAzureServiceBusTransport(serviceBusConnection);
builder.Services.AddAzureServiceBusHealthChecks();

#elif RABBITMQ
builder.Services.AddRabbitMQTransport(rabbitMqConnection);
builder.Services.AddRabbitMQHealthChecks();

#endif

// Add trace store for observability
builder.Services.AddWhizbangInMemoryTraceStore();

// Register service instance provider (MUST be before workers that depend on it)
builder.Services.AddSingleton<IServiceInstanceProvider, ServiceInstanceProvider>();

// Register OrderedStreamProcessor for message ordering in transport consumer workers
builder.Services.AddSingleton<OrderedStreamProcessor>();

// Register unified Whizbang API with EF Core Postgres driver
// This automatically registers ALL infrastructure:
// - NpgsqlDataSource with JSON serialization configured
// - Pooled DbContext factory (HotChocolate parallel resolver safe)
// - Scoped DbContext for mutations/receptors
// - IInbox, IOutbox, IEventStore (using EF Core implementations)
// - IPerspectiveStore<T> and ILensQuery<T> for all discovered perspective models
// Source generator discovers perspective models from BffDbContext
// WithRouting() puts the publish side on the same topology the workers subscribe to. With no
// Inbox/Outbox call that is the DEFAULT: commands publish to inbox.<contract-namespace> — the entity
// the handling service provisions — instead of one shared catch-all every service filters.
_ = builder.Services
  .AddWhizbang()
  // Publish-only service, so there is nothing to own or subscribe to — the call itself is what
  // registers the outbox routing strategy.
  .WithRouting(static _ => { })
  .WithEFCore<BffDbContext>()
  .WithDriver.Postgres;

// Register perspectives (ProductCatalogPerspective, InventoryLevelsPerspective)
// Generated by PerspectiveRunnerRegistryGenerator - registers all IPerspectiveRunner implementations
_ = builder.Services.AddPerspectiveRunners();

// TODO: BFF.API doesn't have receptors, so ReceptorDiscoveryGenerator doesn't run
// Need to refactor SeedMutations to use IOutbox/ITransport instead of IDispatcher
// For now, skip dispatcher registration (SeedMutations will fail until refactored)
// builder.Services.AddWhizbangDispatcher();

builder.Services.AddWhizbangLifecycleMessageDeserializer();

// Register lenses (readonly repositories - high-level interface)
builder.Services.AddScoped<IOrderLens, OrderLens>();
builder.Services.AddScoped<IProductCatalogLens, ProductCatalogLens>();
builder.Services.AddScoped<IInventoryLevelsLens, InventoryLevelsLens>();

// TODO: SeedMutations requires IDispatcher which isn't available in BFF (no receptors)
// Need to refactor to use IOutbox/ITransport
// builder.Services.AddScoped<SeedMutations>();

// Transport consumer - receives events from all services
// Perspectives are invoked automatically via PerspectiveInvoker
var consumerOptions = new TransportConsumerOptions();

#if AZURESERVICEBUS
// Azure Service Bus subscription names (must be unique across all topics in Aspire AppHost model)
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "products",
  RoutingKey: "sub-bff-products"
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "orders",
  RoutingKey: "sub-bff-orders"
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "payments",
  RoutingKey: "sub-bff-payments"
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "shipping",
  RoutingKey: "sub-bff-shipping"
));

#elif RABBITMQ
// RabbitMQ exchanges and queues
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "products",             // RabbitMQ exchange name
  RoutingKey: "bff-products-queue" // RabbitMQ queue name
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "orders",
  RoutingKey: "bff-orders-queue"
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "payments",
  RoutingKey: "bff-payments-queue"
));
consumerOptions.Destinations.Add(new TransportDestination(
  Address: "shipping",
  RoutingKey: "bff-shipping-queue"
));

#endif

builder.Services.AddSingleton(consumerOptions);
// This host names its destinations by hand rather than calling AddTransportConsumer(), so it hosts the consumer
// itself, with its start point: Accept commands, once this instance's row says it is eligible for work.
builder.Services.AddWhizbangWorker<TransportConsumerWorker>();

// Outbox publisher worker - publishes pending messages from outbox to Service Bus
// Options configured via appsettings.json "WorkCoordinatorPublisher" section.
// ClaimWorker into PerspectiveOnly mode so the two pollers don't race.
// Configure PerspectiveWorkerOptions from appsettings.json
builder.Services.AddOptions<PerspectiveWorkerOptions>()
  .Bind(builder.Configuration.GetSection("PerspectiveWorker"));

// Register event type provider for AOT-compatible polymorphic event deserialization
builder.Services.AddSingleton<IEventTypeProvider, ECommerce.Contracts.ECommerceEventTypeProvider>();

// Perspective worker - processes perspective checkpoints (event replay for read models).
// AddWhizbang() hosts it, starting at Accept commands.

// Add HotChocolate GraphQL server with filtering/sorting/projection support. AddBffTypes() is generated by
// HotChocolate's source generator from the [QueryType] class, so the schema is registered without runtime type
// scanning (native AOT, #3138).
builder.Services
  .AddGraphQLServer()
  .AddBffTypes()
  // SeedMutations is not a GraphQL type yet: it needs IDispatcher (see the TODO above)
  .AddFiltering()  // Enable WHERE clauses
  .AddSorting()    // Enable ORDER BY clauses
  .AddProjections();  // Enable field selection optimization

// Add FastEndpoints for REST API. DiscoveredTypes is generated by FastEndpoints' source generator: the endpoints are
// found at compile time, not by scanning assemblies at startup.
builder.Services.AddFastEndpoints(DiscoveredTypes.All);
// OpenAPI document for the endpoints (FastEndpoints.OpenApi, on Microsoft.AspNetCore.OpenApi). A native AOT publish
// exports it to wwwroot/openapi before compiling (ExportOpenApiDocsOnPublish in the project file).
builder.Services.OpenApiDocument(o => o.DocumentName = "v1");

// Add SignalR for real-time client updates (AOT-compatible with typed hub)
builder.Services.AddSignalR()
  .AddJsonProtocol(options => {
    // Use global registry for AOT compatibility (includes all registered contexts)
    options.PayloadSerializerOptions = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();
  });

// Add CORS for Angular - uses Aspire service discovery to get Angular URL
builder.Services.AddCors(options => {
  options.AddDefaultPolicy(policy => {
    policy.WithOrigins(angularUrl)  // Angular URL from Aspire service discovery
      .AllowAnyHeader()
      .AllowAnyMethod()
      .AllowCredentials();  // Required for SignalR
  });
});

// The OpenAPI export run starts the host to describe the endpoints: no worker, consumer or warmup runs in it.
if (builder.IsExportMode()) {
  builder.Services.RemoveAll<IHostedService>();
}

var app = builder.Build();

// Log discovered Angular URL for debugging
app.Logger.LogInformation("CORS configured for Angular UI at: {AngularUrl}", angularUrl);


// Development-only: Auto-seed products on startup
// TODO: Disabled until SeedMutations refactored to not use IDispatcher
// #if DEBUG
// if (app.Environment.IsDevelopment()) {
//   using (var scope = app.Services.CreateScope()) {
//     var seedMutations = scope.ServiceProvider.GetRequiredService<SeedMutations>();
//     try {
//       var seededCount = await seedMutations.SeedProducts();
//       if (seededCount > 0) {
//         app.Logger.LogInformation("Development seeding: {Count} products seeded", seededCount);
//       }
//     } catch (Exception ex) {
//       app.Logger.LogWarning(ex, "Development seeding failed - continuing anyway");
//     }
//   }
// }
// #endif

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment()) {
  app.UseDeveloperExceptionPage();
}

app.UseHttpsRedirection();

// Enable CORS before other middleware
app.UseCors();

// FastEndpoints (REST API). The serializer contexts (Generated/FastEndpoints) and the binding cache are generated, so
// requests and responses are read and written without reflection.
app.UseFastEndpoints(config => {
  config.Endpoints.RoutePrefix = "api";
  config.Serializer.Options.AddSerializerContextsFromECommerce_BFF_API();
  config.Binding.ReflectionCache.AddFromECommerceBFFAPI();
});

// During the native AOT publish, the build runs the app once with export-openapi-docs=true: it writes the document
// and exits here. Otherwise this returns at once.
await app.ExportOpenApiDocsAndExitAsync("v1");

// OpenAPI: generated live in development, the exported document served as a static file otherwise.
if (app.Environment.IsDevelopment()) {
  app.MapOpenApi();
} else {
  app.UseStaticFiles();
}

// Map SignalR hubs
app.MapHub<OrderStatusHub>("/hubs/order-status");
app.MapHub<ProductInventoryHub>("/hubs/product-inventory");

// Map GraphQL endpoint with the Nitro GraphQL IDE
app.MapGraphQL("/graphql");

// Aspire health checks and diagnostics
app.MapDefaultEndpoints();

// Initialize database schema before serving (after the pipeline, so an OpenAPI export run never reaches it)
// Uses generated EnsureWhizbangDatabaseInitializedAsync() extension method
// Creates all PerspectiveRow<T> entities + Inbox/Outbox/EventStore tables + PostgreSQL functions
using (var scope = app.Services.CreateScope()) {
  var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
  var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
  await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger);
}

app.Run();
