// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators;

/// <summary>
/// Aggregated view of a polymorphic base type and all its derived types.
/// Created by grouping InheritanceInfo records during code generation.
/// </summary>
/// <remarks>
/// <para>
/// This record is computed transiently during code generation, not cached long-term.
/// The primary cached type is <see cref="InheritanceInfo"/>.
/// </para>
/// <para>
/// Uses <see cref="ImmutableArray{T}"/> for DerivedTypes to ensure proper value equality.
/// </para>
/// </remarks>
/// <param name="BaseTypeName">Fully qualified base type name with global:: prefix</param>
/// <param name="BaseSimpleName">Simple type name without namespace, used for method naming</param>
/// <param name="DerivedTypes">All concrete derived types that inherit from or implement this base</param>
/// <docs>extending/source-generators/polymorphic-serialization</docs>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonPolymorphicAbstractType_DiscoversDerivedTypesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithJsonDerivedTypeAttributes_DiscoversDerivedTypesAsync</tests>
/// <tests>tests/Whizbang.Generators.Tests/MessageJsonContextGeneratorTests.cs:Generator_WithUserBaseClass_AutoDiscoversPolymorphicTypesAsync</tests>
internal sealed record PolymorphicTypeInfo(
    string BaseTypeName,
    string BaseSimpleName,
    EquatableArray<string> DerivedTypes
) {
  /// <summary>
  /// Unique identifier derived from fully qualified name, suitable for C# identifiers.
  /// Strips "global::" prefix and replaces every character an identifier cannot hold ("." and, for a
  /// constructed generic base, "&lt;", "&gt;", "," and " ") with "_".
  /// E.g., "global::MyApp.Events.BaseEvent" becomes "MyApp_Events_BaseEvent", and
  /// "global::MyApp.Events.EventBase&lt;int&gt;" becomes "MyApp_Events_EventBase_int_" (#2072).
  /// Each call builds a new string.
  /// </summary>
  /// <returns>The C# identifier form of <see cref="BaseTypeName"/>.</returns>
  public string GetUniqueIdentifier() =>
    new([.. BaseTypeName.Replace("global::", "").Select(c => char.IsLetterOrDigit(c) ? c : '_')]);
}
