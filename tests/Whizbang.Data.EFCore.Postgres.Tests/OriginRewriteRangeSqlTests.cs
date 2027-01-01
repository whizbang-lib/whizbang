// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3024: an origin generation bump records the ranges of its own lane each rewrite reached, by type, so a consumer
/// re-verifies those ranges and keeps what it verified between and above them. A refold of a sealed epoch records the
/// epoch's range for the types whose bucket changed; a range rewrite records the part above the lane's sealed end over its
/// own range, for the types its caller names (#3046), and leaves the sealed part to the refold of each epoch. 408's and
/// 1172's floors are recorded as before, for a consumer that predates the ranges.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1250_ARewriteRecordsTheRangesItReached.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-rewrite-re-verifies-only-the-ranges-it-reached</docs>
[Category("Integration")]
[Category("Shard4")]
public class OriginRewriteRangeSqlTests : EFCoreTestBase {
  private const string REWRITTEN = "Contracts.AgentMessageSent, Contracts";
  private const string UNTOUCHED = "Contracts.JobPosted, Contracts";
  private const long WIDTH = 10;
  private const string LOCAL = "'00000000-0000-0000-0000-000000000000'::uuid";
  private static readonly string[] _rewrittenOnly = [REWRITTEN];
  private static readonly long[] _floorTwelve = [12L];

  [Test]
  public async Task ASealedEpochRefold_RecordsTheEpochsRange_ForTheTypesItChangedAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var moved = await _insertAsync(conn, REWRITTEN, origin: TrackedGuid.New().Value, originSequence: 40, commitSequence: 5);
    var since = await _generationAsync(conn);

    // The event moves back to the local lane inside sealed epoch 0: the commit's refold (592) changes its type's bucket.
    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = $1", moved);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsNotNull().Because("an origin on this release records the ranges it reached");
    await Assert.That(rewrite.Scope.Ranges).IsEquivalentTo([new IntegrityRewriteRange(await _normalizedAsync(conn, REWRITTEN), 0, 10)])
      .Because("the refold reached epoch 0 only, [0, 10), and changed only the moved type's bucket");
    await Assert.That(rewrite.RewrittenFrom).IsEqualTo(0L).Because("#2262's floor of all is recorded as before");
  }

  [Test]
  public async Task ARangeAboveTheSealedEnd_IsRecordedFromItsStartToItsEnd_WithoutTypesAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    await _rangeRewriteAsync(conn, 23, 24, types: null);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(null, 23, 25)])
      .Because("above the sealed end (20) no epoch fold describes the range, so it is recorded over itself, [23, 25), and a "
        + "caller that names no types records it for every type");
    await Assert.That(rewrite.Scope.UnscopedFrom).IsEqualTo(23L).Because("1172's floor without types, for an older consumer");
  }

  [Test]
  public async Task ARangeAboveTheSealedEnd_IsRecordedForTheTypesTheCallerNamesAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    await _rangeRewriteAsync(conn, 23, 24, types: [REWRITTEN]);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(REWRITTEN, 23, 25)])
      .Because("#3046: a caller that knows the types it changed records the range for them only");
    await Assert.That(rewrite.Scope.UnscopedFrom).IsNull();
    await Assert.That(rewrite.Scope.Types).IsEquivalentTo([new IntegrityTypeRewrite(REWRITTEN, 23)]);
  }

  [Test]
  public async Task ARangeInSealedEpochs_IsRecordedByTheTypesItsRefoldsChangedAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    // The event of the untouched type at 15 (sealed epoch 1) is removed, and the range 13..24 refolded, as a removal path does.
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, "DELETE FROM wh_event_store WHERE commit_sequence = 15");
      await _execAsync(conn, $"SELECT _wh_refold_epochs_covering({LOCAL}, 13, 24)");
      await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
      await tx.CommitAsync();
    }

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([
      new IntegrityRewriteRange(null, 20, 25),
      new IntegrityRewriteRange(await _normalizedAsync(conn, UNTOUCHED), 10, 20),
    ]).Because("#3046: in sealed epoch 1 the refold names exactly the type whose bucket changed, over the epoch; only the part "
      + "above the sealed end, [20, 25), is a range whose types the caller did not name");
  }

  [Test]
  public async Task ARangeWithNoEndAndNoFrontier_IsRecordedFromItsStartWithNoEndAsync() {
    await using var conn = await _openAsync();
    var since = await _generationAsync(conn);

    // Nothing of the local lane was ever sealed (no frontier), and the caller knows no end.
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, $"SELECT _wh_refold_epochs_covering_types({LOCAL}, 4, NULL, NULL)");
      await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
      await tx.CommitAsync();
    }

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(null, 4, null)])
      .Because("with no sealed epoch the whole range is above the sealed end, and with no end known it reaches the head");
  }

  [Test]
  public async Task ANoteWithNoEnd_IsRecordedAsARangeWithNoEnd_AndLowersAsBeforeAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "DO $$ BEGIN PERFORM _wh_note_origin_rewrite(7); PERFORM _wh_bump_origin_generation(); END $$");

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(null, 7, null)])
      .Because("408's note names a floor only: a range with no end known, which a consumer re-verifies from 7 up, as before");
  }

  [Test]
  public async Task ATypedNoteWithNoEnd_IsRecordedAsARangeWithNoEnd_ForItsTypesAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    await _execAsync(conn, $"DO $$ BEGIN PERFORM _wh_note_origin_rewrite_types(3, ARRAY['{REWRITTEN}']); PERFORM _wh_bump_origin_generation(); END $$");

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([new IntegrityRewriteRange(REWRITTEN, 3, null)]);
  }

  [Test]
  public async Task TheAnswer_MergesTheRangesOfEveryGenerationSince_PerTypeAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);

    foreach (var (from, until, type) in new (long, long, string?)[] {
      (0, 10, REWRITTEN), (5, 15, REWRITTEN), (15, 20, REWRITTEN), (30, 40, UNTOUCHED), (50, 60, null), (70, 70, null),
    }) {
      await _noteRangeAsync(conn, from, until, type);
    }

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([
      new IntegrityRewriteRange(null, 50, 60),
      new IntegrityRewriteRange(REWRITTEN, 0, 20),
      new IntegrityRewriteRange(UNTOUCHED, 30, 40),
    ]).Because("overlapping and adjacent ranges of one type join across generations; an empty range reaches nothing");
    await Assert.That(rewrite.Scope.UnscopedFrom).IsEqualTo(50L);
    await Assert.That(rewrite.RewrittenFrom).IsEqualTo(0L);
  }

  [Test]
  public async Task ARowRecordedBeforeRangesWereKept_CountsAsItsFloorsWithNoEndAsync() {
    await using var conn = await _openAsync();
    await _sealLocalLaneAsync(conn);
    var since = await _generationAsync(conn);
    // Two generations an older release recorded: one before types were kept (a floor), one with types and no ranges.
    await _execAsync(conn, "UPDATE wh_settings SET setting_value = (setting_value::bigint + 2)::text WHERE setting_key = 'integrity_origin_generation'");
    await _execAsync(conn, "INSERT INTO wh_integrity_origin_rewrites (generation, rewritten_from) VALUES ($1, 70)", since + 1);
    await _execAsync(conn, "INSERT INTO wh_integrity_origin_rewrites (generation, rewritten_from, scoped, unscoped_from, rewritten_types, type_floors) "
      + "VALUES ($1, 12, true, 90, $2, $3)", since + 2, _rewrittenOnly, _floorTwelve);

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);

    await Assert.That(rewrite!.Scope!.Ranges).IsEquivalentTo([
      new IntegrityRewriteRange(null, 70, null),
      new IntegrityRewriteRange(REWRITTEN, 12, null),
    ]).Because("a row that names no end reaches the head from its floors, as it did when it was written");
  }

  [Test]
  public async Task TheAnswer_SinceAGenerationTheLogDoesNotReach_IsNotVouchedAsync() {
    await using var conn = await _openAsync();
    await _execAsync(conn, "UPDATE wh_settings SET setting_value = '50' WHERE setting_key = 'integrity_origin_rewrite_log_from'");

    await Assert.That(await _coordinator().GetIntegrityHistoryRewriteAsync(10)).IsNull()
      .Because("the log starts after the asked generation, so the ranges since it are not known");
  }

  [Test]
  public async Task TheMerge_JoinsOverlappingAndAdjacentRangesPerType_AndDropsEmptyOnesAsync() {
    await using var conn = await _openAsync();

    var merged = await _scalarTextAsync(conn, """
      SELECT _wh_rewrite_ranges_merge('[{"t":"A","f":10,"u":20},{"t":"A","f":0,"u":5},{"t":"A","f":5,"u":7},
        {"t":"A","f":15,"u":30},{"t":null,"f":40,"u":null},{"t":null,"f":45,"u":50},{"t":"B","f":3,"u":3}]'::jsonb)::text
      """);

    await Assert.That(merged).IsEqualTo("""[{"f": 40, "t": null, "u": null}, {"f": 0, "t": "A", "u": 7}, {"f": 10, "t": "A", "u": 30}]""");
  }

  [Test]
  public async Task TheMerge_PastItsLimit_KeepsATypesSpanAsync() {
    await using var conn = await _openAsync();

    var merged = await _scalarTextAsync(conn, """
      SELECT _wh_rewrite_ranges_merge(
        (SELECT jsonb_agg(jsonb_build_object('t', 'A', 'f', g * 10, 'u', g * 10 + 1)) FROM generate_series(0, 64) g)
        || '[{"t":"B","f":1,"u":2}]'::jsonb)::text
      """);

    await Assert.That(merged).IsEqualTo("""[{"f": 0, "t": "A", "u": 641}, {"f": 1, "t": "B", "u": 2}]""")
      .Because("65 ranges of one type are more than the 64 kept: their span covers every one, re-verifying more, never less");
  }

  // ── helpers ──────────────────────────────────────────────────────────

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  /// <summary>Epoch width 10; the local lane holds both types in epoch 0 (at 1 and 2), one at 15 (epoch 1) and one at 25
  /// (open epoch 2); epochs 0 and 1 are sealed, so the sealed end is 20.</summary>
  private static async Task _sealLocalLaneAsync(NpgsqlConnection conn) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', $1, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, WIDTH.ToString(CultureInfo.InvariantCulture));
    foreach (var (seq, type) in new (long, string)[] { (1, REWRITTEN), (2, UNTOUCHED), (15, UNTOUCHED), (25, REWRITTEN) }) {
      var id = await _insertAsync(conn, type, origin: null, originSequence: null, commitSequence: seq);
      await EmitChainDigestFold.FoldAsync(conn, id);
    }
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, string type, Guid? origin, long? originSequence, long commitSequence) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence)
      VALUES (@id, @id, @id, 'TestAggregate', 1, @t, NULL, 0, @cs, NOW() - INTERVAL '2 hours', @o, @seq)
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("cs", commitSequence);
    cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)originSequence ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  /// <summary>A rewrite of a range of the local lane, as the removal and reclassification paths make it: the range's refold
  /// (naming the types the caller changed, or none) and the bump in one transaction.</summary>
  private static async Task _rangeRewriteAsync(NpgsqlConnection conn, long from, long to, string[]? types) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = $"SELECT _wh_refold_epochs_covering_types({LOCAL}, $1, $2, $3)";
      cmd.Parameters.Add(new NpgsqlParameter { Value = from });
      cmd.Parameters.Add(new NpgsqlParameter { Value = to });
      cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = (object?)types ?? DBNull.Value });
      await cmd.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
    await tx.CommitAsync();
  }

  /// <summary>One generation whose rewrite reached [from, until) of one type (null: types not known).</summary>
  private static async Task _noteRangeAsync(NpgsqlConnection conn, long from, long until, string? type) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT _wh_note_origin_rewrite_range($1, $2, $3)";
      cmd.Parameters.Add(new NpgsqlParameter { Value = from });
      cmd.Parameters.Add(new NpgsqlParameter { Value = until });
      object types = type is null ? DBNull.Value : new[] { type };
      cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = types });
      await cmd.ExecuteNonQueryAsync();
    }
    await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
    await tx.CommitAsync();
  }

  private static async Task<string> _normalizedAsync(NpgsqlConnection conn, string type) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT event_type FROM wh_digest_epochs WHERE origin_service_id = {LOCAL} AND event_type LIKE $1 LIMIT 1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = type.Split(',')[0] + "%" });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _generationAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE((SELECT setting_value::bigint FROM wh_settings WHERE setting_key = 'integrity_origin_generation'), 0)";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _scalarTextAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    do {
      while (await reader.ReadAsync()) {
        // Drained: run for its effect.
      }
    } while (await reader.NextResultAsync());
  }
}
