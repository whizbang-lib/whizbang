// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// One change a redefinition made that the function's final definition does not carry.
/// </summary>
/// <param name="Function">The function, bare and lower-cased.</param>
/// <param name="Migration">The migration whose change was lost.</param>
/// <param name="Fragment">The change: an added line, the tokens a changed line gained, or a removed line still present.</param>
/// <param name="FinalMigration">The migration holding the final definition.</param>
public sealed record LostRedefinitionChange(string Function, string Migration, string Fragment, string FinalMigration) {
  /// <inheritdoc />
  public override string ToString() =>
    $"{Function}: {Migration}'s change [{Fragment}] is absent from the final definition in {FinalMigration}, which does not descend from it";
}

/// <summary>
/// Reconstructs how each SQL function's redefinitions descend from one another, and reports the changes a final definition
/// silently dropped (the bug class of two branches each copying a function whole from the same earlier definition: the
/// higher-numbered copy wins, and the other branch's change is gone with no error anywhere).
/// </summary>
/// <remarks>
/// <para>
/// Each definition's parent is the earlier definition it is most similar to (by the longest common subsequence of its
/// lines; a tie goes to the later one): the one its author copied. A change made on the final definition's own line of
/// descent may later be undone on purpose, because the author of each descendant saw it. A change made on any other line
/// of descent was never seen by the final definition's author, so the final definition must carry it (a definition that
/// is a line-for-line copy of an earlier one is a revert, and descends from the latest):
/// </para>
/// <list type="bullet">
///   <item>a line the change added is present in the final definition (as a run of tokens, so rewrapping is allowed);</item>
///   <item>a line the change rewrote: every run of tokens it gained is present;</item>
///   <item>a run of lines the change removed outright is not present, as a run, in the final definition.</item>
/// </list>
/// <para>
/// Comments are ignored, and so is whitespace. A run of punctuation alone distinguishes nothing and is not checked.
/// </para>
/// </remarks>
public static partial class FunctionRedefinitionLineage {
  [GeneratedRegex(
    @"CREATE\s+(?:OR\s+REPLACE\s+)?FUNCTION\s+(?:__SCHEMA__\s*\.\s*|""?[A-Za-z_]\w*""?\s*\.\s*)?""?(?<name>[A-Za-z_]\w*)""?\s*\(",
    RegexOptions.IgnoreCase)]
  private static partial Regex _createFunction();

  [GeneratedRegex(@"\bAS\s+(?<tag>\$[A-Za-z_]*\$)", RegexOptions.IgnoreCase)]
  private static partial Regex _bodyOpener();

  [GeneratedRegex(@"\w+|[^\s\w]")]
  private static partial Regex _token();

  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex _lineComment();

  [GeneratedRegex(@"\s+")]
  private static partial Regex _whitespace();

  [GeneratedRegex(@"^\d+")]
  private static partial Regex _number();

  /// <summary>One definition of one function: the migration that wrote it and its lines (header and body).</summary>
  public sealed record Definition(string Migration, IReadOnlyList<string> Lines);

  /// <summary>
  /// Every function's definitions, keyed by bare lower-cased name: within one file the last definition counts. A
  /// definition built by dynamic SQL (a <c>format()</c> template) is not a definition the database holds verbatim and
  /// is skipped.
  /// </summary>
  public static IReadOnlyDictionary<string, List<Definition>> DefinitionsByFunction(IEnumerable<(string Name, string Sql)> migrationsInOrder) {
    var result = new Dictionary<string, List<Definition>>(StringComparer.Ordinal);
    foreach (var (migration, sql) in migrationsInOrder) {
      var inFile = new Dictionary<string, Definition>(StringComparer.Ordinal);
      var creates = _createFunction().Matches(sql);
      for (var i = 0; i < creates.Count; i++) {
        var create = creates[i];
        var next = i + 1 < creates.Count ? creates[i + 1].Index : sql.Length;
        var opener = _bodyOpener().Match(sql, create.Index + create.Length);
        if (!opener.Success || opener.Index >= next) {
          continue;
        }
        var header = sql[create.Index..opener.Index];
        if (header.Contains('%', StringComparison.Ordinal)) {
          continue;
        }
        var tag = opener.Groups["tag"].Value;
        var bodyStart = opener.Index + opener.Length;
        var bodyEnd = sql.IndexOf(tag, bodyStart, StringComparison.Ordinal);
        if (bodyEnd < 0) {
          continue;
        }
        var lines = new List<string>();
        lines.AddRange(_lines(header));
        lines.AddRange(_lines(sql[bodyStart..bodyEnd]));
        inFile[create.Groups["name"].Value.ToLowerInvariant()] = new Definition(migration, lines);
      }
      foreach (var (function, definition) in inFile) {
        if (!result.TryGetValue(function, out var list)) {
          list = [];
          result[function] = list;
        }
        list.Add(definition);
      }
    }
    return result;
  }

  /// <summary>
  /// The changes lost from the final definition of every function that migrations numbered <paramref name="floor"/> or
  /// above define more than once. The definition in effect below the floor is the common starting point.
  /// </summary>
  public static IReadOnlyList<LostRedefinitionChange> LostChanges(IEnumerable<(string Name, string Sql)> migrationsInOrder, int floor) =>
    _lostChanges(DefinitionsByFunction(migrationsInOrder), floor);

  /// <summary>
  /// As <see cref="LostChanges(IEnumerable{ValueTuple{string, string}}, int)"/>, where a function whose body moved to
  /// another (<paramref name="movedBodies"/>: function to the function now holding its body) is checked against the
  /// definitions of the function its body moved to.
  /// </summary>
  public static IReadOnlyList<LostRedefinitionChange> LostChanges(IEnumerable<(string Name, string Sql)> migrationsInOrder, int floor,
      IReadOnlyDictionary<string, string> movedBodies) {
    var definitions = DefinitionsByFunction(migrationsInOrder).ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
    foreach (var (function, movedTo) in movedBodies) {
      var source = definitions[function];
      var target = definitions[movedTo];
      // The function's own definitions up to the move, then its body's: from the move on, the wrapper carries no body.
      var moved = _numberOf(target[0].Migration);
      definitions[function] = [.. source.Where(d => _numberOf(d.Migration) < moved), .. target];
    }
    return _lostChanges(definitions, floor);
  }

  /// <summary>
  /// The changes lost from the last of <paramref name="redefinitions"/>, given the definition they all started from (none
  /// for a function new in the guarded range).
  /// </summary>
  public static IReadOnlyList<LostRedefinitionChange> LostChanges(string function, Definition? start, IReadOnlyList<Definition> redefinitions) {
    var nodes = new List<Definition>();
    if (start is not null) {
      nodes.Add(start);
    }
    var parents = new Dictionary<Definition, Definition?>();
    foreach (var definition in redefinitions) {
      Definition? parent = null;
      var best = -1.0;
      foreach (var candidate in nodes) {
        var similarity = _similarity(candidate.Lines, definition.Lines);
        if (similarity >= best) {
          best = similarity;
          parent = candidate;
        }
      }
      // A copy of an earlier definition, line for line, is a revert of everything after it: its author copied the
      // function as it stood and took the later changes out, which is deliberate, so it descends from the latest.
      if (best >= 1.0 && nodes.Count > 0) {
        parent = nodes[^1];
      }
      parents[definition] = parent;
      nodes.Add(definition);
    }

    var final = redefinitions[^1];
    var lineOfDescent = new HashSet<Definition>();
    for (Definition? at = final; at is not null; at = parents.GetValueOrDefault(at)) {
      lineOfDescent.Add(at);
    }

    var finalTokens = _tokens(string.Join(' ', final.Lines));
    var lost = new List<LostRedefinitionChange>();
    foreach (var definition in redefinitions) {
      if (lineOfDescent.Contains(definition)) {
        continue;
      }
      var before = parents[definition]?.Lines ?? [];
      // A change repeated at several sites of the function (two inserts gaining the same column) is reported once.
      foreach (var fragment in _changeFragments(before, definition.Lines, finalTokens).Distinct(StringComparer.Ordinal)) {
        lost.Add(new LostRedefinitionChange(function, definition.Migration, fragment, final.Migration));
      }
    }
    return lost;
  }

  private static List<LostRedefinitionChange> _lostChanges(IReadOnlyDictionary<string, List<Definition>> definitionsByFunction, int floor) {
    var lost = new List<LostRedefinitionChange>();
    foreach (var (function, definitions) in definitionsByFunction) {
      var below = definitions.LastOrDefault(d => _numberOf(d.Migration) < floor);
      var guarded = definitions.Where(d => _numberOf(d.Migration) >= floor).ToList();
      if (guarded.Count < 2) {
        continue;
      }
      lost.AddRange(LostChanges(function, below, guarded));
    }
    return lost;
  }

  private static IEnumerable<string> _changeFragments(IReadOnlyList<string> before, IReadOnlyList<string> after, IReadOnlyList<string> finalTokens) {
    foreach (var (removed, added) in _hunks(before, after)) {
      if (removed.Count == 0) {
        foreach (var line in added) {
          var tokens = _trimPunctuation(_tokens(line));
          if (tokens.Count > 0 && !_containsRun(finalTokens, tokens)) {
            yield return string.Join(' ', tokens);
          }
        }
      } else if (added.Count == 0) {
        var tokens = _trimPunctuation(_tokens(string.Join(' ', removed)));
        if (tokens.Count > 0 && _containsRun(finalTokens, tokens)) {
          yield return "removed: " + string.Join(' ', tokens);
        }
      } else {
        var oldTokens = _tokens(string.Join(' ', removed));
        var newTokens = _tokens(string.Join(' ', added));
        foreach (var run in _insertedRuns(oldTokens, newTokens)) {
          var trimmed = _trimPunctuation(run);
          if (trimmed.Count > 0 && !_containsRun(finalTokens, trimmed)) {
            yield return string.Join(' ', trimmed);
          }
        }
      }
    }
  }

  // ── diff primitives ──────────────────────────────────────────────────────

  private static List<string> _lines(string text) {
    var lines = new List<string>();
    foreach (var raw in text.Split('\n')) {
      var line = _whitespace().Replace(_lineComment().Replace(raw, ""), " ").Trim();
      if (line.Length > 0) {
        lines.Add(line);
      }
    }
    return lines;
  }

  private static List<string> _tokens(string text) =>
    [.. _token().Matches(text).Select(m => m.Value.ToLowerInvariant())];

  private static List<string> _trimPunctuation(IReadOnlyList<string> tokens) {
    var start = 0;
    var end = tokens.Count;
    while (start < end && !_isWord(tokens[start])) {
      start++;
    }
    while (end > start && !_isWord(tokens[end - 1])) {
      end--;
    }
    return [.. tokens.Skip(start).Take(end - start)];
  }

  private static bool _isWord(string token) => char.IsLetterOrDigit(token[0]) || token[0] == '_';

  private static bool _containsRun(IReadOnlyList<string> haystack, IReadOnlyList<string> run) {
    for (var i = 0; i + run.Count <= haystack.Count; i++) {
      var match = true;
      for (var j = 0; j < run.Count && match; j++) {
        match = string.Equals(haystack[i + j], run[j], StringComparison.Ordinal);
      }
      if (match) {
        return true;
      }
    }
    return false;
  }

  private static double _similarity(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
    a.Count + b.Count == 0 ? 1.0 : 2.0 * _matchedPairs(a, b).Count / (a.Count + b.Count);

  /// <summary>The longest common subsequence of two sequences, as index pairs in order.</summary>
  private static List<(int A, int B)> _matchedPairs(IReadOnlyList<string> a, IReadOnlyList<string> b) {
    var length = new int[a.Count + 1, b.Count + 1];
    for (var i = a.Count - 1; i >= 0; i--) {
      for (var j = b.Count - 1; j >= 0; j--) {
        length[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
          ? length[i + 1, j + 1] + 1
          : Math.Max(length[i + 1, j], length[i, j + 1]);
      }
    }
    var pairs = new List<(int, int)>();
    int x = 0, y = 0;
    while (x < a.Count && y < b.Count) {
      if (string.Equals(a[x], b[y], StringComparison.Ordinal)) {
        pairs.Add((x++, y++));
      } else if (length[x + 1, y] >= length[x, y + 1]) {
        x++;
      } else {
        y++;
      }
    }
    return pairs;
  }

  /// <summary>Each run of unmatched lines between matched ones: what was removed there and what was added in its place.</summary>
  private static IEnumerable<(List<string> Removed, List<string> Added)> _hunks(IReadOnlyList<string> before, IReadOnlyList<string> after) {
    var pairs = _matchedPairs(before, after);
    pairs.Add((before.Count, after.Count));
    int x = 0, y = 0;
    foreach (var (a, b) in pairs) {
      if (a > x || b > y) {
        yield return (before.Skip(x).Take(a - x).ToList(), after.Skip(y).Take(b - y).ToList());
      }
      x = a + 1;
      y = b + 1;
    }
  }

  private static IEnumerable<List<string>> _insertedRuns(IReadOnlyList<string> before, IReadOnlyList<string> after) {
    var matchedInAfter = new HashSet<int>(_matchedPairs(before, after).Select(p => p.B));
    var run = new List<string>();
    for (var j = 0; j < after.Count; j++) {
      if (matchedInAfter.Contains(j)) {
        if (run.Count > 0) {
          yield return run;
          run = [];
        }
      } else {
        run.Add(after[j]);
      }
    }
    if (run.Count > 0) {
      yield return run;
    }
  }

  private static int _numberOf(string migration) {
    var match = _number().Match(migration);
    return match.Success ? int.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
  }
}
