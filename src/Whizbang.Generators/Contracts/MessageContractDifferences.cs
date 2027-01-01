// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Whizbang.Generators.Contracts;

/// <summary>Says in words what changed between two shapes of one message, naming the member and the path to it.</summary>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/MessageContractDifferencesTests.cs</tests>
public static class MessageContractDifferences {
  /// <summary>Every difference from <paramref name="before"/> to <paramref name="after"/>, in order of path.</summary>
  public static IReadOnlyList<string> Between(MessageContractShape before, MessageContractShape after) {
    var comparison = new Comparison(before, after);
    comparison.Run();
    return comparison.Found;
  }

  private const string NOTHING = "nothing";

  /// <summary>One walk through both shapes at once, which meets each pair of described types once.</summary>
  private sealed class Comparison(MessageContractShape before, MessageContractShape after) {
    private readonly Dictionary<string, ContractType> _before = before.Types.ToDictionary(static t => t.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, ContractType> _after = after.Types.ToDictionary(static t => t.Name, StringComparer.Ordinal);
    private readonly HashSet<(string, string)> _met = [];

    public List<string> Found { get; } = [];

    public void Run() {
      if (before.Kind != after.Kind) {
        Found.Add($"it was {_an(before.Kind)} and is {_an(after.Kind)}");
      }
      _fields("", before.Fields, after.Fields);
    }

    private void _fields(string path, IEnumerable<ContractField> old, IEnumerable<ContractField> current) {
      var oldFields = old.ToDictionary(static f => f.Name, StringComparer.Ordinal);
      var currentFields = current.ToDictionary(static f => f.Name, StringComparer.Ordinal);
      foreach (var (from, to) in _renamed(oldFields, currentFields)) {
        Found.Add($"'{path}{from}' is called '{path}{to}' now");
        _field(path + to, oldFields[from] with { Formerly = currentFields[to].Formerly }, currentFields[to]);
        oldFields.Remove(from);
        currentFields.Remove(to);
      }
      var added = currentFields.Values.Where(f => !oldFields.ContainsKey(f.Name)).ToList();
      foreach (var name in oldFields.Keys.Union(currentFields.Keys, StringComparer.Ordinal).OrderBy(static n => n, StringComparer.Ordinal)) {
        if (!oldFields.TryGetValue(name, out var was)) {
          Found.Add($"added '{path}{name}' ({_plain(currentFields[name].Type)})");
        } else if (!currentFields.TryGetValue(name, out var now)) {
          Found.Add($"removed '{path}{name}' ({_plain(was.Type)}){_keepingIt(path, was, added)}");
        } else {
          _field(path + name, was, now);
        }
      }
    }

    // A carried type's member that says it had the name of one that is gone.
    private static List<(string From, string To)> _renamed(Dictionary<string, ContractField> old, Dictionary<string, ContractField> current) =>
      [.. current.Values.Where(now => now.Formerly is not null && !old.ContainsKey(now.Name))
        .SelectMany(now => (now.Formerly ?? "").Split([", "], StringSplitOptions.None).Where(name => old.ContainsKey(name) && !current.ContainsKey(name)).Take(1)
          .Select(name => (From: name, To: now.Name)))];

    // Inside a carried type nothing else tells a rename from a member gone and another added, and locked as that, older
    // messages lose the value.
    private static string _keepingIt(string path, ContractField was, List<ContractField> added) =>
      path.Length > 0 && added.Find(f => f.Type == was.Type) is { } perhaps
        ? $". If it is '{path}{perhaps.Name}' now, mark that [FormerName(\"{was.Name}\")] so older messages keep its value"
        : "";

    private void _field(string path, ContractField was, ContractField now) {
      _type(path, was.Type, now.Type);
      _flag(path, was.Required, now.Required, "is now required", "is no longer required");
      _flag(path, was.Nullable, now.Nullable, "may now be null", "may no longer be null");
      _flag(path, was.StreamId, now.StreamId, "is now the stream id", "is no longer the stream id");
      _value(path, was.Default, now.Default, "defaulted to", "defaults to", NOTHING);
      _value(path, was.Protected, now.Protected, "was protected as", "is protected as", NOTHING);
      _value(path, was.Ignored, now.Ignored, "was left out", "is left out", "never");
      _value(path, was.Formerly, now.Formerly, "was also read as", "is also read as", NOTHING);
    }

    private void _flag(string path, bool was, bool now, string gained, string lost) {
      if (was != now) {
        Found.Add($"'{path}' {(now ? gained : lost)}");
      }
    }

    private void _value(string path, string? was, string? now, string before, string after, string none) {
      if (was != now) {
        Found.Add($"'{path}' {before} {was ?? none} and {after} {now ?? none}");
      }
    }

    /// <summary>Two types are the same when they are built alike around described types that are the same.</summary>
    private void _type(string path, string was, string now) {
      var oldTypes = MessageContractShapeText.DescribedIn(was).ToList();
      var currentTypes = MessageContractShapeText.DescribedIn(now).ToList();
      if (_frame(was) != _frame(now)) {
        Found.Add($"'{path}' was {_plain(was)} and is {_plain(now)}");
        return;
      }
      for (var i = 0; i < oldTypes.Count; i++) {
        if (_met.Add((oldTypes[i], currentTypes[i]))) {
          _described(path, _before[oldTypes[i]], _after[currentTypes[i]]);
        }
      }
    }

    private void _described(string path, ContractType was, ContractType now) {
      if (was.Kind != now.Kind) {
        Found.Add($"'{path}' was {_an(was.Kind)} and is {_an(now.Kind)}");
      }
      _value(path, was.Converter, now.Converter, "was written by", "is written by", NOTHING);
      if (was.Kind != now.Kind) {
        return; // Every member differs too, which says nothing more.
      }
      _fields(path + ".", was.Fields, now.Fields);
      Found.AddRange(was.Members.Except(now.Members).Select(member => $"'{path}' lost {member}"));
      Found.AddRange(now.Members.Except(was.Members).Select(member => $"'{path}' gained {member}"));
      _variants(path, was.Variants ?? [], now.Variants ?? []);
    }

    private void _variants(string path, IReadOnlyList<ContractVariant> was, IReadOnlyList<ContractVariant> now) {
      Found.AddRange(was.Where(v => now.All(n => n.Value != v.Value)).Select(v => $"'{path}' can no longer be a '{v.Value}'"));
      Found.AddRange(now.Where(v => was.All(o => o.Value != v.Value)).Select(v => $"'{path}' can now be a '{v.Value}'"));
      foreach (var variant in was) {
        if (now.FirstOrDefault(n => n.Value == variant.Value) is { } same) {
          _type($"{path}({variant.Value})", variant.Type, same.Type);
        }
      }
    }

    private static string _an(string kind) => kind[0] is 'e' or 'o' ? $"an {kind}" : $"a {kind}";

    // The type with each described type's name left out: what is built around them.
    private static string _frame(string type) => string.Join("{}", type.Split(MessageContractShapeText.Braces).Where(static (_, i) => i % 2 == 0));

    private static string _plain(string type) => type.Replace("{", "").Replace("}", "");
  }
}
