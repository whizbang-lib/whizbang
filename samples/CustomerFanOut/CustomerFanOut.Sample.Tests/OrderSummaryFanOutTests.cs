// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using CustomerFanOut.Sample.Events;
using CustomerFanOut.Sample.Generated;
using CustomerFanOut.Sample.Models;
using CustomerFanOut.Sample.Perspectives;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Collective;

namespace CustomerFanOut.Sample.Tests;

/// <summary>
/// The sample's fan-outs, through the framework's public API: the registry the generator emits for the sample, the rows
/// a customer event targets (the live update's filter) and what each targeted order becomes (the replay's in-memory
/// apply). The live set-based update and the commit-order replay against a database are covered by the framework's
/// own integration tests.
/// </summary>
/// <docs>fundamentals/perspectives/multi-stream#fan-out-from-another-stream</docs>
public class OrderSummaryFanOutTests {
  private const string TENANT = "tenant-a";
  private static readonly Guid _customer = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddSeconds(1));
  private static readonly Guid _otherCustomer = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddSeconds(2));

  private static IReadOnlyList<PerspectiveFanOutEntry> _entries() =>
    new ServiceCollection().AddPerspectiveFanOutRegistry().BuildServiceProvider().GetPerspectiveFanOutEntries();

  [Test]
  public async Task TheGeneratedRegistry_DeclaresEachCustomerEvent_KeyedByTheCustomerIdColumnAsync() {
    var entries = _entries();

    await Assert.That(entries.Select(e => e.EventType).ToList()).IsEquivalentTo([typeof(CustomerRenamed), typeof(CustomerDeleted)]);
    foreach (var entry in entries) {
      await Assert.That((entry.ModelType, entry.PerspectiveType, entry.KeyProperty, entry.KeyColumn))
        .IsEqualTo((typeof(OrderSummary), typeof(OrderSummaryProjection), nameof(OrderSummary.CustomerId), "customer_id"));
    }
  }

  [Test]
  public async Task ARename_TargetsTheCustomersOrdersInItsTenant_AndTheyTakeTheNewNameAsync() {
    var rows = _orders();
    var renamed = new CustomerRenamed { CustomerId = _customer, Name = "Acme Ltd" };

    var targeted = _apply(rows, renamed);

    await Assert.That(targeted.ConvertAll(r => r.Id)).IsEquivalentTo([rows[0].Id, rows[1].Id])
      .Because("the customer's two orders in the event's tenant, not another customer's, not another tenant's");
    await Assert.That(targeted.TrueForAll(r => r.Data.CustomerName == "Acme Ltd")).IsTrue();
    await Assert.That(rows[2].Data.CustomerName).IsEqualTo("Brightway");
    await Assert.That(rows[3].Data.CustomerName).IsEqualTo("Acme");
  }

  [Test]
  public async Task ADelete_MarksTheCustomersOrders_AndKeepsThemAsync() {
    var rows = _orders();

    var targeted = _apply(rows, new CustomerDeleted { CustomerId = _customer });

    await Assert.That(targeted.Count).IsEqualTo(2);
    await Assert.That(targeted.TrueForAll(r => r.Data.CustomerDeleted && r.Data.Total == 10m)).IsTrue()
      .Because("a fan-out marks the orders through setters and never purges them: an order outlives its customer");
    await Assert.That(rows.Count).IsEqualTo(4);
  }

  [Test]
  public async Task TheOrdersOwnEvent_SetsTheKeyAsync() {
    var placed = new OrderPlaced { OrderId = Guid.CreateVersion7(DateTimeOffset.UnixEpoch), CustomerId = _customer, CustomerName = "Acme", Total = 10m };

    var order = new OrderSummaryProjection().Apply(new OrderSummary(), placed);

    await Assert.That((order.OrderId, order.CustomerId, order.CustomerName, order.Total))
      .IsEqualTo((placed.OrderId, _customer, "Acme", 10m));
  }

  // The rows the event targets, through the live update's filter, each changed by the fan-out's Apply as a replay folds it.
  private static List<PerspectiveRow<OrderSummary>> _apply<TEvent>(List<PerspectiveRow<OrderSummary>> rows, TEvent foreign)
      where TEvent : Whizbang.Core.IEvent {
    var entries = _entries();
    var entry = entries.Single(e => e.EventType == typeof(TEvent));
    var scope = PerspectiveFanOutEntry.CollectiveEventFor(foreign, _customer, TENANT).Scope;
    var targets = new FanOutScopeResolver(entries).ScopeFilter<OrderSummary>(scope).Compile();
    var spec = entry.Invoker(new OrderSummaryProjection(), foreign);
    var executor = new CollectiveInMemoryExecutor<OrderSummary>();
    var targeted = rows.Where(targets).ToList();
    foreach (var row in targeted) {
      row.Data = (OrderSummary)executor.ApplyToRow(spec, row.Data, row.Id);
    }
    return targeted;
  }

  private static List<PerspectiveRow<OrderSummary>> _orders() => [
    _row(1, _customer, "Acme", TENANT),
    _row(2, _customer, "Acme", TENANT),
    _row(3, _otherCustomer, "Brightway", TENANT),
    _row(4, _customer, "Acme", "tenant-b"),
  ];

  private static PerspectiveRow<OrderSummary> _row(int order, Guid customer, string name, string tenant) {
    var id = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddMinutes(order));
    return new PerspectiveRow<OrderSummary> {
      Id = id,
      Data = new OrderSummary { OrderId = id, CustomerId = customer, CustomerName = name, Total = 10m },
      Metadata = new PerspectiveMetadata(),
      Scope = new PerspectiveScope { TenantId = tenant },
      CreatedAt = DateTime.UnixEpoch,
      UpdatedAt = DateTime.UnixEpoch,
      Version = 1,
    };
  }
}
