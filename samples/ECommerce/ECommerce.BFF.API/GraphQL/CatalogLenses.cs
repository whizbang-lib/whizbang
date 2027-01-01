// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618 // The lens's Query is what the generated field reads on the EFCore engine.

using ECommerce.Contracts.Lenses;
using Whizbang.Core.Lenses;
using Whizbang.Transports.HotChocolate;

namespace ECommerce.BFF.API.GraphQL;

/// <summary>
/// The product catalog as a GraphQL lens: filtering, sorting, paging and projection over the catalog, deleted products
/// left out by the lens's default filter, so a request can narrow the catalog but never see a deleted product.
/// </summary>
/// <example>
/// <code>
/// products(where: { data: { price: { gt: 50 } } }, order: [{ data: { name: ASC } }]) { nodes { data { name price } } }
/// </code>
/// </example>
[GraphQLLens(QueryName = "products", DefaultFilter = "{ data: { deletedAt: { eq: null } } }")]
public interface IProductCatalogGraphQLLens : ILensQuery<ProductDto>;

/// <summary>Inventory levels as a GraphQL lens: filtering, sorting, paging and projection.</summary>
/// <example>
/// <code>
/// inventory(where: { data: { available: { lt: 10 } } }, order: [{ data: { available: ASC } }]) { nodes { data { productId available } } }
/// </code>
/// </example>
[GraphQLLens(QueryName = "inventory")]
public interface IInventoryGraphQLLens : ILensQuery<InventoryLevelDto>;

/// <summary>A GraphQL lens answered by the model's registered lens query.</summary>
public abstract class GraphQLLensOver<TModel>(ILensQuery<TModel> inner) : ILensQuery<TModel> where TModel : class {
  /// <inheritdoc/>
  public IScopedLensAccess<TModel> Scope(QueryScope scope) => inner.Scope(scope);

  /// <inheritdoc/>
  public IScopedLensAccess<TModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);

  /// <inheritdoc/>
  public IScopedLensAccess<TModel> DefaultScope => inner.DefaultScope;

  /// <inheritdoc/>
  public IQueryable<PerspectiveRow<TModel>> Query => inner.Query;

  /// <inheritdoc/>
  public Task<TModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
}

/// <summary>The product catalog lens, over the registered product lens query.</summary>
public sealed class ProductCatalogGraphQLLens(ILensQuery<ProductDto> inner) : GraphQLLensOver<ProductDto>(inner), IProductCatalogGraphQLLens;

/// <summary>The inventory lens, over the registered inventory lens query.</summary>
public sealed class InventoryGraphQLLens(ILensQuery<InventoryLevelDto> inner) : GraphQLLensOver<InventoryLevelDto>(inner), IInventoryGraphQLLens;
