# Tutorial 02: Validation, Command Refusal & Event Cascades (E-Commerce Storefront Sample)

Runnable C# solution matching **Tutorial 02** (`learn/tutorials/02-validation-and-pipeline`) and its video walkthrough.

## Projects

- `Storefront.Api`: ASP.NET Core Minimal API demonstrating an ordered `[ReceptorPriority(ReceptorPriority.FIRST)]` validation guard throwing `CommandRefusedException`, a checkout receptor returning `(CartAcceptedReceipt, CartSubmittedEvent)`, and an observer receptor automatically triggered on `CartSubmittedEvent` (`POST /cart/submit`).
- `Storefront.Api.Tests`: TUnit test harness verifying early command refusal (`empty-cart` never runs `SubmitCartReceptor` and cascades zero events) and valid tuple event cascading.

## Run Tests

```sh
dotnet test Storefront.Api.Tests/Storefront.Api.Tests.csproj -c Release
```

## Run the API

```sh
dotnet run --project Storefront.Api/Storefront.Api.csproj
```
