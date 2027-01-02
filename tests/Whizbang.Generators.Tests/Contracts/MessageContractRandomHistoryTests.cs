// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// Random histories of one message: fields added, removed and renamed, mistakes made and undone, versions locked, updated
/// and released. A model written apart from the code under test knows what each version looked like, and two rules hold after
/// every step: the build passes exactly when every version has a lock that says what the model says, and a released lock
/// never changes. Each history comes from its number alone, so a failure repeats.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractCheck.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Contracts/MessageContractLockPlan.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Contracts/MemberVersions.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MessageContractRandomHistoryTests {
  private const int STEPS = 40;

  [Test]
  [RequiresAssemblyFiles]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  [Arguments(4)]
  [Arguments(5)]
  [Arguments(6)]
  [Arguments(7)]
  [Arguments(8)]
  [Arguments(9)]
  [Arguments(10)]
  [Arguments(11)]
  [Arguments(12)]
  public async Task AnyHistory_KeepsTheRulesAsync(int number) {
    var history = new History(number);
    var told = new StringBuilder();
    for (var step = 0; step < STEPS; step++) {
      told.Append(CultureInfo.InvariantCulture, $"{step}: {await history.StepAsync()}\n");

      var errors = await history.ErrorsAsync();
      await Assert.That(errors.Length == 0).IsEqualTo(history.IsInOrder)
        .Because($"the build said [{string.Join(", ", errors)}]\n{told}\n{history.Source}");
      await Assert.That(history.ReleasedLocksChanged).IsFalse().Because(told.ToString());
    }
    await Assert.That(history.Releases).IsGreaterThan(1).Because("a history that releases nothing proves nothing");
  }

  /// <summary>A field: its type, its first and last version, and its former names with the last version of each.</summary>
  private sealed class Field(string name, string type, int from) {
    public string Name { get; set; } = name;
    public string Type { get; set; } = type;
    public int From { get; } = from;
    public int? Through { get; set; }
    public List<(int Through, string Name)> Former { get; } = [];

    public bool IsIn(int version) => version >= From && version <= (Through ?? int.MaxValue);

    public string NameIn(int version) => Former.Where(f => version <= f.Through).Select(static f => f.Name).FirstOrDefault() ?? Name;

    public string Declaration() {
      var text = new StringBuilder("  ");
      var first = From;
      foreach (var former in Former) {
        text.Append(CultureInfo.InvariantCulture, $"[InVersions(From = {first}, Through = {former.Through}, Name = \"{former.Name}\", Reason = \"Renamed\")] ");
        first = former.Through + 1;
      }
      if (Through is { } last) {
        text.Append(CultureInfo.InvariantCulture, $"[InVersions(From = {first}, Through = {last}, Reason = \"Removed\")] ");
      } else if (Former.Count == 0 && From > 1) {
        text.Append(CultureInfo.InvariantCulture, $"[InVersions(From = {From}, Reason = \"Added\")] ");
      }
      return text.Append(CultureInfo.InvariantCulture, $"public {Type}? {Name} {{ get; init; }}\n").ToString();
    }
  }

  private sealed class History(int number) {
    private static readonly string[] _types = ["int", "string", "decimal", "Guid"];

    private readonly Random _random = new(number);
    private readonly List<Field> _fields = [new("Start", "int", 1)];
    private readonly SortedDictionary<int, (string Text, string Shape)> _locks = [];
    private readonly Dictionary<int, string> _released = [];
    private int _names;
    private (Field Field, string Type)? _mistake;

    public int Releases { get; private set; }

    public bool ReleasedLocksChanged => _released.Any(r => !_locks.TryGetValue(r.Key, out var now) || now.Text != r.Value);

    /// <summary>Whether every version up to now has a lock saying what the model says, and there is no lock beyond.</summary>
    public bool IsInOrder => _locks.Count == _current && Enumerable.Range(1, _current).All(v => _locks.TryGetValue(v, out var l) && l.Shape == _shapeIn(v));

    public string Source => $"public record Cart : IEvent {{\n{string.Concat(_fields.Select(static f => f.Declaration()))}}}";

    private int _lastReleased => _released.Count;

    private int _current => _fields.SelectMany(static f => f.Former.Select(static n => n.Through + 1).Append(f.From).Append((f.Through ?? 0) + 1)).Max();

    // Changes go into the version not released yet: the current one, or else the next.
    private int _draft => _lastReleased + 1;

    public async Task<string> StepAsync() {
      if (_mistake is { } mistake) {
        mistake.Field.Type = mistake.Type;
        _mistake = null;
        return "undo the mistake";
      }
      return _random.Next(10) switch {
        0 or 1 or 2 => _add(),
        3 => _remove(),
        4 => _rename(),
        5 => await _retypeWithoutAVersionAsync(),
        6 or 7 => await _lockAsync(),
        _ => await _releaseAsync(),
      };
    }

    public async Task<string[]> ErrorsAsync() => [.. (await _runAsync("")).Where(static d => d.Severity == DiagnosticSeverity.Error).Select(static d => d.Id)];

    private string _add() {
      var field = new Field($"F{++_names}", _types[_random.Next(_types.Length)], _draft);
      _fields.Add(field);
      return $"add {field.Name} in {field.From}";
    }

    private string _remove() {
      if (_pick() is not { } field) {
        return "nothing to remove";
      }
      if (field.From == _draft) {
        _fields.Remove(field); // Never released, so it leaves no trace.
        return $"take back {field.Name}";
      }
      // A name given in the version being drafted goes with the field: that version never had it.
      if (field.Former.Count > 0 && field.Former[^1].Through == _draft - 1) {
        field.Name = field.Former[^1].Name;
        field.Former.RemoveAt(field.Former.Count - 1);
      }
      field.Through = _draft - 1;
      return $"remove {field.Name} after {field.Through}";
    }

    private string _rename() {
      if (_pick() is not { } field) {
        return "nothing to rename";
      }
      var before = field.Name;
      field.Name = $"F{++_names}";
      if (field.From < _draft && !field.Former.Exists(f => f.Through == _draft - 1)) {
        field.Former.Add((_draft - 1, before));
      }
      return $"rename {before} to {field.Name} in {_draft}";
    }

    // Without an attribute this changes every version the field is in, the released ones too.
    private async Task<string> _retypeWithoutAVersionAsync() {
      if (_pick() is not { } field) {
        return "nothing to retype";
      }
      _mistake = (field, field.Type);
      field.Type = field.Type == "int" ? "string" : "int";
      await _applyAsync("new"); // Has to be refused: a lock written now would record the mistake.
      return $"retype {field.Name} without a version";
    }

    private Field? _pick() {
      var present = _fields.Where(f => f.IsIn(_draft)).ToList();
      return present.Count > 1 ? present[_random.Next(present.Count)] : null;
    }

    private async Task<string> _lockAsync() {
      // A draft that was taken back leaves its lock behind, and only its author can delete that.
      foreach (var beyond in _locks.Keys.Where(v => v > _current).ToList()) {
        _locks.Remove(beyond);
      }
      await _applyAsync("update");
      await _applyAsync("new");
      return $"lock up to {_current}";
    }

    private async Task<string> _releaseAsync() {
      if (_current == _lastReleased) {
        return "nothing to release";
      }
      await _lockAsync();
      foreach (var (version, contractLock) in _locks) {
        _released.TryAdd(version, contractLock.Text);
      }
      Releases++;
      return $"release {_current}";
    }

    private async Task _applyAsync(string mode) {
      foreach (var carried in (await _runAsync(mode)).Where(static d => d.Id == "WHIZ223").Select(static d => d.Properties[MessageContractAnalyzer.LOCK_PROPERTY]!.Split('.'))) {
        var file = _decoded(carried[1]);
        var version = int.Parse(file[(file.LastIndexOf('v') + 1)..^".json".Length], CultureInfo.InvariantCulture);
        _locks[version] = (_decoded(carried[2]), _shapeIn(version));
      }
    }

    private string _shapeIn(int version) =>
      string.Join(",", _fields.Where(f => f.IsIn(version)).Select(f => $"{f.NameIn(version)}:{f.Type}").Order(StringComparer.Ordinal));

    [SuppressMessage("SingleFile", "IL3002", Justification = "The tests run from their build output.")]
    private async Task<Diagnostic[]> _runAsync(string mode) => [.. (await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>(
      $"#nullable enable\nusing System;\nusing Whizbang.Core;\nusing Whizbang.Core.Attributes;\nnamespace Shop;\n{Source}",
      [.. _locks.Select(static l => ($"/p/.whizbang/contracts/Shop.Cart/v{l.Key}.json", (string?)l.Value.Text))],
      new() { ["build_property.WhizbangLockContracts"] = mode })).Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal))];

    private static string _decoded(string part) => Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(part));
  }
}
