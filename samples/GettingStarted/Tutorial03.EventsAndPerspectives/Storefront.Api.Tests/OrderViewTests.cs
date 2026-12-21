// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Storefront.Api.Contracts;
using Storefront.Api.Data;
using Storefront.Api.Generated;
using Storefront.Api.Perspectives;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;
using Whizbang.Data.EFCore.Postgres.Generated;

namespace Storefront.Api.Tests;

/// <summary>
/// Verifies Tutorial 03 pure perspective projections, [MustExist], and in-memory ILensQuery queries.
/// </summary>
public class OrderViewTests {
  private static ServiceProvider _createProvider(string dbName) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton(Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    services.AddDbContextFactory<StorefrontDbContext>(options =>
      options.UseInMemoryDatabase(dbName)
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    services.AddScoped(sp =>
      sp.GetRequiredService<IDbContextFactory<StorefrontDbContext>>().CreateDbContext());
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services.Configure<Whizbang.Core.Configuration.WhizbangCoreOptions>(options =>
      options.DefaultQueryScope = QueryScope.Global);
    _ = services
      .AddWhizbang()
      .WithEFCore<StorefrontDbContext>()
      .WithDriver.InMemory;
    services.AddSingleton<IEventStore>(_ => new InMemoryEventStore());
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task OrderSummaryPerspective_PureApply_FoldsPlacedAndShippedEventsAsync() {
    var perspective = new OrderSummaryPerspective();
    var orderId = Guid.NewGuid();
    var shippedAt = new DateTimeOffset(2026, 12, 20, 15, 0, 0, TimeSpan.Zero);

    var placed = perspective.Apply(
      new OrderSummaryView(),
      new OrderPlacedEvent(orderId, "Ada Lovelace", 149.99m));
    var shipped = perspective.Apply(
      placed,
      new OrderShippedEvent(orderId, shippedAt));

    await Assert.That(shipped.OrderId).IsEqualTo(orderId);
    await Assert.That(shipped.Customer).IsEqualTo("Ada Lovelace");
    await Assert.That(shipped.Total).IsEqualTo(149.99m);
    await Assert.That(shipped.Status).IsEqualTo("Shipped");
    await Assert.That(shipped.ShippedAt).IsEqualTo(shippedAt);
  }

  [Test]
  public async Task RunnerAndLensQuery_InMemory_FoldsEventsAndQueriesOrderViewAsync() {
    await using var provider = _createProvider($"Storefront_{Guid.NewGuid():N}");
    await using var scope = provider.CreateAsyncScope();
    var sp = scope.ServiceProvider;

    var eventStore = sp.GetRequiredService<IEventStore>();
    var registry = sp.GetRequiredService<IPerspectiveRunnerRegistry>();
    var lens = sp.GetRequiredService<ILensQuery<OrderSummaryView>>();

    var orderId = Guid.NewGuid();
    var shippedAt = new DateTimeOffset(2026, 12, 20, 16, 30, 0, TimeSpan.Zero);
    var placedEvt = new OrderPlacedEvent(orderId, "Grace Hopper", 89.50m);
    var shippedEvt = new OrderShippedEvent(orderId, shippedAt);

    await eventStore.AppendAsync(orderId, new MessageEnvelope<OrderPlacedEvent>(MessageId.New(), placedEvt, []));
    await eventStore.AppendAsync(orderId, new MessageEnvelope<OrderShippedEvent>(MessageId.New(), shippedEvt, []));

    var perspectiveName = typeof(OrderSummaryPerspective).FullName!;
    var runner = registry.GetRunner(perspectiveName, sp);
    await Assert.That(runner).IsNotNull();
    await runner!.RunAsync(orderId, perspectiveName, lastProcessedEventId: null, CancellationToken.None);

    var view = await lens.DefaultScope.GetByIdAsync(orderId);
    await Assert.That(view).IsNotNull();
    await Assert.That(view!.Customer).IsEqualTo("Grace Hopper");
    await Assert.That(view.Status).IsEqualTo("Shipped");
    await Assert.That(view.ShippedAt).IsEqualTo(shippedAt);
  }

  [Test]
  public async Task Runner_SeparateBatches_PreservesPlacedStateWhenShippedArrivesAsync() {
    await using var provider = _createProvider($"Storefront_{Guid.NewGuid():N}");
    await using var scope = provider.CreateAsyncScope();
    var sp = scope.ServiceProvider;

    var eventStore = sp.GetRequiredService<IEventStore>();
    var registry = sp.GetRequiredService<IPerspectiveRunnerRegistry>();
    var lens = sp.GetRequiredService<ILensQuery<OrderSummaryView>>();
    var perspectiveName = typeof(OrderSummaryPerspective).FullName!;
    var runner = registry.GetRunner(perspectiveName, sp)!;

    var orderId = Guid.NewGuid();
    var placedId = MessageId.New();
    await eventStore.AppendAsync(orderId, new MessageEnvelope<OrderPlacedEvent>(
      placedId, new OrderPlacedEvent(orderId, "Ada Lovelace", 42.00m), []));
    await runner.RunAsync(orderId, perspectiveName, lastProcessedEventId: null, CancellationToken.None);

    var placedView = await lens.DefaultScope.GetByIdAsync(orderId);
    await Assert.That(placedView).IsNotNull();
    await Assert.That(placedView!.Status).IsEqualTo("Placed");
    await Assert.That(placedView.ShippedAt).IsNull();

    var shippedAt = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);
    await eventStore.AppendAsync(orderId, new MessageEnvelope<OrderShippedEvent>(
      MessageId.New(), new OrderShippedEvent(orderId, shippedAt), []));
    await runner.RunAsync(orderId, perspectiveName, lastProcessedEventId: placedId.Value, CancellationToken.None);

    var shippedView = await lens.DefaultScope.GetByIdAsync(orderId);
    await Assert.That(shippedView).IsNotNull();
    await Assert.That(shippedView!.Customer).IsEqualTo("Ada Lovelace");
    await Assert.That(shippedView.Total).IsEqualTo(42.00m);
    await Assert.That(shippedView.Status).IsEqualTo("Shipped");
    await Assert.That(shippedView.ShippedAt).IsEqualTo(shippedAt);
  }
}
