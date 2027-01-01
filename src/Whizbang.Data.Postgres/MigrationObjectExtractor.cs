// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The SQL objects a migration file defines or redefines, extracted for the ledger's
/// redefinition-closure expansion (see <see cref="MigrationRedefinitionClosure"/>): parsed from the
/// file's DDL, together with what an explicit <c>-- Objects:</c> header names (required for files whose
/// definitions hide inside dynamic SQL). <see cref="ExplicitOverride"/> says the file carries such a header.
/// </summary>
/// <docs>operations/infrastructure/migrations</docs>
public sealed record MigrationObjectSet(IReadOnlyList<string> Objects, bool ExplicitOverride);

/// <summary>
/// Extracts the SQL object names a migration file defines. Several migrations may redefine the
/// same function over time; a hash-driven ledger replay that re-runs an EARLIER definition leaves
/// the database on that earlier definition unless every LATER same-object migration re-runs after
/// it. The extractor supplies the per-file object lists the closure expansion needs to make that
/// re-run automatic. Over-capture (e.g. a CREATE inside a function body's string) merely widens
/// the closure; under-capture is the dangerous direction, so recognition is deliberately broad.
/// </summary>
/// <docs>operations/infrastructure/migrations</docs>
public static partial class MigrationObjectExtractor {
  [GeneratedRegex(@"^\s*--\s*Objects:\s*(?<list>.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
  private static partial Regex _objectsHeader();

  // A line comment, from "--" to the end of its line: prose there ("the trigger we create below") is no object.
  [GeneratedRegex(@"--[^\n]*")]
  private static partial Regex _lineComment();

  // A line continuing the header: a comment indented past "--" by at least two spaces, as a wrapped header is written.
  // The next header ("-- Constants: ..."), a blank line or a line of code ends it.
  [GeneratedRegex(@"^\s*--\s{2,}(?<more>\S.*?)\s*$")]
  private static partial Regex _objectsContinuation();

  // The name is matched whole (an atomic group) and is never IF or a qualifier followed by ".": format('DROP TABLE IF
  // EXISTS %s') and format('DROP TABLE pg_temp.%I') name no object, and reading one would link unrelated files.
  [GeneratedRegex(
    @"CREATE\s+(?:OR\s+REPLACE\s+)?(?:UNIQUE\s+)?(?:FUNCTION|PROCEDURE|TABLE|VIEW|INDEX|TRIGGER)\s+(?:CONCURRENTLY\s+)?(?:IF\s+NOT\s+EXISTS\s+)?(?:__SCHEMA__\s*\.\s*|""?[A-Za-z_]\w*""?\s*\.\s*)?(?>""?(?<name>(?!IF\b)[A-Za-z_]\w*)""?)(?!\s*\.)",
    RegexOptions.IgnoreCase)]
  private static partial Regex _createStatement();

  [GeneratedRegex(
    @"DROP\s+(?:FUNCTION|PROCEDURE|TABLE|VIEW|INDEX|TRIGGER)\s+(?:CONCURRENTLY\s+)?(?:IF\s+EXISTS\s+)?(?:__SCHEMA__\s*\.\s*|""?[A-Za-z_]\w*""?\s*\.\s*)?(?>""?(?<name>(?!IF\b)[A-Za-z_]\w*)""?)(?!\s*\.)",
    RegexOptions.IgnoreCase)]
  private static partial Regex _dropStatement();

  [GeneratedRegex(
    @"ALTER\s+TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?(?:__SCHEMA__\s*\.\s*|""?[A-Za-z_]\w*""?\s*\.\s*)?(?>""?(?<name>(?!IF\b)[A-Za-z_]\w*)""?)(?!\s*\.)",
    RegexOptions.IgnoreCase)]
  private static partial Regex _alterStatement();

  /// <summary>
  /// Extracts the object names <paramref name="sql"/> defines. An explicit
  /// <c>-- Objects: name1, name2</c> (or <c>-- Objects: none</c>) header adds to parsing, never replaces it, so a header
  /// can never under-declare (#2862); a header may wrap onto following comment lines indented past <c>--</c> by at least two spaces, each
  /// of which lists more objects until the next header, a blank line or code; otherwise <c>CREATE [OR REPLACE] FUNCTION | TABLE | VIEW | INDEX | TRIGGER</c>, <c>ALTER TABLE</c>,
  /// and <c>DROP …</c> statements are recognized. Names are normalized: any schema qualifier
  /// (including the <c>__SCHEMA__.</c> placeholder) is stripped and the bare name lower-cased.
  /// </summary>
  public static MigrationObjectSet Extract(string sql) {
    ArgumentNullException.ThrowIfNull(sql);

    var header = _objectsHeader().Match(sql);
    if (header.Success) {
      var list = header.Groups["list"].Value.Trim();
      if (string.Equals(list, "none", StringComparison.OrdinalIgnoreCase)) {
        return new MigrationObjectSet(_parsed(sql), ExplicitOverride: true);
      }
      list += _continuation(sql, header.Groups["list"].Index);
      // A header adds what parsing cannot see (dynamic SQL); it never takes away what the file creates.
      var declared = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(n => n.ToLowerInvariant())
        .Concat(_parsed(sql))
        .Distinct()
        .ToList();
      return new MigrationObjectSet(declared, ExplicitOverride: true);
    }

    return new MigrationObjectSet(_parsed(sql), ExplicitOverride: false);
  }

  // A header that wraps onto following lines (#2862): every object it names, not only the first line's. Each continuation
  // line is joined with a comma, so a line that ends without one still separates its last name from the next line's first.
  private static string _continuation(string sql, int listStart) {
    var more = new System.Text.StringBuilder();
    var lineEnd = sql.IndexOf('\n', listStart);
    if (lineEnd < 0) {
      return string.Empty;
    }
    foreach (var line in sql[(lineEnd + 1)..].Split('\n')) {
      var match = _objectsContinuation().Match(line);
      if (!match.Success) {
        break;
      }
      more.Append(',').Append(match.Groups["more"].Value);
    }
    return more.ToString();
  }

  // The objects the file's statements create, drop or alter, its line comments left out.
  private static List<string> _parsed(string sql) {
    var code = _lineComment().Replace(sql, string.Empty);
    var names = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (Match m in _createStatement().Matches(code).Concat(_dropStatement().Matches(code)).Concat(_alterStatement().Matches(code))) {
      var name = m.Groups["name"].Value.ToLowerInvariant();
      if (seen.Add(name)) {
        names.Add(name);
      }
    }
    return names;
  }
}
