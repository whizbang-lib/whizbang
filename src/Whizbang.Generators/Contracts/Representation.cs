// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>What one <c>[RepresentsMessage]</c> says.</summary>
/// <param name="Message">The full type name the message is sent as.</param>
/// <param name="Assembly">The assembly it is sent from, blank when the attribute doesn't say.</param>
/// <param name="Version">The version, or 0 for any.</param>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/RepresentsMessageAnalyzerTests.cs</tests>
internal sealed record Representation(string Message, string Assembly, int Version) {
  /// <summary>The name the message is sent, stored and subscribed to under.</summary>
  public string SentAs => $"{Message}, {Assembly}";

  /// <summary>The attribute's metadata name.</summary>
  public const string ATTRIBUTE = "Whizbang.Core.Attributes.RepresentsMessageAttribute";

  private const string REPRESENTS_MESSAGE_ATTRIBUTE = "global::" + ATTRIBUTE;

  /// <summary>Whether <paramref name="type"/> stands for another service's message, and so is none of this project's.</summary>
  public static bool Is(INamedTypeSymbol type) => _attributesOf(type).Any();

  /// <summary>Every message and version <paramref name="type"/> stands for.</summary>
  public static IReadOnlyList<Representation> Of(INamedTypeSymbol type) =>
    [.. _attributesOf(type).Select(static a =>
      _read(a.ConstructorArguments.FirstOrDefault().Value as string ?? "", AttributeUtilities.GetIntValue(a, nameof(Version), 0)))];

  // Whatever follows the assembly, such as its version, is no part of the name a message is sent under.
  private static Representation _read(string name, int version) {
    var parts = name.Split(',');
    return new(parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : "", version);
  }

  /// <summary>Why <paramref name="type"/> can't stand for a message, or null when it can.</summary>
  public static string? ProblemOf(INamedTypeSymbol type, IReadOnlyList<Representation> represented) {
    if (DeclaredContractReader.KindOf(type) is null) {
      return "it is not an event, a command or a message.";
    }
    if (type.IsAbstract) {
      return "it is abstract, so nothing can be read as it.";
    }
    if (type.IsGenericType) {
      return "it is generic, so a message can't say which type to read.";
    }
    if (!_isPublic(type)) {
      return "it is not public, so the generated JSON code can't read it.";
    }
    if (DeclaredContractReader.HasVersion(type)) {
      return "it also has [SchemaVersion], which makes it a message of this project.";
    }
    if (_isPinned(type)) {
      return "it also has [PinnedId], which is for messages of this project.";
    }
    if (represented.Any(static r => string.IsNullOrWhiteSpace(r.Message))) {
      return "the name is blank.";
    }
    if (represented.FirstOrDefault(static r => r.Assembly.Length == 0) is { } unplaced) {
      return $"'{unplaced.Message}' has no assembly. Use the name the message is sent under: \"{unplaced.Message}, Its.Assembly\".";
    }
    if (represented.Any(static r => r.Version < 0)) {
      return "versions count from 1 up.";
    }
    return represented.Distinct().Count() < represented.Count ? "it names one message and version twice." : null;
  }

  private static bool _isPinned(INamedTypeSymbol type) => type.GetAttributes().Any(static a =>
    TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.PINNED_ID_ATTRIBUTE));

  private static bool _isPublic(INamedTypeSymbol type) {
    for (var scope = type; scope is not null; scope = scope.ContainingType) {
      if (scope.DeclaredAccessibility != Accessibility.Public) {
        return false;
      }
    }
    return true;
  }

  private static IEnumerable<AttributeData> _attributesOf(INamedTypeSymbol type) =>
    type.GetAttributes().Where(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, REPRESENTS_MESSAGE_ATTRIBUTE));
}
