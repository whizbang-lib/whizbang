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
/// the sealed end for the types its caller names: reclassification and the retired-type purge name theirs (1252), and
/// the restore of a stream archived before cuts carried the types it restored (1253). The exclusions and the redelivery
/// reconciles refold only a received lane (an exclusion refuses this service's own events; a reconcile moves events into
/// their origin's lane) and this service's own through each epoch's refold, so they record nothing of unknown types
/// either. Each test also hands the answer to a consumer of <see cref="OTHER"/> that is sealed above it and keeps verified
/// history above that, and asserts its guard leaves both where they were.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1250_ARewriteRecordsTheRangesItReached.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1252_ReclassificationAndPurgeRecordTheTypesTheyChanged.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1253_AnArchiveRestoreRecordsTheTypesItRestored.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-rewrite-records-only-the-types-it-changed</docs>
[Category("Integration")]
[Category("Shard4")]
public partial class RewriteWriterTypeScopeSqlTests : EFCoreTestBase {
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
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
  }

  [Test]
  public async Task RetiredTypePurge_RecordsOnlyTheRetiredTypes_AboveTheSealedEndTooAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT * FROM wh_retire_event_types($1, 500)", (object)new[] { REWRITTEN.Split(',')[0] });

    await _assertOnlyTheRewrittenTypeAsync(since, "a purge of one type removes that type's events only");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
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
  public async Task ArchiveRestore_OfAStreamArchivedBeforeCutsCarried_RecordsOnlyItsTypes_AboveTheSealedEndTooAsync() {
    await using var conn = await _openAsync();
    // A stream of the rewritten type with an event in sealed epoch 0 and one above the sealed end.
    var archived = TrackedGuid.New().Value;
    await _laneOfTwoTypesAsync(conn, (5, REWRITTEN, archived), (27, REWRITTEN, archived));
    await _archiveAsAnEarlierReleaseDidAsync(conn, archived);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT * FROM wh_restore_archived_stream($1)", archived);

    await _assertOnlyTheRewrittenTypeAsync(since, "the restore folds back the events of the type it restored only");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
  }

  [Test]
  [Arguments("SELECT * FROM wh_adopt_redelivered_origin($1, $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundle_by_first_hop($1, NULL, $2, $3)")]
  [Arguments("SELECT * FROM wh_reconcile_redelivered_bundle_counting_satisfied($1, NULL, $2, $3)")]
  public async Task RedeliveryReconcile_AdoptingOneTypesEventsIntoTheirOrigin_RecordsOnlyItsTypeAsync(string reconcile) {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    // Events of the rewritten type stored here without an origin, one in sealed epoch 0 and one above the sealed end, are
    // redelivered by their origin, which takes them into its own lane.
    var adopted = await _idsAtAsync(conn, 1, 25);
    var since = await _generationAsync(conn);

    await _execAsync(conn, reconcile, TrackedGuid.New().Value, adopted, new long[] { 100, 101 });

    await _assertOnlyTheRewrittenTypeAsync(since, "the events that left this service's lane are of the rewritten type only");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
  }

  [Test]
  public async Task Exclusion_AndItsReversal_OfAReceivedType_RecordNoRewriteOfThisServicesLaneAsync() {
    await using var conn = await _openAsync();
    await _laneOfTwoTypesAsync(conn);
    var received = await _insertAsync(conn, REWRITTEN, commitSequence: 28, origin: TrackedGuid.New().Value);
    await EmitChainDigestFold.FoldAsync(conn, received);
    var since = await _generationAsync(conn);

    await _execAsync(conn, "SELECT * FROM wh_integrity_exclude($1, 'test', 'operator', NULL, 'this-svc', NOW())", (object)new[] { received });
    await Assert.That(await _flagsAsync(conn, received) & 256).IsEqualTo(256).Because("precondition: the exclusion marked the event");
    await Assert.That(await _generationAsync(conn)).IsEqualTo(since)
      .Because("an exclusion takes a received event out of its origin's lane, which no consumer of this service verifies");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);

    await _execAsync(conn, "SELECT * FROM wh_integrity_unexclude($1, 'test', 'operator', NULL, NOW())", (object)new[] { received });
    await Assert.That(await _flagsAsync(conn, received) & 256).IsEqualTo(0).Because("precondition: the reversal unmarked the event");
    await Assert.That(await _generationAsync(conn)).IsEqualTo(since).Because("and so does its reversal");
    await _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(conn, since);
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

  /// <summary>
  /// A consumer of <see cref="OTHER"/> only, at generation <paramref name="since"/>, sealed through 12 and keeping [14, 40)
  /// verified (both reach every epoch and the open part of the lane), takes the answer as its receptor does
  /// (<c>IntegrityManifestReceptor.RewriteFloorFor</c> and <c>RewriteRangesFor</c>, counting the types it compares and
  /// those not known): its guard must leave the seal and the kept range where they were.
  /// </summary>
  private async Task _assertAConsumerOfTheOtherTypeKeepsItsSealAsync(NpgsqlConnection conn, long since) {
    var origin = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at, origin_generation, verified_above_from, verified_above_until)
      VALUES ($1, 12, NOW(), $2, ARRAY[14]::bigint[], ARRAY[40]::bigint[])
      """, origin, since);
    var rewrite = await _coordinator().GetIntegrityHistoryRewriteAsync(since);
    var answer = new IntegrityManifest {
      ManifestStreamId = origin,
      OriginServiceId = origin,
      OriginServiceName = "origin",
      RewrittenSinceGeneration = since,
      RewrittenFrom = rewrite?.RewrittenFrom,
      RewriteScope = rewrite?.Scope,
    };
    static bool Counts(string type) => type == OTHER;
    var guard = new IntegrityHistoryRewrite(since, IntegrityManifestReceptor.RewriteFloorFor(answer, Counts)) {
      Ranges = IntegrityManifestReceptor.RewriteRangesFor(answer, Counts),
    };
    var coordinator = _coordinator();

    await Assert.That(await coordinator.EnsureIntegritySealGenerationAsync(origin, await _generationAsync(conn), guard)).IsTrue()
      .Because("nothing a consumer of the other type verified changed, so the round in flight stands");
    await Assert.That(await coordinator.GetIntegritySealAsync(origin)).IsEqualTo(12L)
      .Because("a range of the other type, or of unknown types, below the seal would lower it");
    await Assert.That(await _keptAsync(conn, origin)).IsEqualTo("14-40")
      .Because("a range of the other type, or of unknown types, above the seal would take a piece out of what it keeps");
  }

  /// <summary>The kept ranges of a consumer's seal, as from-until pairs.</summary>
  private static async Task<string> _keptAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(r.f || '-' || r.u, ',' ORDER BY r.f), '')
      FROM wh_integrity_seals s
      LEFT JOIN LATERAL unnest(s.verified_above_from, s.verified_above_until) AS r(f, u) ON true
      WHERE s.origin_service_id = $1
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// What an archive of a whole stream did before cuts carried their digest (460): the events moved to the archive, their
  /// buckets went and nothing was carried, and the sealed epochs they sat in were refolded without them and the generation
  /// moved. Written by hand: today's archive carries, and refuses a stream above the sealed end.
  /// </summary>
  private static async Task _archiveAsAnEarlierReleaseDidAsync(NpgsqlConnection conn, Guid stream) {
    await using var tx = await conn.BeginTransactionAsync();
    await _execAsync(conn, """
      INSERT INTO wh_event_archive
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, event_data, metadata, scope, version, created_at,
         flags, commit_sequence, origin_service_id, origin_commit_sequence, insert_order)
      SELECT es.event_id, es.stream_id, es.aggregate_id, es.aggregate_type, es.event_type, NULL, NULL, es.scope, es.version,
             es.created_at, es.flags, es.commit_sequence, es.origin_service_id, es.origin_commit_sequence, es.insert_order
      FROM wh_event_store es
      WHERE es.stream_id = $1
      """, stream);
    await _execAsync(conn, "DELETE FROM wh_stream_digests WHERE stream_id = $1", stream);
    await _execAsync(conn, "DELETE FROM wh_event_store WHERE stream_id = $1", stream);
    await _execAsync(conn, $"SELECT refold_digest_epochs({LOCAL}, 0, 1)");
    await _execAsync(conn, "SELECT _wh_bump_origin_generation()");
    await tx.CommitAsync();
  }

  /// <summary>The ids of the local lane's events at the positions.</summary>
  private static async Task<Guid[]> _idsAtAsync(NpgsqlConnection conn, params long[] positions) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT array_agg(event_id ORDER BY commit_sequence) FROM wh_event_store WHERE origin_service_id IS NULL AND commit_sequence = ANY($1)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = positions });
    return (Guid[])(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<int> _flagsAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(flags, 0) FROM wh_event_store WHERE event_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = eventId });
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>Epoch width 10; each type with one event in epoch 0, one in epoch 1 and one above the sealed end (20), each
  /// on a stream of its own, and any <paramref name="more"/> events on the streams they name; epochs 0 and 1 are sealed.</summary>
  private static async Task _laneOfTwoTypesAsync(NpgsqlConnection conn, params (long Seq, string Type, Guid Stream)[] more) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', $1, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, WIDTH.ToString(CultureInfo.InvariantCulture));
    foreach (var (seq, type) in new (long, string)[] { (1, REWRITTEN), (2, OTHER), (15, REWRITTEN), (16, OTHER), (25, REWRITTEN), (26, OTHER) }) {
      var id = await _insertAsync(conn, type, commitSequence: seq);
      await EmitChainDigestFold.FoldAsync(conn, id);
    }
    foreach (var (seq, type, stream) in more) {
      await EmitChainDigestFold.FoldAsync(conn, await _insertAsync(conn, type, commitSequence: seq, stream: stream));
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
