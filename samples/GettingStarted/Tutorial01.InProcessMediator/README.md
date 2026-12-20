# Tutorial 01: The In-Process Mediator (E-Commerce Storefront Sample)

Runnable C# solution matching **Tutorial 01** (`learn/tutorials/01-in-process-mediator`) and its video walkthrough.

## Projects

- `Storefront.Api`: ASP.NET Core Minimal API wired strictly in-memory with `IDispatcher` and `ApplyDiscountReceptor` (`POST /cart/discount`).
- `Storefront.Api.Tests`: TUnit test harness verifying `LocalInvokeAsync<DiscountApplied>` with the `WELCOME10` e-commerce promo rule.

## Run Tests

```sh
dotnet test Storefront.Api.Tests/Storefront.Api.Tests.csproj -c Release
```

## Run the API

```sh
dotnet run --project Storefront.Api/Storefront.Api.csproj
```
