// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>Order created event without [MustExist].</summary>
public sealed record MustExistOrderCreated : IEvent {
  [StreamId]
  public Guid OrderId { get; init; }
  public string Customer { get; init; } = "";
}

/// <summary>Order shipped event requiring an existing model via [MustExist].</summary>
public sealed record MustExistOrderShipped : IEvent {
  [StreamId]
  public Guid OrderId { get; init; }
  public DateTimeOffset ShippedAt { get; init; }
}

/// <summary>Order view updated by MustExistOrderPerspective.</summary>
public sealed record MustExistOrderView {
  [StreamId]
  public Guid OrderId { get; init; }
  public string Customer { get; init; } = "";
  public string Status { get; init; } = "";
  public DateTimeOffset? ShippedAt { get; init; }
}

/// <summary>Perspective exercising creation (nullable current) and update ([MustExist] non-nullable current).</summary>
public sealed class MustExistOrderPerspective :
    IPerspectiveFor<MustExistOrderView, MustExistOrderCreated>,
    IPerspectiveFor<MustExistOrderView, MustExistOrderShipped> {
  public int ShippedApplyCalls { get; private set; }

  public MustExistOrderView Apply(MustExistOrderView? current, MustExistOrderCreated @event) =>
    new() {
      OrderId = @event.OrderId,
      Customer = @event.Customer,
      Status = "Created",
    };

  [MustExist]
  public MustExistOrderView Apply(MustExistOrderView current, MustExistOrderShipped @event) {
    ShippedApplyCalls++;
    return current with {
      Status = "Shipped",
      ShippedAt = @event.ShippedAt,
    };
  }
}

/// <summary>
/// Runtime verification for <see cref="MustExistAttribute"/>: verifies end-to-end execution through the
/// generated runner for both create-then-update sequences and empty-model initialization on a new stream.
/// </summary>
/// <docs>extending/attributes/must-exist</docs>
public class MustExistRuntimeTests {
  [Test]
  public async Task MustExist_CreateThenUpdate_AppliesTransitionAsync() {
    var events = new InMemoryEventStore();
    var rows = new InMemoryRows<MustExistOrderView>();
    var perspective = new MustExistOrderPerspective();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton(perspective);
    var runner = GeneratedRunners.Create(
      "Whizbang.Core.Unit.Perspectives.Tests.Generated.MustExistOrderPerspectiveRunner",
      services.BuildServiceProvider(),
      events,
      rows);
    var orderId = TrackedGuid.New().Value;
    var shippedAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    await events.AppendAsync(orderId, GeneratedRunners.Envelope(new MustExistOrderCreated {
      OrderId = orderId,
      Customer = "Ada Lovelace",
    }));
    await events.AppendAsync(orderId, GeneratedRunners.Envelope(new MustExistOrderShipped {
      OrderId = orderId,
      ShippedAt = shippedAt,
    }));

    await runner.RunAsync(orderId, nameof(MustExistOrderPerspective), lastProcessedEventId: null, CancellationToken.None);

    await Assert.That(perspective.ShippedApplyCalls).IsEqualTo(1);
    await Assert.That(rows.Row(orderId).Customer).IsEqualTo("Ada Lovelace");
    await Assert.That(rows.Row(orderId).Status).IsEqualTo("Shipped");
    await Assert.That(rows.Row(orderId).ShippedAt).IsEqualTo(shippedAt);
  }

  [Test]
  public async Task MustExist_NoExistingRow_RunnerInitializesEmptyModelBeforeApplyAsync() {
    var events = new InMemoryEventStore();
    var rows = new InMemoryRows<MustExistOrderView>();
    var perspective = new MustExistOrderPerspective();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton(perspective);
    var runner = GeneratedRunners.Create(
      "Whizbang.Core.Unit.Perspectives.Tests.Generated.MustExistOrderPerspectiveRunner",
      services.BuildServiceProvider(),
      events,
      rows);
    var orderId = TrackedGuid.New().Value;
    var shippedAt = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    await events.AppendAsync(orderId, GeneratedRunners.Envelope(new MustExistOrderShipped {
      OrderId = orderId,
      ShippedAt = shippedAt,
    }));

    await runner.RunAsync(orderId, nameof(MustExistOrderPerspective), lastProcessedEventId: null, CancellationToken.None);

    await Assert.That(perspective.ShippedApplyCalls).IsEqualTo(1);
    await Assert.That(rows.Row(orderId).OrderId).IsEqualTo(orderId);
    await Assert.That(rows.Row(orderId).Status).IsEqualTo("Shipped");
  }
}
