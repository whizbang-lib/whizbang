// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Contracts.Commands;
using ECommerce.Contracts.Lenses;
using ECommerce.InventoryWorker.Lenses;
using ECommerce.InventoryWorker.Services;
using ECommerce.InventoryWorker.Tests.Receptors;

namespace ECommerce.InventoryWorker.Tests.Services;

/// <summary>
/// Tests for <see cref="ProductCatalogSeeder"/>: twelve products, each with a UUIDv7 id, and nothing when the catalog has products.
/// </summary>
public class ProductCatalogSeederTests {
  [Test]
  public async Task Seed_WithAnEmptyCatalog_SendsTwelveProducts_EachWithAUuidV7IdAsync() {
    var dispatcher = new TestDispatcher();
    var seeder = new ProductCatalogSeeder(dispatcher, new TestProductLens([]), new TestLogger<ProductCatalogSeeder>());

    var seeded = await seeder.SeedAsync(CancellationToken.None);

    await Assert.That(seeded).IsEqualTo(12);
    var commands = dispatcher.SentMessages.Cast<CreateProductCommand>().ToList();
    await Assert.That(commands.Count).IsEqualTo(12);
    await Assert.That(commands.Select(static c => c.ProductId.Value.Version).Distinct()).IsEquivalentTo([7]);
    await Assert.That(commands.Select(static c => c.ProductId).Distinct().Count()).IsEqualTo(12);
    await Assert.That(commands[0].Name).IsEqualTo("Team Sweatshirt");
    await Assert.That(commands[0].InitialStock).IsEqualTo(75);
  }

  [Test]
  public async Task Seed_WithProductsInTheCatalog_SendsNothingAsync() {
    var dispatcher = new TestDispatcher();
    var existing = new ProductDto {
      ProductId = Guid.Parse("0198c2f0-5a10-7c3e-9b1d-2f4e6a8c0e12"),
      Name = "Team Scarf",
      Description = "Knitted supporter scarf",
      Price = 22.99m,
      ImageUrl = "/images/scarf.png",
      CreatedAt = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc),
      UpdatedAt = null,
      DeletedAt = null
    };
    var seeder = new ProductCatalogSeeder(dispatcher, new TestProductLens([existing]), new TestLogger<ProductCatalogSeeder>());

    var seeded = await seeder.SeedAsync(CancellationToken.None);

    await Assert.That(seeded).IsEqualTo(0);
    await Assert.That(dispatcher.SentMessages).Count().IsEqualTo(0)
      .Because("a restart must not add the catalog again: the seed mints new ids each time, so it has to look at what exists");
  }

  /// <summary>The catalog as the seed reads it: every product, whatever ids are asked for by id.</summary>
  private sealed class TestProductLens(IReadOnlyList<ProductDto> products) : IProductLens {
    public Task<ProductDto?> GetByIdAsync(Guid productId, CancellationToken cancellationToken = default) =>
      Task.FromResult(products.FirstOrDefault(p => p.ProductId == productId));

    public Task<IReadOnlyList<ProductDto>> GetAllAsync(bool includeDeleted = false, CancellationToken cancellationToken = default) =>
      Task.FromResult(products);

    public Task<IReadOnlyList<ProductDto>> GetByIdsAsync(IEnumerable<Guid> productIds, CancellationToken cancellationToken = default) {
      var ids = productIds.ToHashSet();
      return Task.FromResult<IReadOnlyList<ProductDto>>([.. products.Where(p => ids.Contains(p.ProductId))]);
    }
  }
}
