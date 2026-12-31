// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Whizbang.Generators.Utilities;

/// <summary>
/// The value of <c>$type</c> each type derived from a polymorphic base is written with. The generated JSON context writes
/// by this rule and the message contract shape records by it, so a contract lock holds what stored payloads really say.
/// </summary>
/// <docs>extending/source-generators/polymorphic-serialization</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal static class PolymorphicDiscriminators {
  private const string GLOBAL = "global::";

  /// <summary>
  /// Assigns each derived type its <c>$type</c> discriminator for one polymorphic base.
  ///
  /// <para>The simple name is the discriminator — it is the wire format already in stored payloads,
  /// so it must not change for a base whose derived types have distinct simple names. But simple
  /// names are NOT unique in general: two types with the same name in different namespaces (or two
  /// sagas, whose generated event classes are named identically by construction) collide, and STJ
  /// rejects a duplicate discriminator by throwing when it configures the base — taking down the
  /// whole base typeinfo, not just the colliding pair. Where that happens, the colliding types
  /// (and only those) fall back to their fully qualified name, which is unique by definition.</para>
  ///
  /// <para>This changes no discriminator that works today: a base whose simple names are already
  /// distinct emits byte-identical output, and a base with a collision could not be configured at
  /// all, so it had no working wire format to preserve.</para>
  /// </summary>
  /// <returns>Map of fully qualified derived type name to the discriminator to emit.</returns>
  /// <docs>extending/source-generators/polymorphic-serialization</docs>
  public static Dictionary<string, string> Assign(IReadOnlyCollection<string> derivedTypes) {
    var collidingSimpleNames = derivedTypes
        .GroupBy(SimpleName, StringComparer.Ordinal)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToImmutableHashSet(StringComparer.Ordinal);

    var assigned = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var derivedType in derivedTypes) {
      var simpleName = SimpleName(derivedType);
      assigned[derivedType] = collidingSimpleNames.Contains(simpleName)
          ? derivedType.Replace(GLOBAL, "")
          : simpleName;
    }

    return assigned;
  }

  /// <summary>
  /// Extracts simple type name from fully qualified name.
  /// E.g., "global::MyApp.Events.BaseEvent" → "BaseEvent"
  /// </summary>
  public static string SimpleName(string fullyQualifiedName) {
    var name = fullyQualifiedName.Replace(GLOBAL, "");
    var lastDot = name.LastIndexOf('.');
    return lastDot >= 0 ? name[(lastDot + 1)..] : name;
  }
}
