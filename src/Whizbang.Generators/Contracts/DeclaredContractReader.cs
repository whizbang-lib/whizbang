// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>Reads what a type says about the message it is a version of, following <c>[SchemaVersion(typeof(X), n)]</c>.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
internal static class DeclaredContractReader {
  private const string SCHEMA_VERSION_ATTRIBUTE = "global::Whizbang.Core.Attributes.SchemaVersionAttribute";

  /// <summary>Whether <paramref name="type"/> is a message that can be sent: concrete, and not generic.</summary>
  public static bool IsMessage(INamedTypeSymbol type) =>
    type is { IsAbstract: false, IsGenericType: false, TypeKind: TypeKind.Class or TypeKind.Struct } && _kindOf(type) is not null;

  /// <summary>What <paramref name="type"/>, a message, declares.</summary>
  /// <param name="type">The message's type.</param>
  /// <param name="compilation">The compilation it is declared in.</param>
  /// <param name="formerNames">The former names the pinned-type ledger records, by pinned id.</param>
  public static DeclaredContract Read(INamedTypeSymbol type, Compilation compilation, ILookup<string, string> formerNames) {
    var declared = _attributeOf(type);
    var (key, anchor) = _messageOf(type);
    var reason = declared is null ? null : AttributeUtilities.GetStringValue(declared, "Reason");
    return new(
      _anchorOf(type, formerNames),
      key,
      anchor is null ? null : _anchorOf(anchor, formerNames),
      declared?.ConstructorArguments.LastOrDefault().Value as int? ?? 1,
      reason is null ? [] : [reason],
      MessageContractShapeReader.Read(type, _kindOf(type)!, compilation));
  }

  /// <summary>The name the type or one it leads to gives, or else the type the message is named after; neither for a loop.</summary>
  private static (string? Key, INamedTypeSymbol? Anchor) _messageOf(INamedTypeSymbol type) {
    var met = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
    var current = type;
    while (met.Add(current)) {
      switch (_attributeOf(current)?.ConstructorArguments.FirstOrDefault().Value) {
        case string key:
          return (key, null);
        case INamedTypeSymbol next:
          current = next;
          break;
        default:
          return (null, current);
      }
    }
    return (null, null);
  }

  private static ContractAnchor _anchorOf(INamedTypeSymbol type, ILookup<string, string> formerNames) {
    var pinnedId = type.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.PINNED_ID_ATTRIBUTE))
      ?.ConstructorArguments.FirstOrDefault().Value as string;
    return new(TypeNameUtilities.BuildClrTypeName(type), pinnedId, pinnedId is null ? [] : [.. formerNames[pinnedId]]);
  }

  private static AttributeData? _attributeOf(INamedTypeSymbol type) =>
    type.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, SCHEMA_VERSION_ATTRIBUTE));

  private static string? _kindOf(INamedTypeSymbol type) {
    if (TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_EVENT)) {
      return "event";
    }
    if (TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_COMMAND)) {
      return "command";
    }
    return TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_MESSAGE) ? "message" : null;
  }
}
