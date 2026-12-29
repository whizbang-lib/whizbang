// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// The collection under C# 14's implicit span conversion, for the rewrites that read the candidates of a
/// <c>Contains</c>.
/// </summary>
/// <remarks>
/// <para>
/// C# 14 binds <c>array.Contains(value)</c> in an expression tree to
/// <c>MemoryExtensions.Contains(op_Implicit(array), value)</c>, a call over a span. The array is what the query is
/// given and what Npgsql binds as a PostgreSQL array, so a rewrite that accepts an array's candidates reads them from
/// under the conversion; anything else is returned as it is. Every rewrite that reads candidates goes through here, so
/// an array is accepted by each of them the same way.
/// </para>
/// <para>
/// On a query run through a context, Entity Framework already presents the span call as <c>Enumerable.Contains</c> by
/// the time the interceptors see the tree (<c>ConvertedScopeQueryParityTests</c> runs the span form against a
/// database). This covers a tree that reaches a rewrite without that pass, so the rewrites do not depend on its order.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryRewriterTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/JsonbContainmentRewriterGuardTests.cs</tests>
internal static class SpanContains {
  /// <summary>The array a span conversion was applied to, or the expression itself when it is not one.</summary>
  /// <param name="candidates">The collection a <c>Contains</c> searches.</param>
  /// <returns>The collection the query was given.</returns>
  internal static Expression Candidates(Expression candidates) =>
    candidates is MethodCallExpression { Method.Name: "op_Implicit", Arguments: [var source] } ? source : candidates;
}
