// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #2994: no stream path orders by an origin's commit sequence ahead of a known origin stream version. Within one origin's
/// stream, two events that both carry a version are ordered by it; the commit sequence decides only when either lacks
/// one, because sequences stamped before migration 197 can be inverted within a stream. Every function's latest
/// definition is read, and so is the C# that orders a stream, so a new site cannot bring the earlier rule back.
/// </summary>
/// <remarks>
/// <para>
/// The SQL is found by what it does, so a new function is covered without being listed: an <c>ORDER BY</c> that names an
/// origin commit sequence before an origin stream version, a <c>CASE</c> whose first branch comparing two events'
/// positions compares their sequences while a later one compares their versions, and a function that compares two origin
/// sequences and never reads a version at all.
/// </para>
/// <para>
/// A site that is sequence-first on purpose is allowed only by its function and its reason in <see cref="_allowed"/>; an
/// allowance that no longer matches fails, so the list cannot go stale. And every function that decides a stream
/// position by the rule in force must read the switch (<see cref="_readsTheRule"/>): a definition copied forward without
/// it would decide by one rule for good.
/// </para>
/// </remarks>
/// <docs>fundamentals/event-store/origin-version-order#locked-by-a-test</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1201_AReceivedStreamIsStoredInItsOriginsVersionOrder.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/ReplayEventOrder.cs</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class OriginVersionBeforeSequenceGuardTests {
  private const string SEQUENCE = "(?:origin_commit_sequence|origin_seq|source_commit_sequence|p_origin_sequence|p_other_origin_sequence|v_origin_sequence)";
  private const string VERSION = "(?:origin_stream_version|origin_ver|source_stream_version|v_origin_version)";

  [GeneratedRegex(SEQUENCE, RegexOptions.IgnoreCase)]
  private static partial Regex Sequence();

  [GeneratedRegex(VERSION, RegexOptions.IgnoreCase)]
  private static partial Regex Version();

  [GeneratedRegex(SEQUENCE + @"\s*[<>]=?\s*[\w.]*" + SEQUENCE, RegexOptions.IgnoreCase)]
  private static partial Regex TwoSequencesCompared();

  [GeneratedRegex(@"\bORDER BY\b", RegexOptions.IgnoreCase)]
  private static partial Regex OrderBy();

  [GeneratedRegex(@"\bCASE\b|\bEND\b(?!\s+(?:IF|LOOP|CASE)\b)", RegexOptions.IgnoreCase)]
  private static partial Regex CaseOrEnd();

  [GeneratedRegex(@"\bWHEN\b", RegexOptions.IgnoreCase)]
  private static partial Regex When();

  [GeneratedRegex(@"\bTHEN\b", RegexOptions.IgnoreCase)]
  private static partial Regex Then();

  [GeneratedRegex(@"\G(?:LIMIT|FROM|WHERE|ROWS|RANGE)\b", RegexOptions.IgnoreCase)]
  private static partial Regex EndsAnOrderBy();

  [GeneratedRegex(@"--[^\r\n]*")]
  private static partial Regex LineComment();

  /// <summary>Sequence-first on purpose: the function, the kind of site, and why it is not a stream ordered against its versions.</summary>
  private static readonly (string Function, string Kind, string Reason)[] _allowed = [
    ("_wh_emit_received_events", "ORDER BY",
      "rule 1's order of the events that are not rule 2's backbone: under rule 2 none of them carries a version, and "
      + "under rule 1 the sequence is first by definition; the backbone, in version order, places them (1201)"),
    ("wh_refile_events", "ORDER BY",
      "orders fan-out children moved from several streams onto one: the origin's commit sequence is the only position "
      + "events of different streams share, and a version orders one stream only. The re-sequence then stores the "
      + "target stream by the rule in force"),
    ("_wh_supersedes", "sequences only",
      "which copy of a superseding key is the newer: it is given no versions, and what it decides (the copy kept, the "
      + "slot a key is counted in) is read by the integrity lanes; converting it is tracked apart from #2994"),
  ];

  /// <summary>The functions that decide a stream position by the rule in force: each must read the switch.</summary>
  private static readonly string[] _readsTheRule = [
    "_wh_emit_received_events", "_wh_follows_origin_marks", "wh_received_stream_order_window",
    "wh_resequence_stream_by_rule", "wh_rewind_fan_out_rows_applied_late", "wh_origin_version_ask", "wh_origin_version_ask_among",
    "wh_fill_origin_stream_versions",
  ];

  [Test]
  public async Task NoFunction_OrdersByAnOriginsCommitSequence_AheadOfAKnownOriginStreamVersion_InItsLatestDefinitionAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    await Assert.That(functions.Keys).Contains("_wh_emit_received_events")
      .Because("precondition: the receive chain is among the functions read");
    await Assert.That(functions.Keys).Contains("wh_rewind_fan_out_rows_applied_late");

    var findings = _findings(functions);
    var offenders = findings.Where(f => !_allowed.Any(a => a.Function == f.Function && a.Kind == f.Kind))
      .Select(f => $"{f.Function} ({f.Kind}): {f.Text}").ToList();
    var stale = _allowed.Where(a => !findings.Any(f => f.Function == a.Function && f.Kind == a.Kind))
      .Select(a => $"{a.Function} ({a.Kind})").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("these order one origin's events by commit sequence ahead of a known origin stream version; compare the "
        + "versions first when both carry one (#2994): " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task EveryFunctionThatDecidesAPositionByTheRuleInForce_ReadsTheSwitchAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));

    var blind = _readsTheRule
      .Where(name => !functions.TryGetValue(name, out var body)
        || !(body.Contains("_wh_stream_order_version_first(", StringComparison.Ordinal)
          || body.Contains("wh_stream_order_rule(", StringComparison.Ordinal)))
      .ToList();

    await Assert.That(blind).IsEmpty()
      .Because("each of these decides a stream position and must read the stream order rule in force, or an instance of "
        + "an earlier release and this one would store one stream in two orders: " + string.Join(", ", blind));
  }

  [Test]
  public async Task TheGuard_FlagsEachWayOfPuttingTheSequenceFirst_AndPassesVersionFirstAsync() {
    var functions = _latestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_orders_by_sequence_first() RETURNS void AS $$
        BEGIN
          -- ORDER BY es.origin_commit_sequence, es.origin_stream_version in a comment is not code
          PERFORM 1 FROM __SCHEMA__.wh_event_store es
          ORDER BY es.origin_commit_sequence NULLS LAST, es.origin_stream_version NULLS LAST, es.event_id;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compares_sequence_first() RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store o, __SCHEMA__.wh_event_store se
          WHERE CASE WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                     THEN o.origin_commit_sequence > se.origin_commit_sequence
                     WHEN se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                     THEN o.origin_stream_version > se.origin_stream_version
                     ELSE o.event_id > se.event_id END;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__._wh_never_reads_a_version(p_origin_sequence BIGINT, p_other_origin_sequence BIGINT)
        RETURNS BOOLEAN AS $$
          SELECT p_origin_sequence > p_other_origin_sequence
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compares_version_first() RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store o, __SCHEMA__.wh_event_store se
          WHERE CASE WHEN se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                     THEN o.origin_stream_version > se.origin_stream_version
                     WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                     THEN o.origin_commit_sequence > se.origin_commit_sequence
                     ELSE o.event_id > se.event_id END
          ORDER BY o.origin_stream_version, o.origin_commit_sequence;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reads_a_window_of_the_lane(p_from BIGINT) RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store es WHERE es.origin_commit_sequence >= p_from
          ORDER BY es.origin_commit_sequence;
        END;
        $$ LANGUAGE plpgsql;
        """),
    ]);

    var flagged = _findings(functions).Select(f => $"{f.Function}: {f.Kind}").Order(StringComparer.Ordinal).ToList();

    await Assert.That(flagged).IsEquivalentTo([
      "_wh_never_reads_a_version: sequences only",
      "wh_compares_sequence_first: CASE",
      "wh_orders_by_sequence_first: ORDER BY",
    ]).Because("an order with the sequence ahead of the version, a CASE that compares sequences before versions and a "
      + "function that compares two sequences and reads no version are each flagged; the version first, a window of the "
      + "lane (one sequence against a bound) and a comment are not");
  }

  /// <summary>
  /// The C# that orders a stream: a sort or a comparison keyed on an origin's commit sequence is allowed only where the
  /// rule puts it, by its exact text.
  /// </summary>
  [Test]
  public async Task NoRunnerOrDriver_OrdersAStreamByAnOriginsCommitSequence_OutsideTheRuleAsync() {
    var root = _repositoryRoot();
    string[] trees = [
      "src/Whizbang.Core/Workers", "src/Whizbang.Core/Perspectives", "src/Whizbang.Core/Messaging",
      "src/Whizbang.Data.Postgres", "src/Whizbang.Data.EFCore.Postgres", "src/Whizbang.Data.Dapper.Postgres",
      "src/Whizbang.Data.Dapper.Custom", "src/Whizbang.Data.Dapper.Sqlite", "src/Whizbang.Core/Archival",
    ];
    (string File, string Text, string Reason)[] allowed = [
      ("ReplayEventOrder.cs", "positioned.OrderBy(originSequence)",
        "rule 1, and the order rule 2 keeps for the events without a version (ReplayEventOrder._bySequenceFirst)"),
      ("LastInReplayOrder.cs", "_byOrigin, static e => e.SourceCommitSequence)",
        "rule 1's last event, taken only when the rule in force is rule 1 or the stream carries no version"),
      ("RebuildRowRouting.cs", "candidate.SourceCommitSequence < current.SourceCommitSequence",
        "merges several streams of one origin: a commit sequence is a position across streams, a version is not"),
    ];
    var files = trees.SelectMany(t => Directory.EnumerateFiles(Path.Combine(root, t), "*.cs", SearchOption.AllDirectories))
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .ToList();
    await Assert.That(files.Select(Path.GetFileName)).Contains("ReplayEventOrder.cs")
      .Because("precondition: the scan reads the replay order, or it is not reading what it guards");

    var findings = new List<(string File, string Text)>();
    foreach (var file in files) {
      foreach (var line in await File.ReadAllLinesAsync(file)) {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith('*') && SortsBySequence().IsMatch(line)) {
          findings.Add((Path.GetFileName(file), trimmed));
        }
      }
    }
    var offenders = findings.Where(f => !allowed.Any(a => a.File == f.File && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(f => $"{f.File}: {f.Text}").ToList();
    var stale = allowed.Where(a => !findings.Any(f => f.File == a.File && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(a => $"{a.File}: {a.Text}").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("these order a stream by an origin's commit sequence; order through ReplayEventOrder with the rule in "
        + "force (#2994): " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  // A sort keyed on an origin's commit sequence, two of them compared, or one handed over as a sort key.
  [GeneratedRegex(@"\b(?:OrderBy|OrderByDescending|ThenBy|ThenByDescending)\s*\(\s*(?:originSequence\b|[^;]*?\b(?:Source|Origin)CommitSequence\b)"
    + @"|\b(?:Source|Origin)CommitSequence\s*[<>]=?\s*\w+\.(?:Source|Origin)CommitSequence\b"
    + @"|\bstatic\s+\w+\s*=>\s*\w+\.(?:Source|Origin)CommitSequence\s*\)")]
  private static partial Regex SortsBySequence();

  private sealed record Finding(string Function, string Kind, string Text);

  private static List<Finding> _findings(Dictionary<string, string> functions) {
    var findings = new List<Finding>();
    foreach (var (function, body) in functions) {
      findings.AddRange(_orderBys(body)
        .Where(_sequenceComesFirst)
        .Select(order => new Finding(function, "ORDER BY", order.Trim())));
      findings.AddRange(_cases(body)
        .Where(_comparesSequencesBeforeVersions)
        .Select(@case => new Finding(function, "CASE", @case.Length > 160 ? @case[..160] : @case)));
      if (TwoSequencesCompared().IsMatch(body) && !Version().IsMatch(body)) {
        findings.Add(new Finding(function, "sequences only", TwoSequencesCompared().Match(body).Value));
      }
    }
    return findings;
  }

  private static bool _sequenceComesFirst(string orderBy) {
    var sequence = Sequence().Match(orderBy);
    var version = Version().Match(orderBy);
    return sequence.Success && version.Success && sequence.Index < version.Index;
  }

  // The first branch that compares two events' sequences comes before the first that compares their versions.
  private static bool _comparesSequencesBeforeVersions(string @case) {
    var conditions = When().Split(@case).Skip(1).Select(when => Then().Split(when)[0]).ToList();
    var bySequence = conditions.FindIndex(c => Sequence().Count(c) >= 2);
    var byVersion = conditions.FindIndex(c => Version().Count(c) >= 2);
    return bySequence >= 0 && byVersion >= 0 && bySequence < byVersion;
  }

  // Each ORDER BY's keys: up to the parenthesis that closes its window or subquery, a statement end, or the next clause.
  private static IEnumerable<string> _orderBys(string body) {
    foreach (Match match in OrderBy().Matches(body)) {
      var start = match.Index + match.Length;
      var depth = 0;
      var end = start;
      for (; end < body.Length; end++) {
        var ch = body[end];
        if (ch == '(') {
          depth++;
        } else if (ch == ')' && depth-- == 0) {
          break;
        } else if (ch == ';' || (depth == 0 && EndsAnOrderBy().IsMatch(body, end))) {
          break;
        }
      }
      yield return body[start..end];
    }
  }

  // Every CASE ... END, the inner ones too.
  private static IEnumerable<string> _cases(string body) {
    var open = new Stack<int>();
    foreach (Match token in CaseOrEnd().Matches(body)) {
      if (token.Value.Equals("CASE", StringComparison.OrdinalIgnoreCase)) {
        open.Push(token.Index);
      } else if (open.TryPop(out var start)) {
        yield return body[start..token.Index];
      }
    }
  }

  private static Dictionary<string, string> _latestDefinitions(IEnumerable<(string Name, string Sql)> migrations) =>
    MigrationFunctionBodies.LastWord(migrations.Select(m => (m.Name, LineComment().Replace(m.Sql, ""))))
      .ToDictionary(f => f.Key, f => f.Value.NormalizedBody, StringComparer.Ordinal);

  // The up migrations only: a .down.sql restores an earlier word and is never the latest definition.
  private static IEnumerable<(string Name, string Sql)> _migrations(string directory) =>
    Directory.EnumerateFiles(directory, "*.sql")
      .Where(f => !f.EndsWith(".down.sql", StringComparison.Ordinal))
      .Order(MigrationFileOrder.Instance)
      .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

  private static string _migrationsDirectory() =>
    Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "Migrations");

  /// <summary>The repository root, found by walking up to the directory holding <c>src</c> and <c>tests</c>.</summary>
  private static string _repositoryRoot() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null
        && !(Directory.Exists(Path.Combine(dir.FullName, "src"))
          && Directory.Exists(Path.Combine(dir.FullName, "tests")))) {
      dir = dir.Parent;
    }
    return dir?.FullName
      ?? throw new InvalidOperationException("could not find the repository root, so the guard cannot scan what it guards");
  }
}
