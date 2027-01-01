// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3496: every place that removes a perspective's cursor or its pending work, or changes what a stored event is below the
/// coverage mark, is known, with the reason a gap it opens is still found. The places are found mechanically: the SQL
/// functions from the migrated database, which holds the latest definition of each, and the library's own statements from its
/// sources. A new place fails here until it is put back in scope and listed, and a place that is gone fails too.
/// </summary>
/// <remarks>See <c>ai-docs/quiet-when-idle.md</c> for the rule and <c>ai-docs/perspective-coverage-audit.md</c> for the table.</remarks>
/// <docs>resilience/stream-integrity#what-opens-a-coverage-gap-without-an-event</docs>
[Category("Integration")]
[Category("Shard2")]
public partial class PerspectiveCoverageOpeningsGuardTests : EFCoreTestBase {
  private const string LISTED = "the trigger on wh_perspective_cursors lists the pair";
  private const string STAYS_LISTED = "a pair with no cursor is on the open list for as long as its work is pending";
  private const string EVENT_GONE = "its events go with it, so nothing is owed";
  private const string HAS_CURSOR = "only for a pair whose cursor stays";

  /// <summary>Every function that removes a cursor, a work row, or what says a pair owes nothing, or that gives a stored event
  /// another stream, type or commit sequence; each with why the audit still finds a gap it opens.</summary>
  private static readonly Dictionary<string, string> _functions = new(StringComparer.Ordinal) {
    ["_wh_evict_perspective_row_companions"] = LISTED,
    ["_wh_remove_purged_row_companions"] = LISTED,
    ["_wh_repair_rewinds_from_unread_events"] = HAS_CURSOR,
    ["_wh_repair_unreplayable_rewinds"] = HAS_CURSOR,
    ["complete_perspective_cursor_work"] = "it writes the cursor; for work it ends without one, " + STAYS_LISTED,
    ["complete_perspective_events"] = STAYS_LISTED,
    ["move_to_dead_letters"] = STAYS_LISTED,
    ["process_perspective_event_completions"] = STAYS_LISTED,
    ["reap_exhausted_orphaned_perspective_rows"] = EVENT_GONE,
    ["register_message_associations"] = "the perspective no longer folds the type; folding it again asks for a full pass",
    ["stamp_pending_commit_sequences"] = "a first stamp is drawn above every position the mark has reached",
    ["wh_archive_stream"] = LISTED + ", and " + EVENT_GONE,
    ["wh_delete_stream_archive"] = "the archive goes, and the store holds no event of it",
    ["wh_perform_maintenance"] = "it removes finished work, and work whose event is gone",
    ["wh_purge_streams"] = LISTED + ", and " + EVENT_GONE,
    ["wh_refile_events"] = LISTED + ", and the trigger on wh_event_store lists the stream an event moved to",
    ["wh_remove_rewind_lifecycle_events_batch"] = EVENT_GONE,
    ["wh_remove_unregistered_perspective_cursors"] = "no association names the perspective; registering it again asks for a full pass",
    ["wh_restore_archived_stream"] = "the trigger on wh_event_archive lists the pairs the restored cursors do not cover",
    ["wh_retire_event_types"] = EVENT_GONE,
    ["wh_truncate_stream_prefix"] = EVENT_GONE,
  };

  /// <summary>The same for the statements the library's C# sources hold.</summary>
  private static readonly Dictionary<string, string> _sources = new(StringComparer.Ordinal) {
    ["DapperEventTypeRenameTool.cs"] = "the trigger on wh_event_store asks for a full pass",
    ["PostgresObjectArchiveStore.cs"] = "it moves archived events to an object store; the trigger on wh_event_archive lists what is hot",
    ["PostgresPerspectivePurgeMarkerStore.cs"] = "the trigger on wh_stream_purge_markers lists what the marker covered",
  };

  /// <summary>The triggers the reasons above name.</summary>
  private static readonly string[] _triggers = [
    "wh_event_archive_lists_restored_coverage_trg",
    "wh_event_store_lists_moved_coverage_trg",
    "wh_event_store_rechecks_renamed_coverage_trg",
    "wh_message_associations_recheck_added_coverage_trg",
    "wh_message_associations_recheck_changed_coverage_trg",
    "wh_perspective_cursors_cleared_trg",
    "wh_perspective_cursors_list_removed_trg",
    "wh_stream_purge_markers_list_cleared_coverage_trg",
  ];

  [Test]
  public async Task EveryFunctionThatCanOpenAGap_IsKnown_WithItsReasonAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _openersAsync(conn)).IsEquivalentTo(_functions.Keys)
      .Because("a place that removes a cursor or pending work, or moves an event below the mark, must put its pair back in scope in "
        + "the same transaction, or only the daily full pass finds the gap. Do that, then list it here with the reason (#3496)");
  }

  [Test]
  public async Task AFunctionNobodyListed_IsFoundAsync() {
    await using var conn = await _openAsync();
    await _runAsync(conn, """
      CREATE FUNCTION unlisted_cursor_cleanup() RETURNS void AS $$
      BEGIN
        -- DELETE FROM wh_event_archive in a comment is no write
        DELETE FROM public.wh_perspective_cursors WHERE status = 99;
      END; $$ LANGUAGE plpgsql;
      CREATE FUNCTION unlisted_work_retirement() RETURNS void AS
        'UPDATE wh_perspective_events w SET instance_id = NULL, processed_at = NOW() WHERE w.status = 99' LANGUAGE sql;
      CREATE FUNCTION harmless_reset() RETURNS void AS
        'UPDATE wh_perspective_events w SET processed_at = NULL WHERE w.status = 99' LANGUAGE sql;
      """);

    await Assert.That((await _openersAsync(conn)).Except(_functions.Keys)).IsEquivalentTo(["unlisted_cursor_cleanup", "unlisted_work_retirement"])
      .Because("the guard is only worth its list if it sees what is not on it");
  }

  [Test]
  public async Task EveryStatementOfTheSourcesThatCanOpenAGap_IsKnown_WithItsReasonAsync() {
    var found = Directory.EnumerateFiles(Path.Combine(_root(), "src"), "*.cs", SearchOption.AllDirectories)
      .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && _opensInSource(File.ReadAllText(f)))
      .Select(static f => Path.GetFileName(f));

    await Assert.That(found).IsEquivalentTo(_sources.Keys)
      .Because("a statement in C# is as much a place that opens a gap as a function is (#3496)");
  }

  [Test]
  public async Task TheTriggersTheReasonsRestOn_AreThere_AndEnabledAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _namesAsync(conn, "SELECT tgname FROM pg_trigger WHERE NOT tgisinternal AND tgenabled = 'O' AND tgname LIKE '%coverage%' "
      + "OR tgname LIKE 'wh_perspective_cursors_%_trg' AND tgenabled = 'O'")).IsEquivalentTo(_triggers);
  }

  // ---------------------------------------------------------------------------------------------

  private static async Task<List<string>> _openersAsync(NpgsqlConnection conn) {
    var openers = new List<string>();
    await using var cmd = new NpgsqlCommand(
      "SELECT DISTINCT p.proname, p.prosrc FROM pg_proc p WHERE p.pronamespace = 'public'::regnamespace AND p.prokind IN ('f', 'p')", conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      var body = _sqlComment().Replace(reader.GetString(1), " ");
      if (_removes().IsMatch(body) || _endsWork().IsMatch(body) || _placesAnEvent().IsMatch(body)) {
        openers.Add(reader.GetString(0));
      }
    }
    return [.. openers.Distinct(StringComparer.Ordinal)];
  }

  private static bool _opensInSource(string source) {
    var code = _csharpComment().Replace(source, string.Empty);
    return _removes().IsMatch(code) || _placesAnEvent().IsMatch(code) || _removesEntities().IsMatch(code)
      || (code.Contains("PurgeMarkerSql.TABLE", StringComparison.Ordinal) && code.Contains("DELETE FROM {_table}", StringComparison.Ordinal));
  }

  // A cursor, a work row, or a row that says a pair owes nothing or that an event is away, removed. The schema is a name, a
  // quoted name or a C# interpolation.
  [GeneratedRegex(@"(?:DELETE\s+FROM|TRUNCATE(?:\s+TABLE)?)\s+(?:ONLY\s+)?[^\s;]{0,40}?(?:wh_perspective_cursors|wh_perspective_events|wh_stream_purge_markers|wh_perspective_evictions|wh_event_archive|PERSPECTIVE_CURSORS_TABLE)\b", RegexOptions.IgnoreCase)]
  private static partial Regex _removes();

  // Work marked finished: the row stays, and nothing is pending any more.
  [GeneratedRegex(@"UPDATE\s+[^\s;]{0,40}?wh_perspective_events\b[^;]*?\bSET\b[^;]*?\bprocessed_at\s*=\s*(?:NOW\(\)|p_now)", RegexOptions.IgnoreCase)]
  private static partial Regex _endsWork();

  // A stored event given a stream, a type or a commit sequence: by an insert that names the sequence, or by an update.
  [GeneratedRegex(@"INSERT\s+INTO\s+[^\s;(]{0,40}?wh_event_store\s*\([^)]*\bcommit_sequence\b|UPDATE\s+[^\s;]{0,40}?wh_event_store\b(?:\s+\w+)?\s+SET\s[^;]*?(?<![\w.])(?:stream_id|event_type|commit_sequence)\s*=", RegexOptions.IgnoreCase)]
  private static partial Regex _placesAnEvent();

  [GeneratedRegex(@"Set<Perspective(?:Cursor|Event)Record>\(\)[^;]*(?:ExecuteDelete|Remove)")]
  private static partial Regex _removesEntities();

  [GeneratedRegex("--[^\n]*")]
  private static partial Regex _sqlComment();

  [GeneratedRegex(@"^\s*//.*$", RegexOptions.Multiline)]
  private static partial Regex _csharpComment();

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task _runAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<string>> _namesAsync(NpgsqlConnection conn, string sql) {
    var names = new List<string>();
    await using var cmd = new NpgsqlCommand(sql, conn);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      names.Add(reader.GetString(0));
    }
    return names;
  }

  private static string _root() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(directory!.FullName, "Whizbang.slnx"))) {
      directory = directory.Parent;
    }
    return directory.FullName;
  }
}
