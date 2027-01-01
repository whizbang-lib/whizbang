// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Models;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// The shapes the stream model analyzers (#2640) recognize, read the way the generators read them: a receptor's message
/// types, a perspective's models, and a model's stream key.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/StreamModelRequestAnalyzerTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/OwnStreamLensReadAnalyzerTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/PerspectiveSyncOnCommandReceptorAnalyzerTests.cs</tests>
internal static class StreamModelShapes {
  private const string RECEPTOR_PREFIX = "Whizbang.Core.IReceptor<";
  private const string SYNC_RECEPTOR_PREFIX = "Whizbang.Core.ISyncReceptor<";
  private const string PERSPECTIVE_BASE_PREFIX = "Whizbang.Core.Perspectives.IPerspectiveBase<";
  private const string GLOBAL_PERSPECTIVE_PREFIX = "Whizbang.Core.Perspectives.IGlobalPerspectiveFor<";
  private const string EVENT_INTERFACE = "Whizbang.Core.IEvent";
  private const string HAS_STREAM_ID_INTERFACE = "Whizbang.Core.IHasStreamId";
  private const string STREAM_ID_ATTRIBUTE = "Whizbang.Core.StreamIdAttribute";

  /// <summary>The message types <paramref name="type"/> receives as a receptor, sync or async; none for any other type.</summary>
  public static IEnumerable<ITypeSymbol> ReceivedMessages(INamedTypeSymbol type) =>
    type.AllInterfaces
      .Where(static i => _startsWith(i, RECEPTOR_PREFIX) || _startsWith(i, SYNC_RECEPTOR_PREFIX))
      .Select(static i => i.TypeArguments[0]);

  /// <summary>Whether <paramref name="message"/> is an event.</summary>
  public static bool IsEvent(ITypeSymbol message) =>
    TypeNameUtilities.IsNamed(message, EVENT_INTERFACE) || message.AllInterfaces.Any(static i => TypeNameUtilities.IsNamed(i, EVENT_INTERFACE));

  /// <summary>
  /// The models <paramref name="perspective"/> maintains, each with whether any interface it maintains it through is a
  /// global (multi-stream) one; none for a type that is no perspective.
  /// </summary>
  public static IEnumerable<(ITypeSymbol Model, bool Global)> MaintainedModels(INamedTypeSymbol perspective) =>
    perspective.AllInterfaces
      .Select(static i => (Interface: i, Global: _startsWith(i, GLOBAL_PERSPECTIVE_PREFIX) && i.TypeArguments.Length >= 3,
        Single: _startsWith(i, PERSPECTIVE_BASE_PREFIX) && i.TypeArguments.Length >= 2))
      .Where(static i => i.Global || i.Single)
      .GroupBy(static i => i.Interface.TypeArguments[0], SymbolEqualityComparer.Default)
      .Select(static g => ((ITypeSymbol)g.Key!, g.Any(static i => i.Global)));

  /// <summary>Whether <paramref name="model"/> has a [StreamId] property, its own or a base class's, without which no runner folds it.</summary>
  public static bool HasStreamId(ITypeSymbol model) => ModelStreamId.Find(model) is not null;

  /// <summary>Whether <paramref name="property"/> is its type's stream id: marked [StreamId], or IHasStreamId's StreamId.</summary>
  public static bool IsStreamId(IPropertySymbol property) =>
    _isMarkedStreamId(property)
    || (property.Name == "StreamId" && property.ContainingType.AllInterfaces.Any(static i => TypeNameUtilities.IsNamed(i, HAS_STREAM_ID_INTERFACE)));

  private static bool _isMarkedStreamId(IPropertySymbol property) =>
    property.GetAttributes().Any(static a => TypeNameUtilities.IsNamed(a.AttributeClass, STREAM_ID_ATTRIBUTE));

  private static bool _startsWith(INamedTypeSymbol type, string prefix) =>
    TypeNameUtilities.Display(type.OriginalDefinition).StartsWith(prefix, StringComparison.Ordinal);
}
