// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>What one <c>[RepresentsMessage]</c> says: the message its type stands for, and the version, or 0 for any.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
internal sealed record Representation(string Message, int Version) {
  private const string REPRESENTS_MESSAGE_ATTRIBUTE = "global::Whizbang.Core.Attributes.RepresentsMessageAttribute";

  /// <summary>Whether <paramref name="type"/> stands for another service's message, and so is none of this project's.</summary>
  public static bool Is(INamedTypeSymbol type) => _attributesOf(type).Any();

  /// <summary>Every message and version <paramref name="type"/> stands for.</summary>
  public static IReadOnlyList<Representation> Of(INamedTypeSymbol type) =>
    [.. _attributesOf(type).Select(static a =>
      new Representation(a.ConstructorArguments.FirstOrDefault().Value as string ?? "", AttributeUtilities.GetIntValue(a, nameof(Version), 0)))];

  private static IEnumerable<AttributeData> _attributesOf(INamedTypeSymbol type) =>
    type.GetAttributes().Where(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, REPRESENTS_MESSAGE_ATTRIBUTE));
}
