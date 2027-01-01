// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using HotChocolate;
using HotChocolate.Data;
using HotChocolate.Data.Filters;
using HotChocolate.Data.Filters.Expressions;
using HotChocolate.Data.Projections.Expressions;
using HotChocolate.Data.Sorting;
using HotChocolate.Data.Sorting.Expressions;
using HotChocolate.Internal;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// The filter provider on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine (#3166): a field that resolves to
/// a Whizbang SQL lens query has its <c>where</c> translated to SQL; any other field (an application's own resolver
/// returning a queryable) is filtered exactly as HotChocolate filters it, by the queryable provider this extends.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class WhizbangSqlFilterProvider(Action<IFilterProviderDescriptor<QueryableFilterContext>> configure)
    : QueryableFilterProvider(configure) {
  /// <inheritdoc/>
  public override IQueryBuilder CreateBuilder<TEntityType>(string argumentName) =>
    new Builder(base.CreateBuilder<TEntityType>(argumentName), argumentName);

  private sealed class Builder(IQueryBuilder queryable, string argumentName) : IQueryBuilder {
    public void Prepare(IMiddlewareContext context) => queryable.Prepare(context);

    public void Apply(IMiddlewareContext context) {
      if (context.Result is not IPerspectiveSqlLensQuery query) {
        queryable.Apply(context);
        return;
      }
      var literal = context.ArgumentLiteral<IValueNode>(argumentName);
      if (literal is NullValueNode) {
        return;
      }
      var type = (IFilterInputType)context.Selection.Field.Arguments[argumentName].Type.NamedType();
      var filter = PerspectiveFilterTranslator.Translate(query.ModelType, type, literal);
      query.Filter = Merge(query.Filter, filter);
    }
  }

  /// <summary>
  /// The filter a field reads: the one it already holds (a lens's default filter) and the request's, both when both are
  /// set, otherwise whichever is.
  /// </summary>
  /// <param name="existing">The filter the field already holds.</param>
  /// <param name="requested">The request's translated filter.</param>
  /// <returns>The merged filter, or null for none.</returns>
  /// <remarks>
  /// Internal so its contract is asserted directly: the request's filter translates to null only for a literal that is
  /// not an object, which validation and the null check before the translation keep from here, so a held filter with
  /// no requested one cannot be reached through a request.
  /// </remarks>
  internal static Core.Querying.QueryPredicate? Merge(Core.Querying.QueryPredicate? existing, Core.Querying.QueryPredicate? requested) =>
    existing is not null && requested is not null
      ? new Core.Querying.QueryAllOf([existing, requested])
      : requested ?? existing;
}

/// <summary>
/// The sort provider on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine (#3166): a Whizbang SQL lens query
/// has its <c>order</c> translated to SQL; any other field is sorted as HotChocolate sorts it.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class WhizbangSqlSortProvider(Action<ISortProviderDescriptor<QueryableSortContext>> configure)
    : QueryableSortProvider(configure) {
  /// <inheritdoc/>
  public override IQueryBuilder CreateBuilder<TEntityType>(string argumentName) =>
    new Builder(base.CreateBuilder<TEntityType>(argumentName), argumentName);

  private sealed class Builder(IQueryBuilder queryable, string argumentName) : IQueryBuilder {
    public void Prepare(IMiddlewareContext context) => queryable.Prepare(context);

    public void Apply(IMiddlewareContext context) {
      if (context.Result is not IPerspectiveSqlLensQuery query) {
        queryable.Apply(context);
        return;
      }
      var literal = context.ArgumentLiteral<IValueNode>(argumentName);
      if (literal is NullValueNode) {
        return;
      }
      var type = (ISortInputType)context.Selection.Field.Arguments[argumentName].Type.NamedType();
      query.Order = [.. PerspectiveSortTranslator.Translate(query.ModelType, type, literal), .. query.Order];
    }
  }
}

/// <summary>
/// The projection provider on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine (#3166): a Whizbang SQL lens
/// query reads only the row parts the request selects; any other field is projected as HotChocolate projects it.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class WhizbangSqlProjectionProvider : QueryableProjectionProvider {
  /// <summary>The provider, with HotChocolate's queryable projection handlers.</summary>
  public WhizbangSqlProjectionProvider() : base(descriptor => descriptor.AddDefaults()) { }

  /// <inheritdoc/>
  public override IQueryBuilder CreateBuilder<TEntityType>() => new Builder(base.CreateBuilder<TEntityType>());

  private sealed class Builder(IQueryBuilder queryable) : IQueryBuilder {
    public void Prepare(IMiddlewareContext context) => queryable.Prepare(context);

    public void Apply(IMiddlewareContext context) {
      if (context.Result is IPerspectiveSqlLensQuery query) {
        query.RowParts = PerspectiveRowSelection.Of(context);
        return;
      }
      queryable.Apply(context);
    }
  }
}

/// <summary>
/// Cursor paging for a Whizbang SQL lens query (#3166): HotChocolate's own index cursors and page arithmetic, with the
/// slice and the count run as SQL.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class WhizbangSqlCursorPagingProvider : CursorPagingProvider {
  private static readonly WhizbangSqlCursorPagingProvider _instance = new();

  /// <summary>
  /// The provider a generated lens field of the SQL engine pages with, handed to HotChocolate's <c>UsePaging</c>
  /// directly. It is never registered among HotChocolate's paging providers, so no other field can be given it: a
  /// field that names no provider and that no registered provider claims still falls back as it did before.
  /// </summary>
  /// <param name="services">The schema's services (unused).</param>
  /// <param name="sourceType">The field's result type (unused).</param>
  /// <param name="providerName">The provider name asked for (unused).</param>
  /// <returns>The provider.</returns>
#pragma warning disable RCS1163, IDE0060 // The delegate's shape is HotChocolate's GetCursorPagingProvider; the provider is the same for every field.
  public static CursorPagingProvider Resolve(IServiceProvider services, IExtendedType sourceType, string? providerName = null) => _instance;
#pragma warning restore RCS1163, IDE0060

  /// <inheritdoc/>
  public override bool CanHandle(IExtendedType source) {
    ArgumentNullException.ThrowIfNull(source);
    return typeof(IPerspectiveSqlLensQuery).IsAssignableFrom(source.Source);
  }

  /// <inheritdoc/>
  protected override CursorPagingHandler CreateHandler(IExtendedType source, PagingOptions options) => new Handler(options);

  private sealed class Handler(PagingOptions options) : CursorPagingHandler<Page, object>(options) {
    private static readonly Algorithm _algorithm = new();
    private static readonly Executor _executor = new();

    protected override async ValueTask<Connection> SliceAsync(IResolverContext context, object source, CursorPagingArguments arguments) =>
      await SliceAsync(context, new Page((IPerspectiveSqlLensQuery)source, 0, null), arguments, _algorithm, _executor, context.RequestAborted);
  }

  /// <summary>A query and the slice of it to read.</summary>
  private sealed record Page(IPerspectiveSqlLensQuery Query, int Skip, int? Take);

  private sealed class Algorithm : CursorPaginationAlgorithm<Page, object> {
    protected override Page ApplySkip(Page query, int skip) => query with { Skip = skip };

    protected override Page ApplyTake(Page query, int take) => query with { Take = take };
  }

  private sealed class Executor : ICursorPaginationQueryExecutor<Page, object> {
    public async ValueTask<int> CountAsync(Page originalQuery, CancellationToken cancellationToken) =>
      (await originalQuery.Query.ReadAsync(skip: null, take: 0, includeTotalCount: true, cancellationToken)).TotalCount ?? 0;

    public async ValueTask<CursorPaginationData<object>> QueryAsync(
        Page slicedQuery, Page originalQuery, int offset, bool includeTotalCount, CancellationToken cancellationToken) {
      var (rows, total) = await slicedQuery.Query.ReadAsync(slicedQuery.Skip, slicedQuery.Take, includeTotalCount, cancellationToken);
      var edges = ImmutableArray.CreateBuilder<Edge<object>>(rows.Count);
      for (var i = 0; i < rows.Count; i++) {
        edges.Add(IndexEdge<object>.Create(rows[i], offset + i));
      }
      return new CursorPaginationData<object>(edges.MoveToImmutable(), total);
    }
  }
}

/// <summary>
/// The last step of a generated lens field that has no paging, on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/>
/// engine: once filtering, sorting and projection have set the query's parts, runs it for every row it matches.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
public static class WhizbangSqlLensFieldMiddleware {
  /// <summary>The middleware.</summary>
  public static FieldMiddleware ReadAll { get; } = next => async context => {
    await next(context);
    if (context.Result is IPerspectiveSqlLensQuery query) {
      context.Result = (await query.ReadAsync(skip: null, take: null, includeTotalCount: false, context.RequestAborted)).Rows;
    }
  };
}
