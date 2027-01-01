// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using GreenDonut;
using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Types;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

// Names the registration HotChocolate's source generator writes for this assembly's types: AddNativeGraphQLTypes().
[assembly: Module("NativeGraphQLTypes")]

namespace Whizbang.NativeAot.GraphQL.Tests;

/// <summary>A strong id a product carries, filtered with Whizbang's own id filter handler.</summary>
[WhizbangId]
public readonly partial struct NativeSkuId;

/// <summary>
/// A row the application query type serves, with one property of each shape a filter compares: a string, an int, a
/// Guid and a <c>[WhizbangId]</c>.
/// </summary>
[SuppressIndexAdvisory("An in-memory list in a native AOT schema test: no perspective table to index.")]
public sealed class Product {
  /// <summary>The key the DataLoader loads by.</summary>
  public required int Id { get; init; }

  /// <summary>Filtered and sorted as a string.</summary>
  public required string Name { get; init; }

  /// <summary>Filtered as an int.</summary>
  public required int Stock { get; init; }

  /// <summary>Sorted as a decimal.</summary>
  public required decimal Price { get; init; }

  /// <summary>Filtered as a Guid.</summary>
  public required Guid Key { get; init; }

  /// <summary>Filtered as a <c>[WhizbangId]</c>.</summary>
  public required NativeSkuId Sku { get; init; }
}

/// <summary>The rows every query reads, fixed so each test knows its answer.</summary>
public static class Catalog {
  /// <summary>The Guid of the second product.</summary>
  public static readonly Guid BananaKey = Guid.Parse("01938a5e-0000-7000-8000-0000000000b2");

  /// <summary>The id of the second product.</summary>
  public static readonly NativeSkuId BananaSku = NativeSkuId.From(Guid.Parse("01938a5e-0000-7000-8000-0000000000c2"));

  /// <summary>The products, in id order.</summary>
  public static readonly IReadOnlyList<Product> Products = [
    new Product { Id = 1, Name = "apple", Stock = 3, Price = 1.25m, Key = Guid.Parse("01938a5e-0000-7000-8000-0000000000b1"), Sku = NativeSkuId.From(Guid.Parse("01938a5e-0000-7000-8000-0000000000c1")) },
    new Product { Id = 2, Name = "banana", Stock = 12, Price = 0.5m, Key = BananaKey, Sku = BananaSku },
    new Product { Id = 3, Name = "carrot", Stock = 20, Price = 0.75m, Key = Guid.Parse("01938a5e-0000-7000-8000-0000000000b3"), Sku = NativeSkuId.From(Guid.Parse("01938a5e-0000-7000-8000-0000000000c3")) },
  ];

  /// <summary>Every batch of keys the product DataLoader was asked for, in order.</summary>
  public static ConcurrentQueue<int[]> ProductBatches { get; } = new();
}

/// <summary>
/// The application's query type, written by HotChocolate's source generator ([QueryType]), as a consumer's own query type
/// is: nothing here is bound by reflection.
/// </summary>
[QueryType]
public static partial class CatalogQueries {
  /// <summary>One product by id, read through the DataLoader, so two in one request are loaded in one batch.</summary>
  public static Task<Product?> GetProductByIdAsync(int id, IProductByIdDataLoader loader, CancellationToken cancellationToken) =>
    loader.LoadAsync(id, cancellationToken);

  /// <summary>Every product, filterable and sortable: HotChocolate applies the filter and the sort to this query.</summary>
  [UseFiltering]
  [UseSorting]
  [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The in-memory IQueryable is what HotChocolate filters and sorts here; which of its expressions run natively is what this host asserts.")]
  [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The in-memory IQueryable is what HotChocolate filters and sorts here; which of its expressions run natively is what this host asserts.")]
  public static IQueryable<Product> GetProducts() => Catalog.Products.AsQueryable();
}

/// <summary>The product DataLoader, written by HotChocolate's source generator ([DataLoader]).</summary>
public static class ProductDataLoaders {
  /// <summary>Loads the products with <paramref name="ids"/> in one batch, and records the batch.</summary>
  [DataLoader]
  public static Task<IReadOnlyDictionary<int, Product>> GetProductByIdAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken) {
    Catalog.ProductBatches.Enqueue([.. ids]);
    IReadOnlyDictionary<int, Product> found = Catalog.Products.Where(p => ids.Contains(p.Id)).ToDictionary(p => p.Id);
    return Task.FromResult(found);
  }
}
