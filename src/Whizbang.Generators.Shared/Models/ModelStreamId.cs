// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// Decides which property is a perspective model's stream id, once, for everything built from it (#2746): the runner that
/// seeds it, the registry that lists the runner, the primary-key filter registration, the keyed runner, and the build
/// checks. A model may get it from a base class, as a saga run's row gets <c>BaseSagaModel.Id</c>.
/// </summary>
/// <docs>extending/attributes/streamid</docs>
/// <tests>tests/Whizbang.Generators.Tests/PerspectiveRunnerGeneratorTests.cs:PerspectiveRunnerGenerator_ModelInheritsStreamId_SeedsItAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/StreamIdRegistrationGenerationTests.cs:InheritedStreamId_IsRegisteredAsync</tests>
public static class ModelStreamId {
  private const string STREAM_ID_ATTRIBUTE = "Whizbang.Core.StreamIdAttribute";

  /// <summary>
  /// The model's stream id: the nearest <c>[StreamId]</c> property up its class chain, and at one level a
  /// <c>[StreamId(Override = true)]</c> ahead of a plain one; null when it has none.
  /// </summary>
  /// <param name="model">A perspective's model.</param>
  /// <returns>The property, or null.</returns>
  public static IPropertySymbol? Find(ITypeSymbol model) =>
    PropertiesOf(model)
      .Select(static p => (Property: p, Attribute: _streamIdOf(p)))
      .Where(static p => p.Attribute is not null)
      .GroupBy(static p => p.Property.ContainingType, SymbolEqualityComparer.Default)
      .Select(static level => level.OrderByDescending(static p => _isOverride(p.Attribute!)).First().Property)
      .FirstOrDefault();

  /// <summary>
  /// The model's own and inherited instance properties, the most derived class first. A property that hides an inherited
  /// one of its name, or overrides it, stands for both.
  /// </summary>
  /// <param name="model">A perspective's model.</param>
  /// <returns>The properties.</returns>
  public static IEnumerable<IPropertySymbol> PropertiesOf(ITypeSymbol model) {
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var type = model; type is not null; type = type.BaseType) {
      foreach (var property in type.GetMembers().OfType<IPropertySymbol>()) {
        if (!property.IsStatic && !property.IsIndexer && seen.Add(property.Name)) {
          yield return property;
        }
      }
    }
  }

  private static AttributeData? _streamIdOf(IPropertySymbol property) =>
    property.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsNamed(a.AttributeClass, STREAM_ID_ATTRIBUTE));

  private static bool _isOverride(AttributeData attribute) =>
    attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Override").Value.Value is true;
}
