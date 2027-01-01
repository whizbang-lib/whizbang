// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>The distance a search over a shared vector field ranks by.</summary>
internal enum SharedVectorDistance {
  Cosine,
  L2,
  InnerProduct,
}

/// <summary>A row of a search over a shared vector field, beside the vector it references.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
public sealed class SharedVectorMatch<TRow> {
  /// <summary>The row.</summary>
  public TRow Row { get; init; } = default!;

  /// <summary>The vector the row references.</summary>
  public Vector Vector { get; init; } = null!;
}

/// <summary>
/// A search over a settled shared vector field, driven by the vector table (#2629): the vectors in distance order, which
/// the vector index built on the table serves, joined to the rows by the reference, with the query's own filters applied
/// in the join, so the plan stops at the limit. The statement is tagged, and
/// <see cref="QueryTranslation.SharedVectorCommandInterceptor"/> widens the index scan for it so a top-k still fills when
/// many rows share a vector or the filters reject most candidates. A field that is not settled (rows still inline after it
/// was turned shared) is ranked by the vector read from either place instead, which is exact.
/// </summary>
/// <remarks>
/// Only rows that hold a vector are ranked, as a vector index over the inline column ranks them.
/// </remarks>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorSearchTests.cs</tests>
internal static class SharedVectorSearch {
  /// <summary>The tag a search driven by a vector table carries.</summary>
  public const string TAG = "whizbang:shared-vector-search";

  /// <summary>
  /// The search driven by the vector table when <paramref name="propertyName"/> is a settled shared field of the query's
  /// row; otherwise null.
  /// </summary>
  public static IOrderedQueryable<PerspectiveRow<TModel>>? TryOrder<TModel>(
      IQueryable<PerspectiveRow<TModel>> query, string propertyName, SharedVectorDistance distance, Vector search)
      where TModel : class {
    var root = _root(query.Expression);
    // Vector columns are shadow properties named in snake case, as the ordering itself addresses them.
    var property = root?.EntityType.FindProperty(VectorSearchExtensions.ToSnakeCase(propertyName));
    if (root is null || property is null) {
      return null;
    }
    var table = PerspectiveRowTables.TableOf(root.EntityType)!;
    var column = property.GetColumnName();
    var vectors = root.EntityType.Model.FindEntityType(SharedVectorColumns.VectorTable(table, column));
    if (vectors is null || !SharedVectorFields.IsSettled(table, column)) {
      return null;
    }
    var reference = column + "_hash";
    var joined = query.TagWith(TAG).Join(
      query.Provider.CreateQuery<SharedVectorRow>(new EntityQueryRootExpression((IAsyncQueryProvider)query.Provider, vectors)),
      r => EF.Property<byte[]>(r, reference),
      v => v.VectorHash,
      (r, v) => new SharedVectorMatch<PerspectiveRow<TModel>> { Row = r, Vector = v.Vector });
    var ordered = distance switch {
      SharedVectorDistance.Cosine => joined.OrderBy(m => m.Vector.CosineDistance(search)),
      SharedVectorDistance.L2 => joined.OrderBy(m => m.Vector.L2Distance(search)),
      _ => joined.OrderBy(m => m.Vector.MaxInnerProduct(search)),
    };
    // The rows in the vectors' order. Typed as ordered so the caller can add a ThenBy, as after any ordering.
    var rows = ordered.Select(m => m.Row);
    return (IOrderedQueryable<PerspectiveRow<TModel>>)query.Provider.CreateQuery<PerspectiveRow<TModel>>(
      Expression.Convert(rows.Expression, typeof(IOrderedQueryable<PerspectiveRow<TModel>>)));
  }

  private static EntityQueryRootExpression? _root(Expression expression) {
    while (expression is MethodCallExpression call && call.Arguments.Count > 0) {
      expression = call.Arguments[0];
    }
    return expression as EntityQueryRootExpression;
  }
}
