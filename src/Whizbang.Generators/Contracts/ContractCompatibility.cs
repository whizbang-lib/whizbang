// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace Whizbang.Generators.Contracts;

/// <summary>
/// Decides whether a local type can read a message another service sends: every member it requires is there with a type it
/// can hold, protected members stay protected, and the stream id is the same member. Members it doesn't declare don't matter.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Generators.Tests/Contracts/ContractCompatibilityTests.cs</tests>
public static class ContractCompatibility {
  /// <summary>Each reason <paramref name="reader"/> can't read what <paramref name="sender"/> writes; none when it can.</summary>
  /// <param name="reader">The local type's shape.</param>
  /// <param name="sender">The message's shape, as its sender locked it.</param>
  public static IReadOnlyList<string> Problems(MessageContractShape reader, MessageContractShape sender) {
    var comparison = new Comparison(reader, sender);
    comparison.Run();
    return comparison.Found;
  }

  private static readonly string[] _oneByte = ["byte", "sbyte"];
  private static readonly string[] _upToTwoBytes = [.. _oneByte, "short", "ushort"];
  private static readonly string[] _upToFourBytes = [.. _upToTwoBytes, "int", "uint"];

  // What a type holds besides itself, without losing any of it.
  private static readonly Dictionary<string, string[]> _holds = new(StringComparer.Ordinal) {
    ["short"] = _oneByte,
    ["int"] = _upToTwoBytes,
    ["long"] = _upToFourBytes,
    ["float"] = _upToTwoBytes,
    ["double"] = [.. _upToFourBytes, "float"],
    ["decimal"] = [.. _upToFourBytes, "long", "ulong"],
    ["guid"] = ["id"],
    ["id"] = ["guid"],
  };

  /// <summary>One walk through both shapes, which meets each pair of described types once.</summary>
  private sealed class Comparison(MessageContractShape reader, MessageContractShape sender) {
    private readonly Dictionary<string, ContractType> _readers = reader.Types.ToDictionary(static t => t.Name, StringComparer.Ordinal);
    private readonly Dictionary<string, ContractType> _senders = sender.Types.ToDictionary(static t => t.Name, StringComparer.Ordinal);
    private readonly HashSet<(string, string)> _met = [];

    public List<string> Found { get; } = [];

    public void Run() {
      if (reader.Kind != sender.Kind) {
        Found.Add($"it is {_an(reader.Kind)}, and the message is {_an(sender.Kind)}");
      }
      _fields("", reader.Fields, sender.Fields);
      if (reader.Fields.FirstOrDefault(static f => f.StreamId) is { } mine
          && sender.Fields.FirstOrDefault(static f => f.StreamId) is { } theirs && mine.Name != theirs.Name) {
        Found.Add($"its stream id is '{mine.Name}', and the message's is '{theirs.Name}'");
      }
    }

    private void _fields(string path, IEnumerable<ContractField> wanted, IEnumerable<ContractField> sent) {
      var byName = sent.ToDictionary(static f => f.Name, StringComparer.Ordinal);
      foreach (var field in wanted) {
        if (byName.TryGetValue(field.Name, out var found)) {
          _field(path + field.Name, field, found);
        } else if (field.Required) {
          Found.Add($"it requires '{path}{field.Name}', which the message doesn't have");
        }
      }
    }

    private void _field(string path, ContractField wanted, ContractField sent) {
      if (wanted.Required && sent.Nullable) {
        Found.Add($"it requires '{path}', which the message may leave out");
      }
      if (wanted.Protected != sent.Protected) {
        Found.Add(_protection(path, wanted.Protected, sent.Protected));
      }
      var described = new List<(string Wanted, string Sent)>();
      if (_canHold(ContractFieldType.Parse(wanted.Type), ContractFieldType.Parse(sent.Type), described)) {
        foreach (var (mine, theirs) in described) {
          _type(path, mine, theirs);
        }
      } else {
        Found.Add($"'{path}' is {_plain(wanted.Type)} here, and the message has {_plain(sent.Type)}");
      }
    }

    private static string _protection(string path, string? wanted, string? sent) {
      if (sent is null) {
        return $"'{path}' is protected as {wanted} here, and not in the message";
      }
      return $"'{path}' is protected as {sent} in the message, and {(wanted is null ? "not" : $"as {wanted}")} here";
    }

    /// <summary>Whether one type can hold the other, as far as their form says. The described types in them are still to be compared.</summary>
    private static bool _canHold(ContractFieldType wanted, ContractFieldType sent, List<(string, string)> described) {
      if (sent.IsNullable && !wanted.IsNullable) {
        return false;
      }
      if (wanted.Name is "json" or "object" && !wanted.IsDescribed) {
        return true;
      }
      if (wanted.IsDescribed && sent.IsDescribed) {
        described.Add((wanted.Name, sent.Name));
        return true;
      }
      if (wanted.Items.Count > 0 && wanted.Items.Count == sent.Items.Count) {
        return (wanted.IsSequence || wanted.Items[0].Name == sent.Items[0].Name) && _canHold(wanted.Items[^1], sent.Items[^1], described);
      }
      return !wanted.IsDescribed && !sent.IsDescribed && wanted.Items.Count == sent.Items.Count
        && (wanted.Name == sent.Name || (_holds.TryGetValue(wanted.Name, out var smaller) && smaller.Contains(sent.Name)));
    }

    private void _type(string path, string wanted, string sent) {
      if (!_met.Add((wanted, sent))) {
        return;
      }
      var mine = _readers[wanted];
      var theirs = _senders[sent];
      if (mine.Kind != theirs.Kind || mine.Converter != theirs.Converter) {
        Found.Add($"'{path}' is {_written(mine)} here, and the message has {_written(theirs)}");
        return;
      }
      _fields(path + ".", mine.Fields, theirs.Fields);
      Found.AddRange(theirs.Members.Except(mine.Members).Select(member => $"'{path}' doesn't know {member}"));
      foreach (var variant in theirs.Variants ?? []) {
        if ((mine.Variants ?? []).FirstOrDefault(v => v.Value == variant.Value) is { } known) {
          _type(path, ContractFieldType.Parse(known.Type).Name, ContractFieldType.Parse(variant.Type).Name);
        } else {
          Found.Add($"'{path}' doesn't know '{variant.Value}'");
        }
      }
    }

    private static string _written(ContractType type) => type.Converter is null ? _an(type.Kind) : $"{_an(type.Kind)} written by {type.Converter}";

    private static string _an(string kind) => kind[0] is 'e' or 'o' ? $"an {kind}" : $"a {kind}";

    private static string _plain(string type) => type.Replace("{", "").Replace("}", "");
  }
}
