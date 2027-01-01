// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2518 (rounds 9 and 10): each feature that waits for the whole fleet gates on a heartbeat marker of its own. #2625 and
/// #2518 both raised <c>stored_form_level</c> from 1 to 2, git merged the identical edits without a conflict, and a mixed
/// fleet could have opened the strong-id gate for instances that cannot read the new form. A marker one feature owns cannot
/// collide that way, and a release that carries one feature never claims another. <c>stored_form_level</c> is frozen at 2,
/// with the two features already on it.
/// </summary>
/// <remarks>
/// <see cref="_owners"/> names the feature behind every marker level a migration gates on, and the migration files that
/// hold its gate. <see cref="_problemsIn"/> reads one file: every gate in it must be declared for that file, so a later
/// migration that reads another feature's marker fails even while its own marker is read elsewhere in the file, and every
/// mention of a <c>..._level</c> marker must be part of a form the reader recognizes (a numeric gate, its
/// <c>jsonb_typeof</c> guard, or a reported column). The reader looks for the name, not for the operators around it
/// (#2717), so a spelling nobody thought of (a subscript, a function, a containment, a JSON path, dynamic SQL) fails too.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Messaging/HeartbeatRequest.cs</code-under-test>
/// <docs>fundamentals/identity/whizbang-ids#stored-form</docs>
[Category("Unit")]
public partial class HeartbeatMarkerGateGuardTests {
  private sealed record Gate(string Marker, int Level, string Feature, string[] Files);

  private const string STRONG_ID_MIGRATION = "562_StrongIdsStoredAsUuidStrings.sql";

  /// <summary>Every marker level a migration gates on, the one feature it belongs to, and the files that hold its gate.</summary>
  private static readonly Gate[] _owners = [
    new(HeartbeatRequest.STORED_FORM_LEVEL_KEY, 1, "#2323 stored metadata trim",
      ["537_StoredMetadataLeavesOutWhatTheRowHolds.sql"]),
    new(HeartbeatRequest.STORED_FORM_LEVEL_KEY, 2, "#2625 packed vectors", [
      "720_VectorEventBodiesArePackedOnceEveryInstanceReadsThem.sql",
      "750_StoredVectorHistoryIsPackedAndCanBeUnpackedForADowngrade.sql",
      "750_StoredVectorHistoryIsPackedAndCanBeUnpackedForADowngrade.down.sql"]),
    new(HeartbeatRequest.PARTITION_OWNERSHIP_LEVEL_KEY, 1, "#2555 partition ownership by map",
      ["565_PartitionsAreOwnedByThePublishedMap.sql"]),
    new(HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, 1, "#2518 strong ids stored as UUID strings", [STRONG_ID_MIGRATION]),
    new(HeartbeatRequest.READ_CONTRACT_LEVEL_KEY, 1, "#2773 read contracts",
      ["898_AReadModelsNameIsItsReadContract.sql"]),
    new(HeartbeatRequest.STREAM_ORDER_LEVEL_KEY, 1, "#2994 stream order rule 2",
      ["1200_AStreamIsOrderedByTheRuleEveryInstanceHasReached.sql",
       "1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.sql",
       "1207_AReleaseBeforeTheStreamOrderSwitchStandsDownOnceItOpens.down.sql"]),
    new(HeartbeatRequest.PERSPECTIVE_LIVES_LEVEL_KEY, 1, "#3063 perspective record lives",
      ["1350_APerspectiveRecordHasLives.sql"]),
    new(HeartbeatRequest.COLLECTIVE_STAMPING_LEVEL_KEY, 1, "#3028 collective stamping",
      ["1352_ACollectiveApplyStampsTheRecordsItReaches.sql"]),
  ];

  /// <summary>A marker a migration reads only to report it, never to gate on: the feature it belongs to and its files.</summary>
  private sealed record Report(string Marker, string Feature, string[] Files);

  private const string INTEGRITY_LEVEL_MIGRATION = "1338_EachLiveInstanceIsCountedByTheIntegrityLevelItAnnounces.sql";

  /// <summary>
  /// #3087: every marker a migration reads only to report (a guard or a reported column, never a gate), and the files that
  /// read it. A reported marker is no feature's switch: a gate on it is not declared in <see cref="_owners"/>, so it fails.
  /// </summary>
  private static readonly Report[] _reported = [
    new(HeartbeatRequest.INTEGRITY_LEVEL_KEY, "#3087 integrity capability level", [INTEGRITY_LEVEL_MIGRATION]),
  ];

  /// <summary>The marker shared before this rule; the features already on it stay, and no other joins them.</summary>
  private static readonly string[] _frozenSharedMarkerFeatures = ["#2323 stored metadata trim", "#2625 packed vectors"];

  /// <summary>Names ending in <c>_level</c> that migrations write in a string and that are no marker, spelled exactly.</summary>
  private static readonly string[] _otherNamesInStrings =
    ["sql_log_level", "wh_record_service_integrity_level", "wh_integrity_instances_by_level"];

  /// <summary>A function that turns a document's keys into columns, so a bare name can read a key.</summary>
  [GeneratedRegex(@"\b(?:jsonb?_to_record(?:set)?|jsonb?_populate_record(?:set)?|json_table)\s*\(", RegexOptions.IgnoreCase)]
  private static partial Regex _keysAsColumns();

  /// <summary>A whole name ending in <c>_level</c>, wherever it is written.</summary>
  [GeneratedRegex(@"(?<![a-z0-9_])[a-z0-9_]*_level(?![a-z0-9_])", RegexOptions.IgnoreCase)]
  private static partial Regex _anyLevelName();

  /// <summary>A comment or a string literal, whichever starts first, so neither is looked for inside the other.</summary>
  [GeneratedRegex(@"--[^\n]*|/\*.*?\*/|'(?:[^']|'')*'", RegexOptions.Singleline)]
  private static partial Regex _commentOrString();

  /// <summary>A <c>COMMENT ON</c> statement, whose text describes and never reads.</summary>
  [GeneratedRegex(@"\bCOMMENT\s+ON\s(?:[^';]|'(?:[^']|'')*')*;", RegexOptions.IgnoreCase)]
  private static partial Regex _commentOn();

  /// <summary>Every marker a heartbeat writes: the numbers in its metadata whose key ends in <c>_level</c>.</summary>
  private static readonly HashSet<string> _markers = _heartbeatMarkers();

  private static HashSet<string> _heartbeatMarkers() {
    using var heartbeat = JsonDocument.Parse(new HeartbeatRequest(Guid.Empty, "svc", "host", 1).MetadataJson());
    return [.. heartbeat.RootElement.EnumerateObject().Select(p => p.Name).Where(n => n.EndsWith("_level", StringComparison.Ordinal))];
  }

  /// <summary>The SQL that runs: every comment and <c>COMMENT ON</c> blanked, each character and line where it was.</summary>
  private static string _withoutComments(string sql) {
    static string blank(Match m) => string.Concat(m.Value.Select(c => c == '\n' ? '\n' : ' '));
    return _commentOn().Replace(_commentOrString().Replace(sql, m => m.Value[0] == '\'' ? m.Value : blank(m)), blank);
  }

  /// <summary>
  /// Every mention of a marker in SQL without comments: a name ending in <c>_level</c> inside a string, unless it is a
  /// known name of something else; and a marker's bare name where a document's keys become columns. Elsewhere a bare name
  /// is a column or a variable of its own, which can hold a marker only through one of those two.
  /// </summary>
  private static IEnumerable<Match> _mentionsIn(string sql) {
    var strings = _commentOrString().Matches(sql);
    var keysAsColumns = _keysAsColumns().IsMatch(sql);
    return _anyLevelName().Matches(sql).Where(name =>
      strings.Any(s => s.Index < name.Index && name.Index < s.Index + s.Length)
        ? !_otherNamesInStrings.Contains(name.Value, StringComparer.Ordinal)
        : keysAsColumns && _markers.Contains(name.Value));
  }

  /// <summary>A numeric gate: <c>(x.metadata -&gt;&gt; 'key')::NUMERIC &gt;= n</c>.</summary>
  [GeneratedRegex(@"\(\s*[a-z_.]*metadata\s*->>\s*'([a-z_]+_level)'\s*\)\s*::\s*NUMERIC\s*>=\s*(\d+)", RegexOptions.IgnoreCase)]
  private static partial Regex _numericGate();

  /// <summary>A gate's guard: <c>jsonb_typeof(x.metadata -&gt; 'key') = 'number'</c>.</summary>
  [GeneratedRegex(@"jsonb_typeof\(\s*[a-z_.]*metadata\s*->\s*'([a-z_]+_level)'\s*\)\s*=\s*'number'", RegexOptions.IgnoreCase)]
  private static partial Regex _typeGuard();

  /// <summary>A reported column: the key read as text as the last column before <c>FROM</c>, never compared.</summary>
  [GeneratedRegex(@"[a-z_.]*metadata\s*->>\s*'([a-z_]+_level)'\s*\n\s*FROM\b", RegexOptions.IgnoreCase)]
  private static partial Regex _reportedColumn();

  private static string _migrationsDirectory() => Path.GetFullPath(Path.Combine(
    AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Whizbang.Data.Postgres", "Migrations"));

  private static async Task<Dictionary<string, string>> _migrationsAsync() {
    var files = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var path in Directory.GetFiles(_migrationsDirectory(), "*.sql").Order(MigrationFileOrder.Instance)) {
      files[Path.GetFileName(path)] = await File.ReadAllTextAsync(path);
    }
    return files;
  }

  private static int _int(Group group) => int.Parse(group.Value, System.Globalization.CultureInfo.InvariantCulture);

  /// <summary>The gates one file holds, as (marker, level).</summary>
  private static IEnumerable<(string Marker, int Level)> _gatesIn(string sql) =>
    _numericGate().Matches(sql).Select(m => (m.Groups[1].Value, _int(m.Groups[2])));

  /// <summary>
  /// What is wrong with one migration file: a gate not declared for it, a guard or reported column of a marker the file is
  /// not declared to gate on, or a mention of a <c>..._level</c> marker in no form the reader recognizes.
  /// </summary>
  private static List<string> _problemsIn(string file, string text) {
    var problems = new List<string>();
    var sql = _withoutComments(text);
    var declared = _owners.Where(o => o.Files.Contains(file, StringComparer.Ordinal)).ToList();
    var reported = _reported.Where(r => r.Files.Contains(file, StringComparer.Ordinal)).ToList();
    foreach (var (marker, level) in _gatesIn(sql)) {
      if (!declared.Any(o => o.Marker == marker && o.Level == level)) {
        problems.Add($"{file}: gates on {marker} >= {level}, which is not declared for this file");
      }
    }
    var recognized = new List<(int Start, int End)>();
    foreach (var (form, regex) in new[] { ("gate", _numericGate()), ("guard", _typeGuard()), ("reported column", _reportedColumn()) }) {
      foreach (Match m in regex.Matches(sql)) {
        recognized.Add((m.Index, m.Index + m.Length));
        if (form != "gate" && !declared.Any(o => o.Marker == m.Groups[1].Value) && !reported.Any(r => r.Marker == m.Groups[1].Value)) {
          problems.Add($"{file}: a {form} of {m.Groups[1].Value}, which this file is not declared to gate on or report");
        }
      }
    }
    foreach (var mention in _mentionsIn(sql).Where(m => !recognized.Any(r => r.Start <= m.Index && m.Index < r.End))) {
      var start = sql.LastIndexOf('\n', mention.Index) + 1;
      var end = sql.IndexOf('\n', mention.Index);
      var line = sql.AsSpan(0, start).Count('\n') + 1;
      problems.Add($"{file}:{line}: reads {mention.Value} in a form the guard does not recognize: "
        + $"'{(end < 0 ? sql[start..] : sql[start..end]).Trim()}'");
    }
    return problems;
  }

  [Test]
  public async Task TheGuard_ReadsTheRealGatesAsync() {
    var files = await _migrationsAsync();

    await Assert.That(files.Count(f => _gatesIn(f.Value).Any())).IsGreaterThanOrEqualTo(6)
      .Because("a guard over no gates proves nothing");
    await Assert.That(_gatesIn(files[STRONG_ID_MIGRATION])).Contains((HeartbeatRequest.STRONG_ID_DOCUMENT_LEVEL_KEY, 1));
  }

  [Test]
  public async Task EveryMigration_GatesOnlyOnTheMarkersDeclaredForIt_InFormsTheGuardRecognizesAsync() {
    var files = await _migrationsAsync();

    var problems = files.SelectMany(f => _problemsIn(f.Key, f.Value)).ToList();
    var unheld = _owners.SelectMany(o => o.Files
        .Where(f => !files.TryGetValue(f, out var sql) || !_gatesIn(sql).Contains((o.Marker, o.Level)))
        .Select(f => $"{o.Marker} {o.Level} ({o.Feature}) is declared for {f}, which holds no such gate"))
      .ToList();

    var unread = _reported.SelectMany(r => r.Files
        .Where(f => !files.TryGetValue(f, out var sql) || !_reportsIn(sql).Contains(r.Marker))
        .Select(f => $"{r.Marker} ({r.Feature}) is declared as reported in {f}, which reports no such marker"))
      .ToList();

    await Assert.That(problems).IsEmpty();
    await Assert.That(unheld).IsEmpty().Because("a declaration names the files whose gate it is");
    await Assert.That(unread).IsEmpty().Because("a reported marker's declaration names the files that read it");
  }

  /// <summary>The markers one file reads as a reported column.</summary>
  private static HashSet<string> _reportsIn(string sql) =>
    [.. _reportedColumn().Matches(sql).Select(m => m.Groups[1].Value)];

  /// <summary>
  /// #3087: <c>integrity_level</c> is reported per instance and counted by level, never a switch. The migration that counts
  /// it reads it in a form the guard recognizes; a gate on it fails, because no feature declares one; and its read in a
  /// file not declared to report it fails too.
  /// </summary>
  [Test]
  public async Task AReportedMarker_IsReadOnlyWhereDeclared_AndNeverGatedOnAsync() {
    var files = await _migrationsAsync();
    await Assert.That(files.ContainsKey(INTEGRITY_LEVEL_MIGRATION)).IsTrue()
      .Because("the migration that counts the live instances by level reads the marker");
    var sql = files[INTEGRITY_LEVEL_MIGRATION];
    await Assert.That(_reportsIn(sql)).Contains(HeartbeatRequest.INTEGRITY_LEVEL_KEY);
    await Assert.That(_problemsIn(INTEGRITY_LEVEL_MIGRATION, sql)).IsEmpty();

    var gated = _problemsIn(INTEGRITY_LEVEL_MIGRATION,
      sql + "\nSELECT count(*) FROM wh_service_instances si WHERE (si.metadata ->> 'integrity_level')::NUMERIC >= 1;");
    var elsewhere = _problemsIn(STRONG_ID_MIGRATION, sql);

    await Assert.That(gated).Contains(p => p.Contains("integrity_level >= 1, which is not declared for this file", StringComparison.Ordinal))
      .Because("a reported marker is no feature's switch; a gate on it must be declared as one");
    await Assert.That(elsewhere).Contains(p => p.Contains("a reported column of integrity_level", StringComparison.Ordinal))
      .Because("a file not declared to report the marker may not read it");
    await Assert.That(_reported.Where(r => _owners.Any(o => o.Marker == r.Marker)).Select(r => r.Marker).ToList()).IsEmpty()
      .Because("a marker is either a feature's switch or a reported value, never both");
  }

  /// <summary>Every reported marker is one every heartbeat writes, as a number, so a reader always finds it.</summary>
  [Test]
  public async Task TheHeartbeat_AnnouncesEveryReportedMarker_AsANumberAsync() {
    using var heartbeat = JsonDocument.Parse(new HeartbeatRequest(Guid.Empty, "svc", "host", 1).MetadataJson());

    var missing = _reported.Where(r => !heartbeat.RootElement.TryGetProperty(r.Marker, out var v) || v.ValueKind != JsonValueKind.Number)
      .Select(r => r.Marker).ToList();

    await Assert.That(missing).IsEmpty();
  }

  /// <summary>
  /// Round 10: the collision this guard exists for, made in the strong-id migration's latch alone. The file still reads its
  /// own marker in its other two functions, so a guard that only asked whether each gate is declared somewhere passed it.
  /// </summary>
  [Test]
  public async Task AStrongIdGateThatReadsTheStoredFormLevel_IsFound_EvenBesideItsOwnMarkerAsync() {
    var sql = (await _migrationsAsync())[STRONG_ID_MIGRATION];
    var gate = sql.IndexOf("CREATE OR REPLACE FUNCTION __SCHEMA__.wh_strong_id_document_gate()", StringComparison.Ordinal);
    var body = sql.IndexOf("$$ LANGUAGE", gate, StringComparison.Ordinal);
    var latch = sql[gate..body]
      .Replace("'strong_id_document_level'", "'stored_form_level'", StringComparison.Ordinal)
      .Replace("::NUMERIC >= 1", "::NUMERIC >= 2", StringComparison.Ordinal);
    await Assert.That(latch).Contains("(si.metadata ->> 'stored_form_level')::NUMERIC >= 2")
      .Because("the mutation must reach the latch, or the test proves nothing");

    var problems = _problemsIn(STRONG_ID_MIGRATION, sql[..gate] + latch + sql[body..]);

    await Assert.That(problems).Contains(p => p.Contains("stored_form_level >= 2, which is not declared for this file", StringComparison.Ordinal));
  }

  /// <summary>A marker read in a spelling the guard does not parse fails it, rather than passing unseen.</summary>
  [Test]
  [Arguments("AND (si.metadata->>'stored_form_level')::int >= 2")]
  [Arguments("AND (si.metadata #>> '{strong_id_document_level}')::NUMERIC >= 1")]
  [Arguments("AND si.metadata ? 'partition_ownership_level'")]
  [Arguments("AND (si.metadata['stored_form_level'])::int >= 2")]
  [Arguments("AND jsonb_extract_path_text(si.metadata, 'stored_form_level')::int >= 2")]
  [Arguments("AND si.metadata @> '{\"stored_form_level\": 2}'")]
  [Arguments("AND si.metadata @? '$.stored_form_level ? (@ >= 2)'")]
  [Arguments("AND si.metadata ?| ARRAY['strong_id_document_level']")]
  [Arguments("AND (SELECT m.stored_form_level FROM jsonb_to_record(si.metadata) AS m(stored_form_level INTEGER)) >= 2")]
  [Arguments("AND (si.metadata ->> ('stored_form' || '_level'))::NUMERIC >= 2")]
  [Arguments("AND (si.metadata ->> 'a_marker_no_heartbeat_writes_level')::int >= 1")]
  [Arguments("AND (si.metadata ->> 'strong_id_document_level')::NUMERIC > 0")]
  public async Task AMarkerReadTheGuardCannotParse_FailsItAsync(string read) {
    var problems = _problemsIn(STRONG_ID_MIGRATION, $"SELECT count(*) FROM wh_service_instances si WHERE true {read};");

    await Assert.That(problems).Contains(p => p.Contains("in a form the guard does not recognize", StringComparison.Ordinal));
  }

  /// <summary>A marker spelled inside dynamic SQL is a mention like any other.</summary>
  [Test]
  public async Task AMarkerReadInDynamicSql_FailsTheGuardAsync() {
    var problems = _problemsIn(STRONG_ID_MIGRATION,
      "DO $do$ BEGIN EXECUTE format('SELECT 1 FROM %I WHERE (metadata ->> ''stored_form_level'')::NUMERIC >= 2', t); END $do$;");

    await Assert.That(problems).Contains(p => p.Contains("in a form the guard does not recognize", StringComparison.Ordinal));
  }

  /// <summary>
  /// Text about a marker is not a read of one: a comment, a <c>COMMENT ON</c>, and a name that only ends in
  /// <c>_level</c> pass. A quote inside a comment, or <c>--</c> inside a string, does not hide the read after it.
  /// </summary>
  [Test]
  public async Task TextAboutAMarker_IsNoRead_AndHidesNoneAsync() {
    const string text = """
      -- an instance's stored_form_level says what it reads
      /* 'stored_form_level' */
      COMMENT ON FUNCTION f() IS 'opens when stored_form_level >= 2; '
        'every instance''s row says so';
      SELECT log_level, p_level FROM wh_log WHERE setting_key = 'sql_log_level' AND note = '-- not a comment'
      """;

    await Assert.That(_problemsIn(STRONG_ID_MIGRATION, text + ";")).IsEmpty();
    await Assert.That(_problemsIn(STRONG_ID_MIGRATION, text + " AND metadata['stored_form_level'] IS NOT NULL;"))
      .Contains(p => p.Contains("562_StrongIdsStoredAsUuidStrings.sql:5: ", StringComparison.Ordinal));
  }

  [Test]
  public async Task NoTwoFeatures_GateOnTheSameMarkerAsync() {
    var shared = _owners.GroupBy(o => o.Marker)
      .Where(g => g.Select(o => o.Feature).Distinct().Count() > 1
                  && (g.Key != HeartbeatRequest.STORED_FORM_LEVEL_KEY
                      || !g.Select(o => o.Feature).Order(StringComparer.Ordinal).SequenceEqual(_frozenSharedMarkerFeatures)))
      .Select(g => $"{g.Key}: {string.Join(", ", g.Select(o => o.Feature).Distinct())}").ToList();
    var twoAtOneLevel = _owners.GroupBy(o => (o.Marker, o.Level)).Where(g => g.Count() > 1)
      .Select(g => $"{g.Key.Marker} {g.Key.Level}").ToList();
    var twoInOneFile = _owners.SelectMany(o => o.Files.Select(f => (File: f, o.Feature))).GroupBy(x => x.File)
      .Where(g => g.Select(x => x.Feature).Distinct().Count() > 1)
      .Select(g => $"{g.Key}: {string.Join(", ", g.Select(x => x.Feature).Distinct())}").ToList();

    await Assert.That(shared).IsEmpty()
      .Because("a feature that waits for the fleet announces itself under a marker of its own; stored_form_level is "
        + "frozen with the two features already on it");
    await Assert.That(twoAtOneLevel).IsEmpty().Because("two features at one level of one marker collide silently in a merge");
    await Assert.That(twoInOneFile).IsEmpty().Because("a migration gates for the one feature it belongs to");
  }

  [Test]
  public async Task TheHeartbeat_AnnouncesEachMarker_AtTheHighestLevelGatedOnItAsync() {
    using var heartbeat = JsonDocument.Parse(new HeartbeatRequest(Guid.Empty, "svc", "host", 1).MetadataJson());

    var wrong = _owners.GroupBy(o => o.Marker)
      .Select(g => (Marker: g.Key, Highest: g.Max(o => o.Level),
        Announced: heartbeat.RootElement.TryGetProperty(g.Key, out var v) ? v.GetInt32() : (int?)null))
      .Where(m => m.Announced != m.Highest)
      .Select(m => $"{m.Marker}: gated up to {m.Highest}, announced {m.Announced?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "never"}")
      .ToList();

    await Assert.That(wrong).IsEmpty()
      .Because("a gate whose level no build announces never opens, and a level no gate asks for announces nothing");
  }
}
