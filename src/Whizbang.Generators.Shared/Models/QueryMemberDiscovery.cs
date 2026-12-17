// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The members of a request-exposed perspective model as a query translates them, rendered as the C# that registers them
/// in <c>PerspectiveQueryMemberRegistry</c> (#3166): each member's stored key (its <c>[JsonPropertyName]</c>, else its
/// name), its shape (a single value, a composite, a list, a dictionary), what it holds, the subtypes an abstract member is
/// stored as with their discriminator, and whether an enumeration is stored by name.
/// </summary>
/// <remarks>
/// The members are the ones the serializer writes: every public readable instance property, its base types' included,
/// that is not <c>[JsonIgnore]</c>d unconditionally. A type met again inside itself is described without members, so a
/// recursive model ends; a query cannot reach further into it than the document holds anyway.
/// </remarks>
/// <docs>apis/graphql/filtering</docs>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveQueryMemberGeneratorTests.cs</tests>
public static class QueryMemberDiscovery {
  private const string MEMBER = "global::Whizbang.Core.Perspectives.PerspectiveQueryMember";
  private const string SUBTYPE = "global::Whizbang.Core.Perspectives.PerspectiveQueryMemberSubtype";
  private const string SHAPE = "global::Whizbang.Core.Perspectives.PerspectiveQueryMemberShape.";
  private const string JSON_PROPERTY_NAME = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
  private const string JSON_IGNORE = "System.Text.Json.Serialization.JsonIgnoreAttribute";
  private const string JSON_CONVERTER = "System.Text.Json.Serialization.JsonConverterAttribute";
  private const string JSON_DERIVED_TYPE = "System.Text.Json.Serialization.JsonDerivedTypeAttribute";
  private const string STRONG_ID = "Whizbang.Core.IWhizbangId";
  private const string STRONG_ID_ATTRIBUTE = "Whizbang.Core.WhizbangIdAttribute";
  private const string DEFAULT_DISCRIMINATOR = "$type";

  private static readonly HashSet<string> _scalarTypes = new(System.StringComparer.Ordinal) {
    "System.Guid", "System.DateTime", "System.DateTimeOffset", "System.DateOnly", "System.TimeOnly", "System.TimeSpan",
    "System.Uri",
  };

  /// <summary>The members of <paramref name="model"/>, rendered as a C# array of <c>PerspectiveQueryMember</c>.</summary>
  /// <param name="model">The perspective model.</param>
  /// <returns>The array expression.</returns>
  public static string Render(INamedTypeSymbol model) =>
    _renderMembers(model, [TypeNameUtilities.FullyQualified(model)]);

  private static string _renderMembers(INamedTypeSymbol type, List<string> enclosing) {
    var rendered = _properties(type).Select(p => _renderMember(p.Name, _jsonKey(p), p.Type, _enumAsName(p), enclosing));
    return "new " + MEMBER + "[] { " + string.Join(", ", rendered) + " }";
  }

  // The properties the serializer writes, the type's own first and then each base type's, each name once.
  private static IEnumerable<IPropertySymbol> _properties(INamedTypeSymbol type) {
    var seen = new HashSet<string>(System.StringComparer.Ordinal);
    for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType) {
      foreach (var property in current.GetMembers().OfType<IPropertySymbol>()) {
        if (property.IsStatic || property.IsIndexer || property.GetMethod is null
            || property.DeclaredAccessibility != Accessibility.Public
            || property.GetAttributes().Any(_ignoresAlways)
            || !seen.Add(property.Name)) {
          continue;
        }
        yield return property;
      }
    }
  }

  // [JsonIgnore] with no condition, or Condition = Always (1 in JsonIgnoreCondition), leaves the member out of every
  // document; any other condition (Never 0, WhenWritingDefault 2, WhenWritingNull 3) still stores it when it has a value.
  private static bool _ignoresAlways(AttributeData attribute) =>
    TypeNameUtilities.IsNamed(attribute.AttributeClass, JSON_IGNORE)
    && attribute.NamedArguments.Where(n => n.Key == "Condition").Select(n => (int?)n.Value.Value).FirstOrDefault() is null or 1;

  private static string _jsonKey(IPropertySymbol property) =>
    property.GetAttributes()
      .Where(a => TypeNameUtilities.IsNamed(a.AttributeClass, JSON_PROPERTY_NAME))
      .Select(a => a.ConstructorArguments.FirstOrDefault().Value as string)
      .FirstOrDefault(name => name is not null) ?? property.Name;

  // An enumeration stored by name: a string enum converter on the member, or on the enumeration itself.
  private static bool _enumAsName(IPropertySymbol property) {
    var type = _underlying(property.Type);
    return type.TypeKind == TypeKind.Enum
      && (_hasStringEnumConverter(property.GetAttributes()) || _hasStringEnumConverter(type.GetAttributes()));
  }

  private static bool _hasStringEnumConverter(IEnumerable<AttributeData> attributes) =>
    attributes.Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, JSON_CONVERTER)
      && a.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol converter
      && TypeNameUtilities.SimpleName(converter).StartsWith("JsonStringEnumConverter", System.StringComparison.Ordinal));

  private static ITypeSymbol _underlying(ITypeSymbol type) =>
    type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
      ? nullable.TypeArguments[0]
      : type;

  private static string _renderMember(string name, string jsonKey, ITypeSymbol declared, bool enumAsName, List<string> enclosing) {
    var text = new StringBuilder();
    text.Append("new ").Append(MEMBER).Append('(')
      .Append(_literal(name)).Append(", ")
      .Append(_literal(jsonKey)).Append(", ")
      .Append("typeof(").Append(_typeName(declared)).Append("), ");

    var type = _underlying(declared);
    if (_isScalar(type)) {
      text.Append(SHAPE).Append("Scalar)");
      if (enumAsName) {
        text.Append(" { EnumAsName = true }");
      }
    } else if (_dictionaryValue(type) is { } value) {
      text.Append(SHAPE).Append("Dictionary) { Element = ").Append(_renderMember("", "", value, enumAsName: false, enclosing)).Append(" }");
    } else if (_listElement(type) is { } element) {
      text.Append(SHAPE).Append("List) { Element = ").Append(_renderMember("", "", element, enumAsName: false, enclosing)).Append(" }");
    } else {
      text.Append(SHAPE).Append("Composite)");
      _appendComposite(text, (INamedTypeSymbol)type, enclosing);
    }
    return text.ToString();
  }

  // A composite's members, and for an abstract member its discriminator and the subtypes it can be stored as. A type met
  // again inside itself is described without members.
  private static void _appendComposite(StringBuilder text, INamedTypeSymbol type, List<string> enclosing) {
    var name = TypeNameUtilities.FullyQualified(type);
    if (enclosing.Contains(name)) {
      return;
    }
    enclosing.Add(name);
    text.Append(" { Members = ").Append(_renderMembers(type, enclosing));

    // The form Whizbang's serializer stores (MessageJsonContextGenerator): the discriminator property is always "$type",
    // and its value each subtype's simple name, or its full name where two subtypes share a simple name; what
    // [JsonPolymorphic] and [JsonDerivedType] declare for either is not what reaches the document.
    var derived = type.GetAttributes()
      .Where(a => TypeNameUtilities.IsNamed(a.AttributeClass, JSON_DERIVED_TYPE)
        && a.ConstructorArguments.Length >= 1
        && a.ConstructorArguments[0].Value is INamedTypeSymbol)
      .Select(a => (INamedTypeSymbol)a.ConstructorArguments[0].Value!)
      // The serializer stores only the subtypes it can create: public and concrete.
      .Where(d => !d.IsAbstract && d.DeclaredAccessibility == Accessibility.Public)
      .ToList();
    if (derived.Count > 0) {
      var colliding = derived.GroupBy(TypeNameUtilities.SimpleName, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key)
        .ToImmutableHashSet(StringComparer.Ordinal);
      text.Append(", Discriminator = ").Append(_literal(DEFAULT_DISCRIMINATOR)).Append(", Subtypes = new ").Append(SUBTYPE).Append("[] { ");
      text.Append(string.Join(", ", derived.Select(subtype => {
        var value = colliding.Contains(TypeNameUtilities.SimpleName(subtype)) ? TypeNameUtilities.FullyQualified(subtype).Replace("global::", "") : TypeNameUtilities.SimpleName(subtype);
        return "new " + SUBTYPE + "(" + _literal(value) + ", typeof(" + TypeNameUtilities.FullyQualified(subtype) + "), "
          + _renderMembers(subtype, enclosing) + ")";
      })));
      text.Append(" }");
    }
    text.Append(" }");
    enclosing.RemoveAt(enclosing.Count - 1);
  }

  // The type as typeof names it: a dynamic member is an object to the serializer, and typeof cannot name dynamic.
  private static string _typeName(ITypeSymbol type) =>
    type.TypeKind == TypeKind.Dynamic
      ? "object"
      : TypeNameUtilities.FullyQualified(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));

  private static bool _isScalar(ITypeSymbol type) =>
    type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char
      or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
      or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
      or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_DateTime
      || type.TypeKind == TypeKind.Enum
      || (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
      || _scalarTypes.Any(name => TypeNameUtilities.IsNamed(type.OriginalDefinition, name))
      || type.AllInterfaces.Any(i => TypeNameUtilities.IsNamed(i, STRONG_ID))
      // A strong id as an application declares one: its IWhizbangId implementation is another generator's output, which
      // a generator does not see, so the attribute is what says so.
      || type.GetAttributes().Any(a => TypeNameUtilities.IsNamed(a.AttributeClass, STRONG_ID_ATTRIBUTE))
      || type is not INamedTypeSymbol and not IArrayTypeSymbol;

  private static ITypeSymbol? _dictionaryValue(ITypeSymbol type) =>
    _selfAndInterfaces(type)
      .Where(i => TypeNameUtilities.IsNamed(i.OriginalDefinition, "System.Collections.Generic.IDictionary<TKey, TValue>")
        || TypeNameUtilities.IsNamed(i.OriginalDefinition, "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>"))
      .Select(i => i.TypeArguments[1])
      .FirstOrDefault();

  private static ITypeSymbol? _listElement(ITypeSymbol type) =>
    type is IArrayTypeSymbol array
      ? array.ElementType
      : _selfAndInterfaces(type)
        .Where(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
        .Select(i => i.TypeArguments[0])
        .FirstOrDefault();

  private static IEnumerable<INamedTypeSymbol> _selfAndInterfaces(ITypeSymbol type) =>
    type is INamedTypeSymbol named ? new[] { named }.Concat(type.AllInterfaces) : type.AllInterfaces;

  private static string _literal(string value) =>
    "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
