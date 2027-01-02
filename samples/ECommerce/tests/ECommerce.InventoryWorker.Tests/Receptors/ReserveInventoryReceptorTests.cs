// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.InventoryWorker.Receptors;

namespace ECommerce.InventoryWorker.Tests.Receptors;

/// <summary>
/// Tests for <see cref="ReserveInventoryReceptor"/>.
/// </summary>
public class ReserveInventoryReceptorTests {
  private static readonly OrderId _orderId = OrderId.Parse("01234567-89ab-7def-8123-456789abcdef");
  private static readonly ProductId _productId = ProductId.Parse("0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12");

  [Test]
  public async Task HandleAsync_ReturnsInventoryReservedEventToBeCascadedAsync() {
    var receptor = new ReserveInventoryReceptor(new TestLogger<ReserveInventoryReceptor>());
    var command = new ReserveInventoryCommand { OrderId = _orderId, ProductId = _productId, Quantity = 3 };

    var reserved = await receptor.HandleAsync(command);

    await Assert.That(reserved.OrderId).IsEqualTo("01234567-89ab-7def-8123-456789abcdef");
    await Assert.That(reserved.ProductId).IsEqualTo(_productId.Value);
    // The returned event is the one Whizbang cascades. The receptor takes no dispatcher, so it cannot publish a
    // second copy of it.
    await Assert.That(reserved.Quantity).IsEqualTo(3);
  }
}
