// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Lenses;
using Whizbang.Core.Querying;

namespace Whizbang.Transports.HotChocolate.Querying;

/// <summary>
/// What a generated lens field resolves to on the <see cref="Core.Querying.QueryEngine.WhizbangSql"/> engine (#3166): a
/// query not yet run. The filtering, sorting and projection middleware set its parts; paging, or the field's last step
/// for a list, runs it once, through the model's <see cref="IPerspectiveQuerySource{TModel}"/>, which enforces the
/// caller's scope.
/// </summary>
/// <docs>apis/graphql/query-engines</docs>
public interface IPerspectiveSqlLensQuery {
  /// <summary>The perspective model.</summary>
  Type ModelType { get; }

  /// <summary>The request's filter, or null.</summary>
  QueryPredicate? Filter { get; set; }

  /// <summary>The request's ordering terms.</summary>
  IReadOnlyList<QueryOrder> Order { get; set; }

  /// <summary>The row parts the request selects.</summary>
  PerspectiveRowParts RowParts { get; set; }

  /// <summary>Runs the query for a slice of its rows.</summary>
  /// <param name="skip">Rows to skip, or null.</param>
  /// <param name="take">Rows to take, or null for all.</param>
  /// <param name="includeTotalCount">Whether to count every matching row as well.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The rows and, when asked, the count.</returns>
  Task<(IReadOnlyList<object> Rows, int? TotalCount)> ReadAsync(
    int? skip, int? take, bool includeTotalCount, CancellationToken cancellationToken);
}

/// <summary>A query not yet run over <typeparamref name="TModel"/>'s rows.</summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <param name="source">The model's query source.</param>
/// <param name="scope">The query scope, or null for the service's default.</param>
/// <docs>apis/graphql/query-engines</docs>
/// <tests>tests/Whizbang.Transports.HotChocolate.Postgres.Integration.Tests/Baseline/LensQueryBaselineTests.cs</tests>
public sealed class PerspectiveSqlLensQuery<TModel>(IPerspectiveQuerySource<TModel> source, QueryScope? scope = null)
    : IPerspectiveSqlLensQuery where TModel : class {
  /// <inheritdoc/>
  public Type ModelType => typeof(TModel);

  /// <inheritdoc/>
  public QueryPredicate? Filter { get; set; }

  /// <inheritdoc/>
  public IReadOnlyList<QueryOrder> Order { get; set; } = [];

  /// <inheritdoc/>
  public PerspectiveRowParts RowParts { get; set; } = PerspectiveRowParts.All;

  /// <inheritdoc/>
  public async Task<(IReadOnlyList<object> Rows, int? TotalCount)> ReadAsync(
      int? skip, int? take, bool includeTotalCount, CancellationToken cancellationToken) {
    var result = await source.ReadAsync(new PerspectiveQuery(Filter, Order, skip, take, RowParts), scope, includeTotalCount, cancellationToken);
    return (result.Rows, result.TotalCount);
  }
}
