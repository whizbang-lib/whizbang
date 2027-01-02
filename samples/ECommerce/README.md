# ECommerce Sample Application

A production-ready distributed e-commerce application demonstrating the Whizbang messaging library with .NET Aspire orchestration.

## Architecture Overview

This sample implements a microservices-based e-commerce system using event-driven architecture, CQRS patterns, and a Backend for Frontend (BFF) architecture for the user interface.

### Frontend

**ECommerce.UI** (Angular 20, Port 4200)
- Modern Angular 20 application with Clarity Design System
- Real-time order updates via SignalR WebSocket connection
- State management: NgRx hybrid approach (Signal Store + traditional Store/Effects)
- Features:
  - Product catalog with 12 soccer team swag items
  - Shopping cart with live total calculations
  - Order tracking with real-time status updates
  - Admin dashboard with statistics and inventory management

### Backend Services

1. **BFF.API** (Backend for Frontend, Port 7001)
   - Dedicated API for the Angular UI
   - SignalR hub at `/hubs/order-status` for real-time updates
   - **Perspectives**: Event listeners that update denormalized read models
     - `OrderSummaryPerspective`: Maintains order status snapshots
     - `OrderStatsPerspective`: Calculates aggregate statistics
     - `ProductInventoryPerspective`: Tracks real-time inventory
   - **Lenses**: Query-optimized read repositories using Dapper
     - `OrderLens`: Fast queries for order data
     - `ProductLens`: Product catalog queries
   - **Fire-and-forget Commands**: Returns correlation IDs immediately, processes async
   - Real-time SignalR notifications pushed to connected clients via Perspectives

2. **OrderService.API** (Port 5000)
   - REST API (FastEndpoints) at `/api/*`
   - GraphQL API (HotChocolate) at `/graphql`
   - Handles order creation and queries
   - Emits `OrderCreatedEvent`

3. **InventoryWorker** (Background Service)
   - Consumes `OrderCreatedEvent`
   - Reserves inventory for each line of the order
   - Emits `InventoryReservedEvent`
   - Owns the product catalog, and seeds it with twelve products the first time it starts

4. **PaymentWorker** (Background Service)
   - Consumes `OrderCreatedEvent`
   - Takes the payment
   - Emits `PaymentProcessedEvent`, or `PaymentFailedEvent` when the payment is declined

5. **ShippingWorker** (Background Service)
   - Consumes `PaymentProcessedEvent`
   - Creates the shipment
   - Emits `ShipmentCreatedEvent`

6. **NotificationWorker** (Background Service)
   - Consumes `OrderCreatedEvent`, `PaymentFailedEvent` and `ShipmentCreatedEvent`
   - Sends the customer a notification for each and emits `NotificationSentEvent`

### The Order Flow

One order travels through every service. Each step is a receptor that **returns** the next message, and Whizbang
cascades what a receptor returns: it stores a returned event and sends it to the other services, and it dispatches a
returned command to the receptor that handles it.

```
POST /api/orders (OrderService.API)
  CreateOrderCommand -> CreateOrderReceptor -> OrderCreatedEvent
    InventoryWorker:    OrderInventoryReceptor    -> ReserveInventoryCommand (one per line) -> InventoryReservedEvent
    PaymentWorker:      OrderPaymentReceptor      -> ProcessPaymentCommand -> PaymentProcessedEvent | PaymentFailedEvent
    NotificationWorker: OrderNotificationReceptor -> SendNotificationCommand -> NotificationSentEvent
  PaymentProcessedEvent
    ShippingWorker:     PaymentShippingReceptor   -> CreateShipmentCommand -> ShipmentCreatedEvent
  PaymentFailedEvent
    NotificationWorker: PaymentFailedNotificationReceptor -> SendNotificationCommand -> NotificationSentEvent
  ShipmentCreatedEvent
    NotificationWorker: ShipmentNotificationReceptor      -> SendNotificationCommand -> NotificationSentEvent
  every event -> BFF.API perspectives (the order, catalog and inventory read models)
```

- **A receptor emits each message once, by returning it.** No receptor here publishes the event it returns: doing both
  stores and delivers the event twice, and every later step doubles again. See the docs site,
  fundamentals/dispatcher/message-cascade.
- **A declined payment is an outcome, not a fault.** `ProcessPaymentReceptor` returns `PaymentFailedEvent` rather than
  throwing, so the command is handled once. The sample's payment provider (`SimulatedPaymentGateway`) approves every
  payment up to 1000 and declines a larger one: order more than that to see a declined payment.
- **Every id is a UUIDv7.** `ProductId`, `OrderId` and `CustomerId` refuse any other version, so a request has to carry
  UUIDv7 values; the seeded products and every id the services mint are UUIDv7.

### Infrastructure

- **PostgreSQL**: Persistent storage for outbox/inbox patterns and message state
  - `bffdb`: BFF API database (perspectives, read models)
  - `ordersdb`: Order service database
  - `inventorydb`: Inventory service database
  - `paymentdb`: Payment service database
  - `shippingdb`: Shipping service database
  - `notificationdb`: Notification service database

- **Azure Service Bus** (the default) or **RabbitMQ** (`-p:TransportProvider=RabbitMQ`): cross-service message transport
  - `ecommerce.contracts.events`: every service publishes its events here (the topic of the events' namespace), and
    every consuming service has its own subscription on it
  - `inbox.ecommerce.contracts.commands`: commands, received by the services that handle one
  - `inbox.whizbang`, `inbox.whizbang.service.<service>` and the `whizbang.*` topics: Whizbang's own coordination
  - The names are derived by Whizbang's routing; no service names a topic by hand. `ECommerce.AppHost/FleetTopology.cs`
    lists them all, and the AppHost declares the Azure Service Bus emulator's entities from that table (the emulator
    cannot create one on demand). The RabbitMQ transport declares its own exchanges and queues

- **SignalR**: Real-time WebSocket communication
  - BFF API hosts SignalR hub for pushing live updates to Angular UI
  - Perspectives automatically trigger SignalR notifications on event handling

### Messaging Patterns

#### BFF Architecture with Perspectives

The **Backend for Frontend (BFF)** pattern provides a dedicated API layer optimized for the Angular UI:

**Perspectives** - Event-driven read model updates:
- Implement `IPerspectiveOf<TEvent>` to listen for specific events
- Automatically update denormalized tables optimized for queries
- Trigger SignalR notifications to push updates to connected UI clients
- Examples:
  - `OrderSummaryPerspective`: Updates order status table on every order event
  - `OrderStatsPerspective`: Maintains aggregate statistics for dashboard
  - `ProductInventoryPerspective`: Real-time inventory tracking

**Lenses** - Query-optimized repositories:
- Read-only repositories using Dapper for fast queries
- Query denormalized data updated by Perspectives
- No business logic - pure data access layer
- Examples:
  - `OrderLens`: Fast order lookups by ID, customer, status
  - `ProductLens`: Product catalog queries

**Fire-and-forget Commands**:
- API immediately returns correlation ID to caller
- Command processing happens asynchronously
- UI polls or receives SignalR updates for status
- Prevents long-running HTTP requests

#### Outbox Pattern
- Events are first stored in PostgreSQL outbox table
- `OutboxPublisherWorker` reliably publishes events to Azure Service Bus
- Guarantees at-least-once delivery across service boundaries

#### Inbox Pattern
- `ServiceBusConsumerWorker` deduplicates incoming messages
- Tracks processed message IDs in PostgreSQL inbox table
- Ensures exactly-once processing within each service

#### Command Topology (per-namespace inboxes)

Every service here calls `WithRouting(...)` with **no inbox/outbox strategy call**, which is the
default topology:

- a service subscribes to one `inbox.<contract-namespace>` entity per command namespace its
  receptors handle, plus the system broadcast inbox `inbox.whizbang`;
- publishers send commands to those same entities (the derivation is shared, so publisher and
  subscriber can never disagree), and events keep going to per-namespace domain topics;
- there is **no catch-all** topic that every service binds to and filters.

That is three broker operations per command — send, deliver, settle — instead of one send plus a
delivery-and-discard for every other service bound to a shared inbox.

**`ECommerce.NotificationWorker` deliberately differs**: it adds `KeepSharedInbox()`, the
mid-migration shape. It subscribes to its per-namespace inboxes *and* the legacy catch-all, so it
receives whether or not a given publisher has been upgraded — a strict superset. That is the
configuration a fleet runs in while it migrates service by service.

##### Migrating an existing service

An existing service that names a legacy strategy explicitly keeps working untouched — that choice
also restores the pre-migration routing state, so its shared inbox is still provisioned:

```csharp
// Unchanged on upgrade: legacy strategies, shared inbox still created, nothing flipped.
routing.Inbox.UseSharedTopic("inbox")
       .Outbox.UseSharedTopic("inbox");
```

To adopt the new topology, migrate one namespace at a time:

1. **Handling service** — drop the `Inbox.UseSharedTopic(...)` call and add `KeepSharedInbox()`. It
   now provisions and subscribes to its per-namespace inboxes while keeping the catch-all, so
   nothing is missed while publishers lag.
2. **Each publisher** — flip that one namespace: `routing.RouteCommandNamespaceToInbox("myapp.orders.commands")`,
   or the configuration entry `Whizbang:Routing:CommandNamespacesToInbox`. Rolling back is removing
   the entry; `RouteNoCommandNamespacesToInbox()` (or
   `Whizbang:Routing:RouteAllCommandNamespacesToInbox=false`) rolls the publisher back entirely.
3. **When every namespace is flipped** — drop `KeepSharedInbox()` and the remaining strategy calls.
   The catch-all is then referenced by nothing and can be deleted at the broker.

Each step is configuration-bindable, so a migration step or a rollback needs no code change.

## Project Structure

```
ECommerce/
├── ECommerce.AppHost/              # .NET Aspire orchestration
├── ECommerce.ServiceDefaults/       # Shared telemetry, health checks
├── ECommerce.UI/                    # Angular 20 frontend application
│   ├── src/app/
│   │   ├── components/              # Catalog, Cart, Orders, Admin
│   │   ├── services/                # ProductService, OrderService, SignalRService
│   │   └── store/                   # NgRx state management
│   │       ├── cart/                # Cart Signal Store
│   │       └── orders/              # Orders Store, Effects, Actions
│   └── public/images/               # Product images
├── ECommerce.BFF.API/               # Backend for Frontend API
│   ├── Endpoints/                   # BFF API endpoints
│   ├── Hubs/                        # SignalR hubs (OrderStatusHub)
│   ├── Lenses/                      # Read repositories (OrderLens, ProductLens)
│   └── Perspectives/                # Event-driven read model updates
│       ├── OrderSummaryPerspective
│       ├── OrderStatsPerspective
│       └── ProductInventoryPerspective
├── ECommerce.OrderService.API/      # REST/GraphQL API service
│   ├── Endpoints/                   # FastEndpoints
│   ├── GraphQL/                     # HotChocolate queries/mutations
│   └── Receptors/                   # Command/event handlers
├── ECommerce.InventoryWorker/       # Inventory management service
│   └── Receptors/                   # Event handlers
├── ECommerce.PaymentWorker/         # Payment processing service
│   └── Receptors/                   # Event handlers
├── ECommerce.ShippingWorker/        # Shipping fulfillment service
│   └── Receptors/                   # Event handlers
├── ECommerce.NotificationWorker/    # Notification service
│   └── Receptors/                   # Event handlers
├── ECommerce.Contracts/             # Shared message contracts
│   ├── Commands/                    # Command messages
│   └── Events/                      # Event messages
└── ECommerce.IntegrationTests/      # Integration tests (TUnit)
```

## Settings the Sample Ships With

Each service's `appsettings.json` carries three settings that let the six services run together out of the box:

| Setting | Value | Why |
|---|---|---|
| `Whizbang:MessageSecurity:AllowAnonymous` | `true` | The sample has no authentication, so no message carries a security context. Whizbang refuses such a message by default (`SecurityContextRequiredException`). A real service leaves this off and sends its messages under the caller's context |
| `ConnectionPool:MaxPoolSize` | `6` | A default PostgreSQL server accepts 100 connections, and Npgsql's default pool is 100 per service. Beside its pool each service holds up to 9 connections for Whizbang's own work (notifications, coordination, maintenance), so six services at `6 + 9` fit in 90 |
| `Whizbang:WorkCoordinatorGate:MaxConcurrent` | `3` | The most message work a service runs at once. The default of 50 suits a pool of 100; against a pool of 6 the rest would wait for a connection |

Raise the pool and the gate together when you run fewer services on the server, or raise the server's
`max_connections`.

## Prerequisites

The sample builds and runs on Windows, macOS and Linux. Check a machine with:

```bash
dotnet run samples/ECommerce/tools/check-prerequisites/check-prerequisites.cs
```

It lists what is present and what is missing, with the install command for your OS, and exits non-zero when
something required is missing. Run it from the repository root.

| Needed for | Prerequisite |
|---|---|
| Build | The .NET SDK named in the repository's `global.json` (11.0.100 or later) |
| Build | PowerShell 7 (`pwsh`). The build runs `extract-registry.ps1` after each project; Windows PowerShell 5.1 is not enough |
| Run | Docker or Podman, running (PostgreSQL, RabbitMQ and the Service Bus emulator start as containers) |
| Run | Node.js 20+ for the Angular UI, and pnpm 10+ (`corepack enable pnpm`) to install its packages by hand |
| Run | A trusted HTTPS development certificate (`dotnet dev-certs https --trust`) |
| Windows | Long paths enabled for Windows and for git (`git config --global core.longpaths true`); generated sources sit deep in each project |
| Optional | A native AOT toolchain, to publish with `PublishAot`: see the docs site, operations/deployment/native-aot |
| Optional | Azure CLI, for a real Azure Service Bus instead of the emulator |

## Setup and Running

### Option 1: Using .NET Aspire (Recommended)

.NET Aspire automatically provisions and orchestrates all services and infrastructure.

```bash
cd samples/ECommerce/ECommerce.AppHost
dotnet run
```

This will:
1. Start PostgreSQL containers for all service databases (including bffdb)
2. Start the Azure Service Bus emulator, with the topics and subscriptions of `FleetTopology.cs`
3. Apply database migrations
4. Start all 6 backend services (OrderService, BFF, 4 workers)
5. Start the Angular UI at http://localhost:4200
6. Open Aspire Dashboard at https://localhost:17195

Access the application:
- **Angular UI**: http://localhost:4200 - Shopping interface with catalog, cart, orders, and admin
- **BFF API**: Check Aspire Dashboard for assigned port
- **OrderService API**: Check Aspire Dashboard for assigned port
- **Aspire Dashboard**: Monitor all services, logs, and telemetry

### Option 2: Manual Setup

If running services individually:

1. **Start Infrastructure**

```bash
# Start PostgreSQL
docker run -d --name postgres -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:16

# Start Azure Service Bus emulator (requires Azure CLI)
# Or use connection string to real Azure Service Bus
```

2. **Configure Connection Strings**

Update `appsettings.Development.json` in each service:

```json
{
  "ConnectionStrings": {
    "ordersdb": "Host=localhost;Database=ordersdb;Username=postgres;Password=postgres",
    "servicebus": "Endpoint=sb://localhost..."
  }
}
```

3. **Run Services**

```bash
# Terminal 1 - OrderService.API
cd ECommerce.OrderService.API
dotnet run

# Terminal 2 - InventoryWorker
cd ECommerce.InventoryWorker
dotnet run

# Terminal 3 - PaymentWorker
cd ECommerce.PaymentWorker
dotnet run

# Terminal 4 - ShippingWorker
cd ECommerce.ShippingWorker
dotnet run

# Terminal 5 - NotificationWorker
cd ECommerce.NotificationWorker
dotnet run
```

## Testing

### Running Integration Tests

```bash
cd ECommerce.IntegrationTests
dotnet run
```

### Manual API Testing

#### Using REST API (FastEndpoints)

The ids in a request are UUIDv7 values. Use a product id from the seeded catalog (the inventory worker logs each
product's id when it seeds it); the customer id can be any UUIDv7.

```bash
# Create an order
curl -X POST https://localhost:5000/api/orders \
  -H "Content-Type: application/json" \
  -d '{
    "customerId": "0198c2f0-5a0f-7b2d-8a0c-1e3d5f7a9b01",
    "lineItems": [
      {
        "productId": "0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12",
        "productName": "Team Scarf",
        "quantity": 2,
        "unitPrice": 22.99
      }
    ]
  }'
```

#### Using GraphQL API

Navigate to `https://localhost:5000/graphql` in your browser to access the GraphQL playground.

```graphql
mutation {
  createOrder(
    customerId: "0198c2f0-5a0f-7b2d-8a0c-1e3d5f7a9b01"
    lineItems: [
      {
        productId: "0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12"
        productName: "Team Scarf"
        quantity: 1
        unitPrice: 22.99
      }
    ]
  )
}
```

## Monitoring and Observability

### Health Checks

All services expose health check endpoints (in development mode):

- `/health` - Overall health status
- `/alive` - Liveness probe

```bash
curl https://localhost:5000/health
```

### OpenTelemetry

Services are instrumented with OpenTelemetry for:
- **Distributed Tracing**: Request flows across services
- **Metrics**: Performance and usage metrics
- **Structured Logging**: Searchable, contextual logs

View telemetry in the Aspire Dashboard when running via AppHost.

### Message Registry

Each service generates a `.whizbang/cache/message-registry.json` file (a regenerable,
git-ignored artifact) containing:
- All message types (commands, events)
- Dispatchers and their message flows
- Receptors and their message handling
- Perspectives (read models/projections)

The solution automatically merges these into a master registry for the VSCode extension.

## Key Features Demonstrated

### Whizbang Messaging Library

- **Source-Generated Dispatch**: Zero-reflection message routing
- **Type-Safe Handlers**: Compile-time verified message handling
- **Message Envelope**: Distributed tracing with hop-based metadata
- **Perspectives**: Event-driven read model updates (`IPerspectiveOf<TEvent>`)
- **Lenses**: Query-optimized read repositories
- **Outbox Pattern**: Reliable cross-service event publishing
- **Inbox Pattern**: Exactly-once message processing
- **Fire-and-forget Commands**: Async processing with immediate response

### Modern Frontend Architecture

- **Angular 20**: Latest Angular with standalone components
- **Clarity Design System**: VMware's enterprise UI component library
- **NgRx Hybrid State**: Signal Store (cart) + traditional Store/Effects (orders)
- **Real-time Updates**: SignalR WebSocket integration
- **BFF Pattern**: Backend optimized for frontend needs
- **Responsive Design**: Mobile-first UI with Clarity components

### .NET Aspire

- **Service Orchestration**: Automatic infrastructure provisioning
- **Service Discovery**: Inter-service communication
- **Resilience**: Built-in retry policies and circuit breakers
- **Observability**: Unified telemetry and monitoring
- **Node.js Integration**: Automatic Angular dev server orchestration

### ASP.NET Core

- **FastEndpoints**: Minimal API framework for high-performance REST
- **HotChocolate**: GraphQL server with schema-first approach
- **Health Checks**: Readiness and liveness probes

### Persistence

- **Dapper**: Lightweight ORM for PostgreSQL
- **Transactional Outbox**: Database-backed reliable messaging
- **Inbox Deduplication**: Idempotent message processing

## Architecture Decisions

### Why Outbox Pattern?

The outbox pattern ensures that:
1. Domain events are atomically committed with business data
2. Events are eventually published to Azure Service Bus
3. No events are lost due to infrastructure failures

### Why Inbox Pattern?

The inbox pattern provides:
1. Idempotent message handling (exactly-once semantics)
2. Protection against duplicate messages from Azure Service Bus
3. Audit trail of processed messages

### Why Separate Databases?

Each service has its own database for:
1. Service autonomy and independent scaling
2. Clear ownership of data
3. Ability to evolve schemas independently
4. Failure isolation

## Troubleshooting

### Services Won't Start

1. Check Docker is running
2. Verify ports 5000-5005 are available
3. Check Aspire Dashboard logs for errors

### Messages Not Being Delivered

1. Verify Azure Service Bus connection string
2. Check outbox tables for pending messages
3. Review OutboxPublisherWorker logs
4. Confirm ServiceBusConsumerWorker is running

### Database Connection Errors

1. Verify PostgreSQL containers are running
2. Check connection strings in appsettings
3. Ensure databases are created and migrations applied

## Further Reading

- [Whizbang Documentation](https://whizbang-lib.github.io)
- [.NET Aspire Documentation](https://learn.microsoft.com/dotnet/aspire)
- [Outbox Pattern](https://microservices.io/patterns/data/transactional-outbox.html)
- [FastEndpoints](https://fast-endpoints.com)
- [HotChocolate GraphQL](https://chillicream.com/docs/hotchocolate)

## License

This sample application is provided for demonstration purposes and is available under the same license as the Whizbang library.
