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

  /// <summary>
  /// Whether <paramref name="type"/> is a message of its project that can be sent: concrete, not generic, and not a stand-in
  /// for another service's message.
  /// </summary>
  public static bool IsMessage(INamedTypeSymbol type) =>
    type is { IsAbstract: false, IsGenericType: false, TypeKind: TypeKind.Class or TypeKind.Struct }
    && KindOf(type) is not null && !Representation.Is(type);

  /// <summary>
  /// The version <paramref name="type"/>, a message, writes, and the key it declares, or null when that is its own name. A
  /// message whose type was renamed says nothing about it here: its lock does (<see cref="MessageContractKeyGenerator"/>).
  /// </summary>
  public static (int Version, string? Key) CurrentOf(INamedTypeSymbol type) {
    var members = MessageContractShapeReader.MembersOf(type).Select(p => MemberVersions.Read(type, p));
    var (key, anchor) = _messageOf(type);
    var own = TypeNameUtilities.BuildClrTypeName(type);
    var declared = key ?? (anchor is null ? own : TypeNameUtilities.BuildClrTypeName(anchor));
    return (CurrentVersionOf(type, members), declared == own ? null : declared);
  }

  /// <summary>
  /// What <paramref name="type"/>, a message, declares: one contract for each version it describes, from its own first one to
  /// the highest its members make.
  /// </summary>
  /// <param name="type">The message's type.</param>
  /// <param name="members">The versions its members are in, all of which can be right.</param>
  /// <param name="compilation">The compilation it is declared in.</param>
  /// <param name="formerNames">The former names the pinned-type ledger records, by pinned id.</param>
  public static IEnumerable<DeclaredContract> Read(
      INamedTypeSymbol type, IReadOnlyList<MemberVersions> members, Compilation compilation, ILookup<string, string> formerNames) {
    var declared = _attributeOf(type);
    var (key, anchor) = _messageOf(type);
    var self = _anchorOf(type, formerNames);
    var named = anchor is null ? null : _anchorOf(anchor, formerNames);
    var first = FirstVersionOf(type);
    var made = members.SelectMany(static m => m.Makes)
      .Append((Version: first, Reason: declared is null ? null : AttributeUtilities.GetStringValue(declared, "Reason"), IsItsOwn: true))
      .Where(m => m.Version >= first).ToLookup(static m => m.Version);
    var nameOf = members.ToDictionary<MemberVersions, ISymbol>(static m => m.Property, SymbolEqualityComparer.Default);
    var latest = CurrentVersionOf(type, members);
    var retired = members.Where(m => m.NameIn(latest) is null).ToList();
    for (var version = first; version <= latest; version++) {
      var at = version;
      yield return new(
        self, key, named, version,
        [.. made[version].Select(static m => m.Reason).OfType<string>().Distinct().OrderBy(static r => r, StringComparer.Ordinal)],
        MessageContractShapeReader.Read(type, KindOf(type)!, compilation, property => nameOf[property].NameIn(at)),
        made.Contains(version),
        made[version].All(static m => m.IsItsOwn),
        [.. retired.Select(m => m.NameIn(at)).OfType<string>()]);
    }
  }

  /// <summary>The first version <paramref name="type"/> describes: the one it declares, or 1.</summary>
  public static int FirstVersionOf(INamedTypeSymbol type) => _attributeOf(type)?.ConstructorArguments.LastOrDefault().Value as int? ?? 1;

  /// <summary>The highest version <paramref name="type"/> or one of its members makes.</summary>
  public static int CurrentVersionOf(INamedTypeSymbol type, IEnumerable<MemberVersions> members) =>
    members.SelectMany(static m => m.Makes).Select(static m => m.Version).Append(FirstVersionOf(type)).Max();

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
          return _keyInMetadata(current, type) is { } locked ? (locked, null) : (null, current);
      }
    }
    return (null, null);
  }

  /// <summary>The key another assembly says its renamed type is locked as (<see cref="MessageContractKeyGenerator"/>), or null.</summary>
  private static string? _keyInMetadata(INamedTypeSymbol type, INamedTypeSymbol from) {
    var assembly = TypeNameUtilities.AssemblyOf(type);
    if (SymbolEqualityComparer.Default.Equals(assembly, TypeNameUtilities.AssemblyOf(from))) {
      return null; // Its locks are at hand.
    }
    var entry = TypeNameUtilities.BuildClrTypeName(type) + "=";
    return assembly.GetAttributes()
      .Where(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, "global::System.Reflection.AssemblyMetadataAttribute")
        && a.ConstructorArguments[0].Value as string == MessageContractKeyGenerator.METADATA_KEY)
      .Select(static a => a.ConstructorArguments[1].Value as string)
      .FirstOrDefault(value => value?.StartsWith(entry, StringComparison.Ordinal) == true)?[entry.Length..];
  }

  private static ContractAnchor _anchorOf(INamedTypeSymbol type, ILookup<string, string> formerNames) {
    var pinnedId = type.GetAttributes()
      .FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, StandardInterfaceNames.PINNED_ID_ATTRIBUTE))
      ?.ConstructorArguments.FirstOrDefault().Value as string;
    return new(TypeNameUtilities.BuildClrTypeName(type), pinnedId, pinnedId is null ? [] : [.. formerNames[pinnedId]]);
  }

  /// <summary>Whether <paramref name="type"/> says which version of a message it is.</summary>
  public static bool HasVersion(INamedTypeSymbol type) => _attributeOf(type) is not null;

  private static AttributeData? _attributeOf(INamedTypeSymbol type) =>
    type.GetAttributes().FirstOrDefault(static a => TypeNameUtilities.IsFullyQualifiedNamed(a.AttributeClass, SCHEMA_VERSION_ATTRIBUTE));

  /// <summary><c>event</c>, <c>command</c> or <c>message</c>, or null for a type that is none of them.</summary>
  public static string? KindOf(INamedTypeSymbol type) {
    if (TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_EVENT)) {
      return "event";
    }
    if (TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_COMMAND)) {
      return "command";
    }
    return TypeNameHelper.ImplementsInterface(type, StandardInterfaceNames.I_MESSAGE) ? "message" : null;
  }
}
