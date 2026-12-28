// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3132: a received stream's order by its origins is decided by one implementation in each language:
/// <c>wh_received_stream_order</c> in SQL and <c>ReplayEventOrder</c> in C#. The re-sequence window once asked its own
/// question (an id above the next one's) while the plan answered another (the origin's commit order), so a stream the plan
/// left in place was marked on every pass. This reads every function's latest definition and the C# that orders a stream,
/// and fails on any other site that decides that order inline: a neighbor inversion read with <c>lag</c> or <c>lead</c>,
/// a ranking by an origin's position, or two events' origin positions compared.
/// </summary>
/// <remarks>
/// <para>
/// The sites are found by what they do, so a new one is covered without being listed. A site that predates the one
/// implementation and decides something else, or decides one arriving event's place on a path where reading its whole
/// stream is not affordable, is allowed only by its exact text and its reason; an allowance that no longer matches fails,
/// so the list cannot go stale.
/// </para>
/// <para>
/// The two implementations are held to each other by
/// <c>ReceivedStreamResequenceSqlTests.TheOrder_InSqlAndInCSharp_AgreeOverGeneratedStreams_UnderBothRulesAsync</c>.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/resequencing-received-streams#the-order</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1391_TheResequenceWindowAsksTheOrderItself.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/ReplayEventOrder.cs</code-under-test>
[Category("Migrations")]
[Category("Shard3")]
public partial class StreamOrderOneImplementationGuardTests {
  /// <summary>The one SQL implementation of a received stream's order.</summary>
  private const string SQL_ORDER = "wh_received_stream_order";

  /// <summary>The one C# implementation, which every C# path that orders a stream by its origins deals through.</summary>
  private const string CSHARP_ORDER = "ReplayEventOrder.cs";

  // An origin position: a column, or a variable or parameter holding one (#3135 audit: 1205 compared against those).
  private const string POSITION = "(?:origin_commit_sequence|origin_stream_version|v_origin_sequence|v_origin_version|p_origin_sequence|p_other_origin_sequence|p_origin_version)";
  private const string CSHARP_POSITION = "(?:Source|Origin)(?:CommitSequence|StreamVersion)";

  // A neighbor's origin position or id read to find an inversion.
  [GeneratedRegex(@"\b(?:lag|lead)\s*\([^)]*?\b(?:origin_commit_sequence|origin_stream_version|event_id|message_id)\b",
    RegexOptions.IgnoreCase)]
  private static partial Regex NeighborRead();

  // Events ranked or walked by an origin's position.
  [GeneratedRegex(@"\bORDER BY\s+[^;)]*?\borigin_(?:commit_sequence|stream_version)\b", RegexOptions.IgnoreCase)]
  private static partial Regex RankedByPosition();

  // Two events' origin positions compared.
  [GeneratedRegex(@"\b" + POSITION + @"\w*\s*[<>]=?\s*[\w.(]*?\b" + POSITION + @"\b", RegexOptions.IgnoreCase)]
  private static partial Regex PositionsCompared();

  // Two ids compared as positions, in any function (#3135 audit: the id guard reads a roster and missed 455 and 761).
  [GeneratedRegex(@"[\w.]*\b(?:event_id|message_id)\s*[<>]=?\s*[\w.]*?(?:event_id|message_id|after_id)\b", RegexOptions.IgnoreCase)]
  private static partial Regex IdsCompared();

  // A position and an id compared as one row value, (position, id) > (position, id): a pairwise placement.
  [GeneratedRegex(@"\(\s*[\w.]*" + POSITION + @"\s*,\s*[\w.]*(?:event_id|message_id)\s*\)\s*[<>]", RegexOptions.IgnoreCase)]
  private static partial Regex PositionAndIdCompared();

  // C#: a sort keyed on an origin's position, two of them compared, or one handed over as a sort key.
  [GeneratedRegex(@"\b(?:OrderBy|OrderByDescending|ThenBy|ThenByDescending|MinBy|MaxBy)\s*\([^;]*?\b" + CSHARP_POSITION + @"\b"
    + @"|\b" + CSHARP_POSITION + @"\s*[<>]=?\s*\w+\." + CSHARP_POSITION + @"\b"
    + @"|\bstatic\s+\w+\s*=>\s*\w+\." + CSHARP_POSITION + @"\b"
    + @"|\b(?:OrderBy|OrderByDescending|ThenBy|ThenByDescending)\s*\(\s*(?:originSequence|originVersion)\b"
    + @"|\b(?:lag|lead)\s*\([^)]*?\b(?:origin_commit_sequence|origin_stream_version|event_id|message_id)\b"
    // #3135 audit: an id read out of a row's JSON and compared as text in SQL a driver builds. #3153: on either side of
    // the comparison, and cast or not; an inequality (<>) orders nothing and is not one.
    + @"|->>\s*'(?:EventId|MessageId)'\s*\)?(?:\s*::\s*\w+)?\s*(?:<(?![>=])|<=|>)"
    + @"|(?:<(?![>=])|<=|(?<!<)>=?)\s*\(*\s*[\w.{}@]*->>\s*'(?:EventId|MessageId)'",
    RegexOptions.IgnoreCase)]
  private static partial Regex CSharpOrders();

  [GeneratedRegex(@"--[^\r\n]*")]
  private static partial Regex LineComment();

  /// <summary>SQL sites allowed by exact text: the function, the text, and why it is not a second order.</summary>
  private static readonly (string Function, string Text, string Reason)[] _allowedSql = [
    ("_wh_emit_received_events", "se.origin_stream_version < applied.origin_stream_version",
      "#3165: a filter only. The receive chain screens each arriving event against the events its perspectives already "
      + "applied, from the cursor's origin marks, on the inbox path where reading the whole stream per event is not "
      + "affordable. On complete marks it misses no straggler (an incomplete cursor's screen, which compares with the last "
      + "applied event alone, can; a follow-up of #3165), and every event it flags is confirmed against " + SQL_ORDER
      + " before it is declared one (TheReceiveChain_ConfirmsEveryFlaggedStraggler_ThroughTheOneOrderAsync)"),
    ("_wh_emit_received_events", "se.origin_commit_sequence < applied.origin_commit_sequence",
      "the same screen, by the commit sequences where either event carries no version; confirmed the same way"),
    ("_wh_emit_received_events", "o.origin_stream_version > se.origin_stream_version",
      "the receive chain places one arriving event before the first stored event of its origin it precedes"),
    ("_wh_emit_received_events", "o.origin_commit_sequence > se.origin_commit_sequence",
      "the same placement, by the commit sequences where either event carries no version"),
    ("_wh_emit_received_events", "p.message_id > k.place_message_id",
      "the receive placement's last resort for an event without an origin position, after the positions and versions "
      + "(StreamOrderNeverByIdGuardTests allows it for the same reason)"),
    ("_wh_emit_received_events", "p.message_id > r.place_message_id", "the same, under rule 2"),
    // 1512 (#3216): an applied event without a position is compared as the whole of its 80-bit prefix.
    ("_wh_emit_received_events", "o.event_id >= spf.floor_event_id",
      "the same, for the straggler screen, which the one order confirms (#3165)"),
    ("_wh_emit_received_events", "o.event_id >= spf.low_floor_event_id",
      "1512 (#3216): the same screen, for an applied event without a position against a newcomer without one"),
    ("_wh_emit_received_events", "o.event_id > sp.low_event_id",
      "1491 (#3216): the same screen for a newcomer without a position, against the lower of its own id and its "
      + "composite's; the one order confirms"),
    ("wh_continue_outbox_streams", "o.message_id <= ow.o_after_id",
      "an outbox continuation's lease boundary: the rows this instance leased in this pass, up to the id it claimed "
      + "through; it decides no received stream's order"),
    ("wh_settle_id_ordered_rewind_flags", "te.event_id < c.last_event_id",
      "recognizes the flags the retired id-order rule raised, so it reads the id as that rule did, to settle them"),
    ("wh_origin_version_ask", "ORDER BY es.origin_commit_sequence LIMIT v_bound",
      "a keyset walk over one origin's events across every stream: a page boundary, never a stream's order"),
    ("wh_origin_version_ask_among", "ORDER BY es.origin_commit_sequence LIMIT v_bound",
      "the same keyset walk, among the origins asked"),
    ("prune_ancient_ephemeral_pointers", "ORDER BY h.origin_commit_sequence LIMIT c_head_probe",
      "a bounded look above one origin's position, across every stream, for any settled event: whether a lane keeps its head "
      + "without a pointer (#3354), never a stream's order"),
    ("wh_prefix_cut_snapshots", "later.event_id > c.last_event_id",
      "#3357: a filter only, beside the version. A cursor may stand on either of two applied events, one with the higher version "
      + "and one with the higher id, so an event counts as unread only past it by both; by one alone a cut would wait forever. "
      + "It places no event (PrefixCutSnapshotSqlTests.AnEventAfterTheCursorInOneOrderOnly_IsNotBehindAsync)"),
    ("wh_refile_events", "ORDER BY es.origin_commit_sequence NULLS LAST",
      "orders fan-out children moved from several streams onto one by the only position they share; the re-sequence "
      + "then stores the target stream by the one order"),
    ("_wh_supersedes", "p_origin_sequence > p_other_origin_sequence",
      "which copy of a superseding key is the newer: given no versions, and read by the integrity lanes; converting it is "
      + "tracked apart (OriginVersionBeforeSequenceGuardTests allows it for the same reason)"),
    ("wh_verified_placement_candidates", "ELSE n.origin_stream_version",
      "finds the stored neighbors of one event being verified, by the version or origin version it carries: a lookup, "
      + "never a stream's order"),
    ("wh_legacy_composite_children", "ORDER BY r.origin_service_id, r.origin_commit_sequence, r.event_id",
      "the legacy-child identification (#3184) numbers the rows of a bounded, index-backed read so it can stop at its "
      + "row bound and report truncation: paging over the placed-child record, never a stream's order"),
    ("wh_legacy_composite_children", "ORDER BY p.origin_service_id, p.origin_commit_sequence",
      "the same bounded read's index order (wh_placed_child_origin_ids by origin and position), for paging"),
    ("wh_legacy_composite_children", "r.event_type, r.origin_commit_sequence, r.event_id",
      "the same paging, over the integrity exclusions read (by origin, state, type and position)"),
    ("wh_legacy_composite_children", "x.event_type, x.origin_commit_sequence",
      "the same bounded read's index order over the integrity exclusions, for paging"),
  ];

  /// <summary>C# sites allowed by exact text: the file, the text, and why it is not a second order.</summary>
  private static readonly (string File, string Text, string Reason)[] _allowedCSharp = [
    ("LastInReplayOrder.cs", "_lastVersioned, static e => e.SourceStreamVersion.GetValueOrDefault())",
      "the last event in ReplayEventOrder's order, found without materializing the stream; held to ReplayEventOrder by "
      + "LastInReplayOrderVersionFirstTests.OverManyRandomStreams_WhenItNamesAnEvent_ItIsTheOneAFullReplayFoldsLastAsync"),
    ("LastInReplayOrder.cs", "_byOrigin, static e => e.SourceCommitSequence)",
      "the same incremental last event, under rule 1"),
    ("RebuildRowRouting.cs", "candidate.SourceCommitSequence < current.SourceCommitSequence",
      "merges several streams of one origin onto one row: a commit sequence is a position across streams, and each "
      + "stream was ordered by ReplayEventOrder before the merge"),
  ];

  [Test]
  public async Task NoSqlFunction_DecidesAReceivedStreamsOrderInline_OutsideTheOneImplementationAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    await Assert.That(functions.Keys).Contains(SQL_ORDER).Because("precondition: the one implementation is defined");
    await Assert.That(functions.Keys).Contains("_wh_emit_received_events")
      .Because("precondition: the receive chain is among the functions read");

    var findings = _sqlFindings(functions);
    var offenders = findings.Where(f => !_allowedSql.Any(a => a.Function == f.Function && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(f => $"{f.Function}: {f.Text}").ToList();
    var stale = _allowedSql.Where(a => !findings.Any(f => f.Function == a.Function && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(a => $"{a.Function}: {a.Text}").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because($"these decide a received stream's order inline; read {SQL_ORDER} instead: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheWindowAndThePlan_BothReadTheOneImplementationAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    var resequencer = await File.ReadAllTextAsync(
      Path.Combine(_repositoryRoot(), "src", "Whizbang.Data.Postgres", "PostgresReceivedStreamResequencer.cs"));

    await Assert.That(functions["wh_received_stream_order_window"]).Contains($"{SQL_ORDER}(")
      .Because("the window marks a stream when the one implementation would move one of its events");
    await Assert.That(resequencer).Contains($"{SQL_ORDER}(")
      .Because("the plan is the one implementation's moves, so it cannot disagree with the window");
  }

  /// <summary>
  /// #3154: whether a fan-out follows the point a row took its key is one rule, by commit sequences alone: the live
  /// lookup reads <c>wh_collective_follows_start</c> and the replay <c>CollectiveReplayStart.FollowsStart</c>, held to
  /// each other by <c>CollectiveFollowsStartAgreementTests</c>. Neither compares ids (the id checks above and
  /// <c>StreamOrderSourceGuardTests</c> allow no site for them).
  /// </summary>
  [Test]
  public async Task TheMissedFanOutLookup_ReadsTheOneFollowsRuleAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));
    var start = await File.ReadAllTextAsync(
      Path.Combine(_repositoryRoot(), "src", "Whizbang.Core", "Perspectives", "CollectiveReplayStart.cs"));

    await Assert.That(functions["wh_rewind_row_fan_outs_missed"]).Contains("wh_collective_follows_start(")
      .Because("the lookup decides \"after the key\" by the one SQL rule");
    await Assert.That(functions["wh_rewind_row_fan_outs_missed"]).DoesNotContain("> k.after_id")
      .Because("no id is compared as an order");
    await Assert.That(start).Contains("=> FollowsStart(NamesAStart, StartSequence, localCommitSequence)")
      .Because("the replay decides it by the one C# rule");
  }

  /// <summary>
  /// #3165: the receive chain's straggler test is allowed above as a screen only, so the chain must confirm what it
  /// flags through the one order; this fails if the confirmation is removed and the screen decides alone again.
  /// </summary>
  [Test]
  public async Task TheReceiveChain_ConfirmsEveryFlaggedStraggler_ThroughTheOneOrderAsync() {
    var functions = _latestDefinitions(_migrations(_migrationsDirectory()));

    await Assert.That(functions["_wh_emit_received_events"]).Contains($"{SQL_ORDER}(")
      .Because("an event the straggler screen flags is a straggler only when the one order moves it");
  }

  [Test]
  public async Task NoCSharpPath_OrdersAStreamByItsOrigins_OutsideTheOneImplementationAsync() {
    var root = _repositoryRoot();
    string[] trees = [
      "src/Whizbang.Core/Workers", "src/Whizbang.Core/Perspectives", "src/Whizbang.Core/Messaging",
      "src/Whizbang.Data.Postgres", "src/Whizbang.Data.EFCore.Postgres", "src/Whizbang.Data.Dapper.Postgres",
      "src/Whizbang.Data.Dapper.Custom", "src/Whizbang.Data.Dapper.Sqlite", "src/Whizbang.Core/Archival",
    ];
    var files = trees.SelectMany(t => Directory.EnumerateFiles(Path.Combine(root, t), "*.cs", SearchOption.AllDirectories))
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .ToList();
    await Assert.That(files.Select(Path.GetFileName)).Contains(CSHARP_ORDER)
      .Because("precondition: the scan reads the replay order, or it is not reading what it guards");

    var findings = new List<(string File, string Text)>();
    foreach (var file in files.Where(f => Path.GetFileName(f) != CSHARP_ORDER)) {
      findings.AddRange(_csharpFindings(Path.GetFileName(file), await File.ReadAllLinesAsync(file)));
    }
    var offenders = findings.Where(f => !_allowedCSharp.Any(a => a.File == f.File && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(f => $"{f.File}: {f.Text}").ToList();
    var stale = _allowedCSharp.Where(a => !findings.Any(f => f.File == a.File && f.Text.Contains(a.Text, StringComparison.Ordinal)))
      .Select(a => $"{a.File}: {a.Text}").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because($"these order a stream by its origins outside {CSHARP_ORDER}; deal through it: " + string.Join(" | ", offenders));
    await Assert.That(stale).IsEmpty()
      .Because("these allowances match nothing any more; remove them: " + string.Join(" | ", stale));
  }

  [Test]
  public async Task TheGuard_FlagsEachWayOfDecidingTheOrderInline_AndPassesTheOneImplementationAsync() {
    var functions = _latestDefinitions([
      ("001_a.sql", """
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_inversion_by_id(p_stream UUID) RETURNS BOOLEAN AS $$
          -- lag(es.event_id) in a comment is not code
          SELECT bool_or(x.prev_id > x.event_id)
          FROM (SELECT es.event_id, lag(es.event_id) OVER (ORDER BY es.version) AS prev_id FROM __SCHEMA__.wh_event_store es) x
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_ranks_by_sequence(p_stream UUID) RETURNS void AS $$
        BEGIN
          PERFORM row_number() OVER (ORDER BY es.origin_commit_sequence) FROM __SCHEMA__.wh_event_store es;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compares_versions(p_stream UUID) RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store a, __SCHEMA__.wh_event_store b
          WHERE a.origin_stream_version > b.origin_stream_version;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_places_one_against_another(p_event UUID) RETURNS void AS $$
        DECLARE
          v_origin_sequence BIGINT;
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store es
          WHERE (es.origin_commit_sequence, es.event_id) > (v_origin_sequence, p_event);
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_compares_ids(p_after UUID) RETURNS void AS $$
        BEGIN
          PERFORM 1 FROM __SCHEMA__.wh_event_store es, __SCHEMA__.wh_event_store o WHERE o.event_id > es.event_id;
        END;
        $$ LANGUAGE plpgsql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_reads_the_order(p_stream UUID) RETURNS BOOLEAN AS $$
          SELECT EXISTS (SELECT 1 FROM __SCHEMA__.wh_received_stream_order(p_stream, TRUE) o
                         WHERE o.ordered_version <> o.stored_version)
        $$ LANGUAGE sql;
        CREATE OR REPLACE FUNCTION __SCHEMA__.wh_received_stream_order(p_stream UUID, p_rule BOOLEAN) RETURNS void AS $$
        BEGIN
          PERFORM row_number() OVER (ORDER BY es.origin_commit_sequence) FROM __SCHEMA__.wh_event_store es;
        END;
        $$ LANGUAGE plpgsql;
        """),
    ]);
    string[] csharp = [
      "var a = events.OrderBy(e => e.SourceCommitSequence).ToList();",
      "var b = x.OriginStreamVersion > y.OriginStreamVersion;",
      "_best = _atLeast(envelope, _best, static e => e.SourceStreamVersion) ? envelope : _best;",
      "var c = items.OrderBy(originVersion).ToList();",
      "const string Sql = \"SELECT lag(es.event_id) OVER (ORDER BY es.version) FROM wh_event_store es\";",
      "var e = $\"{incoming}->>'EventId' >= {table}.metadata->>'EventId'\";",
      "var f = $\"{table}.metadata->>'CommitSequence' IS NULL OR x.id < ({incoming}->>'EventId')::uuid\";",
      "var g = $\"({incoming}->>'MessageId')::uuid > s.event_id\";",
      "// events.OrderBy(e => e.SourceCommitSequence) is how a comment reads",
      "var d = events.OrderBy(e => e.LocalStreamVersion).ToList();",
      "var h = $\"{table}.metadata->>'EventId' IS NULL OR wb.event_id = ({incoming}->>'EventId')::uuid\";",
      "var i = $\"AND (t.metadata->>'EventId')::uuid <> {key} AND {key} <> (t.metadata->>'MessageId')::uuid\";",
    ];

    var sqlFlagged = _sqlFindings(functions).Select(f => f.Function).Distinct().Order(StringComparer.Ordinal).ToList();
    var csharpFlagged = _csharpFindings("Probe.cs", csharp).Select(f => f.Text).ToList();

    await Assert.That(sqlFlagged).IsEquivalentTo(
      ["wh_compares_ids", "wh_compares_versions", "wh_inversion_by_id", "wh_places_one_against_another", "wh_ranks_by_sequence"])
      .Because("a neighbor inversion, a ranking by an origin position, two positions compared and a position and an id "
        + "compared as one row value against a variable, and two ids compared, are each flagged; a function that reads the one implementation, "
        + "the implementation itself and a comment are not");
    await Assert.That(csharpFlagged).IsEquivalentTo([csharp[0], csharp[1], csharp[2], csharp[3], csharp[4], csharp[5], csharp[6], csharp[7]],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a sort on an origin position, two compared, one handed over as a key, a delegate sort key, a neighbor "
        + "read in SQL text and ids compared as JSON text (#3153: on the right of the comparison too, and cast) are each "
        + "flagged; a sort by the local version, a comment and an id matched for equality or inequality are not");
  }

  private sealed record Finding(string Function, string Text);

  private static List<Finding> _sqlFindings(Dictionary<string, string> functions) {
    var findings = new List<Finding>();
    foreach (var (function, body) in functions.Where(f => f.Key != SQL_ORDER)) {
      foreach (var pattern in new[] { NeighborRead(), RankedByPosition(), PositionsCompared(), PositionAndIdCompared(), IdsCompared() }) {
        foreach (Match match in pattern.Matches(body)) {
          var start = Math.Max(0, match.Index - 40);
          var end = Math.Min(body.Length, match.Index + match.Length + 40);
          findings.Add(new Finding(function, body[start..end]));
        }
      }
    }
    return findings;
  }

  private static IEnumerable<(string File, string Text)> _csharpFindings(string file, IReadOnlyList<string> lines) {
    foreach (var line in lines) {
      var trimmed = line.TrimStart();
      if (!trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith('*') && CSharpOrders().IsMatch(line)) {
        yield return (file, trimmed);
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
