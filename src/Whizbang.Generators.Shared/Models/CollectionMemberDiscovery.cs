// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The collections in a perspective model's mapped document that Entity Framework fills in place, each with its path and
/// whether a setter it may call outside an object initializer exists.
/// </summary>
/// <remarks>
/// <para>
/// One answer for two callers. The Entity Framework configuration generator has Entity Framework use the property of each
/// collection that has such a setter, and the native AOT analyzer (WHIZ206) reports each one that has not. Asked twice
/// separately, the two could disagree about a member, and the disagreement would be silent: a collection left on its
/// backing field with no warning, or a warning about one the configuration already covers.
/// </para>
/// <para>
/// upstream-workaround: dotnet/efcore#40023. EF Core's query precompiler declares a by-value field accessor for a
/// <c>List&lt;T&gt;</c> reached through its backing field, and the first read throws <c>BadImageFormatException</c>.
/// Reached through its property, no accessor is declared.
/// </para>
/// <para>
/// A collection here is a generic collection that is not a dictionary. An array is filled as one value and never read
/// first, so it is not one; neither is a dictionary, which the Whizbang type mapping stores as one value, nor a string.
/// A model stored opaquely is one value too: Entity Framework never looks inside it, so it has no collection here.
/// A top-level field promoted to a jsonb column is left out of the document and read from its column, so it is not one
/// either.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Generators.Tests/PerspectivePropertyAccessGenerationTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveModelCollectionSetterAnalyzerTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/CollectionMemberDiscoveryTests.cs</tests>
public static class CollectionMemberDiscovery {
  private const string PHYSICAL_FIELD_ATTRIBUTE = "Whizbang.Core.Perspectives.PhysicalFieldAttribute";

  /// <summary>
  /// Every collection Entity Framework fills in place in the model's mapped document, in walk order, or none when the
  /// model is stored opaquely.
  /// </summary>
  /// <param name="modelType">The perspective's model type, or null when it is not a named type (nothing to walk).</param>
  /// <returns>Each collection's property, its member path (such as <c>Items.Notes</c>) and whether it has a setter
  /// that is not init-only, of any visibility.</returns>
  public static IReadOnlyList<(IPropertySymbol Property, string Path, bool HasSetter)> From(INamedTypeSymbol? modelType) {
    var found = new List<(IPropertySymbol Property, string Path, bool HasSetter)>();
    if (modelType is null || MappedPathDiscovery.MustStoreOpaquely(modelType)) {
      return found;
    }

    _walk(modelType, string.Empty, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default), found);
    return found;
  }

  /// <summary>Whether the property has a setter that is not init-only, of any visibility.</summary>
  /// <param name="property">The property.</param>
  /// <returns>True when Entity Framework can assign it outside an object initializer.</returns>
  public static bool HasSetter(IPropertySymbol property) => property.SetMethod is { IsInitOnly: false };

  private static void _walk(
      INamedTypeSymbol type, string path, HashSet<INamedTypeSymbol> onPath,
      List<(IPropertySymbol Property, string Path, bool HasSetter)> found) {
    // A type the path is already inside closes a cycle. The opaque rule judges recursion over declared members only, so
    // a cycle through an inherited member reaches here; the walk stops at it rather than going round for ever.
    if (!onPath.Add(type)) {
      return;
    }

    foreach (var property in _documentProperties(type, topLevel: path.Length == 0)) {
      var here = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
      if (property.Type is not INamedTypeSymbol named || named.SpecialType == SpecialType.System_String
          || DictionaryMemberDiscovery.IsDictionary(named)) {
        continue;
      }

      var element = _collectionElement(named);
      if (element is not null) {
        found.Add((property, here, HasSetter(property)));
      }

      var nested = element ?? named;
      if (_isComplex(nested)) {
        _walk(nested, here, onPath, found);
      }
    }

    onPath.Remove(type);
  }

  /// <summary>
  /// The properties the document maps, base types' included, each name once; at the top, less the fields promoted to a
  /// jsonb column.
  /// </summary>
  private static IEnumerable<IPropertySymbol> _documentProperties(INamedTypeSymbol type, bool topLevel) {
    var seen = new HashSet<string>();
    for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType) {
      foreach (var property in current.GetMembers().OfType<IPropertySymbol>()) {
        if (PolymorphicModelDiscovery.IsAnalyzableProperty(property) && seen.Add(property.Name)
            && !(topLevel && _isPromotedToJsonb(property))) {
          yield return property;
        }
      }
    }
  }

  /// <summary>Whether the property is a physical field stored in a jsonb column, which the document leaves out.</summary>
  private static bool _isPromotedToJsonb(IPropertySymbol property) {
    var attribute = property.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, PHYSICAL_FIELD_ATTRIBUTE));
    if (attribute is null) {
      return false;
    }

    var declared = attribute.NamedArguments.FirstOrDefault(static a => a.Key == "ColumnType").Value.Value as string;
    return PhysicalFieldScalar.IsJsonb(declared ?? PhysicalFieldScalar.DefaultColumnType(property.Type));
  }

  /// <summary>The element of a generic collection (System.Collections.Generic or Immutable), or null.</summary>
  private static INamedTypeSymbol? _collectionElement(INamedTypeSymbol type) {
    if (!type.IsGenericType || type.TypeArguments.Length != 1) {
      return null;
    }

    var definition = TypeNameUtilities.Display(type.ConstructedFrom);
    return definition.StartsWith("System.Collections.Generic.", System.StringComparison.Ordinal)
      || definition.StartsWith("System.Collections.Immutable.", System.StringComparison.Ordinal)
        ? type.TypeArguments[0] as INamedTypeSymbol
        : null;
  }

  /// <summary>Whether the document maps the type member by member: a class or struct outside the System namespaces.</summary>
  private static bool _isComplex(INamedTypeSymbol type) =>
    type.SpecialType == SpecialType.None
    && type.TypeKind is TypeKind.Class or TypeKind.Struct
    && !TypeNameUtilities.IsSystemNamespace(TypeNameUtilities.NamespaceOf(type));
}
