// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Whizbang.Generators.Shared.Utilities;
using Whizbang.Generators.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// The attributes on a message and its members that say nothing about its JSON, as C# that compiles wherever it is put. A lock
/// keeps them so a class that was deleted can be written back as it was.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal static class ContractNotes {
  private const string OURS = "Whizbang";

  // What the lock says in its own words, and what only the class that is there can say.
  private static readonly HashSet<string> _saidOtherwise = new(StringComparer.Ordinal) {
    "global::Whizbang.Core.Attributes.SchemaVersionAttribute",
    "global::Whizbang.Core.Attributes.InVersionsAttribute",
    "global::Whizbang.Core.Attributes.FormerNameAttribute",
    "global::Whizbang.Core.Attributes.RepresentsMessageAttribute",
    "global::Whizbang.Core.Attributes.PinnedIdAttribute",
    StandardInterfaceNames.STREAM_ID_ATTRIBUTE,
    ProtectedDataResolver.PROTECTED_ATTRIBUTE,
  };

  /// <summary>Those on a message, and on the types it is derived from, or null when there are none.</summary>
  public static EquatableArray<string>? Of(INamedTypeSymbol message) {
    var attributes = new List<AttributeData>();
    for (var type = message; type is not null; type = type.BaseType) {
      attributes.AddRange(type.GetAttributes());
    }
    return _asCode(attributes);
  }

  /// <summary>Those on a member, or on the constructor parameter it comes from, or null when there are none.</summary>
  public static EquatableArray<string>? Of(IPropertySymbol member, IParameterSymbol? parameter) =>
    _asCode(member.GetAttributes().Concat(parameter?.GetAttributes() ?? []));

  private static EquatableArray<string>? _asCode(IEnumerable<AttributeData> attributes) {
    EquatableArray<string> notes = [.. attributes.Where(_isNoted).Select(_written).Distinct().OrderBy(static a => a, StringComparer.Ordinal)];
    return notes.Length == 0 ? null : notes;
  }

  // Whizbang's own, and tags a service derives from Whizbang's.
  private static bool _isNoted(AttributeData attribute) {
    if (attribute.AttributeClass is not { } type || _saidOtherwise.Contains(TypeNameUtilities.FullyQualified(type))) {
      return false;
    }
    for (var at = type; at is not null; at = at.BaseType) {
      if (TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(at)).Split('.')[0] == OURS) {
        return true;
      }
    }
    return false;
  }

  private static string _written(AttributeData attribute) {
    const string suffix = "Attribute";
    var name = TypeNameUtilities.BuildClrTypeName(attribute.AttributeClass!);
    var arguments = attribute.ConstructorArguments.Select(_value)
      .Concat(attribute.NamedArguments.Select(static a => $"{a.Key} = {_value(a.Value)}")).ToList();
    name = name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;
    return arguments.Count == 0 ? name : $"{name}({string.Join(", ", arguments)})";
  }

  // Held once: a delegate the compiler makes where it is used is made only by whichever use runs first.
  private static readonly Func<TypedConstant, string> _itemValue = _value;

  // A list is written by Roslyn as its items in braces, which is no expression.
  private static string _value(TypedConstant value) =>
    value is { Kind: TypedConstantKind.Array, IsNull: false, Type: IArrayTypeSymbol list }
      ? $"new {TypeNameUtilities.Display(list.ElementType)}[] {{ {string.Join(", ", value.Values.Select(_itemValue))} }}"
      : value.ToCSharpString();
}
