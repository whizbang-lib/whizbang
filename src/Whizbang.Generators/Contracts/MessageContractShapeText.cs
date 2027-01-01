// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// A shape as text that leaves out what a reader of the JSON can't see. A described type is written as the number it was
/// first met under, walking the members by name, so its own name doesn't count and a recursive type ends.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractShapeReaderTests.cs</tests>
internal sealed class MessageContractShapeText {
  /// <summary>What a described type's name is written between.</summary>
  internal static readonly char[] Braces = ['{', '}'];

  private readonly Dictionary<string, ContractType> _types;
  private readonly Dictionary<string, int> _numbers = new(System.StringComparer.Ordinal);
  private readonly Queue<ContractType> _waiting = new();
  private readonly StringBuilder _text = new();

  private MessageContractShapeText(MessageContractShape shape) {
    _types = shape.Types.ToDictionary(static t => t.Name, System.StringComparer.Ordinal);
  }

  /// <summary>The canonical text of <paramref name="shape"/>.</summary>
  public static string Of(MessageContractShape shape) {
    var writer = new MessageContractShapeText(shape);
    writer._write(shape.Kind, shape.Fields);
    while (writer._waiting.Count > 0) {
      var type = writer._waiting.Dequeue();
      writer._append("type", type.Converter);
      writer._write(type.Kind, type.Fields);
      foreach (var member in type.Members.OrderBy(static m => m, System.StringComparer.Ordinal)) {
        writer._append("member", member);
      }
      foreach (var variant in (type.Variants ?? []).OrderBy(static v => v.Value, System.StringComparer.Ordinal)) {
        writer._append("variant", variant.Value, writer._numbered(variant.Type));
      }
    }
    return writer._text.ToString();
  }

  /// <summary>The names of the described types a field's type holds, which it has in braces.</summary>
  public static IEnumerable<string> DescribedIn(string type) => type.Split(Braces).Where(static (_, i) => i % 2 == 1);

  private void _write(string kind, IEnumerable<ContractField> fields) {
    _append(kind);
    foreach (var field in fields.OrderBy(static f => f.Name, System.StringComparer.Ordinal)) {
      _append("field", field.Name, _numbered(field.Type), field.Required ? "required" : null,
        field.Nullable ? "nullable" : null, field.Default, field.StreamId ? "stream" : null, field.Protected, field.Ignored);
      // Only when there is one, so every lock written before names were kept still has its hash.
      if (field.Formerly is not null) {
        _append("formerly", field.Formerly);
      }
    }
  }

  /// <summary>A field's type with each described type's name, which it holds in braces, replaced by its number.</summary>
  private string _numbered(string type) {
    var parts = type.Split(Braces);
    for (var i = 1; i < parts.Length; i += 2) {
      parts[i] = $"{{{_numberOf(parts[i]).ToString(CultureInfo.InvariantCulture)}}}";
    }
    return string.Concat(parts);
  }

  private int _numberOf(string name) {
    if (!_numbers.TryGetValue(name, out var number)) {
      number = _numbers.Count;
      _numbers[name] = number;
      _waiting.Enqueue(_types[name]);
    }
    return number;
  }

  // Each part carries its length, so no value can run into the next one or pass for another part.
  private void _append(params string?[] parts) {
    foreach (var part in parts) {
      _text.Append(part is null ? "-" : part.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(part);
    }
    _text.Append('\n');
  }
}
