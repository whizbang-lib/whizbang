// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// A field's type taken apart: a simple type, a type the shape describes, or a collection of others. The text form is the
/// one <see cref="MessageContractShapeReader"/> writes: <c>list&lt;{Domain.Line}?&gt;</c>.
/// </summary>
/// <param name="Name"><c>list</c>, <c>set</c> or <c>map</c>, the name of a described type, or the simple type.</param>
/// <param name="IsDescribed">Whether the shape describes it.</param>
/// <param name="IsNullable">Whether an element of this type may be null.</param>
/// <param name="Items">What a collection holds: one type, or a map's key and value.</param>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/ContractCompatibilityTests.cs</tests>
internal sealed record ContractFieldType(string Name, bool IsDescribed, bool IsNullable, IReadOnlyList<ContractFieldType> Items) {
  private static readonly string[] _collections = ["list", "set", "map"];

  /// <summary>Whether it holds one kind of element: in JSON a list and a set are written alike.</summary>
  public bool IsSequence => Items.Count == 1;

  /// <summary>Takes <paramref name="text"/> apart.</summary>
  public static ContractFieldType Parse(string text) {
    var isNullable = text.EndsWith("?", System.StringComparison.Ordinal);
    var type = isNullable ? text[..^1] : text;
    if (type.StartsWith("{", System.StringComparison.Ordinal)) {
      return new(type[1..^1], true, isNullable, []);
    }
    var collection = _collections.FirstOrDefault(c => type.StartsWith(c + "<", System.StringComparison.Ordinal));
    return collection is null
      ? new(type, false, isNullable, [])
      : new(collection, false, isNullable, [.. _split(type[(collection.Length + 1)..^1]).Select(Parse)]);
  }

  /// <summary>The parts between commas that are in no bracket of their own.</summary>
  private static IEnumerable<string> _split(string items) {
    var depth = 0;
    var start = 0;
    for (var i = 0; i < items.Length; i++) {
      depth += items[i] switch { '<' or '{' => 1, '>' or '}' => -1, _ => 0 };
      if (items[i] == ',' && depth == 0) {
        yield return items[start..i];
        start = i + 2;
      }
    }
    yield return items[start..];
  }
}
