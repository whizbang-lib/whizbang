// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Hooks;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Collective;

/// <summary>
/// Walks a perspective's <see cref="ICollectiveSpec{TModel}.Setters"/> LINQ
/// expression and returns each top-level property assignment pre-serialized
/// to the exact JSON text the jsonb column stores, so the adapter can build
/// a single nested <c>jsonb_set(data, '{Prop}', @value::jsonb)</c> UPDATE
/// that mutates the <c>Data</c> column's sub-properties directly.
/// </summary>
/// <remarks>
/// <para>
/// The adapter (<see cref="EFCoreCollectiveAdapter{TModel}"/>) drives every
/// mapping — complex-JSON, scalar/polymorphic, and null setters — through one
/// raw <c>jsonb_set</c> path, so the rewriter's only job is to hand back the
/// serialized <c>(PathName, JsonValue, IsNull)</c> triples. Values are
/// serialized with the <see cref="SerializationProfile.Persistence"/> profile
/// so they match byte-for-byte how the column stores them (e.g. WhizbangId
/// or plain Guid as a JSON string, null as JSON null).
/// </para>
/// <para>
/// Constraint matrix:
/// </para>
/// <list type="bullet">
///   <item><description>Scalar top-level <c>SetProperty(j =&gt; j.PropName, constant)</c> — supported.</description></item>
///   <item><description>Constant value sources (literal, captured local, captured field) — supported.</description></item>
///   <item><description>Multiple chained <c>SetProperty</c> calls — collected in source order.</description></item>
///   <item><description>Computed expressions (<c>j =&gt; j.X + 1</c>) — UNSUPPORTED in v1.0; throws <see cref="NotSupportedException"/> with a pointer to <c>SpecKind = RawSql</c>. Matches the Dapper compiler's constraint matrix.</description></item>
///   <item><description>One key inside a jsonb physical column (<c>j =&gt; j.Settings.Theme</c>) — supported, to a constant value.</description></item>
///   <item><description>Other nested paths (<c>j =&gt; j.Nested.X</c> over the document) — UNSUPPORTED in v1.0; throws <see cref="NotSupportedException"/>.</description></item>
/// </list>
/// <para>
/// AOT note: value evaluation compiles a captured sub-expression
/// (<c>Expression.Lambda(...).Compile()</c>) and serializes via
/// <see cref="JsonSerializer"/>, so IL2026 / IL3050 are suppressed — the
/// values come from compile-time selector metadata, not runtime type
/// scanning. Suppressions documented inline.
/// </para>
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
[SuppressMessage("AOT", "IL2026:RequiresUnreferencedCode", Justification = "Values come from compile-time selector metadata serialized via the persistence JSON context, not runtime type scanning.")]
[SuppressMessage("AOT", "IL3050:RequiresDynamicCode", Justification = "Captured value sub-expressions are compiled from spec setter metadata known at build time, not synthesized at runtime.")]
internal static class CollectiveSettersRewriter {
  // Persistence-profile options so a value serializes byte-for-byte the way the jsonb column stores it
  // (e.g. a WhizbangId or a plain Guid as a JSON string, null as JSON null).
  private static readonly JsonSerializerOptions _persistenceJsonOptions =
    JsonContextRegistry.CreateCombinedOptions(SerializationProfile.Persistence);

  /// <summary>
  /// A single property assignment from the spec, with its value pre-serialized to the JSON text the jsonb
  /// column stores. Feeds the adapter's nested <c>jsonb_set(data, '{PathName}', @value::jsonb)</c> UPDATE;
  /// <see cref="IsNull"/> is carried so a null setter serializes to JSON <c>null</c> (which EF Core 10
  /// cannot express against a <c>ComplexProperty().ToJson()</c> sub-property via <c>ExecuteUpdate</c>).
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="ElementKey"/> is set for an <c>UpsertElement</c> setter: <see cref="PathName"/> is the array
  /// property, <see cref="JsonValue"/> the element, and the adapter assigns
  /// <c>CollectiveElementUpsertSql.ValueSql(PathName, ElementKey, …)</c> instead of the value itself.
  /// </para>
  /// <para>
  /// <see cref="Value"/> is the unserialized value (the comparison's constant for a computed setter): a setter
  /// whose target, or whose compared property, is a <c>[PhysicalField]</c> binds the column from it as a typed
  /// parameter.
  /// </para>
  /// <para>
  /// <see cref="JsonbKey"/> is set for a setter of one key inside a jsonb physical column
  /// (<c>m =&gt; m.Settings.Theme</c>): <see cref="PathName"/> is the column's property, <see cref="JsonValue"/> the
  /// key's new value, and the adapter sets that key with <c>jsonb_set</c> instead of replacing the column.
  /// </para>
  /// </remarks>
  public sealed record CollectiveSetterAssignment(
    string PathName, string JsonValue, bool IsNull, object? Value,
    CollectiveComputedComparison? Comparison = null, string? ElementKey = null, string? JsonbKey = null);

  /// <summary>
  /// A computed setter of the shape <c>j =&gt; j.SomeProp == value</c> (or <c>!=</c>): the new value is a
  /// jsonb-to-jsonb comparison of the row's <see cref="ComparedProperty"/> against the assignment's
  /// (constant) <c>JsonValue</c>, wrapped by the adapter as
  /// <c>to_jsonb((data-&gt;'ComparedProperty')::jsonb &lt;op&gt; @value::jsonb)</c>. Null for constant setters.
  /// <see cref="ComparesStrongIds"/> says the compared property is a strongly-typed id, which a document stores as the
  /// object <c>{"Value": ...}</c> or as its UUID string (#2518), so the adapter compares the UUID each side holds.
  /// </summary>
  public sealed record CollectiveComputedComparison(string ComparedProperty, string SqlOperator, bool ComparesStrongIds = false);

  /// <summary>
  /// Walk the spec setters and return each top-level assignment as (property name, JSON-serialized value,
  /// is-null), per the class-level constraint matrix (constant values, scalar top-level selectors).
  /// </summary>
  public static IReadOnlyList<CollectiveSetterAssignment> CollectAssignments<TModel>(
      Expression<Action<ICollectiveSetters<TModel>>> source)
      where TModel : class {
    ArgumentNullException.ThrowIfNull(source);

    var visitor = new PropertyCollector(typeof(TModel));
    visitor.Visit(source.Body);

    if (visitor.Assignments.Count == 0) {
      throw new InvalidOperationException(
        $"Spec for {TypeNameFormatter.ForLog(typeof(TModel))} produced zero SetProperty calls. " +
        "An ICollectiveSpec must mutate at least one property.");
    }

    var result = new List<CollectiveSetterAssignment>(visitor.Assignments.Count);
    foreach (var a in visitor.Assignments) {
      // For a computed comparison the serialized value is the RHS constant; the adapter wraps it in the
      // to_jsonb(...) comparison. For a constant setter it is the value itself. Serialize against the RHS's own
      // runtime type (comparison) or the target property type (constant).
      var valueType = a.Value?.GetType() ?? a.JsonbKey?.PropertyType ?? (a.Comparison is null ? a.Property.PropertyType : typeof(object));
      var json = JsonSerializer.Serialize(a.Value, valueType, _persistenceJsonOptions);
      result.Add(new CollectiveSetterAssignment(
        a.Property.Name, json, a.Value is null && a.Comparison is null, a.Value, a.Comparison, a.ElementKey, a.JsonbKey?.Name));
    }
    return result;
  }

  /// <summary>
  /// Turn collective apply-hook <see cref="SetPropertyOp"/>s (property name + already-evaluated value) into the
  /// same <see cref="CollectiveSetterAssignment"/> shape the spec setters produce, serialized with the identical
  /// persistence profile so a hook-set field is byte-for-byte consistent with a spec-set one. Constant setters
  /// only — hooks never carry computed comparisons.
  /// </summary>
  public static IReadOnlyList<CollectiveSetterAssignment> FromHookSetters(IEnumerable<SetPropertyOp> setters) {
    ArgumentNullException.ThrowIfNull(setters);
    var result = new List<CollectiveSetterAssignment>();
    foreach (var setter in setters) {
      var valueType = setter.Value?.GetType() ?? setter.PropertyType;
      var json = JsonSerializer.Serialize(setter.Value, valueType, _persistenceJsonOptions);
      result.Add(new CollectiveSetterAssignment(setter.PropertyName, json, setter.Value is null, setter.Value));
    }
    return result;
  }

  private sealed record PropertyAssignment(
    PropertyInfo Property, object? Value, CollectiveComputedComparison? Comparison, string? ElementKey = null, PropertyInfo? JsonbKey = null);

  /// <summary>
  /// Walks the spec body and accumulates one
  /// <see cref="PropertyAssignment"/> per <c>SetProperty</c> call.
  /// Refuses computed expressions and nested paths — those use the
  /// raw-SQL escape hatch.
  /// </summary>
  private sealed class PropertyCollector(Type modelType) : ExpressionVisitor {
    public List<PropertyAssignment> Assignments { get; } = [];

    protected override Expression VisitMethodCall(MethodCallExpression node) {
      if (_isSetter(node, "UpsertElement", 3)) {
        if (node.Object is not null) {
          Visit(node.Object);
        }
        var collection = _extractScalarProperty(_unwrapLambda(node.Arguments[0]));
        if (CollectivePhysicalColumns.Resolve(modelType, collection.Name) is { } column) {
          CollectivePhysicalColumns.EnsureKeyedArrayColumn(modelType, column);
        }
        var key = _elementMemberName(_unwrapLambda(node.Arguments[1]));
        var element = _evaluateValue(node.Arguments[2])
          ?? throw new ArgumentException($"UpsertElement on {collection.Name} needs an element; null cannot be keyed.");
        Assignments.Add(new PropertyAssignment(collection, element, Comparison: null, ElementKey: key));
        return node;
      }
      if (node.Method.Name != "SetProperty" ||
          node.Method.DeclaringType is not { IsGenericType: true } declaring ||
          declaring.GetGenericTypeDefinition() != typeof(ICollectiveSetters<>) ||
          node.Arguments.Count != 2) {
        return base.VisitMethodCall(node);
      }

      // Visit the receiver first so chained calls are collected in source order.
      if (node.Object is not null) {
        Visit(node.Object);
      }

      var selector = _unwrapLambda(node.Arguments[0]);
      var valueExpr = node.Arguments[1];
      // One key inside a jsonb physical column: a constant value only, as the replay applies it.
      if (CollectivePhysicalColumns.TryJsonbKey(modelType, selector) is { } nested) {
        if (_isLambda(valueExpr)) {
          throw new NotSupportedException(
            $"A collective sets {TypeNameFormatter.ForLog(modelType)}.{nested.Root.Name}.{nested.Key.Name} only to a value, not a computed expression.");
        }
        Assignments.Add(new PropertyAssignment(nested.Root, _evaluateValue(valueExpr), Comparison: null, JsonbKey: nested.Key));
        return node;
      }
      var property = _extractScalarProperty(selector);

      // Computed setter: currently a property-vs-constant comparison (j => j.SomeProp == value). The RHS
      // constant becomes the assignment value; the comparison metadata tells the adapter to emit the
      // to_jsonb((data->'X')::jsonb <op> @value::jsonb) shape. Arithmetic / string ops remain RawSql-only.
      if (_isLambda(valueExpr)) {
        var (comparison, rhs) = _parseComputedComparison(valueExpr, property.Name);
        Assignments.Add(new PropertyAssignment(property, rhs, comparison));
        return node;
      }

      Assignments.Add(new PropertyAssignment(property, _evaluateValue(valueExpr), Comparison: null));
      return node;
    }

    private static bool _isSetter(MethodCallExpression node, string name, int arguments) =>
      node.Method.Name == name &&
      node.Method.DeclaringType is { IsGenericType: true } declaring &&
      declaring.GetGenericTypeDefinition() == typeof(ICollectiveSetters<>) &&
      node.Arguments.Count == arguments;

    // The element's key: a direct member of the element (c => c.FieldId), named as the writer stores it.
    private static string _elementMemberName(LambdaExpression key) =>
      _stripConvert(key.Body) is MemberExpression { Expression: ParameterExpression, Member: PropertyInfo prop }
        ? prop.Name
        : throw new NotSupportedException(
          "UpsertElement's key must be a direct property of the element (c => c.Key); nested or computed keys are not supported.");

    private (CollectiveComputedComparison Comparison, object? Rhs) _parseComputedComparison(Expression valueExpr, string targetProperty) {
      var lambda = _unwrapLambda(valueExpr);
      if (lambda.Body is BinaryExpression { NodeType: ExpressionType.Equal or ExpressionType.NotEqual } bin
          && _tryComparedProperty(bin.Left) is { } comparedProperty) {
        var op = bin.NodeType == ExpressionType.Equal ? "=" : "<>";
        var comparesStrongIds = typeof(IWhizbangId).IsAssignableFrom(
          Nullable.GetUnderlyingType(comparedProperty.PropertyType) ?? comparedProperty.PropertyType);
        return (new CollectiveComputedComparison(comparedProperty.Name, op, comparesStrongIds), _evaluateValue(_stripConvert(bin.Right)));
      }
      throw new NotSupportedException(
        "CollectiveSettersRewriter supports computed SetProperty only as a property-vs-constant comparison " +
        $"(j => j.{targetProperty}, j => j.SomeProp == value). Arithmetic, string, and other computed shapes require [CollectiveApplyFor(SpecKind = CollectiveSpecKind.RawSql)].");
    }

    private PropertyInfo? _tryComparedProperty(Expression e) =>
      _stripConvert(e) is MemberExpression { Expression: ParameterExpression, Member: PropertyInfo prop }
          && modelType.IsAssignableTo(prop.DeclaringType)
        ? prop
        : null;

    private static Expression _stripConvert(Expression e) {
      while (e is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
        e = convert.Operand;
      }
      return e;
    }

    // Only the quoted form arrives: SetProperty's parameter is Expression<Func<...>>, so both C# lambda
    // syntax and Expression.Call quote the selector. Anything else is not a selector at all.
    private static LambdaExpression _unwrapLambda(Expression e) =>
      e is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression inner }
        ? inner
        : throw new InvalidOperationException(
          $"Expected a lambda expression for the SetProperty selector; got {e.NodeType} of type {e.Type}.");

    private static bool _isLambda(Expression e) =>
      e is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression } ||
      e is LambdaExpression;

    private PropertyInfo _extractScalarProperty(LambdaExpression selector) {
      var body = selector.Body;
      while (body is UnaryExpression { NodeType: ExpressionType.Convert } convert) {
        body = convert.Operand;
      }
      if (body is MemberExpression { Expression: ParameterExpression, Member: PropertyInfo prop }
          && modelType.IsAssignableTo(prop.DeclaringType)) {
        return prop;
      }
      throw new NotSupportedException(
        "CollectiveSettersRewriter only supports scalar top-level property selectors " +
        "(j => j.PropertyName). Nested paths (j => j.Nested.X), indexed access, or computed " +
        "selectors require [CollectiveApplyFor(SpecKind = CollectiveSpecKind.RawSql)].");
    }

    private static object? _evaluateValue(Expression valueExpr) {
      switch (valueExpr) {
        case ConstantExpression c:
          return c.Value;
        case MemberExpression or UnaryExpression { NodeType: ExpressionType.Convert }:
          // Captured local / field — compile the sub-expression and run it.
          var lambda = Expression.Lambda(valueExpr).Compile();
          return lambda.DynamicInvoke();
        default:
          throw new NotSupportedException(
            $"CollectiveSettersRewriter cannot resolve a value of expression-node kind {valueExpr.NodeType} " +
            "(value sources supported: constant literal, captured local, captured field). " +
            "Use [CollectiveApplyFor(SpecKind = CollectiveSpecKind.RawSql)] for richer value sources.");
      }
    }
  }
}
