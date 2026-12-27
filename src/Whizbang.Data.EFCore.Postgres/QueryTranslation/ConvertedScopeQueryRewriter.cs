// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// Rewrites the collection queries of a perspective row's scope into <see cref="ConvertedScopeMembers"/> markers when
/// the row maps its scope as one converted value (dotnet/efcore#40026, #3297).
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). On the complex mapping
/// Entity Framework translated these itself; on a converted scope it cannot navigate into the value, so each shape the
/// library and its consumers write is planted as a marker before translation:
/// </para>
/// <list type="bullet">
/// <item><c>scope.AllowedPrincipals.Any(p =&gt; values.Contains(p))</c> and
/// <c>EF.Functions.AllowedPrincipalsContainsAny(scope.AllowedPrincipals, values)</c>: any of the values is allowed.</item>
/// <item><c>scope.AllowedPrincipals.Contains(value)</c>: the value is allowed, as containment of the scope.</item>
/// <item><c>scope.Extensions.Any(e =&gt; e.Key == key)</c>, <c>e.Value == value</c>, or both joined by <c>&amp;&amp;</c>
/// (either operand order, <c>==</c> or <c>Equals</c>): an extension matches.</item>
/// <item><c>Count</c>, <c>Count()</c> and <c>Any()</c> on either collection.</item>
/// </list>
/// <para>
/// Anything else over either collection reads its rows through the scope's table functions
/// (<see cref="PerspectiveScopeTables"/>, migration 1660), in the array's order, so every query the complex mapping
/// translated over the collections still translates, with the same rows (<c>ConvertedScopeQueryParityTests</c>). A
/// scalar member (<c>scope.TenantId</c>) needs nothing here: the provider reads it out of the converted value as
/// <c>scope -&gt;&gt; 't'</c>, the SQL the complex mapping produced. A member of that text (<c>scope.TenantId.Length</c>)
/// is read off the text through <see cref="StoredScopeMember"/>, since the provider would read it as one more key into
/// the scope (<c>scope #&gt;&gt; '{t,Length}'</c>, which no scope has).
/// </para>
/// <para>
/// Runs as a query expression interceptor, so it also runs when a query is precompiled for a native AOT build
/// (<c>QueryCompilationContext.CreateQueryExecutorExpression</c> raises the same event). Remove it with the converted
/// scope.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
internal sealed class ConvertedScopeQueryRewriter(IModel? model) : ExpressionVisitor {
  private static readonly MethodInfo _allowedPrincipalsContainsAny =
    ((Func<DbFunctions, List<string>, string[], bool>)WhizbangJsonDbFunctions.AllowedPrincipalsContainsAny).Method;

  /// <inheritdoc />
  protected override Expression VisitMethodCall(MethodCallExpression node) {
    ArgumentNullException.ThrowIfNull(node);

    if (_tryRewrite(node) is { } rewritten) {
      return rewritten;
    }

    return base.VisitMethodCall(node);
  }

  /// <inheritdoc />
  protected override Expression VisitMember(MemberExpression node) {
    ArgumentNullException.ThrowIfNull(node);

    // List<T>.Count on one of the scope's collections.
    if (string.Equals(node.Member.Name, nameof(List<>.Count), StringComparison.Ordinal)
        && node.Expression is MemberExpression collection
        && _convertedScopeCollection(collection) is (var scope, var key)) {
      return Expression.Call(ConvertedScopeMembers.CountMethod, Visit(scope), Expression.Constant(key));
    }

    // A member of one of the scope's text members (string.Length): the member of the text, which the provider would
    // otherwise read as a path one level deeper into the scope (#>> '{t,Length}', a key no scope has).
    if (node.Expression is MemberExpression text && _convertedScopeText(text) is (var textScope, var textKey)) {
      return node.Update(Expression.Call(StoredScopeMember.TextMethod, Visit(textScope), Expression.Constant(textKey)));
    }

    return base.VisitMember(node);
  }

  private Expression? _tryRewrite(MethodCallExpression node) {
    var method = node.Method;

    if (method == _allowedPrincipalsContainsAny
        && node.Arguments[1] is MemberExpression principals
        && _convertedScopeCollection(principals) is (var principalsScope, ConvertedScopeMembers.ALLOWED_PRINCIPALS)) {
      return Expression.Call(ConvertedScopeMembers.AnyAllowedPrincipalMethod, Visit(principalsScope), node.Arguments[2]);
    }

    // List<string>.Contains(value), an instance call on the collection.
    if (node.Object is MemberExpression instance
        && string.Equals(method.Name, nameof(List<>.Contains), StringComparison.Ordinal)
        && node.Arguments.Count == 1
        && _convertedScopeCollection(instance) is (var instanceScope, ConvertedScopeMembers.ALLOWED_PRINCIPALS)) {
      return Expression.Call(ConvertedScopeMembers.HasAllowedPrincipalMethod, Visit(instanceScope), Visit(node.Arguments[0]));
    }

    if (!method.IsStatic || node.Arguments.Count == 0
        || node.Arguments[0] is not MemberExpression source
        || _convertedScopeCollection(source) is not (var scope, var key)) {
      return null;
    }

    var visitedScope = Visit(scope);

    if (method.DeclaringType == typeof(Enumerable) && _indexable(node, method, visitedScope, key) is { } indexable) {
      return indexable;
    }

    // Anything else reads the collection's rows through its table function, as the complex mapping read them through
    // jsonb_to_recordset: the call keeps its operator and its lambdas, over a source Entity Framework can query.
    // The collection was recognized as a converted scope's, which only a model can say (_isConverted), so the model is
    // there to look the table functions up in.
    var rows = _rows(model!, visitedScope, key);
    if (rows is null || !method.GetParameters()[0].ParameterType.IsAssignableFrom(rows.Type)) {
      return null;
    }

    var arguments = new Expression[node.Arguments.Count];
    arguments[0] = rows;
    for (var i = 1; i < arguments.Length; i++) {
      arguments[i] = Visit(node.Arguments[i]);
    }

    return node.Update(null, arguments);
  }

  /// <summary>The shapes a GIN index on the scope answers, with their own operators: null for any other.</summary>
  private Expression? _indexable(MethodCallExpression node, MethodInfo method, Expression visitedScope, string key) =>
    method.Name switch {
      nameof(Enumerable.Count) when node.Arguments.Count == 1 =>
        Expression.Call(ConvertedScopeMembers.CountMethod, visitedScope, Expression.Constant(key)),

      nameof(Enumerable.Any) when node.Arguments.Count == 1 =>
        Expression.GreaterThan(
          Expression.Call(ConvertedScopeMembers.CountMethod, visitedScope, Expression.Constant(key)), Expression.Constant(0)),

      nameof(Enumerable.Contains) when node.Arguments.Count == 2 && key == ConvertedScopeMembers.ALLOWED_PRINCIPALS =>
        Expression.Call(ConvertedScopeMembers.HasAllowedPrincipalMethod, visitedScope, Visit(node.Arguments[1])),

      nameof(Enumerable.Any) when node.Arguments.Count == 2 && node.Arguments[1] is LambdaExpression predicate =>
        key == ConvertedScopeMembers.ALLOWED_PRINCIPALS
          ? _anyPrincipal(visitedScope, predicate)
          : _anyExtension(visitedScope, predicate),

      _ => null,
    };

  /// <summary>
  /// The collection's rows from its table function, in the array's order, as the elements the scope holds; null when
  /// the model does not map the function (a context built without the Whizbang infrastructure).
  /// </summary>
  private static MethodCallExpression? _rows(IModel model, Expression scope, string key) {
    var column = Expression.Call(ConvertedScopeMembers.ColumnMethod, scope);

    if (key == ConvertedScopeMembers.EXTENSIONS) {
      if (model.FindDbFunction(PerspectiveScopeTables.ExtensionsMethod) is null) {
        return null;
      }

      var extensions = Expression.Call(PerspectiveScopeTables.ExtensionsMethod, column);
      var ordered = Expression.Call(PerspectiveScopeTables.OrderExtensionsMethod, extensions, Expression.Quote(PerspectiveScopeTables.ExtensionOrdinal));
      return Expression.Call(PerspectiveScopeTables.SelectExtensionsMethod, ordered, Expression.Quote(PerspectiveScopeTables.AsExtension));
    }

    if (model.FindDbFunction(PerspectiveScopeTables.AllowedPrincipalsMethod) is null) {
      return null;
    }

    var principals = Expression.Call(PerspectiveScopeTables.AllowedPrincipalsMethod, column);
    var inOrder = Expression.Call(PerspectiveScopeTables.OrderPrincipalsMethod, principals, Expression.Quote(PerspectiveScopeTables.PrincipalOrdinal));
    return Expression.Call(PerspectiveScopeTables.SelectPrincipalsMethod, inOrder, Expression.Quote(PerspectiveScopeTables.AsPrincipal));
  }

  /// <summary><c>p =&gt; values.Contains(p)</c>, the values an array or a list of strings rather than something read from the row.</summary>
  private static MethodCallExpression? _anyPrincipal(Expression scope, LambdaExpression predicate) {
    var element = predicate.Parameters[0];
    if (predicate.Body is not MethodCallExpression { Method.Name: nameof(Enumerable.Contains) } contains) {
      return null;
    }

    Expression? values = null;
    Expression? item = null;
    if (contains.Object is not null && contains.Arguments.Count == 1) {
      values = contains.Object;
      item = contains.Arguments[0];
    } else if (contains.Object is null && contains.Arguments.Count == 2) {
      // An array's Contains under C# 14 is over a span of the array: the array is the values.
      values = SpanContains.Candidates(contains.Arguments[0]);
      item = contains.Arguments[1];
    }

    // The values arrive already parameterized, so they cannot be converted here: an array or a list, the two Npgsql
    // binds as a PostgreSQL array, as the containment rewrite requires of its candidates.
    if (values is null || item != element || _readsAParameter(values)
        || !typeof(IEnumerable<string>).IsAssignableFrom(values.Type)) {
      return null;
    }

    return Expression.Call(ConvertedScopeMembers.AnyAllowedPrincipalMethod, scope, values);
  }

  /// <summary><c>e =&gt; e.Key == key</c>, <c>e.Value == value</c>, or both joined by <c>&amp;&amp;</c>.</summary>
  private static MethodCallExpression? _anyExtension(Expression scope, LambdaExpression predicate) {
    var element = predicate.Parameters[0];
    Expression? key = null;
    Expression? value = null;

    foreach (var term in _conjuncts(predicate.Body)) {
      if (_equalityOn(term, element) is not (var member, var operand)) {
        return null;
      }

      if (string.Equals(member, nameof(ScopeExtension.Key), StringComparison.Ordinal) && key is null) {
        key = operand;
      } else if (string.Equals(member, nameof(ScopeExtension.Value), StringComparison.Ordinal) && value is null) {
        value = operand;
      } else {
        return null;
      }
    }

    if (key is null) {
      return Expression.Call(ConvertedScopeMembers.HasExtensionValueMethod, scope, value!);
    }

    return value is null
      ? Expression.Call(ConvertedScopeMembers.HasExtensionKeyMethod, scope, key)
      : Expression.Call(ConvertedScopeMembers.HasExtensionMethod, scope, key, value);
  }

  private static IEnumerable<Expression> _conjuncts(Expression body) =>
    body is BinaryExpression { NodeType: ExpressionType.AndAlso } and
      ? _conjuncts(and.Left).Concat(_conjuncts(and.Right))
      : [body];

  /// <summary>An equality between a member of the element and a value, in either order, as <c>==</c> or <c>Equals</c>.</summary>
  private static (string Member, Expression Operand)? _equalityOn(Expression term, ParameterExpression element) {
    Expression? left = null;
    Expression? right = null;

    switch (term) {
      case BinaryExpression { NodeType: ExpressionType.Equal } equal:
        left = equal.Left;
        right = equal.Right;
        break;
      case MethodCallExpression { Method.Name: nameof(object.Equals), Object: { } instance, Arguments: [var argument] }:
        left = instance;
        right = argument;
        break;
      case MethodCallExpression { Method.Name: nameof(object.Equals), Object: null, Arguments: [var first, var second] }:
        left = first;
        right = second;
        break;
    }

    if (left is MemberExpression { Expression: var l } onLeft && l == element && !_readsAParameter(right!)) {
      return (onLeft.Member.Name, right!);
    }

    if (right is MemberExpression { Expression: var r } onRight && r == element && !_readsAParameter(left!)) {
      return (onRight.Member.Name, left!);
    }

    return null;
  }

  /// <summary>
  /// The scope and the stored key of <c>row.Scope.AllowedPrincipals</c> or <c>row.Scope.Extensions</c>, when the row
  /// maps its scope as a converted value; null otherwise, including on the complex mapping, which needs nothing.
  /// </summary>
  private (Expression Scope, string Key)? _convertedScopeCollection(MemberExpression collection) {
    var key = collection.Member.Name switch {
      nameof(PerspectiveScope.AllowedPrincipals) => ConvertedScopeMembers.ALLOWED_PRINCIPALS,
      nameof(PerspectiveScope.Extensions) => ConvertedScopeMembers.EXTENSIONS,
      _ => null,
    };

    return _onConvertedScope(collection, key);
  }

  /// <summary>
  /// The scope and the stored key of <c>row.Scope.TenantId</c>, <c>UserId</c>, <c>OrganizationId</c> or
  /// <c>CustomerId</c>, when the row maps its scope as a converted value; null otherwise.
  /// </summary>
  private (Expression Scope, string Key)? _convertedScopeText(MemberExpression member) {
    var key = member.Member.Name switch {
      nameof(PerspectiveScope.TenantId) => StoredScopeMember.TENANT,
      nameof(PerspectiveScope.UserId) => StoredScopeMember.USER,
      nameof(PerspectiveScope.OrganizationId) => StoredScopeMember.ORGANIZATION,
      nameof(PerspectiveScope.CustomerId) => StoredScopeMember.CUSTOMER,
      _ => null,
    };

    return _onConvertedScope(member, key);
  }

  /// <summary>The scope and <paramref name="key"/>, when the member is the scope's and the row's scope is converted.</summary>
  private (Expression Scope, string Key)? _onConvertedScope(MemberExpression member, string? key) {
    if (key is null || member.Member.DeclaringType != typeof(PerspectiveScope)
        || member.Expression is not MemberExpression { Member.Name: nameof(PerspectiveRow<>.Scope) } scope
        || scope.Expression is null || !_isConverted(scope.Expression.Type)) {
      return null;
    }

    return (scope, key);
  }

  /// <summary>Whether the model maps this row type's scope as one converted value.</summary>
  private bool _isConverted(Type rowType) {
    if (model is null) {
      return false;
    }

    foreach (var entityType in model.GetEntityTypes()) {
      if (entityType.ClrType == rowType && !entityType.HasSharedClrType) {
        return entityType.FindProperty(nameof(PerspectiveRow<>.Scope)) is not null;
      }
    }

    return false;
  }

  /// <summary>Whether the subtree reads a lambda parameter, which makes it not a value.</summary>
  private static bool _readsAParameter(Expression expression) {
    var finder = new ParameterFinder();
    finder.Visit(expression);
    return finder.Found;
  }

  private sealed class ParameterFinder : ExpressionVisitor {
    public bool Found { get; private set; }

    protected override Expression VisitParameter(ParameterExpression node) {
      Found = true;
      return node;
    }
  }
}

/// <summary>
/// Runs <see cref="ConvertedScopeQueryRewriter"/> on every query of a context the Whizbang query translation is added
/// to (dotnet/efcore#40026, #3297).
/// </summary>
/// <remarks>
/// upstream-workaround: dotnet/efcore#40026. Registered as a service of <see cref="JsonbContainmentOptionsExtension"/>,
/// which every generated context adds through <c>UseWhizbangFunctions</c>, so it runs whether or not the context has
/// promoted fields, and before the interceptors a context adds itself. Remove it with the converted scope.
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/ConvertedScopeQueryParityTests.cs</tests>
internal sealed class ConvertedScopeQueryInterceptor : IQueryExpressionInterceptor {
  /// <inheritdoc />
  public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
    new ConvertedScopeQueryRewriter(eventData.Context?.Model).Visit(queryExpression);
}
