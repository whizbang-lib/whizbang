// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.ShippingWorker.Receptors;
using Microsoft.Extensions.Logging.Abstractions;

namespace ECommerce.ShippingWorker.Tests;

/// <summary>
/// Tests for <see cref="CreateShipmentReceptor"/>.
/// </summary>
public class CreateShipmentReceptorTests {
  [Test]
  public async Task HandleAsync_CreatesShipment_ReturnsShipmentCreatedEventToBeCascadedAsync() {
    // Arrange: the receptor takes no dispatcher, so it cannot publish a second copy of the event it returns
    var receptor = new CreateShipmentReceptor(NullLogger<CreateShipmentReceptor>.Instance);

    var command = new CreateShipmentCommand {
      OrderId = "order-123",
      CustomerId = "customer-123",
      ShippingAddress = "123 Main St, City, State 12345"
    };

    // Act
    var result = await receptor.HandleAsync(command, CancellationToken.None);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result.OrderId).IsEqualTo("order-123");
    await Assert.That(result.CustomerId).IsEqualTo("customer-123");
    await Assert.That(result.TrackingNumber).StartsWith("TRK");
  }

  [Test]
  public async Task HandleAsync_MintsAUuidV7ShipmentIdAsync() {
    var receptor = new CreateShipmentReceptor(NullLogger<CreateShipmentReceptor>.Instance);
    var command = new CreateShipmentCommand {
      OrderId = "order-456",
      CustomerId = "customer-456",
      ShippingAddress = "456 Oak Ave, Town, State 67890"
    };

    var result = await receptor.HandleAsync(command, CancellationToken.None);

    await Assert.That(result.ShipmentId).StartsWith("SHIP-");
    await Assert.That(Guid.ParseExact(result.ShipmentId["SHIP-".Length..], "N").Version).IsEqualTo(7);
  }
}
