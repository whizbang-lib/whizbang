// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Whizbang.Data.EFCore.Postgres.QueryTranslation.Compatibility;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Query expression interceptor that transforms r.Data.PropertyName access
/// to shadow property access for registered physical fields.
/// </summary>
/// <remarks>
/// <para>
/// This interceptor integrates <see cref="PhysicalFieldExpressionVisitor"/> into
/// EF Core's query pipeline using the IQueryExpressionInterceptor interface
/// (available in EF Core 7.0+).
/// </para>
/// <para>
/// Register this interceptor when configuring DbContext:
/// <code>
/// optionsBuilder.AddInterceptors(new PhysicalFieldQueryInterceptor());
/// </code>
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/physical-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/PerspectiveSqlShapeTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/JsonbContainmentSqlMatrixTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/PhysicalJsonbContainmentSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitModeProductionTests.cs:Where_PhysicalField_SqlUsesColumn_NotJsonbAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitModeProductionTests.cs:Sql_Where_GuidField_UsesPhysicalColumnAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SplitModeProductionTests.cs:GroupBy_PhysicalField_SqlNotClientEvalAsync</tests>
public class PhysicalFieldQueryInterceptor : IQueryExpressionInterceptor {
  private readonly StreamIdPrimaryKeyRewriter _streamIds = new();
  private readonly PhysicalFieldExpressionVisitor _visitor = new();
  private readonly OrdinalEqualsRewriter _ordinalEquals = new();
  private readonly SearchContainsRewriter _search = new();

  /// <summary>
  /// Called by EF Core to allow transformation of the query expression tree
  /// before compilation.
  /// </summary>
  public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) {
    ArgumentNullException.ThrowIfNull(eventData);

    // First, a shared vector search in the form EF Core translates (#2629). Then move filters written against the projected model (after Select(r => r.Data)) onto the row,
    // where every pass below can see them, and add the primary key beside a filter on the stream id.
    var rewritten = _streamIds.Visit(SharedVectorOrderingRewriter.Rewrite(queryExpression));

    // Then turn Contains on a Search field into the folded search its index is built over, while the
    // property is still a plain member access that says which model and field it is.
    rewritten = _search.Visit(rewritten);

    // Then redirect promoted properties to their real columns.
    rewritten = _visitor.Visit(rewritten);

    // Then normalize the one shape Entity Framework refuses to translate at all. Unconditional,
    // because it is a compatibility fix rather than an optimization: turning the containment rewrite
    // off must not take a working translation with it, and the pass that reshapes translated SQL
    // cannot do this itself, since by then the refusal has already been raised.
    rewritten = _ordinalEquals.Visit(rewritten);

    // Then compile filters on promoted jsonb columns into containment tests. These have no other
    // translation, so this runs whatever the containment switch says, and it runs before the document
    // pass below, which never claims a promoted column anyway.
    var model = eventData.Context?.Model;
    rewritten = new PhysicalJsonbContainmentRewriter(model).Visit(rewritten);

    // Then compile what is left, which is genuinely JSON, into a containment test where that is
    // equivalent. Order matters twice over: a promoted property is already an EF.Property call by
    // now, so the containment pass cannot claim it, and an ordinal Equals is already an equality, so
    // the containment pass needs no knowledge of StringComparison.
    rewritten = new JsonbContainmentRewriter(model).Visit(rewritten);

    // Last, a query whose result is a Split model's projected document reads the promoted columns beside it (#2304).
    // Last because the registered projection reads the row's document and its columns directly, which no pass above
    // has anything to change in, and because only the query's final projection may be rewritten.
    return SplitDocumentProjectionRewriter.Rewrite(rewritten);
  }
}
