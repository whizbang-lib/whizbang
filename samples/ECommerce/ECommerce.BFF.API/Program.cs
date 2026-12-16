// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using ECommerce.BFF.API;
using ECommerce.BFF.API.Generated;
using ECommerce.BFF.API.GraphQL;
using ECommerce.BFF.API.Hubs;
using ECommerce.BFF.API.Lenses;
using ECommerce.BFF.API.Perspectives;
using ECommerce.Contracts.Events;
using ECommerce.Contracts.Generated;
using ECommerce.Contracts.Lenses;
using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.EntityFrameworkCore;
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

var angularUrl = builder.Configuration["services:ui:http:0"]
    ?? builder.Configuration.GetConnectionString("ui")
    ?? "http://localhost:4200";  // Fallback for local development without Aspire

// The BFF's Whizbang registrations (transport, read models, perspectives, lenses, event consumer), in one method a
// test also calls to prove the composition resolves (BffServiceRegistration).
builder.Services.AddBffServices(builder.Configuration);

// TODO: SeedMutations requires IDispatcher which isn't available in BFF (no receptors)
// Need to refactor to use IOutbox/ITransport
// builder.Services.AddScoped<SeedMutations>();

// Add HotChocolate GraphQL server with filtering/sorting/projection support
builder.Services
  .AddGraphQLServer()
  .AddQueryType<CatalogQueries>()
  // .AddMutationType<SeedMutations>()  // TODO: Disabled until SeedMutations refactored
  .AddFiltering()  // Enable WHERE clauses
  .AddSorting()    // Enable ORDER BY clauses
  .AddProjections();  // Enable field selection optimization

// Outbox publisher worker - publishes pending messages from outbox to Service Bus
// Options configured via appsettings.json "WorkCoordinatorPublisher" section.
// ClaimWorker into PerspectiveOnly mode so the two pollers don't race.
// Perspective worker - processes perspective checkpoints (event replay for read models).
// AddWhizbang() hosts it, starting at Accept commands.

// Add FastEndpoints for REST API (AOT-compatible)
builder.Services.AddFastEndpoints();
builder.Services.SwaggerDocument();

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

var app = builder.Build();

// Log discovered Angular URL for debugging
app.Logger.LogInformation("CORS configured for Angular UI at: {AngularUrl}", angularUrl);

// Initialize database schema on startup
// Uses generated EnsureWhizbangDatabaseInitializedAsync() extension method
// Creates all PerspectiveRow<T> entities + Inbox/Outbox/EventStore tables + PostgreSQL functions
using (var scope = app.Services.CreateScope()) {
  var dbContext = scope.ServiceProvider.GetRequiredService<BffDbContext>();
  var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
  await dbContext.EnsureWhizbangDatabaseInitializedAsync(logger);
}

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
  app.UseSwaggerGen(); // FastEndpoints Swagger UI
}

app.UseHttpsRedirection();

// Enable CORS before other middleware
app.UseCors();

// FastEndpoints (REST API)
app.UseFastEndpoints(config => config.Endpoints.RoutePrefix = "api");

// Map SignalR hubs
app.MapHub<OrderStatusHub>("/hubs/order-status");
app.MapHub<ProductInventoryHub>("/hubs/product-inventory");

// Map GraphQL endpoint with Banana Cake Pop UI (GraphQL IDE)
app.MapGraphQL("/graphql");

// Aspire health checks and diagnostics
app.MapDefaultEndpoints();

app.Run();
