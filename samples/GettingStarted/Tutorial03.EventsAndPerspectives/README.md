# Tutorial 03: Domain Events & Perspectives (E-Commerce Storefront Sample)

Runnable C# solution matching **Tutorial 03** (`learn/tutorials/03-events-and-perspectives`) and its video walkthrough.

## Projects

- `Storefront.Api`: ASP.NET Core Minimal API wired strictly in memory (`WithEFCore<StorefrontDbContext>().WithDriver.InMemory`) separating write receptors (`PlaceOrderReceptor`, `ShipOrderReceptor`), pure read projection (`OrderSummaryPerspective` with `[MustExist]`), and query endpoint (`GET /orders/{orderId}` via `ILensQuery<OrderSummaryView>`).
- `Storefront.Api.Tests`: TUnit test harness verifying pure `Apply` transitions, separate-batch incremental state preservation via `OrderSummaryPerspectiveRunner`, and `ILensQuery<OrderSummaryView>.Scope(QueryScope.Global).GetByIdAsync(...)` queries in memory.

## Run Tests

```sh
dotnet build Storefront.Api.Tests/Storefront.Api.Tests.csproj -c Release
dotnet run --project Storefront.Api.Tests/Storefront.Api.Tests.csproj -c Release --no-build
```

## Run the API

```sh
dotnet run --project Storefront.Api/Storefront.Api.csproj
```
