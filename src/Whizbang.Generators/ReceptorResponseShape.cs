// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// The one definition of what a receptor's response cascades: the receptor interfaces that carry a response, and the
/// messages a response holds once it is unwrapped the way the runtime cascade unwraps it (tuple elements, nested tuples
/// too, array and collection elements, <c>Routed&lt;T&gt;</c> and nullable values). Every reader of a response uses
/// this one walk: the ephemeral laundering analyzer (WHIZ132) and the receptor registry's written set (#2900).
/// </summary>
/// <docs>extending/internals/receptor-registry-query#what-a-service-writes</docs>
/// <tests>tests/Whizbang.Generators.Tests/EphemeralLaunderingAnalyzerTests.cs:CascadedShapes_TupleArrayListAndRouted_ReportOnlyTheSourcedEventsAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorRegistryQueryGeneratorTests.cs:Generator_WrittenMessageTypes_UnwrapEveryCascadedShapeAsync</tests>
internal static class ReceptorResponseShape {
  private const string RECEPTOR = "Whizbang.Core.IReceptor<TMessage, TResponse>";
  private const string SYNC_RECEPTOR = "Whizbang.Core.ISyncReceptor<TMessage, TResponse>";
  private const string ROUTED = "Whizbang.Core.Dispatch.Routed<T>";

  /// <summary>
  /// True when <paramref name="iface"/> is a receptor interface with a response (<c>IReceptor&lt;TMessage, TResponse&gt;</c>
  /// or <c>ISyncReceptor&lt;TMessage, TResponse&gt;</c>), whose second type argument is the response. A void receptor
  /// returns nothing to cascade.
  /// </summary>
  internal static bool IsResponseReceptor(INamedTypeSymbol iface) =>
    TypeNameUtilities.IsNamed(iface.OriginalDefinition, RECEPTOR)
    || TypeNameUtilities.IsNamed(iface.OriginalDefinition, SYNC_RECEPTOR);

  /// <summary>
  /// The message types <paramref name="response"/> cascades: each type <paramref name="isMessage"/> accepts, found by
  /// unwrapping tuples, arrays, collections, <c>Routed&lt;T&gt;</c> and nullable values. A type <paramref name="isMessage"/>
  /// accepts is not unwrapped further; any other type that wraps nothing is not a message and is skipped.
  /// </summary>
  /// <param name="response">The receptor's response type.</param>
  /// <param name="isMessage">Whether a named type is a message this reader counts.</param>
  /// <returns>The messages, in the order the response declares them, with repeats.</returns>
  internal static List<INamedTypeSymbol> Messages(ITypeSymbol response, System.Func<INamedTypeSymbol, bool> isMessage) {
    var found = new List<INamedTypeSymbol>();
    _collect(response, isMessage, found);
    return found;
  }

  private static void _collect(ITypeSymbol type, System.Func<INamedTypeSymbol, bool> isMessage, List<INamedTypeSymbol> found) {
    switch (type) {
      case INamedTypeSymbol { IsTupleType: true } tuple:
        foreach (var element in tuple.TupleElements) {
          _collect(element.Type, isMessage, found);
        }
        break;
      case IArrayTypeSymbol array:
        _collect(array.ElementType, isMessage, found);
        break;
      case INamedTypeSymbol named when isMessage(named):
        found.Add(named);
        break;
      case INamedTypeSymbol wrapper:
        var inner = _wrappedType(wrapper);
        if (inner is not null) {
          _collect(inner, isMessage, found);
        }
        break;
    }
  }

  /// <summary>The value a <c>Nullable&lt;T&gt;</c> or <c>Routed&lt;T&gt;</c> holds, or an enumerable's element; else null.</summary>
  private static ITypeSymbol? _wrappedType(INamedTypeSymbol type) {
    var definition = type.OriginalDefinition;
    if (definition.SpecialType == SpecialType.System_Nullable_T || TypeNameUtilities.IsNamed(definition, ROUTED)) {
      return type.TypeArguments[0];
    }
    return _enumerableOf(type)?.TypeArguments[0];
  }

  private static INamedTypeSymbol? _enumerableOf(INamedTypeSymbol type) =>
    type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
      ? type
      : type.AllInterfaces.FirstOrDefault(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
}
