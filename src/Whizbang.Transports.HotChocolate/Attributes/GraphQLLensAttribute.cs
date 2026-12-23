// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Transports.HotChocolate;

/// <summary>
/// Marks a lens type for HotChocolate GraphQL integration.
/// The source generator discovers this attribute and generates GraphQL type extensions,
/// query resolvers, and schema registrations.
/// </summary>
/// <docs>apis/graphql/lens-integration</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Tests/Unit/GraphQLLensAttributeTests.cs</tests>
/// <example>
/// // Simple - uses system default scope
/// [GraphQLLens(QueryName = "orders")]
/// public interface IOrderLens : ILensQuery&lt;OrderReadModel&gt; { }
///
/// // Data only - just TModel properties
/// [GraphQLLens(QueryName = "products", Scope = GraphQLLensScopes.DataOnly)]
/// public interface IProductLens : ILensQuery&lt;ProductReadModel&gt; { }
///
/// // Full audit trail - Data + Metadata + SystemFields (no Scope/tenancy)
/// [GraphQLLens(
///     QueryName = "auditLog",
///     Scope = GraphQLLensScopes.Data | GraphQLLensScopes.Metadata | GraphQLLensScopes.SystemFields)]
/// public interface IAuditLens : ILensQuery&lt;AuditReadModel&gt; { }
///
/// // Admin view - everything
/// [GraphQLLens(QueryName = "adminOrders", Scope = GraphQLLensScopes.All)]
/// public interface IAdminOrderLens : ILensQuery&lt;OrderReadModel&gt; { }
///
/// // Customized paging and disabled sorting
/// [GraphQLLens(
///     QueryName = "recentOrders",
///     EnableSorting = false,
///     DefaultPageSize = 25,
///     MaxPageSize = 100)]
/// public interface IRecentOrderLens : ILensQuery&lt;OrderReadModel&gt; { }
/// </example>
// Sorting and filtering here are composed from the request, so the build cannot see which
// fields reach an ORDER BY. The marker says so once; EnableSorting and EnableFiltering below
// narrow it when a surface turns one off.
[global::Whizbang.Core.Perspectives.ComposesQueryFromRequest]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class GraphQLLensAttribute : Attribute {
  /// <summary>
  /// The GraphQL query field name. If null, defaults to the pluralized model name
  /// (e.g., "OrderReadModel" becomes "orders").
  /// </summary>
  public string? QueryName { get; set; }

  /// <summary>
  /// Determines which parts of <see cref="Whizbang.Core.Lenses.PerspectiveRow{TModel}"/>
  /// are exposed in GraphQL queries.
  /// Default: <see cref="GraphQLLensScopes.None"/> (uses system configuration).
  /// </summary>
  /// <remarks>
  /// <para>The generated row type for the lens contains only the declared parts, and its filter and sort input
  /// types offer only those parts (further narrowed by <see cref="WhizbangGraphQLOptions.IncludeMetadataInFilters"/>
  /// and <see cref="WhizbangGraphQLOptions.IncludeScopeInFilters"/>). Each lens gets its own GraphQL types, named
  /// after its query (<c>OrdersRow</c>, <c>OrdersRowFilterInput</c>, <c>OrdersRowSortInput</c> for <c>orders</c>),
  /// so two lenses over the same model keep their own field sets.</para>
  /// <para>When left at <see cref="GraphQLLensScopes.None"/>, <see cref="WhizbangGraphQLOptions.DefaultScope"/>
  /// applies. A scope that resolves to <see cref="GraphQLLensScopes.None"/>, or carries an undefined bit, exposes
  /// <see cref="GraphQLLensScopes.Data"/> only.</para>
  /// </remarks>
  public GraphQLLensScopes Scope { get; set; } = GraphQLLensScopes.None;

  /// <summary>
  /// Enable GraphQL filtering on this lens.
  /// When true, generates filter input types and applies <c>[UseFiltering]</c>.
  /// Default: true
  /// </summary>
  public bool EnableFiltering { get; set; } = true;

  /// <summary>
  /// Enable GraphQL sorting on this lens.
  /// When true, generates sort input types and applies <c>[UseSorting]</c>.
  /// Default: true
  /// </summary>
  public bool EnableSorting { get; set; } = true;

  /// <summary>
  /// Enable cursor-based paging on this lens.
  /// When true, applies <c>[UsePaging]</c> with Connection types.
  /// Default: true
  /// </summary>
  public bool EnablePaging { get; set; } = true;

  /// <summary>
  /// Enable field projections on this lens.
  /// When true, applies <c>[UseProjection]</c> for efficient queries.
  /// Default: true
  /// </summary>
  public bool EnableProjection { get; set; } = true;

  /// <summary>
  /// Default page size when paging is enabled.
  /// Default: 10
  /// </summary>
  public int DefaultPageSize { get; set; } = 10;

  /// <summary>
  /// Maximum allowed page size when paging is enabled.
  /// Prevents clients from requesting excessively large pages.
  /// Default: 100
  /// </summary>
  public int MaxPageSize { get; set; } = 100;

  /// <summary>
  /// A filter the lens always applies, ANDed with whatever a request filters (#3180): a GraphQL object literal over the
  /// lens's row filter type, for example <c>{ data: { deletedAt: { eq: null } } }</c> to leave deleted records out.
  /// </summary>
  /// <remarks>
  /// The same on both query engines: the request's <c>where</c> is replaced by <c>{ and: [default, request] }</c> before
  /// the engine reads it, so a request can narrow the lens's rows but never widen past the default. It needs
  /// <see cref="EnableFiltering"/>; a lens that declares one with filtering off is a build error (WHIZ065).
  /// </remarks>
  /// <docs>apis/graphql/lens-integration#default-filter</docs>
  public string? DefaultFilter { get; set; }
}
