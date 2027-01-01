# Customer Fan-Out Sample

One customer event, many order rows. The order service keeps an `OrderSummary` per order, copied from the order's own
events, and the customer service's `CustomerRenamed` and `CustomerDeleted` change the copied customer fields of every
order of that customer. The customer service writes nothing new for it: the order perspective declares the fan-out.

## What this sample shows

| File | Purpose |
|---|---|
| `CustomerFanOut.Sample/Models/OrderSummary.cs` | The model. `CustomerId` is the fan-out key: a `[PhysicalField]` with `[Indexed]`, set only by the order's own events. |
| `CustomerFanOut.Sample/Events/*.cs` | `OrderPlaced` (the order's stream), `CustomerRenamed` and `CustomerDeleted` (the customer's stream). |
| `CustomerFanOut.Sample/Perspectives/OrderSummaryProjection.cs` | `IPerspectiveFor` for the order's own event, and `IPerspectiveFanOutFor` once per customer event, with one `Targets` for both. |
| `CustomerFanOut.Sample/Perspectives/CollectiveSpec.cs` | The one-line spec record a fan-out `Apply` returns. |
| `CustomerFanOut.Sample.Tests/OrderSummaryFanOutTests.cs` | The fan-outs through the public API: the generated registry, the rows a customer event targets, what they become. |

```csharp
public static FanOutKey<OrderSummary> Targets => FanOut.By<OrderSummary>(o => o.CustomerId);

public ICollectiveSpec<OrderSummary> Apply(CustomerRenamed eventData) =>
  new CollectiveSpec<OrderSummary>(s => s.SetProperty(o => o.CustomerName, eventData.Name));

public ICollectiveSpec<OrderSummary> Apply(CustomerDeleted eventData) =>
  new CollectiveSpec<OrderSummary>(s => s.SetProperty(o => o.CustomerDeleted, true));
```

## The decided choices it follows

- **A key, not an expression.** `Targets` names one key column; the build refuses a predicate (WHIZ124).
- **Mark, never purge.** `CustomerDeleted` sets a flag. A fan-out's `Apply` returns setters only, so no order is removed.
- **The key comes from the row's own events.** Only `OrderPlaced` sets `CustomerId`; a fan-out `Apply` that assigned it
  would be refused (WHIZ128).
- **Commit order on replay.** A rebuild or rewind folds each order's customer events where they were committed among
  the order's own events, and a received customer stream in its producer's order.
- **Adding a fan-out rebuilds nothing.** Orders take the customer events committed from the release on; a rebuild or
  rewind of an order folds the earlier ones.

The docs page, `fundamentals/perspectives/multi-stream` ("Fan-out design choices"), gives each choice its reason and
the test that locks it.

## How it runs

The sample is a library and a unit test project, both in `Whizbang.slnx`: CI builds them with the solution and runs
`CustomerFanOut.Sample.Tests` in the unit suite (`WhizbangTestType` is `Unit`). In a host, `AddWhizbang()` registers
the generated fan-out registry, and the EF Core Postgres driver (`.WithEFCore<TDbContext>().WithDriver.Postgres`)
applies each customer event live as one set-based `UPDATE ... WHERE customer_id = @stream` in the event's tenant. A
Dapper host that declares a fan-out is refused at startup.

```bash
dotnet run --project samples/CustomerFanOut/CustomerFanOut.Sample.Tests
```
