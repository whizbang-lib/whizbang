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
/// #3046: every path that rewrites an origin's own history records the rewrite for the types it changed, so a consumer of
/// other types keeps its seal. Each test rewrites one type (<see cref="REWRITTEN"/>) of a local lane that holds another
/// (<see cref="OTHER"/>) in the same sealed epochs and above the sealed end, through the writer's own entry point, and
/// asserts the answer names no range of the other type and none of unknown types: a consumer of the other type counts
/// nothing (<c>IntegrityManifestReceptor.RewriteRangesFor</c>) and keeps its seal.
/// </summary>
/// <remarks>
/// The writers, by how they record (enumerated from every function that notes a rewrite or bumps the generation):
/// a sealed epoch's refold (<c>_wh_fold_digest_epoch</c>, reached from the commit refold of a write into a sealed epoch, the
/// drift heal, the superseding recount, lane repair and placement) records the types whose bucket changed, exactly; a
/// range rewrite (<c>_wh_refold_epochs_covering</c>) leaves its sealed part to those refolds and records the part above
/// the sealed end for the types its caller names: reclassification and the retired-type purge name theirs (1252).
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1250_ARewriteRecordsTheRangesItReached.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1252_ReclassificationAndPurgeRecordTheTypesTheyChanged.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
[Category("Integration")]
[Category("Shard4")]
public class RewriteWriterTypeScopeSqlTests : EFCoreTestBase {
  private const string REWRITTEN = "Contracts.StepRecorded, Contracts";
  private const string OTHER = "Contracts.EntryAppended, Contracts";
  private const string RENAMED = "Contracts.StepNoted, Contracts";
  private const long WIDTH = 10;
  private const string LOCAL = "'00000000-0000-0000-0000-000000000000'::uuid";

  [Test]
  public async Task Reclassification_RecordsOnlyTheTypesItReclassified_AboveTheSealedEndTooAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT * FROM reclassify_events_ephemeral($1)", (object)new[] { REWRITTEN });

    await _assertOnlyTheRewrittenTypeAsync(since, "a reclassification of one type changes that type's fold only");
  }

  [Test]
  public async Task RetiredTypePurge_RecordsOnlyTheRetiredTypes_AboveTheSealedEndTooAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT * FROM wh_retire_event_types($1, 500)", (object)new[] { REWRITTEN.Split(',')[0] });

    await _assertOnlyTheRewrittenTypeAsync(since, "a purge of one type removes that type's events only");
  }

  [Test]
  public async Task SealedEpochRefold_OfADriftedFold_RecordsOnlyTheDriftedTypeAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var since = await _generationAsync(conn);

    // The stored fold of one type drifted from its events; the refold of the sealed epochs puts it right.
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, $"UPDATE wh_digest_epochs SET digest_lo = digest_lo # 1 WHERE origin_service_id = {LOCAL} AND event_type = $1", REWRITTEN);
      await _execAsync(conn, $"SELECT refold_digest_epochs({LOCAL}, 0, 1)");
      await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
      await tx.CommitAsync();
    }

    await _assertOnlyTheRewrittenTypeAsync(since, "the refold compares each bucket and names the ones that changed");
  }

  [Test]
  public async Task LaneRepair_MovingOneTypesEventIntoASealedEpoch_RecordsOnlyItsTypeAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var moved = await _insertAsync(conn, REWRITTEN, commitSequence: 7, origin: TrackedGuid.New().Value);
    var since = await _generationAsync(conn);

    // An event held under a peer's lane is returned to this service's own, inside sealed epoch 0 (the commit refolds it).
    await _execAsync(conn, "UPDATE wh_event_store SET origin_service_id = NULL, origin_commit_sequence = NULL WHERE event_id = $1", moved);

    await _assertOnlyTheRewrittenTypeAsync(since, "the write into the sealed epoch changed that type's bucket only");
  }

  [Test]
  public async Task TypeRename_HealedByTheRefold_RecordsTheOldAndNewNamesOnlyAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var since = await _generationAsync(conn);

    // The rename tool rewrites the stored name and refolds nothing; the drift heal's refold of the sealed epochs records it.
    var rewritten = await _storedAsync(conn, REWRITTEN);
    await _execAsync(conn, "UPDATE wh_event_store SET event_type = $1 WHERE event_type = $2", RENAMED, rewritten);
    await using (var tx = await conn.BeginTransactionAsync()) {
      await _execAsync(conn, $"SELECT refold_digest_epochs({LOCAL}, 0, 1)");
      await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
      await tx.CommitAsync();
    }

    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite!.Scope!.Ranges!.Select(r => r.EventType).Distinct().ToList())
      .IsEquivalentTo(new List<string?> { rewritten, RENAMED })
      .Because("the old name's buckets went and the new name's came; the other type's stayed");
  }

  [Test]
  public async Task TheTypesChanged_IncludeTheTypesSharingASupersedingKeyAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    var retired = await _insertAsync(conn, REWRITTEN, commitSequence: 3, stream: stream, key: "k", group: "g");
    _ = await _insertAsync(conn, OTHER, commitSequence: 4, stream: stream, key: "k", group: "g");
    _ = await _insertAsync(conn, RENAMED, commitSequence: 5, stream: stream);

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT _wh_rewritten_types_of($1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = new[] { retired } });
    var types = (string[])(await cmd.ExecuteScalarAsync())!;

    await Assert.That(types).IsEquivalentTo([await _storedAsync(conn, OTHER), await _storedAsync(conn, REWRITTEN)])
      .Because("the key's slot is counted once in its epoch: moving the retired copy can move the slot to the other type of "
        + "its group; the stream's unkeyed event is not touched");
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

  private async Task _assertOnlyTheRewrittenTypeAsync(long since, string because) {
    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    await Assert.That(rewrite).IsNotNull().Because("precondition: the rewrite moved the generation");
    await Assert.That(rewrite!.Scope!.Ranges).IsNotNull();
    await Assert.That(rewrite.Scope.Ranges!.Count).IsGreaterThan(0).Because("precondition: the rewrite reached history");
    // The name the events were stored under (the purge removes them, so it is not read back after it).
    await Assert.That(rewrite.Scope.Ranges!.All(r => r.EventType == REWRITTEN)).IsTrue()
      .Because($"{because}: a range of {OTHER}, or of unknown types, would lower the seal of a consumer of {OTHER}; recorded: "
        + string.Join(", ", rewrite.Scope.Ranges!.Select(r => $"{r.EventType ?? "(unknown)"} [{r.From}, {r.Until})")));
  }

  /// <summary>Epoch width 10; each type with one event in epoch 0, one in epoch 1 and one above the sealed end (20), each
  /// on a stream of its own; epochs 0 and 1 are sealed.</summary>
  private static async Task _laneOfTwoTypesAsync(NpgsqlConnection conn) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', $1, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, WIDTH.ToString(CultureInfo.InvariantCulture));
    foreach (var (seq, type) in new (long, string)[] { (1, REWRITTEN), (2, OTHER), (15, REWRITTEN), (16, OTHER), (25, REWRITTEN), (26, OTHER) }) {
      var id = await _insertAsync(conn, type, commitSequence: seq);
      await EmitChainDigestFold.FoldAsync(conn, id);
    }
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _sealedEndAsync(conn)).IsEqualTo(20L).Because("precondition: epochs 0 and 1 are sealed, epoch 2 open");
  }

  /// <summary>The name the store holds a type's events under.</summary>
  private static async Task<string> _storedAsync(NpgsqlConnection conn, string type) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_event_store WHERE event_type LIKE $1 LIMIT 1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = type.Split(',')[0] + "%" });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _sealedEndAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT (closed_through_epoch + 1) * epoch_width FROM wh_digest_epoch_frontiers WHERE origin_service_id = {LOCAL}";
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid> _insertAsync(NpgsqlConnection conn, string type, long commitSequence, Guid? origin = null,
      Guid? stream = null, string? key = null, string? group = null) {
    var id = TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, flags,
                                  commit_sequence, created_at, origin_service_id, origin_commit_sequence, supersede_key, supersede_group)
      VALUES (@id, @s, @s, 'TestAggregate', @v, @t, NULL, 0, @cs, NOW() - INTERVAL '2 hours', @o, @os, @k, @g)
      """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("s", stream ?? id);
    cmd.Parameters.AddWithValue("v", (int)commitSequence);
    cmd.Parameters.AddWithValue("t", type);
    cmd.Parameters.AddWithValue("cs", commitSequence);
    cmd.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("os", NpgsqlDbType.Bigint) { Value = origin is null ? DBNull.Value : 40L });
    cmd.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Text) { Value = (object?)key ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("g", NpgsqlDbType.Text) { Value = (object?)group ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<long> _generationAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE((SELECT setting_value::bigint FROM wh_settings WHERE setting_key = 'integrity_origin_generation'), 0)";
    return (long)(await cmd.ExecuteScalarAsync())!;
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
