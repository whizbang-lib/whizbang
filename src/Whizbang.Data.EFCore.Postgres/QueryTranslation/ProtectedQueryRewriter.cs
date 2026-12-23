// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Data.EFCore.Postgres.QueryTranslation;

/// <summary>
/// The lens query guard and the hashed-lookup rewrite over protected perspective model members (#2918), run on every
/// query before Entity Framework extracts its parameters (<see cref="ProtectedQueryCompiler"/>).
/// </summary>
/// <remarks>
/// <para>
/// A member whose storage resolves to ciphertext (its own <c>Storage</c>, else the service default) is sealed in the row,
/// so a query operator that filters, sorts, groups or joins on it is refused with a <see cref="ProtectedDataException"/>
/// naming the model, the member and the operator: never an empty or misordered result. Projecting it is allowed.
/// </para>
/// <para>
/// On an indexed member, <c>member == value</c>, <c>member != value</c> and <c>values.Contains(member)</c> in a filter are
/// rewritten to compare the stored hash (<see cref="ProtectedIndex.Stored"/>) with the value's hash
/// (<see cref="ProtectedIndex.Hash"/>). The hash call holds no reference to the row, so Entity Framework evaluates it on the
/// client as a query parameter: the index key never reaches the database, and the query is compiled once for every value.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#refused-queries</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedQueryRewriterTests.cs</tests>
internal sealed class ProtectedQueryRewriter(ProtectedStorage serviceDefault, ProtectedStorageConversions conversions) : ExpressionVisitor {
  // No conversion recorded: every member follows its own storage.
  private static readonly ProtectedStorageConversions _settled = new();

  private static readonly MethodInfo _stored = typeof(ProtectedIndex).GetMethod(nameof(ProtectedIndex.Stored))!;
  private static readonly MethodInfo _hash = typeof(ProtectedIndex).GetMethod(nameof(ProtectedIndex.Hash))!;
  private static readonly MethodInfo _hashAll = typeof(ProtectedIndex).GetMethod(nameof(ProtectedIndex.HashAll))!;
  private static readonly MethodInfo _opened = new Func<object, object>(Opened).Method;
  private static readonly MethodInfo _contains = new Func<IEnumerable<string?>, string?, bool>(Enumerable.Contains).Method;

  private static readonly HashSet<string> _predicates = new(StringComparer.Ordinal) {
    "Where", "Any", "All", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last",
    "LastOrDefault", "SkipWhile", "TakeWhile",
  };

  private static readonly HashSet<string> _comparingElements = new(StringComparer.Ordinal) {
    "Distinct", "Contains", "Min", "Max", "Order", "OrderDescending", "Except", "Intersect", "Union",
  };

  /// <summary>The query, guarded and rewritten; the query itself when no protected type is registered.</summary>
  /// <param name="query">The query expression.</param>
  /// <param name="serviceDefault">The service's default projection storage.</param>
  /// <returns>The rewritten query.</returns>
  /// <exception cref="ProtectedDataException">The query asks the database something it cannot answer over a sealed member.</exception>
  public static Expression Rewrite(Expression query, ProtectedStorage serviceDefault) =>
    Rewrite(query, serviceDefault, null);

  /// <summary>
  /// The query, guarded and rewritten, with each member whose rows are not settled in the form the service writes (#3186)
  /// treated as sealed whatever its storage: opened on the client in a projection, refused in a filter or an ordering.
  /// </summary>
  /// <param name="query">The query expression.</param>
  /// <param name="serviceDefault">The service's default projection storage.</param>
  /// <param name="conversions">The members not settled; none when null.</param>
  /// <returns>The rewritten query.</returns>
  /// <exception cref="ProtectedDataException">The query asks the database something it cannot answer over a sealed member.</exception>
  public static Expression Rewrite(Expression query, ProtectedStorage serviceDefault, ProtectedStorageConversions? conversions) =>
    new ProtectedQueryRewriter(serviceDefault, conversions ?? _settled).Visit(query);

  /// <inheritdoc/>
  protected override Expression VisitMethodCall(MethodCallExpression node) {
    if (node.Method.DeclaringType != typeof(Queryable)) {
      return base.VisitMethodCall(node);
    }
    var op = node.Method.Name;
    var source = Visit(node.Arguments[0]);
    var hasLambda = node.Arguments.Skip(1).Any(static a => _lambdaOf(a) is not null);
    if (op is not ("Select" or "SelectMany") && (hasLambda || _comparingElements.Contains(op)) && _projectedSealed(source) is { } projected) {
      throw _refused(projected, op, "the projected value is still sealed in the database");
    }
    var arguments = new Expression[node.Arguments.Count];
    arguments[0] = source;
    for (var i = 1; i < arguments.Length; i++) {
      arguments[i] = _lambdaOf(node.Arguments[i]) is { } lambda ? Expression.Quote(_checked(lambda, op)) : Visit(node.Arguments[i]);
    }
    return node.Update(node.Object, arguments);
  }

  // A query operator's lambda: a projection reads each sealed member opened; a filter's allowed lookups are rewritten,
  // and any other use of a sealed member is refused.
  private LambdaExpression _checked(LambdaExpression lambda, string op) {
    if (op == "Select") {
      return Expression.Lambda(lambda.Type, new OpeningProjection(this).Visit(lambda.Body), lambda.Parameters);
    }
    if (op == "SelectMany") {
      return lambda;
    }
    var body = _predicates.Contains(op) ? new LookupRewriter(this).Visit(lambda.Body) : lambda.Body;
    if (new SealedFinder(this).Find(body) is { } found) {
      throw _refused(found, op, _reasonFor(op, found));
    }
    return Expression.Lambda(lambda.Type, body, lambda.Parameters);
  }

  private static string _reasonFor(string op, Sealed found) {
    if (!_predicates.Contains(op)) {
      return "the database would order, group or join ciphertext";
    }
    return found.Member.Indexed ? "an indexed member answers ==, != and Contains only" : "filtering would find nothing";
  }

  private static LambdaExpression? _lambdaOf(Expression argument) =>
    argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression lambda } ? lambda : null;

  // source.Select(r => r.Data.Member): the sealed member the elements are.
  private Sealed? _projectedSealed(Expression source) =>
    source is MethodCallExpression { Method.Name: "Select" } select && select.Method.DeclaringType == typeof(Queryable)
      && _lambdaOf(select.Arguments[^1]) is { } projection
      ? SealedOf(_unconvert(projection.Body))
      : null;

  /// <summary>The sealed protected member <paramref name="expression"/> reads, or <see langword="null"/>.</summary>
  internal Sealed? SealedOf(Expression expression) =>
    expression is MemberExpression { Expression: { } owner } access
      && ProtectedTypes.MemberOf(owner.Type, access.Member.Name) is { } member
      && conversions.QueryStorageOf(owner.Type, member, serviceDefault) == ProtectedStorage.Ciphertext
      ? new Sealed(access, owner.Type, member)
      : null;

  private static Expression _unconvert(Expression expression) {
    while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert) {
      expression = convert.Operand;
    }
    return expression;
  }

  private static ProtectedDataException _refused(Sealed found, string op, string reason) =>
    new($"{TypeNameFormatter.DisplayName(found.Model)}.{found.Member.Name} is a protected member stored sealed, so the database "
      + $"cannot answer '{op}' over it: {reason}. Store it with Storage = ProtectedStorage.Plaintext to query it, or mark it "
      + "Indexed = true for equality lookups (WHIZ152).");

  /// <summary>
  /// Stands for a protected perspective document materialized on the client in a projection: Entity Framework cannot
  /// translate it, so it reads the whole document through the protected reader and the member is taken from the opened
  /// document, never from the database's copy of its stored form.
  /// </summary>
  /// <param name="document">The document.</param>
  /// <returns>The document itself.</returns>
  internal static object Opened(object document) => document;

  /// <summary>A sealed protected member a query reads.</summary>
  internal sealed record Sealed(MemberExpression Access, Type Model, ProtectedMember Member);

  /// <summary>
  /// Reads every sealed member a projection names from its document opened on the client (<see cref="Opened"/>): a
  /// sealed member projected on its own would be read from the row as stored, its envelope, key ids and lookup hash.
  /// </summary>
  private sealed class OpeningProjection(ProtectedQueryRewriter owner) : ExpressionVisitor {
    protected override Expression VisitMember(MemberExpression node) {
      if (owner.SealedOf(node) is not { } found || _isOpened(found.Access.Expression!)) {
        return base.VisitMember(node);
      }
      var document = found.Access.Expression!;
      var opened = Expression.Convert(Expression.Call(ProtectedQueryRewriter._opened, Expression.Convert(document, typeof(object))), document.Type);
      return node.Update(opened);
    }

    private static bool _isOpened(Expression document) =>
      document is UnaryExpression { Operand: MethodCallExpression call } && call.Method == ProtectedQueryRewriter._opened;
  }

  /// <summary>Finds the first sealed member an expression still reads.</summary>
  private sealed class SealedFinder(ProtectedQueryRewriter owner) : ExpressionVisitor {
    private Sealed? _found;

    public Sealed? Find(Expression expression) {
      Visit(expression);
      return _found;
    }

    public override Expression? Visit(Expression? node) {
      if (_found is null && node is not null && owner.SealedOf(node) is { } found) {
        _found = found;
      }
      return _found is null ? base.Visit(node) : node;
    }

    // A member the rewrite already reads through its stored hash is answered, not sealed.
    protected override Expression VisitMethodCall(MethodCallExpression node) =>
      node.Method == ProtectedQueryRewriter._stored ? node : base.VisitMethodCall(node);
  }

  /// <summary>Whether an expression reads a lambda parameter: a row, rather than a value the client holds.</summary>
  private sealed class ParameterFinder : ExpressionVisitor {
    private bool _found;

    public bool Finds(Expression expression) {
      Visit(expression);
      return _found;
    }

    protected override Expression VisitParameter(ParameterExpression node) {
      _found = true;
      return node;
    }
  }

  /// <summary>Rewrites the lookups a hash answers: equality, inequality and Contains on an indexed sealed member.</summary>
  private sealed class LookupRewriter(ProtectedQueryRewriter owner) : ExpressionVisitor {
    protected override Expression VisitBinary(BinaryExpression node) {
      if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual) {
        if (_indexed(node.Left) is { } left && _isClientValue(node.Right)) {
          return Expression.MakeBinary(node.NodeType, _storedOf(left), _hashOf(left, node.Right));
        }
        if (_indexed(node.Right) is { } right && _isClientValue(node.Left)) {
          return Expression.MakeBinary(node.NodeType, _storedOf(right), _hashOf(right, node.Left));
        }
      }
      return base.VisitBinary(node);
    }

    protected override Expression VisitMethodCall(MethodCallExpression node) {
      // values.Contains(member), as Enumerable.Contains(values, member) or a collection's own Contains(member); a string's
      // own Contains is a pattern, never a lookup.
      if (node.Method.Name != nameof(Enumerable.Contains)) {
        return base.VisitMethodCall(node);
      }
      var (values, item) = node.Object is null ? (node.Arguments[0], node.Arguments[1]) : (node.Object, node.Arguments[0]);
      if (values.Type != typeof(string) && _indexed(item) is { } member && _isClientValue(values)) {
        return Expression.Call(_contains,
          Expression.Call(_hashAll, Expression.Constant(member.Member.DataClass), Expression.Constant(member.Member.Purpose, typeof(string)),
            Expression.Convert(_enumerable(values), typeof(IEnumerable)), Expression.Constant(member.Access.Type, typeof(Type))),
          _storedOf(member));
      }
      return base.VisitMethodCall(node);
    }

    // A value the client evaluates: it reads nothing of the row, so its hash is a query parameter.
    private static bool _isClientValue(Expression value) => !new ParameterFinder().Finds(value);

    // An array searched as a span (C# 14 binds array.Contains to MemoryExtensions over an implicit span) is the array.
    private static Expression _enumerable(Expression values) =>
      values is MethodCallExpression { Method.Name: "op_Implicit", Arguments: [var source] } ? source : values;

    private Sealed? _indexed(Expression expression) =>
      owner.SealedOf(_unconvert(expression)) is { Member.Indexed: true } found ? found : null;

    private static MethodCallExpression _storedOf(Sealed member) =>
      Expression.Call(ProtectedQueryRewriter._stored, Expression.Convert(member.Access, typeof(object)));

    private static MethodCallExpression _hashOf(Sealed member, Expression value) =>
      Expression.Call(_hash, Expression.Constant(member.Member.DataClass), Expression.Constant(member.Member.Purpose, typeof(string)),
        Expression.Convert(value, typeof(object)), Expression.Constant(member.Access.Type, typeof(Type)));
  }
}
