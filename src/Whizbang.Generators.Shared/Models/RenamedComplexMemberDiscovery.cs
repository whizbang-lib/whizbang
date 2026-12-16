// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// A member of a perspective model that is a nested object or a collection of objects and carries a
/// <c>[JsonPropertyName]</c> other than its own name (#3139).
/// </summary>
/// <param name="Property">The member, where the diagnostic is reported.</param>
/// <param name="Path">The member's C# path from the model, such as <c>Lines.Package</c>.</param>
/// <param name="JsonName">The name the attribute declares.</param>
public sealed record RenamedComplexMember(IPropertySymbol Property, string Path, string JsonName);

/// <summary>
/// Finds every member of a perspective model whose <c>[JsonPropertyName]</c> Entity Framework ignores: a nested object or
/// a collection of objects, at any depth (#3139).
/// </summary>
/// <remarks>
/// <para>
/// A document stored with <c>ComplexProperty().ToJson()</c> has two writers. Entity Framework reads a scalar's
/// <c>[JsonPropertyName]</c> (it has an attribute convention for properties) but not a complex property's (it has none),
/// so it stores, reads and queries such a member under its C# name, while the atomic upsert's serializer writes the
/// attribute's name. Each one is a value one writer stores where the other never looks.
/// </para>
/// <para>
/// Only what is certain at build time is reported: a scalar to Entity Framework is never reported, which includes a
/// primitive, a primitive collection, a dictionary (stored as a value), a strongly-typed id (a uuid scalar) and a type
/// with its own JSON converter (a value a consumer maps with a converter of its own). A fluent rename is invisible here;
/// the model check at startup covers it.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz813</docs>
/// <tests>tests/Whizbang.Generators.Tests/RenamedComplexMemberDiscoveryTests.cs</tests>
public static class RenamedComplexMemberDiscovery {
  private const string JSON_PROPERTY_NAME_ATTRIBUTE = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
  private const string JSON_CONVERTER_ATTRIBUTE = "System.Text.Json.Serialization.JsonConverterAttribute";
  private const string WHIZBANG_ID_ATTRIBUTE = "Whizbang.Core.WhizbangIdAttribute";

  /// <summary>Every renamed complex member of the model, in declaration order, each type walked once.</summary>
  /// <param name="modelType">The perspective's model type.</param>
  /// <returns>The members, with their paths.</returns>
  public static IReadOnlyList<RenamedComplexMember> From(INamedTypeSymbol? modelType) {
    var found = new List<RenamedComplexMember>();
    if (modelType is not null) {
      _walk(modelType, string.Empty, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default), found);
    }
    return found;
  }

  private static void _walk(INamedTypeSymbol type, string path, HashSet<INamedTypeSymbol> visited, List<RenamedComplexMember> found) {
    if (!visited.Add(type)) {
      return;
    }

    foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(PolymorphicModelDiscovery.IsAnalyzableProperty)) {
      var target = _complexTargetOf(property);
      if (target is null) {
        continue;
      }
      var here = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
      if (_declaredName(property) is { } name && name != property.Name) {
        found.Add(new RenamedComplexMember(property, here, name));
      }
      _walk(target, here, visited, found);
    }
  }

  /// <summary>The object type a member holds, itself or as a collection's element, when Entity Framework maps it as complex.</summary>
  private static INamedTypeSymbol? _complexTargetOf(IPropertySymbol property) {
    if (property.Type is not INamedTypeSymbol declared || _isDictionary(declared)) {
      return null;
    }
    var (target, _) = MappedPathDiscovery.StoredTargetOf(property);
    return target is { TypeKind: TypeKind.Class or TypeKind.Struct } && !_isScalarToEntityFramework(target) ? target : null;
  }

  private static bool _isDictionary(INamedTypeSymbol type) =>
    type.IsGenericType && TypeNameUtilities.SimpleName(type.ConstructedFrom).Contains("Dictionary");

  private static bool _isScalarToEntityFramework(INamedTypeSymbol type) =>
    type.GetAttributes().Any(static a =>
      TypeNameUtilities.IsNamed(a.AttributeClass, WHIZBANG_ID_ATTRIBUTE) || TypeNameUtilities.IsNamed(a.AttributeClass, JSON_CONVERTER_ATTRIBUTE));

  private static string? _declaredName(IPropertySymbol property) =>
    property.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, JSON_PROPERTY_NAME_ATTRIBUTE))
      ?.ConstructorArguments.FirstOrDefault().Value as string;
}
