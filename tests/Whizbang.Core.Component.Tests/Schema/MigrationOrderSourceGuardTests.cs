// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Schema;

/// <summary>
/// Gravity for migration order: every place that lists migrations in order, in the drivers, the generator or a test
/// that reads "the last definition" of a function, orders them through the one rule (<c>MigrationFileOrder</c> at run
/// time, <c>MigrationResourceOrder</c> in the generator), and nothing reads a migration's number as its first three
/// characters.
/// </summary>
/// <remarks>
/// Ordering by the name as text puts <c>1006_</c> between <c>099_</c> and <c>100_</c>. Every site that did so was
/// correct only while every number had three digits, so the first four-digit migration would have run early on both
/// drivers and every "last definition" guard would have read a superseded body. A new site that sorts migration names
/// any other way, or parses a three-digit prefix, fails here.
/// </remarks>
/// <docs>contributors/data-engines/writing-migrations#numbering-and-order</docs>
[Category("Schema")]
public partial class MigrationOrderSourceGuardTests {
  private static readonly string _repoRoot = _findRepoRoot();

  // A statement that lists migrations: by file pattern, by a migrations directory, by the provider, or by the embedded
  // resources (counted only when the statement names .sql, since other resources are listed the same way).
  [GeneratedRegex(@"""\*\.sql""|GetMigrations\(\)|GetManifestResourceNames\(\)|_migrationsDirectory\(\)|MigrationsDirectory\(\)")]
  private static partial Regex _listsMigrations();

  [GeneratedRegex(@"\.(?:Order|OrderBy|OrderByDescending|ThenBy)\s*\(|\bSort\s*\(")]
  private static partial Regex _orders();

  // A migration number read as exactly three digits: a regex group, or the first three characters of a name.
  [GeneratedRegex(@"\(\\d\{3\}\)_|\bName\.AsSpan\(0,\s*3\)|\b(?:file|name|fileName)\[\.\.3\]|Substring\(0,\s*3\)")]
  private static partial Regex _threeDigitNumber();

  // A comparison of two strings as text: string.CompareOrdinal(a, b), with its arguments.
  [GeneratedRegex(@"string\.CompareOrdinal\(((?:[^()]|\([^()]*\))*)\)")]
  private static partial Regex _compareOrdinal();

  // x.CompareTo(...) on something named for a migration, its name or its file.
  [GeneratedRegex(@"\b\w*(?:Name|name|Migration|migration|File|file)\w*\??\.CompareTo\(")]
  private static partial Regex _compareTo();

  // An ordering by a key selector, as text: .OrderBy(x => key, StringComparer.Ordinal), with the key.
  [GeneratedRegex(@"\.(?:OrderBy|OrderByDescending|ThenBy|ThenByDescending)\(\s*\w+\s*=>\s*([^,()]*(?:\([^()]*\))?[^,()]*),\s*StringComparer\.Ordinal(?:IgnoreCase)?\s*\)")]
  private static partial Regex _orderedAsText();

  // What makes an argument or a key a migration's: its name, its file, or a number prefix such as "224_".
  [GeneratedRegex(@"\.Name\b|\bname\b|Migration|\bfile\b|\bFile\b|""\d+_")]
  private static partial Regex _migrationNamed();

  [Test]
  public async Task EveryListOfMigrations_IsOrderedByTheOneRuleAsync() {
    var offenders = new List<string>();
    var lists = 0;
    foreach (var (path, text) in _sources()) {
      foreach (Match anchor in _listsMigrations().Matches(text)) {
        var end = text.IndexOf(';', anchor.Index);
        var statement = text[anchor.Index..(end < 0 ? text.Length : end)];
        if (anchor.Value == "GetManifestResourceNames()" && !statement.Contains(".sql", StringComparison.Ordinal)) {
          continue;
        }
        lists++;
        if (_orders().IsMatch(statement)
            && !statement.Contains("MigrationFileOrder", StringComparison.Ordinal)
            && !statement.Contains("MigrationResourceOrder", StringComparison.Ordinal)) {
          offenders.Add($"{path}:{_lineOf(text, anchor.Index)}");
        }
      }
    }

    await Assert.That(lists).IsGreaterThan(20).Because("a positive control: the scan found the places that list migrations");
    await Assert.That(offenders.Distinct().ToList()).IsEmpty()
      .Because("a list of migrations ordered as text puts 1006 before 100; order it with MigrationFileOrder.Instance "
        + "(MigrationResourceOrder.Instance in a generator), or take the provider's list, which is already in run order");
  }

  [Test]
  public async Task NothingReadsAMigrationNumberAsThreeDigitsAsync() {
    var offenders = new List<string>();
    foreach (var (path, text) in _sources().Concat(_scripts())) {
      foreach (Match m in _threeDigitNumber().Matches(text)) {
        offenders.Add($"{path}:{_lineOf(text, m.Index)} {m.Value}");
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("a migration number has three or more digits; match it with (\\d{3,})_ or read the digits before the first '_'");
  }

  [Test]
  public async Task NoMigrationNameIsComparedOrSortedAsTextAsync() {
    // A name compared or sorted as text puts 1006_ before 224_: string.CompareOrdinal(m.Name, "224_") >= 0 leaves out
    // every four-digit migration, and an OrderBy(m => m.Name, StringComparer.Ordinal).Last() reads a superseded body.
    // Read in every file that lists migrations or is named for them.
    var offenders = new List<string>();
    foreach (var (path, text) in _sources()) {
      if (!_listsMigrations().IsMatch(text) && !Path.GetFileName(path).Contains("Migration", StringComparison.Ordinal)) {
        continue;
      }
      foreach (Match m in _compareOrdinal().Matches(text)) {
        if (_migrationNamed().IsMatch(m.Groups[1].Value)) {
          offenders.Add($"{path}:{_lineOf(text, m.Index)} {m.Value}");
        }
      }
      foreach (Match m in _compareTo().Matches(text)) {
        offenders.Add($"{path}:{_lineOf(text, m.Index)} {m.Value}");
      }
      foreach (Match m in _orderedAsText().Matches(text)) {
        if (_migrationNamed().IsMatch(m.Groups[1].Value)) {
          offenders.Add($"{path}:{_lineOf(text, m.Index)} {m.Value}");
        }
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("a migration's name orders by its number; compare it with MigrationFileOrder.Instance.Compare and order by it "
        + "with MigrationFileOrder.Instance, or take the provider's list, which is already in run order");
  }

  private static IEnumerable<(string Path, string Text)> _sources() {
    var self = Path.Combine("tests", "Whizbang.Core.Component.Tests", "Schema", "MigrationOrderSourceGuardTests.cs");
    foreach (var top in new[] { "src", "tests" }) {
      foreach (var file in Directory.EnumerateFiles(Path.Combine(_repoRoot, top), "*.cs", SearchOption.AllDirectories)) {
        var relative = Path.GetRelativePath(_repoRoot, file);
        if (relative == self || _isBuildOutput(relative)) {
          continue;
        }
        yield return (relative, File.ReadAllText(file));
      }
    }
  }

  private static IEnumerable<(string Path, string Text)> _scripts() =>
    Directory.EnumerateFiles(Path.Combine(_repoRoot, "scripts"), "*.ps*1", SearchOption.AllDirectories)
      .Select(f => (Path.GetRelativePath(_repoRoot, f), File.ReadAllText(f)));

  private static bool _isBuildOutput(string relative) {
    var parts = relative.Split(Path.DirectorySeparatorChar);
    return parts.Contains("bin") || parts.Contains("obj");
  }

  private static int _lineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (!Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
      dir = Path.GetDirectoryName(dir) ?? throw new InvalidOperationException("The repository root was not found above " + AppContext.BaseDirectory);
    }
    return dir;
  }
}
