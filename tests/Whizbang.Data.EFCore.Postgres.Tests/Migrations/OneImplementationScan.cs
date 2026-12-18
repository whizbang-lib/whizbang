// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// What a one-implementation guard reads (#3156, #3157, #3158): every SQL function's latest definition, and the C# under
/// the trees it names, with the comments taken out; and how it judges what it finds against its allowances. A guard finds
/// sites by what they do, allows one only by its exact text and its reason, and fails on an allowance that matches nothing,
/// so its list cannot go stale.
/// </summary>
internal static partial class OneImplementationScan {
  [GeneratedRegex(@"--[^\r\n]*")]
  private static partial Regex _lineComment();

  /// <summary>Each function's latest definition, its body's whitespace collapsed, line comments removed.</summary>
  /// <returns>The body by function name.</returns>
  public static Dictionary<string, string> LatestDefinitions() => LatestDefinitions(Migrations());

  /// <summary>The latest definition of each function in <paramref name="migrations"/>, in the order given.</summary>
  /// <param name="migrations">The migrations, by file name, in apply order.</param>
  /// <returns>The body by function name.</returns>
  public static Dictionary<string, string> LatestDefinitions(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, _lineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  /// <summary>The up migrations in apply order: a <c>.down.sql</c> restores an earlier word and is never the latest.</summary>
  /// <returns>Each file's name and text.</returns>
  public static IEnumerable<(string Name, string Sql)> Migrations() =>
    Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations"), "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

  /// <summary>The C# files under <paramref name="trees"/>, build output left out.</summary>
  /// <param name="trees">Directories relative to the repository root.</param>
  /// <returns>Each file's full path.</returns>
  public static List<string> CSharpFiles(params string[] trees) {
    var root = RepositoryRoot();
    var separator = Path.DirectorySeparatorChar;
    return [.. trees.SelectMany(t => Directory.EnumerateFiles(Path.Combine(root, t), "*.cs", SearchOption.AllDirectories))
      .Where(f => !f.Contains($"{separator}obj{separator}", StringComparison.Ordinal)
        && !f.Contains($"{separator}bin{separator}", StringComparison.Ordinal))
      .Order(StringComparer.Ordinal)];
  }

  /// <summary>Each match of <paramref name="patterns"/> in each body, with forty characters either side.</summary>
  /// <param name="functions">The bodies by function name.</param>
  /// <param name="patterns">What a site looks like.</param>
  /// <returns>The site's function and text.</returns>
  public static List<(string Where, string Text)> SqlFindings(IEnumerable<KeyValuePair<string, string>> functions, params Regex[] patterns) {
    var findings = new List<(string, string)>();
    foreach (var (function, body) in functions) {
      foreach (var pattern in patterns) {
        foreach (Match match in pattern.Matches(body)) {
          var start = Math.Max(0, match.Index - 40);
          var end = Math.Min(body.Length, match.Index + match.Length + 40);
          findings.Add((function, body[start..end]));
        }
      }
    }
    return findings;
  }

  /// <summary>Each line of <paramref name="lines"/> that matches <paramref name="pattern"/> and is not a comment.</summary>
  /// <param name="file">The file's name.</param>
  /// <param name="lines">Its lines.</param>
  /// <param name="pattern">What a site looks like.</param>
  /// <returns>The file and the trimmed line.</returns>
  public static IEnumerable<(string Where, string Text)> CSharpFindings(string file, IReadOnlyList<string> lines, Regex pattern) {
    foreach (var line in lines) {
      var trimmed = line.TrimStart();
      if (!trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith('*') && pattern.IsMatch(line)) {
        yield return (file, trimmed);
      }
    }
  }

  /// <summary>
  /// The findings no allowance covers, and the allowances no finding matches. An allowance covers a finding in the same
  /// place whose text contains the allowance's text.
  /// </summary>
  /// <param name="findings">What the scan found.</param>
  /// <param name="allowed">The allowances: the place, the exact text, and why.</param>
  /// <returns>The offenders and the stale allowances, each as "place: text".</returns>
  public static (List<string> Offenders, List<string> Stale) Judge(
      IReadOnlyCollection<(string Where, string Text)> findings, IReadOnlyCollection<(string Where, string Text, string Reason)> allowed) {
    var offenders = findings
      .Where(f => !allowed.Any(a => a.Where == f.Where && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(f => $"{f.Where}: {f.Text}").ToList();
    var stale = allowed
      .Where(a => !findings.Any(f => f.Where == a.Where && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(a => $"{a.Where}: {a.Text}").ToList();
    return (offenders, stale);
  }

  /// <summary>The repository root, found by walking up to the directory holding <c>src</c> and <c>tests</c>.</summary>
  /// <returns>Its full path.</returns>
  public static string RepositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src")) && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName
      ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards");
  }
}
