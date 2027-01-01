// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Puts a search over a settled shared vector field into the form EF Core translates (#2629). The search is the rows
/// joined to their vectors, ordered by the vector's distance, then projected back to the rows, and is typed as ordered
/// (a conversion to <see cref="IOrderedQueryable{T}"/>) so the caller can add a ThenBy as after any ordering. EF Core
/// translates neither the conversion nor an ordering added after a projection, so a ThenBy is moved under the projection
/// (its key read from the match's row) and the conversion is dropped wherever it stands.
/// </summary>
/// <docs>fundamentals/lenses/vector-search#shared-vector-fields</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SharedVectorSearchTests.cs</tests>
[SuppressMessage("AOT", "IL2060:MakeGenericMethod can break functionality when AOT compiling", Justification = "EF Core data layer inherently uses reflection for query translation")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "EF Core data layer inherently uses reflection for query translation")]
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode", Justification = "Reads SharedVectorMatch.Row, which the search itself constructs, so it is kept; EF Core query translation is reflection-based throughout")]
internal sealed class SharedVectorOrderingRewriter : ExpressionVisitor {
  private static readonly SharedVectorOrderingRewriter _instance = new();

  /// <summary>The query with every shared vector search in its translatable form.</summary>
  public static Expression Rewrite(Expression query) => _strip(_instance.Visit(query));

  /// <inheritdoc />
  protected override Expression VisitUnary(UnaryExpression node) =>
    _isOrderedSearch(node) ? Visit(node.Operand) : base.VisitUnary(node);

  /// <inheritdoc />
  protected override Expression VisitMethodCall(MethodCallExpression node) {
    Expression? source = null;
    if (_isThenBy(node)) {
      source = node.Arguments[0] is MethodCallExpression inner && _isThenBy(inner) ? VisitMethodCall(inner) : node.Arguments[0];
    }
    if (source is not UnaryExpression ordered || !_isOrderedSearch(ordered)) {
      // A ThenBy moved under a search's projection comes back typed as ordered; anywhere else the conversion goes.
      return node.Update(Visit(node.Object), node.Arguments.Select(a => _strip(Visit(a))));
    }

    // A ThenBy over the converted selection of each match's row becomes the converted selection of a ThenBy over the
    // matches themselves, with the key rewritten to read the row through the match.
    var select = (MethodCallExpression)ordered.Operand;
    var matchType = select.Method.GetGenericArguments()[0];
    var key = (LambdaExpression)((UnaryExpression)node.Arguments[1]).Operand;
    var match = Expression.Parameter(matchType, "m");
    var row = Expression.Property(match, nameof(SharedVectorMatch<>.Row));
    var body = new ParameterReplacer(key.Parameters[0], row).Visit(key.Body);
    var arguments = new List<Expression> { Visit(select.Arguments[0]), Expression.Quote(Expression.Lambda(body, match)) };
    arguments.AddRange(node.Arguments.Skip(2));
    var thenBy = node.Method.GetGenericMethodDefinition().MakeGenericMethod(matchType, key.ReturnType);
    return Expression.Convert(Expression.Call(select.Method, Expression.Call(thenBy, arguments), select.Arguments[1]), ordered.Type);
  }

  private static Expression _strip(Expression node) =>
    node is UnaryExpression unary && _isOrderedSearch(unary) ? unary.Operand : node;

  private static bool _isThenBy(MethodCallExpression node) =>
    node.Method.DeclaringType == typeof(Queryable)
    && node.Method.Name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending);

  /// <summary>Whether <paramref name="node"/> is the conversion a shared vector search is typed as ordered by.</summary>
  private static bool _isOrderedSearch(UnaryExpression node) =>
    node.NodeType == ExpressionType.Convert
    && node.Operand is MethodCallExpression { Method.Name: nameof(Queryable.Select) } select
    && select.Method.DeclaringType == typeof(Queryable)
    && select.Method.GetGenericArguments()[0] is { IsGenericType: true } source
    && source.GetGenericTypeDefinition() == typeof(SharedVectorMatch<>);

  private sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor {
    protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
  }
}
