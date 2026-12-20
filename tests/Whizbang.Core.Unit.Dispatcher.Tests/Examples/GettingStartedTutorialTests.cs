// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Unit.Dispatcher.Tests.Generated;

namespace Whizbang.Core.Tests.Dispatcher.Examples;

/// <summary>
/// Runnable verification tests for Tutorials 1 and 2 in the Progressive Getting Started series.
/// Demonstrates in-process Mediator invocation, domain refusal, and local event cascading.
/// </summary>
/// <docs>learn/tutorials/01-in-process-mediator</docs>
public class GettingStartedTutorialTests {
  // Tutorial 1: In-Process Mediator (no message broker or database required)
  public sealed record ApplyDiscount(Guid CartId, decimal Subtotal, string PromoCode);
  public sealed record DiscountApplied(Guid CartId, decimal Subtotal, decimal Discount, decimal Total);

  public sealed class ApplyDiscountReceptor : IReceptor<ApplyDiscount, DiscountApplied> {
    public ValueTask<DiscountApplied> HandleAsync(
        ApplyDiscount message,
        CancellationToken cancellationToken = default) {
      var discount = string.Equals(message.PromoCode, "WELCOME10", StringComparison.OrdinalIgnoreCase)
        ? message.Subtotal * 0.10m
        : 0m;
      return ValueTask.FromResult(new DiscountApplied(
        message.CartId,
        message.Subtotal,
        discount,
        message.Subtotal - discount));
    }
  }

  // Tutorial 2: Validation, Command Refusal & Event Cascade
  public sealed record SubmitCartCommand(Guid CartId, int ItemCount, decimal Total);
  public sealed record CartAcceptedReceipt(Guid CartId, DateTimeOffset AcceptedAt);

  [PinnedId("e8c4b110-9c2d-4f1a-8e33-4a9b61c2d002")]
  [DefaultRouting(DispatchModes.Local)]
  public sealed record CartSubmittedEvent([property: StreamId] Guid CartId, int ItemCount, decimal Total) : IEvent;

  public sealed class SubmitCartReceptor : IReceptor<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)> {
    public ValueTask<(CartAcceptedReceipt, CartSubmittedEvent)> HandleAsync(
        SubmitCartCommand message,
        CancellationToken cancellationToken = default) {
      if (message.ItemCount <= 0) {
        throw new CommandRefusedException("empty-cart", "Cannot submit an empty cart.");
      }

      var accepted = new CartAcceptedReceipt(message.CartId, new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
      var evt = new CartSubmittedEvent(message.CartId, message.ItemCount, message.Total);
      return ValueTask.FromResult((accepted, evt));
    }
  }

  private static readonly ConcurrentQueue<CartSubmittedEvent> _cascadedEvents = new();
  private static readonly ConcurrentQueue<string> _cascadeOrder = new();

  public sealed class CartSubmittedObserverReceptor : IReceptor<CartSubmittedEvent> {
    public ValueTask HandleAsync(CartSubmittedEvent message, CancellationToken cancellationToken = default) {
      _cascadedEvents.Enqueue(message);
      _cascadeOrder.Enqueue("observer");
      return ValueTask.CompletedTask;
    }
  }

  [ReceptorPriority(ReceptorPriority.LAST)]
  public sealed class CheckoutAuditReceptor : IReceptor<CartSubmittedEvent> {
    public ValueTask HandleAsync(CartSubmittedEvent message, CancellationToken cancellationToken = default) {
      _cascadeOrder.Enqueue("audit");
      return ValueTask.CompletedTask;
    }
  }

  private static IDispatcher _createInProcessDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    return services.BuildServiceProvider().GetRequiredService<IDispatcher>();
  }

  [Test]
  public async Task Tutorial01_InProcessMediator_ReturnsTypedResultWithoutBrokerAsync() {
    var dispatcher = _createInProcessDispatcher();

    var result = await dispatcher.LocalInvokeAsync<DiscountApplied>(
      new ApplyDiscount(Guid.NewGuid(), 100m, "WELCOME10"));

    await Assert.That(result.Discount).IsEqualTo(10m);
    await Assert.That(result.Total).IsEqualTo(90m);
  }

  [Test]
  [NotInParallel]
  public async Task Tutorial02_ValidCommand_CascadesLocalEventAndEmptyCartRefusesAsync() {
    _cascadedEvents.Clear();
    _cascadeOrder.Clear();
    var dispatcher = _createInProcessDispatcher();

    var refused = await Assert.ThrowsAsync<CommandRefusedException>(async () =>
      await dispatcher.LocalInvokeAsync<(CartAcceptedReceipt, CartSubmittedEvent)>(
        new SubmitCartCommand(Guid.NewGuid(), ItemCount: 0, Total: 0m)));
    await Assert.That(refused?.Code).IsEqualTo("empty-cart");
    await Assert.That(refused?.Reason).Contains("empty cart");
    await Assert.That(_cascadedEvents).IsEmpty();
    await Assert.That(_cascadeOrder).IsEmpty();

    var cartId = Guid.NewGuid();
    var (receipt, _) = await dispatcher.LocalInvokeAsync<(CartAcceptedReceipt, CartSubmittedEvent)>(
      new SubmitCartCommand(cartId, ItemCount: 3, Total: 149.99m));

    await Assert.That(receipt.CartId).IsEqualTo(cartId);
    await Assert.That(_cascadedEvents.Count).IsEqualTo(1);
    await Assert.That(_cascadeOrder.ToArray())
      .IsEquivalentTo(["observer", "audit"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    _cascadedEvents.TryDequeue(out var recorded);
    await Assert.That(recorded?.CartId).IsEqualTo(cartId);
  }
}
