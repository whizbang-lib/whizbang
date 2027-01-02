// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Reads a message contract lock file, strictly: every part the writer writes must be there and of the right kind, and
/// the shape must still have the hash it was locked with. Anything else is a problem to report, never a missing lock.
/// </summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractLockTests.cs</tests>
internal static class MessageContractLockReader {
  private static readonly string[] _conflictMarkers = ["<<<<<<< ", ">>>>>>> "];

  /// <summary>The lock in <paramref name="text"/>, or null with the <paramref name="problem"/>.</summary>
  public static MessageContractLock? Read(string text, out ContractLockProblem problem) => _read(text, _lockIn, out problem);

  /// <summary>The removal in <paramref name="text"/>, or null with the <paramref name="problem"/>.</summary>
  public static MessageContractRemoval? ReadRemoval(string text, out ContractLockProblem problem) => _read(text, _removalIn, out problem);

  private delegate T? Reading<out T>(JsonElement root, out ContractLockProblem problem) where T : class;

  private static T? _read<T>(string text, Reading<T> read, out ContractLockProblem problem) where T : class {
    var content = text.TrimStart('\uFEFF');
    if (string.IsNullOrWhiteSpace(content)) {
      problem = ContractLockProblem.Empty;
      return null;
    }
    // A marker starts its line; inside a value it can't, because a newline there is escaped.
    if (content.Split('\n').Any(static line => _conflictMarkers.Any(marker => line.StartsWith(marker, StringComparison.Ordinal)))) {
      problem = ContractLockProblem.Conflict;
      return null;
    }
    try {
      using var document = JsonDocument.Parse(content);
      // The format is read before anything else, because nothing else is known about a newer one.
      if (_number(document.RootElement, "format") > MessageContractLock.FORMAT) {
        problem = ContractLockProblem.NewerFormat;
        return null;
      }
      return read(document.RootElement, out problem);
    } catch (Exception e) when (e is JsonException or FormatException) {
      problem = ContractLockProblem.Malformed;
      return null;
    }
  }

  private static MessageContractRemoval _removalIn(JsonElement root, out ContractLockProblem problem) {
    problem = ContractLockProblem.None;
    return new(_text(root, "message"), _number(root, "version"), _text(root, "reason"));
  }

  private static MessageContractLock? _lockIn(JsonElement root, out ContractLockProblem problem) {
    var shape = new MessageContractShape(
      _text(root, "kind"),
      [.. _items(root, "fields").Select(_field)],
      [.. _items(root, "types").Select(_type)], _notes(root));
    var contractLock = new MessageContractLock(
      _text(root, "message"), _number(root, "version"), _text(root, "type"), _optionalText(root, "pinnedId"),
      [.. _items(root, "reasons").Select(_textOf)], shape);
    var hash = _text(root, "hash");
    _requireEveryTypeOnce(shape);
    problem = string.Equals(hash, shape.Hash, StringComparison.Ordinal) ? ContractLockProblem.None : ContractLockProblem.Edited;
    return problem == ContractLockProblem.None ? contractLock : null;
  }

  private static ContractField _field(JsonElement field) => new(
    _text(field, "name"), _text(field, "type"), _flag(field, "required"), _flag(field, "nullable"),
    _optionalText(field, "default"), _flag(field, "streamId"), _optionalText(field, "protected"), _optionalText(field, "ignored"),
    _optionalText(field, "formerly"), _optionalText(field, "member"), _notes(field));

  // Held once: a delegate the compiler makes where it is used is made only by whichever use runs first.
  private static readonly Func<JsonElement, ContractField> _readField = _field;
  private static readonly Func<JsonElement, string> _readText = _textOf;

  // Written only when there are some, so none is the same as no list.
  private static EquatableArray<string>? _notes(JsonElement parent) =>
    _find(parent, "attributes") is { } notes ? [.. _itemsOf(notes).Select(_readText)] : null;

  private static ContractType _type(JsonElement type) => new(
    _text(type, "name"), _text(type, "kind"),
    [.. _optionalItems(type, "fields").Select(_readField)], [.. _optionalItems(type, "members").Select(_readText)],
    _optionalText(type, "converter"),
    _find(type, "variants") is { } variants ? [.. _itemsOf(variants).Select(_variant)] : null);

  private static ContractVariant _variant(JsonElement variant) => new(_text(variant, "$type"), _text(variant, "type"));

  /// <summary>
  /// Refuses a shape that describes one type twice, names one it doesn't describe, or describes one nothing names: the
  /// hash doesn't reach that one, so an edit to it would go unseen.
  /// </summary>
  private static void _requireEveryTypeOnce(MessageContractShape shape) {
    var described = shape.Types.Select(static type => type.Name).ToList();
    var named = shape.Fields.Concat(shape.Types.SelectMany(static type => type.Fields)).Select(static field => field.Type)
      .Concat(shape.Types.SelectMany(static type => type.Variants ?? []).Select(static variant => variant.Type))
      .SelectMany(MessageContractShapeText.DescribedIn);
    var once = new HashSet<string>(named, StringComparer.Ordinal);
    if (once.Count != described.Count || !once.SetEquals(described)) {
      throw new FormatException("The types described and the types named are not the same.");
    }
  }

  private static JsonElement? _find(JsonElement parent, string name) {
    if (parent.ValueKind != JsonValueKind.Object) {
      throw new FormatException("An object was expected.");
    }
    return parent.TryGetProperty(name, out var value) ? value : null;
  }

  private static JsonElement _require(JsonElement parent, string name) =>
    _find(parent, name) ?? throw new FormatException($"'{name}' is missing.");

  private static string _text(JsonElement parent, string name) => _textOf(_require(parent, name));

  private static string? _optionalText(JsonElement parent, string name) =>
    _find(parent, name) is { } value ? _textOf(value) : null;

  private static string _textOf(JsonElement value) =>
    value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text)
      ? text
      : throw new FormatException("Text was expected.");

  private static int _number(JsonElement parent, string name) =>
    _require(parent, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number > 0
      ? number
      : throw new FormatException($"'{name}' is not a number from 1 up.");

  private static bool _flag(JsonElement parent, string name) => _find(parent, name) switch {
    null => false,
    { ValueKind: JsonValueKind.True } => true,
    _ => throw new FormatException($"'{name}' is not true."),
  };

  private static List<JsonElement> _items(JsonElement parent, string name) => _itemsOf(_require(parent, name));

  private static List<JsonElement> _optionalItems(JsonElement parent, string name) =>
    _find(parent, name) is { } value ? _itemsOf(value) : [];

  private static List<JsonElement> _itemsOf(JsonElement value) =>
    value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : throw new FormatException("A list was expected.");
}
