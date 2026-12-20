// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Storefront.Api.Checkout;
using Storefront.Api.Contracts;
using Storefront.Api.Generated;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Observability;

namespace Storefront.Api.Tests;

/// <summary>
/// Verifies the Tutorial 02 command refusal, ordered event cascade, and local observers.
/// </summary>
public class CheckoutTests {
  private static (IDispatcher Dispatcher, CartCheckoutLog Log) _createDispatcher() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(
      new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddSingleton<CartCheckoutLog>();
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    var provider = services.BuildServiceProvider();
    return (
      provider.GetRequiredService<IDispatcher>(),
      provider.GetRequiredService<CartCheckoutLog>());
  }

  [Test]
  public async Task SubmitCart_EmptyCart_RefusesEarlyAndCascadesNothingAsync() {
    var (dispatcher, log) = _createDispatcher();

    var refused = await Assert.ThrowsAsync<CommandRefusedException>(async () =>
      await dispatcher.LocalInvokeAsync<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)>(
        new SubmitCartCommand(Guid.NewGuid(), ItemCount: 0, Total: 0m)));

    await Assert.That(refused?.Code).IsEqualTo("empty-cart");
    await Assert.That(refused?.Reason).Contains("empty cart");
    await Assert.That(log.ExecutedCheckouts).IsEmpty();
    await Assert.That(log.CascadedNotifications).IsEmpty();
    await Assert.That(log.ExecutionTrace).IsEmpty();
  }

  [Test]
  public async Task SubmitCart_NegativeTotal_RefusesWithInvalidTotalCodeAsync() {
    var (dispatcher, log) = _createDispatcher();

    var refused = await Assert.ThrowsAsync<CommandRefusedException>(async () =>
      await dispatcher.LocalInvokeAsync<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)>(
        new SubmitCartCommand(Guid.NewGuid(), ItemCount: 2, Total: -5m)));

    await Assert.That(refused?.Code).IsEqualTo("invalid-total");
    await Assert.That(log.ExecutedCheckouts).IsEmpty();
    await Assert.That(log.CascadedNotifications).IsEmpty();
  }

  [Test]
  public async Task SubmitCart_ValidCart_ReturnsReceiptAndCascadesObserversInPriorityOrderAsync() {
    var (dispatcher, log) = _createDispatcher();
    var cartId = Guid.NewGuid();

    var (receipt, _) = await dispatcher.LocalInvokeAsync<SubmitCartCommand, (CartAcceptedReceipt, CartSubmittedEvent)>(
      new SubmitCartCommand(cartId, ItemCount: 3, Total: 149.99m));

    await Assert.That(receipt.CartId).IsEqualTo(cartId);
    await Assert.That(log.ExecutedCheckouts).Count().IsEqualTo(1);
    await Assert.That(log.CascadedNotifications).Count().IsEqualTo(2);
    await Assert.That(log.ExecutionTrace.ToArray())
      .IsEquivalentTo(["observer", "audit"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }
}
