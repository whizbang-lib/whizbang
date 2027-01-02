// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.InventoryWorker.Lenses;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace ECommerce.InventoryWorker.Services;

/// <summary>
/// Seeds the 12 products matching the frontend mock data. Every product gets a new UUIDv7 id, the only version the
/// sample's ids accept.
/// </summary>
/// <remarks>
/// Idempotent by what the catalog holds, not by id: the ids are new on every run, so a catalog that already has
/// products is left alone. The catalog is a read model, so a restart within moments of the first seed, before the
/// perspective has applied it, can seed a second time.
/// </remarks>
public class ProductCatalogSeeder(
  IDispatcher dispatcher,
  IProductLens productLens,
  ILogger<ProductCatalogSeeder> logger) {

  /// <summary>Sends a CreateProductCommand for each seed product, unless the catalog already has products.</summary>
  /// <param name="cancellationToken">Cancels the read of the catalog.</param>
  /// <returns>The number of products seeded: 12, or 0 when the catalog already had products.</returns>
  public async Task<int> SeedAsync(CancellationToken cancellationToken = default) {
    var existingProducts = await productLens.GetAllAsync(includeDeleted: false, cancellationToken);

    if (existingProducts.Count > 0) {
      logger.LogInformation(
        "ProductCatalogSeeder: Products already exist ({Count} found), skipping seed",
        existingProducts.Count);
      return 0;
    }

    // Seed all 12 products with stock levels matching frontend mocks
    var createProductCommands = new[] {
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Sweatshirt",
        Description = "Premium heavyweight hoodie with embroidered team logo and school colors",
        Price = 45.99m,
        ImageUrl = "/images/sweatshirt.png",
        InitialStock = 75
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team T-Shirt",
        Description = "Moisture-wicking performance tee with screen-printed team name",
        Price = 24.99m,
        ImageUrl = "/images/t-shirt.png",
        InitialStock = 120
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Official Match Soccer Ball",
        Description = "Size 5 competition soccer ball with team logo, FIFA quality approved",
        Price = 34.99m,
        ImageUrl = "/images/soccer-ball.png",
        InitialStock = 45
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Baseball Cap",
        Description = "Adjustable snapback cap with embroidered logo and moisture-wicking band",
        Price = 19.99m,
        ImageUrl = "/images/baseball-cap.png",
        InitialStock = 90
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Foam #1 Finger",
        Description = "Giant foam finger in school colors - perfect for game day!",
        Price = 12.99m,
        ImageUrl = "/images/foam-finger.png",
        InitialStock = 150
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Golf Umbrella",
        Description = "62-inch vented canopy umbrella with team colors and logo",
        Price = 29.99m,
        ImageUrl = "/images/umbrella.png",
        InitialStock = 35
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Portable Stadium Seat",
        Description = "Padded bleacher cushion with backrest in team colors",
        Price = 32.99m,
        ImageUrl = "/images/bleacher-seat.png",
        InitialStock = 60
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Beanie",
        Description = "Warm knit beanie with embroidered team logo for cold game days",
        Price = 16.99m,
        ImageUrl = "/images/beanie.png",
        InitialStock = 85
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Scarf",
        Description = "Knitted supporter scarf with team name and colors - 60 inches long",
        Price = 22.99m,
        ImageUrl = "/images/scarf.png",
        InitialStock = 70
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Water Bottle",
        Description = "32oz insulated stainless steel bottle with team logo",
        Price = 27.99m,
        ImageUrl = "/images/bottle.png",
        InitialStock = 100
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Pennant",
        Description = "Felt pennant flag 12x30 inches - perfect for bedroom or locker decoration",
        Price = 14.99m,
        ImageUrl = "/images/pennant.png",
        InitialStock = 125
      },
      new CreateProductCommand {
        ProductId = ProductId.From(Guid.CreateVersion7()),
        Name = "Team Drawstring Bag",
        Description = "Lightweight cinch sack with zippered pocket - great for gym or practice",
        Price = 18.99m,
        ImageUrl = "/images/drawstring-bag.png",
        InitialStock = 95
      }
    };

    // Dispatch all create product commands sequentially
    foreach (var command in createProductCommands) {
      await dispatcher.SendAsync(command);
      logger.LogInformation(
        "ProductCatalogSeeder: Created product {ProductId} ({Name}) with {Stock} units",
        command.ProductId,
        command.Name,
        command.InitialStock);
    }

    logger.LogInformation("ProductCatalogSeeder: Seeded {Count} products successfully", createProductCommands.Length);
    return createProductCommands.Length;
  }
}
