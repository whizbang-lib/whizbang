// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Writes a message contract lock file. Written by hand rather than by the serializer because its layout is part of what
/// it is for: one line per member, so two changes to one message meet in Git only where they really touch.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockTests.cs</tests>
internal static class MessageContractLockWriter {
  /// <summary>The text of <paramref name="contractLock"/>, ending in one newline.</summary>
  public static string Write(MessageContractLock contractLock) {
    var shape = contractLock.Shape;
    var parts = new List<string> {
      _part("format", _number(MessageContractLock.FORMAT)),
      _part("message", _text(contractLock.Message)),
      _part("version", _number(contractLock.Version)),
      _part("type", _text(contractLock.Type)),
    };
    if (contractLock.PinnedId is { } pinnedId) {
      parts.Add(_part("pinnedId", _text(pinnedId)));
    }
    parts.Add(_part("kind", _text(shape.Kind)));
    parts.Add(_part("reasons", _lines(contractLock.Reasons.Select(_text), "  ")));
    if (shape.Attributes is { } attributes) {
      parts.Add(_part("attributes", _lines(attributes.Select(_text), "  ")));
    }
    parts.Add(_part("fields", _lines(shape.Fields.Select(_field), "  ")));
    parts.Add(_part("types", _lines(shape.Types.Select(_type), "  ")));
    parts.Add(_part("hash", _text(shape.Hash)));
    return _block(parts, "") + "\n";
  }

  /// <summary>The text of <paramref name="removal"/>, ending in one newline.</summary>
  public static string Write(MessageContractRemoval removal) => _block([
    _part("format", _number(MessageContractLock.FORMAT)), _part("message", _text(removal.Message)),
    _part("version", _number(removal.Version)), _part("reason", _text(removal.Reason)),
  ], "") + "\n";

  private static string _field(ContractField field) {
    var parts = new List<string> { _part("name", _text(field.Name)), _part("type", _text(field.Type)) };
    _addWhen(parts, "required", field.Required);
    _addWhen(parts, "nullable", field.Nullable);
    _addWhen(parts, "default", field.Default);
    _addWhen(parts, "streamId", field.StreamId);
    _addWhen(parts, "protected", field.Protected);
    _addWhen(parts, "ignored", field.Ignored);
    _addWhen(parts, "formerly", field.Formerly);
    _addWhen(parts, "member", field.Member);
    if (field.Attributes is { } attributes) {
      parts.Add(_part("attributes", $"[{string.Join(", ", attributes.Select(_text))}]"));
    }
    return $"{{ {string.Join(", ", parts)} }}";
  }

  private static string _type(ContractType type) {
    var parts = new List<string> { _part("name", _text(type.Name)), _part("kind", _text(type.Kind)) };
    _addWhen(parts, "converter", type.Converter);
    if (type.Fields.Length > 0) {
      parts.Add(_part("fields", _lines(type.Fields.Select(_field), "      ")));
    }
    if (type.Members.Length > 0) {
      parts.Add(_part("members", _lines(type.Members.Select(_text), "      ")));
    }
    if (type.Variants is { } variants) {
      parts.Add(_part("variants", _lines(variants.Select(_variant), "      ")));
    }
    return _block(parts, "    ");
  }

  private static string _variant(ContractVariant variant) =>
    $"{{ {_part("$type", _text(variant.Value))}, {_part("type", _text(variant.Type))} }}";

  private static void _addWhen(List<string> parts, string name, bool value) {
    if (value) {
      parts.Add(_part(name, "true"));
    }
  }

  private static void _addWhen(List<string> parts, string name, string? value) {
    if (value is not null) {
      parts.Add(_part(name, _text(value)));
    }
  }

  private static string _part(string name, string value) => $"\"{name}\": {value}";

  private static string _number(int value) => value.ToString(CultureInfo.InvariantCulture);

  // The relaxed encoder: the file is read by people, and never put in a page.
  private static string _text(string value) =>
    $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";

  private static string _block(List<string> parts, string indent) => _wrapped("{", parts, "}", indent);

  private static string _lines(IEnumerable<string> items, string indent) {
    var lines = items.ToList();
    return lines.Count == 0 ? "[]" : _wrapped("[", lines, "]", indent);
  }

  private static string _wrapped(string open, List<string> lines, string close, string indent) {
    var text = new StringBuilder(open).Append('\n');
    for (var i = 0; i < lines.Count; i++) {
      text.Append(indent).Append("  ").Append(lines[i]).Append(i < lines.Count - 1 ? ",\n" : "\n");
    }
    return text.Append(indent).Append(close).ToString();
  }
}
