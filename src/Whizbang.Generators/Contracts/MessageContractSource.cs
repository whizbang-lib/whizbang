// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Writes a message's class back from its lock. The class compiles wherever it is put, and locks to the shape it was
/// written from: same JSON, member for member. What a lock doesn't hold (methods, comments, the types it used for a list or
/// an id) is written the plain way.
/// </summary>
/// <remarks>
/// The types it carries go in a namespace of their own, because the project may still have them: the restored class then
/// never meets a second type of one name. Using the project's own instead changes nothing, since a shape doesn't say what
/// its types are called.
/// </remarks>
/// <docs>tools/cli-contracts</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractSourceTests.cs</tests>
public static class MessageContractSource {
  /// <summary>The C# file for <paramref name="contractLock"/>.</summary>
  /// <param name="contractLock">The version to write.</param>
  /// <param name="isLatest">Whether it is the message's latest. An earlier one gets a name of its own beside it.</param>
  public static string Write(MessageContractLock contractLock, bool isLatest) => new Writer(contractLock, isLatest).Run();

  /// <summary>The name the class gets, without its namespace.</summary>
  /// <param name="contractLock">The version to write.</param>
  /// <param name="isLatest">Whether it is the message's latest.</param>
  public static string NameOf(MessageContractLock contractLock, bool isLatest) =>
    _lastOf(contractLock.Type) + (isLatest ? "" : $"V{_number(contractLock.Version)}");

  private static string _lastOf(string type) => type[(type.LastIndexOfAny(['.', '+']) + 1)..];

  private static string _number(int number) => number.ToString(CultureInfo.InvariantCulture);

  // What a lock calls the types of .NET that are references.
  private static readonly HashSet<string> _referenceNames = new(StringComparer.Ordinal) {
    "string", "object", "uri", "bytes", "any message", "any event", "any command",
  };

  private static readonly HashSet<string> _keywords = new(StringComparer.Ordinal) {
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal", "default",
    "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
    "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
    "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string",
    "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void",
    "volatile", "while",
  };

  private static readonly Dictionary<string, string> _simple = new(StringComparer.Ordinal) {
    ["guid"] = "global::System.Guid",
    ["id"] = "global::System.Guid",
    ["datetime"] = "global::System.DateTime",
    ["datetimeoffset"] = "global::System.DateTimeOffset",
    ["date"] = "global::System.DateOnly",
    ["time"] = "global::System.TimeOnly",
    ["timespan"] = "global::System.TimeSpan",
    ["uri"] = "global::System.Uri",
    ["json"] = "global::System.Text.Json.JsonElement",
    ["bytes"] = "byte[]",
    ["any message"] = "global::Whizbang.Core.IMessage",
    ["any event"] = "global::Whizbang.Core.IEvent",
    ["any command"] = "global::Whizbang.Core.ICommand",
  };

  private sealed class Writer(MessageContractLock contractLock, bool isLatest) {
    private const string CONVERTER = "converter<";
    private readonly StringBuilder _text = new();
    private readonly Dictionary<string, ContractType> _types = contractLock.Shape.Types.ToDictionary(static t => t.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, string> _names = _namesOf(contractLock.Shape.Types);
    private readonly string _space = _spaceOf(contractLock.Type);

    private string _parts => (_space.Length == 0 ? "" : _space + ".") + NameOf(contractLock, isLatest) + "Parts";

    public string Run() {
      _line("#nullable enable");
      _line("using System;");
      _line("using System.Collections.Generic;");
      _line("");
      _line(_space.Length == 0 ? "// Written from its message contract lock." : $"namespace {_space} {{");
      _message();
      if (_space.Length > 0) {
        _line("}");
      }
      var carried = contractLock.Shape.Types.Where(static t => t.Kind != "converter").ToList();
      if (carried.Count > 0) {
        _line("");
        _line($"// The types {NameOf(contractLock, isLatest)} carries, as they were locked. Use the project's own instead where it still has them.");
        _line($"namespace {_parts} {{");
        foreach (var type in carried) {
          _carried(type);
        }
        _line("}");
      }
      return _text.ToString();
    }

    private void _message() {
      // A type inside another comes back inside a part of that one.
      var outer = contractLock.Type.Split('+');
      for (var i = 0; i < outer.Length - 1; i++) {
        _line($"  public partial class {_lastOf(outer[i])} {{");
      }
      var shape = contractLock.Shape;
      _line($"  /// <summary>Version {_number(contractLock.Version)} of {_escaped(contractLock.Message)}, written from its message contract lock.</summary>");
      _line($"  [{_version()}]");
      if (isLatest && contractLock.PinnedId is { } pin) {
        _line($"  [global::Whizbang.Core.Attributes.PinnedId({_quoted(pin)})]");
      }
      foreach (var attribute in shape.Attributes ?? []) {
        _line($"  [global::{attribute}]");
      }
      var marker = shape.Kind switch { "event" => "IEvent", "command" => "ICommand", _ => "IMessage" };
      _line($"  public sealed record {NameOf(contractLock, isLatest)} : global::Whizbang.Core.{marker} {{");
      _fields(shape.Fields);
      _line("  }");
      for (var i = 0; i < outer.Length - 1; i++) {
        _line("  }");
      }
    }

    // The latest is known by its own name where that is the message's. Anything else says whose version it is.
    private string _version() {
      var message = isLatest && contractLock.Message == contractLock.Type ? "" : _quoted(contractLock.Message) + ", ";
      var reason = contractLock.Reasons.Length == 0 ? "" : $", Reason = {_quoted(string.Join("; ", contractLock.Reasons))}";
      return $"global::Whizbang.Core.Attributes.SchemaVersion({message}{_number(contractLock.Version)}{reason})";
    }

    private void _carried(ContractType type) {
      if (type.Kind == "enum") {
        _enum(type);
        return;
      }
      var of = contractLock.Shape.Types.FirstOrDefault(t => (t.Variants ?? []).Any(v => _described(v.Type) == type.Name));
      if (type.Variants is { } variants) {
        _line($"  [global::System.Text.Json.Serialization.JsonPolymorphic{string.Concat(variants.Select(v => $", global::System.Text.Json.Serialization.JsonDerivedType(typeof({_typeOf(ContractFieldType.Parse(v.Type))}))"))}]");
      }
      _line($"  public {(type.Variants is null ? "" : "abstract ")}record {_names[type.Name]}{(of is null ? "" : $" : {_names[of.Name]}")} {{");
      var inherited = new HashSet<string>(of?.Fields.Select(static f => f.Name) ?? [], StringComparer.Ordinal);
      _fields(type.Fields.Where(f => !inherited.Contains(f.Name)));
      _line("  }");
    }

    private void _enum(ContractType type) {
      var isLong = type.Members.Any(static m => !int.TryParse(_valueOf(m), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _));
      var isPastLong = type.Members.Any(static m => !long.TryParse(_valueOf(m), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _));
      var wide = isPastLong ? " : ulong" : " : long";
      _line($"  public enum {_names[type.Name]}{(isLong ? wide : "")} {{");
      foreach (var member in type.Members) {
        _line($"    {_identifier(member[..member.IndexOf('=')])} = {_valueOf(member)},");
      }
      _line("  }");
    }

    private static string _valueOf(string member) => member[(member.IndexOf('=') + 1)..];

    private void _fields(IEnumerable<ContractField> fields) {
      foreach (var field in fields) {
        var name = _identifier(field.Member ?? field.Name);
        foreach (var attribute in _attributesOf(field, name)) {
          _line($"    [global::{attribute}]");
        }
        _checkConverter(field.Type);
        var type = ContractFieldType.Parse(field.Type);
        _line($"    public {(field.Required ? "required " : "")}{_typeOf(type)}{(field.Nullable ? "?" : "")} {name} {{ get; init; }}{_default(field, type)}");
      }
    }

    private static IEnumerable<string> _attributesOf(ContractField field, string name) => [
      .. field.StreamId ? ["Whizbang.Core.StreamId"] : Array.Empty<string>(),
      .. field.Protected is { } data ? [$"Whizbang.Core.Attributes.Protected({string.Join(", ", data.Split(['/'], 2).Select(_quoted))})"] : Array.Empty<string>(),
      .. (field.Formerly?.Split([", "], StringSplitOptions.None) ?? []).Select(static former => $"Whizbang.Core.Attributes.FormerName({_quoted(former)})"),
      .. field.Attributes ?? [],
      .. name.TrimStart('@') != field.Name ? [$"System.Text.Json.Serialization.JsonPropertyName({_quoted(field.Name)})"] : Array.Empty<string>(),
      .. field.Ignored is { } condition
        ? [$"System.Text.Json.Serialization.JsonIgnore(Condition = global::System.Text.Json.Serialization.JsonIgnoreCondition.{condition})"] : Array.Empty<string>(),
    ];

    // What a converter writes, the lock can't see into.
    private void _checkConverter(string type) {
      if (type.StartsWith(CONVERTER, StringComparison.Ordinal)) {
        _line($"    // Check: {type[CONVERTER.Length..^1]} writes this member, and the lock doesn't say as what. Give it its type and that converter.");
      }
      foreach (var written in MessageContractShapeText.DescribedIn(type).Select(name => _types[name]).Where(static t => t.Kind == "converter")) {
        _line($"    // Check: {written.Converter} writes {written.Name}, which isn't in the lock and has to be in the project.");
      }
    }

    private string _typeOf(ContractFieldType type) => _plainTypeOf(type) + (type.IsNullable ? "?" : "");

    private string _plainTypeOf(ContractFieldType type) => type switch {
      { IsDescribed: true } => _types[type.Name].Kind == "converter" ? $"global::{type.Name}" : $"global::{_parts}.{_names[type.Name]}",
      { Name: "list" } => $"global::System.Collections.Generic.IReadOnlyList<{_typeOf(type.Items[0])}>",
      { Name: "set" } => $"global::System.Collections.Generic.IReadOnlySet<{_typeOf(type.Items[0])}>",
      { Name: "map" } => $"global::System.Collections.Generic.IReadOnlyDictionary<{_typeOf(type.Items[0])}, {_typeOf(type.Items[1])}>",
      _ when type.Name.StartsWith(CONVERTER, StringComparison.Ordinal) => _simple["json"],
      _ => _simple.TryGetValue(type.Name, out var simple) ? simple : type.Name,
    };

    private string _default(ContractField field, ContractFieldType type) {
      if (field.Default is { } value) {
        return $" = {_valueOf(value, type)};";
      }
      // Left out, the compiler would warn about a reference that starts as null. This one says the same.
      return field.Required || field.Nullable || !_mayBeReference(type) ? "" : " = default!;";
    }

    private bool _mayBeReference(ContractFieldType type) =>
      type.Items.Count > 0 || _referenceNames.Contains(type.Name)
      || (type.IsDescribed && _types[type.Name].Kind != "enum");

    private string _valueOf(string value, ContractFieldType type) => type switch {
      { Name: "set" } when value == "[]" => $"new global::System.Collections.Generic.HashSet<{_typeOf(type.Items[0])}>()",
      { Name: "map" } when value == "[]" => $"new global::System.Collections.Generic.Dictionary<{_typeOf(type.Items[0])}, {_typeOf(type.Items[1])}>()",
      { Name: "decimal" } when _isNumber(value) => value + "m",
      { Name: "float" } when _isNumber(value) => value + "f",
      { IsDescribed: true } when _isNumber(value) => $"({_typeOf(type)})({value})",
      _ => value,
    };

    private static bool _isNumber(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private void _line(string line) => _text.Append(line).Append('\n');

    private static string _described(string type) => MessageContractShapeText.DescribedIn(type).First();

    private static string _spaceOf(string type) {
      var outermost = type.Split('+')[0];
      var end = outermost.LastIndexOf('.');
      return end < 0 ? "" : outermost[..end];
    }

    /// <summary>A name for each carried type: its own, and a number after it where another has that one.</summary>
    private static Dictionary<string, string> _namesOf(IEnumerable<ContractType> types) {
      var names = new Dictionary<string, string>(StringComparer.Ordinal);
      var taken = new HashSet<string>(StringComparer.Ordinal);
      foreach (var type in types) {
        var generic = type.Name.IndexOf('<');
        var own = _identifier(_lastOf(generic < 0 ? type.Name : type.Name[..generic]));
        names[type.Name] = Enumerable.Range(1, int.MaxValue).Select(i => i == 1 ? own : own + _number(i)).First(taken.Add);
      }
      return names;
    }

    private static string _identifier(string name) {
      var letters = new string([.. name.Select(static c => char.IsLetterOrDigit(c) || c == '_' ? c : '_')]);
      if (letters.Length == 0 || char.IsDigit(letters[0])) {
        letters = "_" + letters;
      }
      return _keywords.Contains(letters) ? "@" + letters : letters;
    }

    private static string _quoted(string value) {
      var text = new StringBuilder("\"");
      foreach (var c in value) {
        text.Append(c switch {
          '"' => "\\\"",
          '\\' => "\\\\",
          _ when char.IsControl(c) => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
          _ => c.ToString(),
        });
      }
      return text.Append('"').ToString();
    }

    private static string _escaped(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;");
  }
}
