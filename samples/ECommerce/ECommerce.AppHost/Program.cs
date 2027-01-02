// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.AppHost;
#if AZURESERVICEBUS
using Whizbang.Hosting.Azure.ServiceBus;
#elif RABBITMQ
using Whizbang.Hosting.RabbitMQ;
#endif

var builder = DistributedApplication.CreateBuilder(args);

// Add PostgreSQL database with pgAdmin (persistent across restarts)
// Password configured via Parameters section in appsettings.json
var postgres = builder.AddPostgres("postgres")
    .WithDataVolume("postgres-data")  // Named volume for persistent PostgreSQL data at /var/lib/postgresql/data
    .WithLifetime(ContainerLifetime.Persistent)  // Keep container running
    .WithPgAdmin(pgadmin => pgadmin
        .WithLifetime(ContainerLifetime.Persistent));  // Keep pgAdmin running (settings in container)

// Create databases for each service (or use a shared database)
var ordersDb = postgres.AddDatabase("ordersdb");
var inventoryDb = postgres.AddDatabase("inventorydb");
var paymentDb = postgres.AddDatabase("paymentdb");
var shippingDb = postgres.AddDatabase("shippingdb");
var notificationDb = postgres.AddDatabase("notificationdb");
var bffDb = postgres.AddDatabase("bffdb");

#if AZURESERVICEBUS
// Add Azure Service Bus Emulator for local development (persistent container)
// The emulator runs in a Docker container and provides a local Service Bus instance
// When publishing to production, Aspire generates the correct Bicep for real Azure Service Bus
var messagingInfra = builder.AddAzureServiceBus("servicebus")
    .RunAsEmulator(configureContainer => configureContainer
        .WithLifetime(ContainerLifetime.Persistent));  // Keep container running (data in container)

// The emulator cannot create a topic or a subscription on demand, so every entity the services use is declared here,
// from the one table of the fleet's topology (FleetTopology.cs): each topic a service publishes to or subscribes to,
// and one subscription per subscribing service, named as the transport names it. Each subscription takes every
// message of its topic; the service discards what it has no handler for.
foreach (var topic in ECommerce.AppHost.FleetTopology.Topics) {
  var topicResource = messagingInfra.AddServiceBusTopic(ECommerce.AppHost.FleetTopology.ResourceNameOf(topic), topic.Name);
  foreach (var service in ECommerce.AppHost.FleetTopology.SubscribersOf(topic)) {
    topicResource
      .AddServiceBusSubscription(
        ECommerce.AppHost.FleetTopology.ResourceNameOf(service, topic),
        Whizbang.Transports.AzureServiceBus.ServiceBusSubscriptionNameHelper.GenerateSubscriptionName(service.Name, topic.Name))
      .WithTrueFilter();
  }
}

#elif RABBITMQ
// Add RabbitMQ for local development (persistent container)
// The RabbitMQ container provides AMQP messaging with Management UI
var messagingInfra = builder.AddRabbitMQ("rabbitmq")
    .WithManagementPlugin()  // Enable management UI at http://localhost:15672
    .WithLifetime(ContainerLifetime.Persistent);  // Keep container running

// The RabbitMQ transport declares its own exchanges, queues and bindings when a service starts, so nothing here is
// needed for the services to run. These declarations describe the fleet's topology (FleetTopology.cs) on the
// resource: each exchange a service publishes to or consumes from, and each service's queue on it. The queue names
// are the transport's; its bindings are narrower than "#" where a queue takes only some routing keys (a command
// inbox is bound once per command the service handles).
foreach (var topic in ECommerce.AppHost.FleetTopology.Topics) {
  messagingInfra.WithExchange(topic.Name, "topic");
  foreach (var service in ECommerce.AppHost.FleetTopology.SubscribersOf(topic)) {
    messagingInfra.WithQueueBinding($"{service.Name}-{topic.Name}", topic.Name, "#");
  }
}

#endif

// Add all ECommerce services with infrastructure dependencies
// WithTelemetryProfile passes the Telemetry settings to each service: the tracing profile (Default or Full) and,
// when set, your own OTLP endpoint. See TelemetryProfile.cs.
// IMPORTANT: Using --no-build to prevent concurrent rebuild conflicts on shared libraries (Whizbang.Core)
// The preLaunchTask in VSCode builds all services once before launching Aspire
var orderService = builder.AddDotnetProject("orderservice", "../ECommerce.OrderService.API/ECommerce.OrderService.API.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(ordersDb, "db")
    .WithReference(messagingInfra)
    .WaitFor(ordersDb)
    .WaitFor(messagingInfra)
    .WithExternalHttpEndpoints();

var inventoryWorker = builder.AddDotnetProject("inventoryworker", "../ECommerce.InventoryWorker/ECommerce.InventoryWorker.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(inventoryDb, "db")
    .WithReference(messagingInfra)
    .WaitFor(inventoryDb)
    .WaitFor(messagingInfra);

var paymentWorker = builder.AddDotnetProject("paymentworker", "../ECommerce.PaymentWorker/ECommerce.PaymentWorker.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(paymentDb, "db")
    .WithReference(messagingInfra)
    .WaitFor(paymentDb)
    .WaitFor(messagingInfra);

var shippingWorker = builder.AddDotnetProject("shippingworker", "../ECommerce.ShippingWorker/ECommerce.ShippingWorker.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(shippingDb, "db")
    .WithReference(messagingInfra)
    .WaitFor(shippingDb)
    .WaitFor(messagingInfra);

var notificationWorker = builder.AddDotnetProject("notificationworker", "../ECommerce.NotificationWorker/ECommerce.NotificationWorker.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(notificationDb, "db")
    .WithReference(messagingInfra)
    .WaitFor(notificationDb)
    .WaitFor(messagingInfra);

// Angular UI integration - Fixed port 4200 via PORT environment variable
// Uses run-script-os in package.json to pass $PORT to ng serve
var angularApp = builder.AddJavaScriptApp("ui", "../ECommerce.UI", "start")
    .WithHttpEndpoint(port: 4200, env: "PORT")
    .WithExternalHttpEndpoints();

var bffService = builder.AddDotnetProject("bff", "../ECommerce.BFF.API/ECommerce.BFF.API.csproj")
    .WithArgs("--no-build")
    .WithTelemetryProfile(builder.Configuration)
    .WithReference(bffDb, "db")
    .WithReference(messagingInfra)
    .WithReference(angularApp)  // BFF can discover Angular URL for CORS
    .WaitFor(bffDb)
    .WaitFor(messagingInfra)
    .WaitFor(angularApp)  // Wait for Angular to be ready
    .WithExternalHttpEndpoints();

// Add custom URLs for easy navigation in Aspire dashboard
bffService
    .WithUrlForEndpoint("http", url => {
      url.DisplayText = "📖 Swagger UI";
      url.Url = "/swagger";
    })
     .WithUrlForEndpoint("http", url => {
       url.DisplayText = "🚀 GraphQL";
       url.Url = "/graphql";
     });

builder.Build().Run();
