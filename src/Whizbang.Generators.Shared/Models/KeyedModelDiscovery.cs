// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>One row-key part of a keyed perspective's model (#3013).</summary>
/// <param name="PropertyName">The model property.</param>
/// <param name="ColumnName">Its column: the snake_case of the property.</param>
/// <param name="TypeName">The property's type, fully qualified.</param>
/// <param name="Order">Its <c>[RowKey(Order)]</c>.</param>
/// <param name="IsSettable">Whether the property has a setter a statement can assign after the instance exists.</param>
/// <param name="EnumScalarType">For an enumeration, the scalar its column holds (<see cref="PhysicalFieldScalar.EnumColumnScalar"/>); else null.</param>
/// <param name="IdScalarType">For a strongly typed id, the type of its <c>Value</c>, which its column holds; else null.</param>
public sealed record RowKeyPartInfo(
    string PropertyName, string ColumnName, string TypeName, int Order, bool IsSettable,
    string? EnumScalarType = null, string? IdScalarType = null) {
  /// <summary>The scalar the part's column holds: the enumeration's or the id's scalar, else the part's own type.</summary>
  public string ColumnScalarType => EnumScalarType is { } e ? "global::" + e : IdScalarType ?? TypeName;
}

/// <summary>
/// A keyed perspective model's identity (#3013): its <c>[StreamId]</c> property and its <c>[RowKey]</c> parts in order,
/// with the first reason the generator cannot build from it, if any.
/// </summary>
/// <param name="StreamIdPropertyName">The <c>[StreamId]</c> property, or null when the model has none.</param>
/// <param name="StreamIdTypeName">The <c>[StreamId]</c> property's type, fully qualified, or null.</param>
/// <param name="StreamIdIsSettable">Whether the <c>[StreamId]</c> property has an ordinary setter.</param>
/// <param name="Parts">The row-key parts, by order.</param>
/// <param name="IsRecord">Whether the model is a record, which a <c>with</c> expression can copy.</param>
/// <param name="Problem">Why no runner can be generated for the model, or null.</param>
public sealed record KeyedModelInfo(
    string? StreamIdPropertyName,
    string? StreamIdTypeName,
    bool StreamIdIsSettable,
    EquatableArray<RowKeyPartInfo> Parts,
    bool IsRecord,
    string? Problem);

/// <summary>
/// Reads a keyed perspective model's stream id and row-key parts, for every generator that builds from them: the keyed
/// runner, the table's composite primary key and the Entity Framework key (#3013).
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#build-checks</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveRunnerGeneratorTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveSchemaGenerationTests.cs</tests>
public static class KeyedModelDiscovery {
  private const string ROW_KEY_ATTRIBUTE = "Whizbang.Core.Perspectives.RowKeyAttribute";
  private const string STREAM_ID_ATTRIBUTE = "Whizbang.Core.StreamIdAttribute";
  private const string KEYED_PERSPECTIVE = "Whizbang.Core.Perspectives.IKeyedPerspective<TModel>";
  private const string PHYSICAL_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.PhysicalFieldAttribute";
  private const string VECTOR_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.VectorFieldAttribute";

  /// <summary>The models <paramref name="perspective"/> keys: the type argument of each <c>IKeyedPerspective&lt;TModel&gt;</c> it implements.</summary>
  /// <param name="perspective">A class.</param>
  /// <returns>The keyed models; empty for a class that is not a keyed perspective.</returns>
  public static IReadOnlyList<ITypeSymbol> KeyedModelsOf(INamedTypeSymbol perspective) =>
    [.. perspective.AllInterfaces
      .Where(static i => TypeNameUtilities.IsNamed(i.OriginalDefinition, KEYED_PERSPECTIVE))
      .Select(static i => i.TypeArguments[0])
      .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default)];

  /// <summary>Whether <paramref name="model"/> declares a <c>[RowKey]</c> property, which keys its table by the parts.</summary>
  /// <param name="model">A perspective model.</param>
  /// <returns>True for a keyed model.</returns>
  public static bool HasRowKeys(ITypeSymbol? model) =>
    model is not null && _properties(model).Any(static p => _rowKeyOf(p) is not null);

  /// <summary>The model's stream id and row-key parts, and the first reason a runner cannot be built from them.</summary>
  /// <param name="model">A keyed perspective's model.</param>
  /// <returns>What the model declares.</returns>
  public static KeyedModelInfo From(ITypeSymbol model) {
    var properties = _properties(model).ToList();
    var streamId = properties.FirstOrDefault(static p =>
      p.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, STREAM_ID_ATTRIBUTE)));
    var keyed = properties.Select(static p => (Property: p, RowKey: _rowKeyOf(p))).Where(static k => k.RowKey is not null).ToList();
    var parts = keyed
      .Select(static k => new RowKeyPartInfo(
        k.Property.Name,
        PostgresIdentifiers.ColumnName(null, k.Property.Name),
        TypeNameUtilities.FullyQualified(k.Property.Type),
        k.RowKey!.NamedArguments.FirstOrDefault(static a => a.Key == "Order").Value.Value as int? ?? 0,
        _isSettable(k.Property),
        PhysicalFieldScalar.EnumColumnScalar(k.Property.Type),
        StrongIdScalar(k.Property.Type)))
      .OrderBy(static p => p.Order)
      .ToList();
    var promoted = properties.Any(static p => p.GetAttributes().Any(static a =>
      TypeNameUtilities.IsNamed(a.AttributeClass, PHYSICAL_FIELD_ATTRIBUTE) || TypeNameUtilities.IsNamed(a.AttributeClass, VECTOR_FIELD_ATTRIBUTE)));

    return new KeyedModelInfo(
      streamId?.Name,
      streamId is null ? null : TypeNameUtilities.FullyQualified(streamId.Type),
      streamId is not null && _isSettable(streamId),
      [.. parts],
      model.IsRecord,
      _problemOf(model, streamId, parts, keyed.Select(static k => k.Property), promoted));
  }

  // The first reason no runner can be built from the model, in the order an author would fix them.
  private static string? _problemOf(
      ITypeSymbol model, IPropertySymbol? streamId, List<RowKeyPartInfo> parts, IEnumerable<IPropertySymbol> keyProperties, bool promoted) {
    if (streamId is null) {
      return "the model has no [StreamId] property";
    }
    if (!TypeNameUtilities.IsNamed(streamId.Type, "System.Guid")) {
      return $"the [StreamId] property {streamId.Name} is a {TypeNameUtilities.MinimallyQualified(streamId.Type)}; a keyed model's stream id is a Guid";
    }
    if (parts.Count == 0) {
      return "the model has no [RowKey] property";
    }
    if (!_ordersRunFromOne(parts)) {
      return "the [RowKey] orders must run 1, 2, 3 ... with no gap or repeat";
    }
    if (keyProperties.FirstOrDefault(static p => !_isSupportedKeyType(p.Type)) is { } unsupported) {
      return $"the row-key part {unsupported.Name} is a {TypeNameUtilities.MinimallyQualified(unsupported.Type)}; a part is a Guid, string, int, long, an enumeration or a strongly typed id over one of them (a public Value and a static From), not nullable";
    }
    if (promoted) {
      return "the model declares a [PhysicalField] or [VectorField]; promoted fields on a keyed model are not supported yet";
    }
    if (!_hasParameterlessConstructor(model)) {
      return "the model has no accessible parameterless constructor, which a new row is created with";
    }
    return _unsettableProblem(model, streamId, parts);
  }

  /// <summary>The physical field a row-key part is: a NOT NULL column, kept in the document too, never indexed on its own.</summary>
  /// <param name="part">The part.</param>
  /// <returns>The field the schema, the Entity Framework model and the query rewriting describe it with.</returns>
  public static PhysicalFieldInfo ToPhysicalField(RowKeyPartInfo part) => new(
    PropertyName: part.PropertyName,
    ColumnName: part.ColumnName,
    TypeName: part.TypeName,
    IsIndexed: false,
    IsUnique: false,
    MaxLength: null,
    IsVector: false,
    VectorDimensions: null,
    VectorDistanceMetric: null,
    VectorIndexType: null,
    VectorIndexLists: null,
    EnumScalarType: part.EnumScalarType,
    IsRowKey: true,
    IdScalarType: part.IdScalarType);

  // A record copies with `with`; a class has its key fields assigned, which an init-only or get-only property refuses.
  private static string? _unsettableProblem(ITypeSymbol model, IPropertySymbol streamId, List<RowKeyPartInfo> parts) =>
    model.IsRecord || (_isSettable(streamId) && parts.All(static p => p.IsSettable))
      ? null
      : "the key properties cannot be set after Apply; make the model a record, or give its [StreamId] and [RowKey] properties a setter";

  private static bool _hasParameterlessConstructor(ITypeSymbol model) =>
    model is INamedTypeSymbol named && named.InstanceConstructors.Any(static c =>
      c.Parameters.Length == 0 && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);

  private static bool _ordersRunFromOne(List<RowKeyPartInfo> parts) {
    for (var i = 0; i < parts.Count; i++) {
      if (parts[i].Order != i + 1) {
        return false;
      }
    }
    return true;
  }

  private static bool _isSupportedKeyType(ITypeSymbol type) =>
    _isScalarKeyType(type) || type.TypeKind == TypeKind.Enum || StrongIdScalar(type) is not null;

  private const string WHIZBANG_ID_ATTRIBUTE = "Whizbang.Core.WhizbangIdAttribute";

  private static bool _isScalarKeyType(ITypeSymbol type) =>
    type.SpecialType is SpecialType.System_String or SpecialType.System_Int32 or SpecialType.System_Int64
    || TypeNameUtilities.IsNamed(type, "System.Guid");

  /// <summary>
  /// The scalar a strongly typed id wraps, fully qualified, or null when <paramref name="type"/> is not one: a
  /// <c>[WhizbangId]</c> (a Guid, whose <c>Value</c> and <c>From</c> another generator writes, so they are not visible
  /// here), or a type with a public instance <c>Value</c> of a Guid, string, int or long and a public static <c>From</c>
  /// taking that scalar and returning the type, which is the shape of the common id libraries.
  /// </summary>
  /// <param name="type">A row-key part's type.</param>
  /// <returns>The wrapped scalar, or null.</returns>
  public static string? StrongIdScalar(ITypeSymbol type) {
    if (type is not INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Class } named || type.SpecialType != SpecialType.None) {
      return null;
    }
    if (named.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, WHIZBANG_ID_ATTRIBUTE))) {
      return "global::System.Guid";
    }
    if (named.GetMembers("Value").OfType<IPropertySymbol>().FirstOrDefault(static p =>
          !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public) is not { } value
        || !_isScalarKeyType(value.Type)) {
      return null;
    }
    var from = named.GetMembers("From").OfType<IMethodSymbol>().Any(m =>
      m.IsStatic && m.DeclaredAccessibility == Accessibility.Public && m.Parameters.Length == 1
      && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, value.Type)
      && SymbolEqualityComparer.Default.Equals(m.ReturnType, named));
    return from ? TypeNameUtilities.FullyQualified(value.Type) : null;
  }

  private static bool _isSettable(IPropertySymbol property) => property.SetMethod is { IsInitOnly: false };

  private static AttributeData? _rowKeyOf(IPropertySymbol property) =>
    property.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, ROW_KEY_ATTRIBUTE));

  // The model's own and inherited instance properties, a derived declaration first.
  private static IEnumerable<IPropertySymbol> _properties(ITypeSymbol model) {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var type = model; type is not null; type = type.BaseType) {
      foreach (var property in type.GetMembers().OfType<IPropertySymbol>()) {
        if (!property.IsStatic && !property.IsIndexer && seen.Add(property.Name)) {
          yield return property;
        }
      }
    }
  }
}
