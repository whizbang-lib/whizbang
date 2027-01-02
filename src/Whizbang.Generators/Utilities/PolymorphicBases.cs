// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Utilities;

/// <summary>
/// The types that stand in for a base type or an interface in JSON: the ones an abstract base declares with
/// <c>[JsonDerivedType]</c>, or the messages of this assembly that derive from a base or implement an interface.
/// </summary>
/// <docs>extending/source-generators/polymorphic-serialization</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal static class PolymorphicBases {
  private const string SERIALIZABLE_ATTRIBUTE = "global::Whizbang.WhizbangSerializableAttribute";

  // One walk of an assembly answers for every message in it.
  private static readonly ConditionalWeakTable<Compilation, List<INamedTypeSymbol>> _messages = new();

  /// <summary>The types that stand in for <paramref name="type"/>, or none when it is only ever itself.</summary>
  public static IReadOnlyList<INamedTypeSymbol> DerivedFrom(INamedTypeSymbol type, Compilation compilation) {
    if (IsDeclared(type)) {
      return type.IsAbstract ? DeclaredDerivedTypes(type) : [];
    }
    // The generated context leaves out an abstract class that doesn't declare its variants.
    if (type.IsAbstract && type.TypeKind != TypeKind.Interface) {
      return [];
    }
    return [.. _messages.GetValue(compilation, _messagesOf).Where(message => _standsInFor(message, type))];
  }

  private static bool _standsInFor(INamedTypeSymbol message, INamedTypeSymbol type) {
    if (type.TypeKind == TypeKind.Interface) {
      return message.AllInterfaces.Contains(type, SymbolEqualityComparer.Default);
    }
    for (var level = message.BaseType; level is not null; level = level.BaseType) {
      if (SymbolEqualityComparer.Default.Equals(level, type)) {
        return true;
      }
    }
    return false;
  }

  /// <summary>Every public message the assembly declares that can be created, nested ones too.</summary>
  private static List<INamedTypeSymbol> _messagesOf(Compilation compilation) {
    var found = new List<INamedTypeSymbol>();
    var waiting = new Stack<INamespaceOrTypeSymbol>();
    waiting.Push(compilation.Assembly.GlobalNamespace);
    while (waiting.Count > 0) {
      foreach (var member in waiting.Pop().GetMembers().OfType<INamespaceOrTypeSymbol>()) {
        waiting.Push(member);
        if (member is INamedTypeSymbol { IsAbstract: false, DeclaredAccessibility: Accessibility.Public } type && _isMessage(type)) {
          found.Add(type);
        }
      }
    }
    return found;
  }

  private static bool _isMessage(INamedTypeSymbol type) =>
    TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_MESSAGE)
    || type.GetAttributes().Any(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, SERIALIZABLE_ATTRIBUTE));

  /// <summary>
  /// Checks if a type has the [JsonPolymorphic] attribute.
  /// Types with this attribute indicate they have derived types that should be discovered.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonPolymorphicAbstractType_DiscoversDerivedTypesAsync</tests>
  public static bool IsDeclared(INamedTypeSymbol typeSymbol) {
    return typeSymbol.GetAttributes().Any(a =>
        TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, "global::System.Text.Json.Serialization.JsonPolymorphicAttribute"));
  }

  /// <summary>
  /// Discovers derived types from [JsonDerivedType] attributes on a polymorphic base type.
  /// Returns public, non-abstract derived types that can be instantiated.
  /// </summary>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonDerivedTypeAttributes_DiscoversDerivedTypesAsync</tests>
  /// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonDerivedTypeInDifferentNamespace_DiscoversAsync</tests>
  public static List<INamedTypeSymbol> DeclaredDerivedTypes(
      INamedTypeSymbol polymorphicBaseType) {

    var discoveredTypes = new List<INamedTypeSymbol>();

    foreach (var attr in polymorphicBaseType.GetAttributes()) {
      // Check for [JsonDerivedType(typeof(DerivedType), ...)]
      if (attr.AttributeClass is not { } attributeClass || TypeNameUtilities.FullyQualified(attributeClass) !=
          "global::System.Text.Json.Serialization.JsonDerivedTypeAttribute") {
        continue;
      }

      // First constructor argument is the derived type
      if (attr.ConstructorArguments.Length == 0) {
        continue;
      }

      var typeArg = attr.ConstructorArguments[0];
      if (typeArg.Value is not INamedTypeSymbol derivedType) {
        continue;
      }

      // Skip abstract types (they need their own discovery)
      if (derivedType.IsAbstract) {
        continue;
      }

      // Skip non-public types
      if (derivedType.DeclaredAccessibility != Accessibility.Public) {
        continue;
      }

      discoveredTypes.Add(derivedType);
    }

    return discoveredTypes;
  }
}
