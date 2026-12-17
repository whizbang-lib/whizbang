// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The schema the generated lens fields build on each engine, every lens's filter and sort input types included, pinned in
/// <c>Baseline/Schema/</c> (#3166): <c>baseline.graphql</c> on Entity Framework Core, <c>baseline.sql.graphql</c> on
/// Whizbang's SQL engine. The SQL engine's schema is the Entity Framework Core one with additions only: a filter or sort
/// field, an argument or a type that disappears fails here.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate.Generators/GraphQLLensTypeGenerator.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<EFCoreEngineBaselineHost, SqlEngineBaselineHost>(Shared = [SharedType.PerTestSession, SharedType.PerTestSession])]
public sealed partial class LensSchemaBaselineTests(EFCoreEngineBaselineHost efCore, SqlEngineBaselineHost sql) {
  /// <summary>A pinned schema's file, copied next to the test assembly.</summary>
  public static string PinnedPath(string file) => Path.Combine(AppContext.BaseDirectory, "Baseline", "Schema", file);

  [Test]
  public async Task TheEFCoreEngineSchema_IsThePinnedBaselineAsync() =>
    await _assertPinnedAsync(efCore, "baseline.graphql");

  [Test]
  public async Task TheSqlEngineSchema_IsThePinnedBaselineAsync() =>
    await _assertPinnedAsync(sql, "baseline.sql.graphql");

  [Test]
  public async Task TheSqlEngineSchema_OnlyAddsToTheEFCoreEngineSchemaAsync() {
    var ef = _members(efCore.Executor.Schema.ToString());
    var added = _members(sql.Executor.Schema.ToString());

    var missing = ef.Where(member => !added.Contains(member)).ToList();

    await Assert.That(missing).IsEmpty().Because("the SQL engine must offer every type, field and argument EF Core offers: " + string.Join(", ", missing));
  }

  private static async Task _assertPinnedAsync(BaselineHost host, string file) {
    var actual = Normalize(host.Executor.Schema.ToString());
    var path = PinnedPath(file);
    var pinned = File.Exists(path) ? Normalize(await File.ReadAllTextAsync(path)) : "";

    if (actual != pinned) {
      // The whole schema is written beside the test assembly, and the message leads with where it first differs: a test
      // runner shortens a long message, so the full schema alone in it can hide the difference.
      await File.WriteAllTextAsync(path + ".actual", actual);
    }
    await Assert.That(actual).IsEqualTo(pinned)
      .Because($"the {host.Engine} schema changed ({_firstDifference(pinned, actual)}); the full schema built now is in {path}.actual and here:"
        + $"\n-----BEGIN SDL-----\n{actual}\n-----END SDL-----");
  }

  // The first line where two schemas differ, with the pinned and the built text of it and a few lines around.
  private static string _firstDifference(string pinned, string actual) {
    var before = pinned.Split('\n');
    var after = actual.Split('\n');
    var at = 0;
    while (at < before.Length && at < after.Length && before[at] == after[at]) {
      at++;
    }
    string Around(string[] lines) => string.Join(" | ", lines.Skip(Math.Max(0, at - 2)).Take(6));
    return $"first difference at line {at + 1} of {before.Length} pinned and {after.Length} built; pinned: {Around(before)}; built: {Around(after)}";
  }

  // Each type with each of its fields, as "type.field: signature" lines: what a client can name.
  private static HashSet<string> _members(string sdl) {
    var members = new HashSet<string>(StringComparer.Ordinal);
    string? type = null;
    foreach (var raw in Normalize(sdl).Split('\n')) {
      var line = raw.Trim();
      if (line.StartsWith("type ", StringComparison.Ordinal) || line.StartsWith("input ", StringComparison.Ordinal)
          || line.StartsWith("enum ", StringComparison.Ordinal) || line.StartsWith("interface ", StringComparison.Ordinal)) {
        type = line.Split(' ')[1];
        members.Add(type);
      } else if (line == "}") {
        type = null;
      } else if (type is not null && line.Length > 0 && !line.StartsWith('"') && !line.StartsWith('@')) {
        // A field with arguments is its name and type, and each argument: an added argument adds, it changes nothing.
        var open = line.IndexOf('(', StringComparison.Ordinal);
        var close = line.LastIndexOf(')');
        if (open > 0 && close > open) {
          var name = line[..open];
          members.Add(type + "." + name + line[(close + 1)..]);
          foreach (var argument in _arguments(line[(open + 1)..close])) {
            members.Add(type + "." + name + "(" + argument + ")");
          }
        } else {
          members.Add(type + "." + line);
        }
      }
    }
    return members;
  }

  /// <summary>Line endings, trailing whitespace and descriptions only; everything else is part of the schema.</summary>
  /// <remarks>
  /// Descriptions are left out: HotChocolate reads them from the XML documentation files beside the assemblies, which a
  /// build may or may not write (a fast or coverage build skips them), so they say nothing about the schema's shape.
  /// </remarks>
  public static string Normalize(string sdl) {
    var kept = new List<string>();
    var inBlock = false;
    foreach (var raw in sdl.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')) {
      var line = raw.TrimEnd();
      var trimmed = line.TrimStart();
      if (trimmed.StartsWith("\"\"\"", StringComparison.Ordinal)) {
        // A block description: its opening line, its body, its closing line; or one line opening and closing it.
        inBlock = !(trimmed.Length > 6 && trimmed.EndsWith("\"\"\"", StringComparison.Ordinal)) && !inBlock;
        continue;
      }
      if (inBlock || (trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length > 1)) {
        continue;
      }
      // An argument's description printed inline, before its name: value("The key." key: String!).
      kept.Add(_inlineDescription().Replace(line, ""));
    }
    return string.Join('\n', _joinArguments(kept)).Trim() + "\n";
  }

  // The arguments of a one-line argument list, split at the commas between them, not those inside a list value.
  private static IEnumerable<string> _arguments(string list) {
    var depth = 0;
    var start = 0;
    for (var i = 0; i < list.Length; i++) {
      depth += list[i] switch { '[' or '{' or '(' => 1, ']' or '}' or ')' => -1, _ => 0 };
      if (list[i] == ',' && depth == 0) {
        yield return list[start..i].Trim();
        start = i + 1;
      }
    }
    yield return list[start..].Trim();
  }

  // An argument list the printer wrapped (it wraps a long one, and descriptions make one long) on one line, as the printer
  // writes a short one: name(a: A, b: B): T.
  private static List<string> _joinArguments(List<string> lines) {
    var joined = new List<string>();
    var at = 0;
    while (at < lines.Count) {
      var line = lines[at];
      if (!line.EndsWith('(')) {
        joined.Add(line);
        at++;
        continue;
      }
      var arguments = new List<string>();
      var close = at + 1;
      while (close < lines.Count && !lines[close].TrimStart().StartsWith(')')) {
        arguments.Add(lines[close].Trim());
        close++;
      }
      var rest = close < lines.Count ? lines[close].TrimStart() : ")";
      joined.Add(line + string.Join(", ", arguments) + rest);
      at = close + 1;
    }
    return joined;
  }

  [System.Text.RegularExpressions.GeneratedRegex("""(?<!=\s)(?<=[(\s])"(?:[^"\\]|\\.)*"\s+(?=[A-Za-z_]\w*\s*:)""")]
  private static partial System.Text.RegularExpressions.Regex _inlineDescription();
}
