// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Events;
using ECommerce.InventoryWorker.Receptors;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace ECommerce.InventoryWorker.Tests.Receptors;

/// <summary>
/// Tests for AdjustInventoryReceptor
/// </summary>
public class AdjustInventoryReceptorTests {
  [Test]
  public async Task HandleAsync_WithValidCommand_ReturnsInventoryAdjustedEventAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = -5,
      Reason = "Damaged goods"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result.ProductId).IsEqualTo(productId);
    await Assert.That(result.QuantityChange).IsEqualTo(-5);
    await Assert.That(result.Reason).IsEqualTo("Damaged goods");
  }

  [Test]
  public async Task HandleAsync_ReturnsInventoryAdjustedEventToBeCascadedAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = 10,
      Reason = "Inventory correction"
    };

    // Act
    var cascadedEvent = await receptor.HandleAsync(command);

    // Assert: the returned event is the one Whizbang cascades. The receptor takes no dispatcher, so it cannot
    // publish a second copy of it.
    await Assert.That(cascadedEvent.ProductId).IsEqualTo(productId);
    await Assert.That(cascadedEvent.QuantityChange).IsEqualTo(10);
    await Assert.That(cascadedEvent.Reason).IsEqualTo("Inventory correction");
  }

  [Test]
  public async Task HandleAsync_WithNegativeAdjustment_MapsCorrectlyAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = -25,
      Reason = "Lost inventory"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result.QuantityChange).IsEqualTo(-25);
  }

  [Test]
  public async Task HandleAsync_WithPositiveAdjustment_MapsCorrectlyAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = 15,
      Reason = "Found inventory"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result.QuantityChange).IsEqualTo(15);
  }

  [Test]
  public async Task HandleAsync_SetsAdjustedAtTimestampAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var beforeCall = DateTime.UtcNow;

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = 3,
      Reason = "Time test"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    var afterCall = DateTime.UtcNow;

    // Assert
    await Assert.That(result.AdjustedAt).IsGreaterThanOrEqualTo(beforeCall);
    await Assert.That(result.AdjustedAt).IsLessThanOrEqualTo(afterCall);
  }

  [Test]
  public async Task HandleAsync_LogsInformation_AboutAdjustmentAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = -2,
      Reason = "Test logging"
    };

    // Act
    await receptor.HandleAsync(command);

    // Assert
    await Assert.That(logger.LoggedMessages).Count().IsGreaterThanOrEqualTo(1);
  }

  [Test]
  public async Task HandleAsync_WithCancellationToken_CompletesSuccessfullyAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = 1,
      Reason = "Cancel test"
    };

    var cts = new CancellationTokenSource();

    // Act
    var result = await receptor.HandleAsync(command, cts.Token);

    // Assert
    await Assert.That(result).IsNotNull();
  }

  [Test]
  public async Task HandleAsync_MapsNewTotalQuantityCorrectlyAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = -10,
      Reason = "Adjustment test"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert - For now, NewTotalQuantity should equal QuantityChange (no existing inventory)
    await Assert.That(result.NewTotalQuantity).IsEqualTo(-10);
  }

  [Test]
  public async Task HandleAsync_WithZeroAdjustment_MapsCorrectlyAsync() {
    // Arrange
    var logger = new TestLogger<AdjustInventoryReceptor>();
    var receptor = new AdjustInventoryReceptor(logger);

    var productId = Guid.CreateVersion7();
    var command = new AdjustInventoryCommand {

      ProductId = productId,
      QuantityChange = 0,
      Reason = "No change needed"
    };

    // Act
    var result = await receptor.HandleAsync(command);

    // Assert
    await Assert.That(result.QuantityChange).IsEqualTo(0);
    await Assert.That(result.NewTotalQuantity).IsEqualTo(0);
  }
}
