// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3236: a sealed digest epoch stays equal to a fresh fold of its events whichever column of a stored event an update
/// changes, as long as the fold reads that column: the event's slot (<c>supersede_slot_at</c>, its key, group and slot
/// type), its type, its tenant, its flags, its local commit sequence, and, for a keyed copy, the stream and version that
/// decide which copy of the key is counted. Before migration 1620 the store recorded a touch only when an event's origin
/// or origin position changed, so each of these updates left the epoch's stored fold disagreeing with its rows.
/// </summary>
/// <remarks>
/// Every test seals a lane as <see cref="_sealReceivedLaneAsync"/> does (width 10; events at 1 and 2 in epoch 0, 15 in
/// epoch 1, 25 in the open epoch 2), updates one event, and compares the stored fold with <c>_wh_epoch_buckets</c>. Each
/// also asserts what the stored fold now counts, so a compare that passes is never one that saw no change.
/// </remarks>
/// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
public partial class SealedEpochLateWriteSqlTests {
  private const string OTHER_TYPE = "Whizbang.Tests.SealedEpochLateWriteOtherEvent, Whizbang.Tests";
  private const string EXEMPT_TYPE = "Whizbang.Core.SystemEvents.EventAudited, Whizbang.Core";
  private const string UPDATE_TRIGGER = "wh_event_store_touches_sealed_epochs_update_trg";

  // ── each column the fold reads ───────────────────────────────────────

  [Test]
  public async Task ASlotPlaceWritten_MovesTheEventIntoAnotherSealedEpoch_AndRefoldsBothAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var moved = await _sealReceivedLaneAroundAsync(conn, origin);

    await _execAsync(conn, $"UPDATE wh_event_store SET supersede_slot_at = 5 WHERE event_id = '{moved}'");

    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(3L)
      .Because("an event that holds a place counts there: epoch 0 now counts it");
    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(0L).Because("and its own position no longer does");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task AKeyWritten_ChangesWhatTheEventIsCountedAs_AndRefoldsItsEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var keyed = await _sealReceivedLaneAroundAsync(conn, origin);
    var digestBefore = await _storedDigestAsync(conn, origin, 1);

    await _execAsync(conn, $"UPDATE wh_event_store SET supersede_key = 'k' WHERE event_id = '{keyed}'");

    await Assert.That(await _storedDigestAsync(conn, origin, 1)).IsNotEqualTo(digestBefore)
      .Because("a keyed event is counted as its slot, not as itself, so the epoch's digest changed");
    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(1L);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task AFlagThatExcludesTheEvent_TakesItOutOfItsSealedEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var excluded = await _sealReceivedLaneAroundAsync(conn, origin);

    await _execAsync(conn, $"UPDATE wh_event_store SET flags = 256 WHERE event_id = '{excluded}'");

    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(0L)
      .Because("an event excluded from integrity is in no fold");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task AFlagCleared_BringsAStoredEventIntoItsSealedEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _sealReceivedLaneAsync(conn, origin);
    var ephemeral = await _insertAsync(conn, origin, originSequence: 5, commitSequence: null, settled: true, flags: 8);
    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(2L).Because("setup: an ephemeral event is in no fold");

    await _execAsync(conn, $"UPDATE wh_event_store SET flags = 0 WHERE event_id = '{ephemeral}'");

    await Assert.That(await _storedCountAsync(conn, origin, 0)).IsEqualTo(3L).Because("the event is counted once its flag is cleared");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
  }

  [Test]
  public async Task ATypeChange_MovesTheEventToAnotherTypesBucket_AndRefoldsItsEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var renamed = await _sealReceivedLaneAroundAsync(conn, origin);

    await _execAsync(conn, $"UPDATE wh_event_store SET event_type = '{OTHER_TYPE}' WHERE event_id = '{renamed}'");

    await Assert.That(await _storedTypesAsync(conn, origin, 1)).IsEquivalentTo(new[] { OTHER_TYPE })
      .Because("the epoch's bucket is the event's new type");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task AChangeToADigestExemptType_TakesTheEventOutOfItsSealedEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var audited = await _sealReceivedLaneAroundAsync(conn, origin);

    await _execAsync(conn, $"UPDATE wh_event_store SET event_type = '{EXEMPT_TYPE}' WHERE event_id = '{audited}'");

    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(0L).Because("an audit record's type is exempt from every digest");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task ATenantChange_MovesTheEventToAnotherTenantsBucket_AndRefoldsItsEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var moved = await _sealReceivedLaneAroundAsync(conn, origin);

    await _execAsync(conn, $"UPDATE wh_event_store SET scope = '{{\"t\":\"tenant-b\"}}'::jsonb WHERE event_id = '{moved}'");

    await Assert.That(await _scalarTextAsync(conn,
        $"SELECT string_agg(scope_tenant, ',') FROM wh_digest_epochs WHERE origin_service_id = '{origin}' AND epoch_id = 1"))
      .IsEqualTo("tenant-b").Because("the epoch's bucket is the event's new tenant");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task AGroupChangeOfAKeyedEvent_RefoldsItsEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var keyed = await _sealReceivedLaneAroundAsync(conn, origin, key: "k");
    var digestBefore = await _storedDigestAsync(conn, origin, 1);

    await _execAsync(conn, $"UPDATE wh_event_store SET supersede_group = 'g' WHERE event_id = '{keyed}'");

    await Assert.That(await _storedDigestAsync(conn, origin, 1)).IsNotEqualTo(digestBefore)
      .Because("a key's slot is named by its group, so the slot the epoch counts changed");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task ASlotTypeChangeOfAKeyedEvent_RefoldsItsEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var keyed = await _sealReceivedLaneAroundAsync(conn, origin, key: "k");

    await _execAsync(conn, $"UPDATE wh_event_store SET supersede_slot_type = '{OTHER_TYPE}' WHERE event_id = '{keyed}'");

    await Assert.That(await _storedTypesAsync(conn, origin, 1)).IsEquivalentTo(new[] { OTHER_TYPE })
      .Because("a keyed event is counted under its slot's type");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  [Test]
  public async Task ACommitSequenceChange_MovesALocalEventBetweenSealedEpochs_RefoldsBoth_AndAdvancesTheGenerationAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var generation = await _generationAsync(conn);

    await _execAsync(conn, "UPDATE wh_event_store SET commit_sequence = 5 WHERE origin_service_id IS NULL AND commit_sequence = 15");

    await Assert.That(await _storedCountAsync(conn, _zero, 0)).IsEqualTo(3L).Because("the event moved into sealed epoch 0");
    await Assert.That(await _storedCountAsync(conn, _zero, 1)).IsEqualTo(0L).Because("and out of sealed epoch 1");
    await Assert.That(await _foldIsFreshAsync(conn, _zero, 0)).IsTrue();
    await Assert.That(await _foldIsFreshAsync(conn, _zero, 1)).IsTrue();
    await Assert.That(await _generationAsync(conn)).IsEqualTo(generation + 1)
      .Because("a rewrite of this service's own sealed history moves its generation, so its consumers lower their seals");
  }

  // ── a keyed copy's change moves its key's count ───────────────────────

  /// <summary>
  /// A key is counted once per lane, by its oldest copy. Two copies of one key sit in sealed epochs 0 and 1; the older one,
  /// in epoch 0, is counted. Its key is changed, so the copy in epoch 1 becomes the oldest and is counted there: the write
  /// changed epoch 1 through a row it never touched.
  /// </summary>
  [Test]
  public async Task AChangeToOneCopyOfAKey_RefoldsTheEpochItsOtherCopyIsCountedInAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture));
    foreach (var seq in new long[] { 1, 2, 15, 25 }) {
      await _insertAsync(conn, origin, seq, commitSequence: null, settled: true);
    }
    var older = await _insertKeyedAsync(conn, origin, originSequence: 3, stream, version: 1, key: "k");
    _ = await _insertKeyedAsync(conn, origin, originSequence: 16, stream, version: 2, key: "k");
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(1L)
      .Because("setup: the newer copy is not counted while the older one is the key's oldest");

    await _execAsync(conn, $"UPDATE wh_event_store SET supersede_key = 'other' WHERE event_id = '{older}'");

    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(2L)
      .Because("the newer copy is now the key's oldest, so epoch 1 counts it");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
    await Assert.That(await _foldIsFreshAsync(conn, origin, 0)).IsTrue();
  }

  // ── a library path that changes a folded column ──────────────────────

  /// <summary>The refile moves an event to another stream (its key's slot is named by its stream) and renumbers both
  /// streams' versions; it refolds nothing itself.</summary>
  [Test]
  public async Task AKeyedEventRefiledToAnotherStream_RefoldsItsSealedEpochAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var keyed = await _sealReceivedLaneAroundAsync(conn, origin, key: "k");
    var digestBefore = await _storedDigestAsync(conn, origin, 1);

    await _execAsync(conn, $"SELECT * FROM wh_refile_events(ARRAY['{keyed}']::uuid[], ARRAY['{TrackedGuid.New().Value}']::uuid[])");

    await Assert.That(await _storedDigestAsync(conn, origin, 1)).IsNotEqualTo(digestBefore)
      .Because("the key's slot is named by its new stream");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 1)).IsTrue();
  }

  // ── what the touch costs ─────────────────────────────────────────────

  /// <summary>
  /// The commit-sequence stamp is the hot path that writes the column: it gives each new local event its first position, from
  /// the sequence, above every position any sealed epoch holds. It never runs the touch. A position that moves does.
  /// </summary>
  [Test]
  public async Task TheStamp_NeverRunsTheTouch_WhileAPositionThatMovesDoesAsync() {
    await using var conn = await _openAsync();
    for (var i = 0; i < 3; i++) {
      _ = await _insertAsync(conn, null, originSequence: null, commitSequence: null, settled: true);
    }
    await using var tx = await conn.BeginTransactionAsync();
    await _execAsync(conn, "SET LOCAL track_functions = 'pl'");

    var stamped = await _scalarAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    var callsAfterTheStamp = await _touchCallsAsync(conn);
    await _execAsync(conn, "UPDATE wh_event_store SET commit_sequence = commit_sequence + 1000 WHERE event_id = (SELECT event_id FROM wh_event_store WHERE origin_service_id IS NULL ORDER BY commit_sequence LIMIT 1)");
    var callsAfterTheMove = await _touchCallsAsync(conn);
    await tx.RollbackAsync();

    await Assert.That(stamped).IsEqualTo(3L).Because("setup: the stamp positioned the three events");
    await Assert.That(callsAfterTheStamp).IsEqualTo(0L)
      .Because("a first position comes from the sequence, above every sealed epoch, so the stamp pays nothing for the touch");
    await Assert.That(callsAfterTheMove).IsEqualTo(1L)
      .Because("the control: a position that moves is read by the touch, so the count above measured a touch that could run");
  }

  // ── the touch covers every column the fold reads ─────────────────────

  /// <summary>
  /// The columns of <c>wh_event_store</c> the canonical epoch fold reads, taken from the deployed fold
  /// (<c>_wh_read_epoch_buckets</c>) and from the rule that decides which copy of a key it counts (<c>_wh_is_slot_anchor</c>),
  /// are each a column the update touch fires on and compares. A column a later fold reads and the touch does not is a write
  /// that changes a sealed epoch with nothing to refold it, so this fails on it.
  /// </summary>
  [Test]
  public async Task TheUpdateTouch_FiresOnEveryColumnTheEpochFoldReadsAsync() {
    await using var conn = await _openAsync();
    var folded = await _foldedColumnsAsync(conn);
    var (fires, when) = await _updateTouchAsync(conn);

    await Assert.That(folded.Count).IsGreaterThanOrEqualTo(12)
      .Because("the fold reads the event's id, stream, version, type, tenant, flags, positions, slot, key, group and slot type");
    await Assert.That(folded.Except(fires).ToList()).IsEmpty()
      .Because("an update of any column the fold reads must fire the touch, or the sealed epoch it changes is never refolded");
    await Assert.That(folded.Where(c => !when.Contains($"old.{c}", StringComparison.OrdinalIgnoreCase)).ToList()).IsEmpty()
      .Because("the touch's condition compares every column the fold reads, so a change to one is never filtered out");
  }

  /// <summary>
  /// Every statement in the library that updates <c>wh_event_store</c>, found by machine (the deployed functions' bodies and
  /// the drivers' sources), sets only columns the fold does not read or columns the update touch fires on. Known writers of
  /// folded columns are asserted found, so an extraction that finds too few fails rather than passes.
  /// </summary>
  [Test]
  public async Task EveryUpdateOfTheEventStore_ThatSetsAColumnTheFoldReads_FiresTheTouchAsync() {
    await using var conn = await _openAsync();
    var folded = await _foldedColumnsAsync(conn);
    var (fires, _) = await _updateTouchAsync(conn);
    var statements = new List<(string Writer, string[] Columns)>();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = """
        SELECT p.proname, p.prosrc FROM pg_proc p
        WHERE p.pronamespace = (SELECT c.relnamespace FROM pg_class c WHERE c.oid = 'wh_event_store'::regclass)
        """;
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        statements.AddRange(_eventStoreUpdates(reader.GetString(1)).Select(c => (reader.GetString(0), c)));
      }
    }
    statements.AddRange(Directory.EnumerateFiles(Path.Combine(_findRepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .SelectMany(f => _eventStoreUpdates(File.ReadAllText(f)).Select(c => (Path.GetFileNameWithoutExtension(f), c))));
    var writersOfFolded = statements.Where(s => s.Columns.Any(folded.Contains)).Select(s => s.Writer).ToHashSet();

    await Assert.That(writersOfFolded).Contains("wh_integrity_exclude").And.Contains("wh_apply_origin_places")
      .And.Contains("wh_refile_events").And.Contains("wh_superseding_history_apply").And.Contains("stamp_pending_commit_sequences")
      .And.Contains("DapperEventTypeRenameTool")
      .Because("the enumeration finds the writers known to change a folded column, in SQL and in C#");
    await Assert.That(statements.SelectMany(s => s.Columns.Where(folded.Contains).Where(c => !fires.Contains(c))
        .Select(c => $"{s.Writer} sets {c}")).ToList()).IsEmpty()
      .Because("a statement that changes a column the fold reads must fire the touch, or the sealed epoch it changes keeps its old fold");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  /// <summary>Seals a received lane as <see cref="_sealReceivedLaneAsync"/> does, the event at 15 (sealed epoch 1) keyed when
  /// <paramref name="key"/> is given; returns that event.</summary>
  private static async Task<Guid> _sealReceivedLaneAroundAsync(NpgsqlConnection conn, Guid origin, string? key = null) {
    await _setAsync(conn, "integrity_epoch_width", WIDTH.ToString(System.Globalization.CultureInfo.InvariantCulture));
    foreach (var seq in new long[] { 1, 2, 25 }) {
      await _insertAsync(conn, origin, seq, commitSequence: null, settled: true);
    }
    var id = await _insertKeyedAsync(conn, origin, originSequence: 15, stream: null, version: 1, key);
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _storedCountAsync(conn, origin, 1)).IsEqualTo(1L).Because("setup: epoch 1 is sealed counting the event");
    return id;
  }

  private static async Task<Guid> _insertKeyedAsync(NpgsqlConnection conn, Guid origin, long originSequence, Guid? stream, long version,
      string? key) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  created_at, origin_service_id, origin_commit_sequence, supersede_key)
      VALUES (@id, @s, @s, 'TestAggregate', @v, @t, NULL, 0, NOW() - INTERVAL '2 hours', @o, @seq, @k)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("s", stream ?? id);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("seq", originSequence);
    cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Text) { Value = (object?)key ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<string> _storedDigestAsync(NpgsqlConnection conn, Guid lane, long epoch) =>
    await _scalarTextAsync(conn,
      $"SELECT string_agg(digest_lo || ':' || digest_hi, ',' ORDER BY event_type) FROM wh_digest_epochs WHERE origin_service_id = '{lane}' AND epoch_id = {epoch}")
    ?? "";

  private static async Task<string[]> _storedTypesAsync(NpgsqlConnection conn, Guid lane, long epoch) {
    var text = await _scalarTextAsync(conn,
      $"SELECT string_agg(event_type, '|' ORDER BY event_type) FROM wh_digest_epochs WHERE origin_service_id = '{lane}' AND epoch_id = {epoch}");
    return text is null ? [] : text.Split('|');
  }

  private static Task<long> _touchCallsAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT COALESCE(SUM(calls), 0) FROM pg_stat_xact_user_functions WHERE funcname = '_wh_touch_sealed_epochs_on_update'");

  /// <summary>The columns of <c>wh_event_store</c> the deployed fold and its anchor rule read. <c>created_at</c> is read only to
  /// say whether a range has settled enough to close, never to count an event, so it is no part of a sealed epoch's fold.</summary>
  private static async Task<HashSet<string>> _foldedColumnsAsync(NpgsqlConnection conn) {
    var columns = new HashSet<string>(StringComparer.Ordinal);
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = """
        SELECT a.attname FROM pg_attribute a WHERE a.attrelid = 'wh_event_store'::regclass AND a.attnum > 0 AND NOT a.attisdropped
        """;
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        columns.Add(reader.GetString(0));
      }
    }
    var fold = await _scalarTextAsync(conn, "SELECT prosrc FROM pg_proc WHERE proname = '_wh_read_epoch_buckets'") ?? "";
    var anchor = await _scalarTextAsync(conn, "SELECT prosrc FROM pg_proc WHERE proname = '_wh_is_slot_anchor'") ?? "";
    var read = _foldReads().Matches(fold).Select(m => m.Groups[1].Value)
      .Concat(_anchorReads().Matches(anchor).Select(m => m.Groups[1].Value));
    return [.. read.Where(columns.Contains).Where(c => c != "created_at")];
  }

  /// <summary>The columns the update touch's trigger fires on, and the text of its condition.</summary>
  private static async Task<(HashSet<string> Fires, string When)> _updateTouchAsync(NpgsqlConnection conn) {
    var fires = new HashSet<string>(StringComparer.Ordinal);
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = $"""
        SELECT a.attname FROM pg_trigger t
        JOIN pg_attribute a ON a.attrelid = t.tgrelid AND a.attnum = ANY (t.tgattr::int2[])
        WHERE t.tgrelid = 'wh_event_store'::regclass AND t.tgname = '{UPDATE_TRIGGER}'
        """;
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        fires.Add(reader.GetString(0));
      }
    }
    var definition = await _scalarTextAsync(conn,
      $"SELECT pg_get_triggerdef(t.oid) FROM pg_trigger t WHERE t.tgrelid = 'wh_event_store'::regclass AND t.tgname = '{UPDATE_TRIGGER}'") ?? "";
    var when = definition.Contains(" WHEN ", StringComparison.Ordinal) ? definition[definition.IndexOf(" WHEN ", StringComparison.Ordinal)..] : "";
    return (fires, when);
  }

  /// <summary>The columns each <c>UPDATE ... wh_event_store ... SET</c> in <paramref name="source"/> assigns.</summary>
  private static IEnumerable<string[]> _eventStoreUpdates(string source) =>
    _eventStoreUpdate().Matches(source).Select(m => _assigned(m.Groups[1].Value));

  private static string[] _assigned(string setList) {
    var parts = new List<string>();
    var depth = 0;
    var start = 0;
    for (var i = 0; i < setList.Length; i++) {
      depth += setList[i] switch { '(' => 1, ')' => -1, _ => 0 };
      if (setList[i] == ',' && depth == 0) {
        parts.Add(setList[start..i]);
        start = i + 1;
      }
    }
    parts.Add(setList[start..]);
    return [.. parts.Select(p => _assignment().Match(p)).Where(m => m.Success).Select(m => m.Groups[1].Value)];
  }

  [GeneratedRegex(@"\bes\.([a-z_]+)")]
  private static partial Regex _foldReads();

  [GeneratedRegex(@"\bo\.([a-z_]+)")]
  private static partial Regex _anchorReads();

  [GeneratedRegex(
    @"UPDATE\s+(?:ONLY\s+)?(?:[""\w{}]+\.)?wh_event_store\b(?:\s+(?:AS\s+)?(?!SET\b)\w+)?\s+SET\s+(.*?)(?=\bFROM\b|\bWHERE\b|\bRETURNING\b|;|""|$)",
    RegexOptions.IgnoreCase | RegexOptions.Singleline)]
  private static partial Regex _eventStoreUpdate();

  [GeneratedRegex(@"^\s*(?:\w+\.)?(\w+)\s*=")]
  private static partial Regex _assignment();

  private static string _findRepositoryRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
        return dir;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("the repository root holds src/Whizbang.Core");
  }

  private static async Task<string?> _scalarTextAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? null : (string)value;
  }
}
