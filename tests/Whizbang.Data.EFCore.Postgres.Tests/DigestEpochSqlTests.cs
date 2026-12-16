// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Epoch substrate for bounded integrity reconciliation (migration 092), against real Postgres.
///
/// <para>
/// Epochs partition each origin lane's commit-sequence space into fixed-width windows and store one
/// immutable XOR fold per <c>(origin, tenant, type, epoch)</c> bucket. Any sequence range then
/// composes by XOR of epoch folds — which is what lets reconciliation stop re-reading history: the
/// exchange cost becomes proportional to the open window, not to everything ever stored.
/// </para>
///
/// <para>
/// Deliberate design point these tests pin: epochs are derived at CLOSURE time by a range recompute
/// against the event store — the emit chain is untouched. The local lane's commit sequence is
/// stamped asynchronously (~1ms after emit), so epoch assignment at emit time is impossible for it;
/// deriving at closure keeps the hot path byte-identical and gives both lanes one mechanism.
/// </para>
///
/// <para>
/// Contract under test:
/// <c>close_digest_epochs(p_now, p_settle_seconds, p_max_epochs) RETURNS INT</c> — advances each
/// lane's contiguous frontier, folding every closable epoch into bucket rows. An epoch is closable
/// only when the lane's settled maximum sequence lies beyond it AND no unsettled event sits inside
/// its range — the second guard exists because a RECEIVED lane can get a fresh-arrived event with
/// an old origin sequence (redelivery), which a settled-max check alone would seal over.
/// <c>refold_digest_epochs(p_origin_lane, p_from, p_to) RETURNS INT</c> — recomputes closed epochs
/// after a repair back-fills events into their range. The zero UUID is the local lane, matching
/// the wh_stream_digests normalization.
/// </para>
/// </summary>
/// <docs>resilience/stream-integrity</docs>
[Category("Integration")]
[Category("Shard2")]
public class DigestEpochSqlTests : EFCoreTestBase {

  private const string ZERO = "00000000-0000-0000-0000-000000000000";

  /// <summary>The event-store flag an at-most-once occurrence carries (<c>EventFlags.AtMostOnce</c>).</summary>
  private const int AT_MOST_ONCE_FLAG = 32;

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task _setWidthAsync(NpgsqlConnection conn, long width) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', @w, 'integer', 'test epoch width')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """;
    cmd.Parameters.AddWithValue("w", width.ToString(System.Globalization.CultureInfo.InvariantCulture));
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Seeds one LOCAL-lane event (origin_service_id NULL) with an explicit commit sequence.</summary>
  private static async Task _seedLocalAsync(NpgsqlConnection conn, Guid streamId, Guid eventId,
      string eventType, long commitSeq, bool settled, int flags = 0, string? tenant = null) {
    await using (var store = conn.CreateCommand()) {
      store.CommandText = $"""
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
           commit_sequence, flags, created_at)
        VALUES (@event, @stream, @stream, 'TestAggregate', @type, @scope::jsonb, @seq,
                @seq, @flags, NOW() - INTERVAL '{(settled ? "2 hours" : "0 seconds")}')
        """;
      store.Parameters.AddWithValue("event", eventId);
      store.Parameters.AddWithValue("stream", streamId);
      store.Parameters.AddWithValue("type", eventType);
      store.Parameters.AddWithValue("scope", tenant is null ? "null" : $"{{\"t\":\"{tenant}\"}}");
      store.Parameters.AddWithValue("seq", commitSeq);
      store.Parameters.AddWithValue(nameof(flags), flags);
      await store.ExecuteNonQueryAsync();
    }
    await using var body = conn.CreateCommand();
    body.CommandText = """
        INSERT INTO wh_event_body (event_id, event_data, metadata)
        VALUES (@event, '{"seeded":true}'::jsonb, @meta::jsonb)
        """;
    body.Parameters.AddWithValue("event", eventId);
    body.Parameters.AddWithValue("meta", "{}");
    await body.ExecuteNonQueryAsync();
    await EmitChainDigestFold.FoldAsync(conn, eventId);
  }

  /// <summary>Seeds one RECEIVED-lane event carrying the origin's stamp; the local commit sequence
  /// is unrelated to the origin sequence, exactly as with real cross-service delivery.</summary>
  private static async Task _seedReceivedAsync(NpgsqlConnection conn, Guid origin, Guid streamId,
      Guid eventId, string eventType, long originSeq, bool settled) {
    await using (var store = conn.CreateCommand()) {
      store.CommandText = $"""
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
           commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
        VALUES (@event, @stream, @stream, 'TestAggregate', @type, 'null'::jsonb, @oseq,
                nextval('wh_commit_seq'), 0, NOW() - INTERVAL '{(settled ? "2 hours" : "0 seconds")}',
                @origin, @oseq)
        """;
      store.Parameters.AddWithValue("event", eventId);
      store.Parameters.AddWithValue("stream", streamId);
      store.Parameters.AddWithValue("type", eventType);
      store.Parameters.AddWithValue(nameof(origin), origin);
      store.Parameters.AddWithValue("oseq", originSeq);
      await store.ExecuteNonQueryAsync();
    }
    await using var body = conn.CreateCommand();
    body.CommandText = """
        INSERT INTO wh_event_body (event_id, event_data, metadata)
        VALUES (@event, '{"seeded":true}'::jsonb, '{}'::jsonb)
        """;
    body.Parameters.AddWithValue("event", eventId);
    await body.ExecuteNonQueryAsync();
    await EmitChainDigestFold.FoldAsync(conn, eventId);
  }

  private static async Task<int> _closeAsync(NpgsqlConnection conn, int settleSeconds = 3600, int maxEpochs = 100) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT close_digest_epochs(NOW(), @settle, @max)";
    cmd.Parameters.AddWithValue("settle", settleSeconds);
    cmd.Parameters.AddWithValue("max", maxEpochs);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<(long Lo, long Hi, int Count)?> _epochRowAsync(NpgsqlConnection conn,
      string originLane, string tenant, string eventType, long epochId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT digest_lo, digest_hi, event_count FROM wh_digest_epochs
      WHERE origin_service_id = @o::uuid AND scope_tenant = @t AND event_type = @ty AND epoch_id = @e
      """;
    cmd.Parameters.AddWithValue("o", originLane);
    cmd.Parameters.AddWithValue("t", tenant);
    cmd.Parameters.AddWithValue("ty", eventType);
    cmd.Parameters.AddWithValue("e", epochId);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return null;
    }
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2));
  }

  /// <summary>The expected fold, computed by the same primitive the production SQL uses.</summary>
  private static async Task<(long Lo, long Hi)> _expectedFoldAsync(NpgsqlConnection conn, params Guid[] eventIds) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT bit_xor(hashtextextended(x::text, 0)), bit_xor(hashtextextended(x::text, 1))
      FROM unnest(@ids::uuid[]) AS x
      """;
    cmd.Parameters.AddWithValue("ids", eventIds);
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  [Test]
  public async Task CloseDigestEpochs_SettledLowerEpoch_ClosesWithCorrectFoldAsync() {
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();
    var e1 = Guid.NewGuid();
    var e2 = Guid.NewGuid();

    // Epoch 0 = sequences [0, 100): two settled events. Epoch 1 holds the settled maximum (105),
    // so epoch 1 itself stays OPEN — the lane will keep appending into it — and only epoch 0 closes.
    await _seedLocalAsync(conn, stream, e1, "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, e2, "Contracts.EpochProbe", 10, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 105, settled: true);

    var closed = await _closeAsync(conn);

    await Assert.That(closed).IsGreaterThanOrEqualTo(1)
      .Because("epoch 0 is fully settled and below the frontier target — it must close");

    var row = await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0);
    await Assert.That(row.HasValue).IsTrue()
      .Because("closing must materialize the bucket-epoch fold row");
    var (Lo, Hi) = await _expectedFoldAsync(conn, e1, e2);
    await Assert.That(row!.Value.Lo).IsEqualTo(Lo)
      .Because("the fold must be the XOR of exactly the epoch's events — lane 0");
    await Assert.That(row.Value.Hi).IsEqualTo(Hi)
      .Because("and lane 1; a wrong fold silently corrupts every future range comparison");
    await Assert.That(row.Value.Count).IsEqualTo(2);

    await Assert.That(await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 1)).IsNull()
      .Because("the epoch holding the settled maximum stays open — later events land in it");
  }

  [Test]
  public async Task CloseDigestEpochs_FreshArrivalWithOldOriginSequence_BlocksThatEpochAsync() {
    // The guard that makes closure safe for RECEIVED lanes: redelivery can land a fresh event with
    // an OLD origin sequence. A settled-max frontier alone would close over it and the fold would
    // be stale from birth. An epoch with any unsettled event in range must not close — and because
    // the frontier is contiguous, closure stalls there until the arrival settles.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var origin = Guid.NewGuid();
    var stream = Guid.NewGuid();

    await _seedReceivedAsync(conn, origin, stream, Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedReceivedAsync(conn, origin, stream, Guid.NewGuid(), "Contracts.EpochProbe", 50, settled: false); // fresh, old seq
    await _seedReceivedAsync(conn, origin, stream, Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);

    _ = await _closeAsync(conn);

    await Assert.That(await _epochRowAsync(conn, origin.ToString(), "", "Contracts.EpochProbe", 0)).IsNull()
      .Because("an unsettled event inside the range means the fold would be incomplete — the epoch must wait");
  }

  /// <summary>
  /// #3087: the fold now answers the redelivery guard from its own read of the range, and the guard still asks about
  /// every event in it, not only the ones the fold counts: a fresh ephemeral event on the local lane holds its epoch open
  /// as it did when the question was asked apart.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_AFreshEventTheFoldDoesNotCount_StillBlocksItsEpochAsync() {
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 50, settled: false, flags: 8); // fresh, not counted
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);

    var closed = await _closeAsync(conn);

    await Assert.That(closed).IsEqualTo(0)
      .Because("the epoch holding the fresh event is the lane's first, and the frontier is contiguous");
    await Assert.That(await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0)).IsNull()
      .Because("an unsettled event in the range holds the epoch open whether or not the fold counts it");
  }

  [Test]
  public async Task CloseDigestEpochs_EphemeralAndAtMostOnce_ExcludedFromFoldAsync() {
    // Regression lock for the proposal's open question 3, settled by reading the emit chain:
    // ephemeral-born events (flags & 8) never enter the fold, so the reaper and the tier-2 pointer
    // prune are NOT seal-invalidation sites. At-most-once occurrences are excluded for the same
    // reason they are excluded from the running digests: they may legitimately never arrive.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();
    var kept = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, kept, "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 6, settled: true, flags: 8);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 7, settled: true, flags: AT_MOST_ONCE_FLAG);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 105, settled: true);

    _ = await _closeAsync(conn);

    var row = await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0);
    await Assert.That(row.HasValue).IsTrue();
    var (Lo, _) = await _expectedFoldAsync(conn, kept);
    await Assert.That(row!.Value.Count).IsEqualTo(1)
      .Because("ephemeral and at-most-once events must not be counted — they are outside the audited set");
    await Assert.That(row.Value.Lo).IsEqualTo(Lo)
      .Because("and must not be folded — otherwise every reap would corrupt a sealed epoch");
  }

  [Test]
  public async Task CloseDigestEpochs_ReceivedLane_KeysOnOriginSequenceAsync() {
    // The received lane's epochs are keyed by the ORIGIN's sequence, not the local one — the local
    // commit sequence of a received event is unrelated to its position in the origin's history.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var origin = Guid.NewGuid();
    var stream = Guid.NewGuid();
    var e1 = Guid.NewGuid();
    var e2 = Guid.NewGuid();

    await _seedReceivedAsync(conn, origin, stream, e1, "Contracts.EpochProbe", 3, settled: true);
    await _seedReceivedAsync(conn, origin, stream, e2, "Contracts.EpochProbe", 7, settled: true);
    await _seedReceivedAsync(conn, origin, stream, Guid.NewGuid(), "Contracts.EpochProbe", 130, settled: true);

    _ = await _closeAsync(conn);

    var row = await _epochRowAsync(conn, origin.ToString(), "", "Contracts.EpochProbe", 0);
    await Assert.That(row.HasValue).IsTrue()
      .Because("each origin gets its own lane with its own frontier");
    var (Lo, _) = await _expectedFoldAsync(conn, e1, e2);
    await Assert.That(row!.Value.Lo).IsEqualTo(Lo);
    await Assert.That(row.Value.Count).IsEqualTo(2);

    await Assert.That(await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0)).IsNull()
      .Because("received events must not leak into the local lane's epochs");
  }

  [Test]
  public async Task CloseDigestEpochs_SecondCall_IsIdempotentAsync() {
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();
    var e1 = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, e1, "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 105, settled: true);

    _ = await _closeAsync(conn);
    var first = await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0);
    var second = await _closeAsync(conn);
    var after = await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0);

    await Assert.That(second).IsEqualTo(0)
      .Because("nothing new became closable — a second pass must not re-close or double-fold");
    await Assert.That(after!.Value.Lo).IsEqualTo(first!.Value.Lo)
      .Because("closed rows are immutable outside an explicit refold");
    await Assert.That(after.Value.Count).IsEqualTo(first.Value.Count);
  }

  [Test]
  public async Task RefoldDigestEpochs_LateArrivalIntoClosedEpoch_MatchesExpectedAsync() {
    // The repair path: after a backfill delivers events whose origin sequence falls inside an
    // already-closed epoch, the repairer refolds that range explicitly. The nightly self-sweep is
    // the backstop for anything that skips this call.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();
    var e1 = Guid.NewGuid();
    var late = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, e1, "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 105, settled: true);
    _ = await _closeAsync(conn);

    await _seedLocalAsync(conn, stream, late, "Contracts.EpochProbe", 9, settled: true);

    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT refold_digest_epochs(@lane::uuid, 0, 0)";
      cmd.Parameters.AddWithValue("lane", ZERO);
      var refolded = (int)(await cmd.ExecuteScalarAsync())!;
      await Assert.That(refolded).IsGreaterThanOrEqualTo(1)
        .Because("the closed epoch's range gained an event — the refold must touch it");
    }

    var row = await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0);
    var (Lo, _) = await _expectedFoldAsync(conn, e1, late);
    await Assert.That(row!.Value.Lo).IsEqualTo(Lo)
      .Because("after refold the epoch reflects the repaired reality, not the stale pre-repair fold");
    await Assert.That(row.Value.Count).IsEqualTo(2);
  }

  [Test]
  public async Task EpochWidth_PinnedAtFirstClose_LaterSettingChangeIsIgnoredAsync() {
    // Epoch identity is floor(seq / width): changing the width remaps every epoch boundary and
    // makes existing folds meaningless. The width is therefore pinned per lane at first close —
    // changing the setting afterwards must not shift the boundaries of an existing lane.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 105, settled: true);
    _ = await _closeAsync(conn);
    await Assert.That((await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0)).HasValue).IsTrue();

    // Sabotage the setting, extend history, close again: epoch 1 must close at the ORIGINAL width.
    await _setWidthAsync(conn, 10);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 205, settled: true);
    _ = await _closeAsync(conn);

    await Assert.That((await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 1)).HasValue).IsTrue()
      .Because("epoch 1 under the pinned width [100,200) is closable once the frontier passes it");
  }

  [Test]
  public async Task Coordinator_CloseDigestEpochsAsync_DrivesTheSqlFunctionAsync() {
    // The C# seam MaintenanceWorker rides. The Core default returns the "unsupported" sentinel, so
    // this pins that the Postgres coordinator actually overrides it and reaches the function — a
    // wiring mistake here would leave the substrate inert while every unit test stayed green
    // (the fake-channel lesson: prove the live effect, not the enqueue).
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    await _setWidthAsync(conn, 100);
    var stream = Guid.NewGuid();

    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 7, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochProbe", 130, settled: true);

    var closed = await coordinator.CloseDigestEpochsAsync(settleSeconds: 3600, maxEpochs: 100);

    await Assert.That(closed).IsGreaterThanOrEqualTo(1)
      .Because("epoch 0 was closable, and the coordinator must have actually run the closure to know that");
    await Assert.That((await _epochRowAsync(conn, ZERO, "", "Contracts.EpochProbe", 0)).HasValue).IsTrue()
      .Because("the live effect — a persisted epoch row — is the proof the call reached the database");
  }

  [Test]
  public async Task Coordinator_CloseDigestEpochsAsync_WithAWidth_SetsItForLanesClosedFromNowOnAsync() {
    // #2353: Sealing:EpochWidth is the configuration path of the store's integrity_epoch_width. It is written before the
    // closure pass, so a lane met for the first time pins it; a lane already pinned keeps its own.
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var stream = Guid.NewGuid();
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochWidthProbe", 7, settled: true);
    await _seedLocalAsync(conn, stream, Guid.NewGuid(), "Contracts.EpochWidthProbe", 130, settled: true);

    _ = await coordinator.CloseDigestEpochsAsync(settleSeconds: 3600, maxEpochs: 100, epochWidth: 50);

    await using var width = conn.CreateCommand();
    width.CommandText = "SELECT epoch_width FROM wh_digest_epoch_frontiers WHERE origin_service_id = @z::uuid";
    width.Parameters.AddWithValue("z", ZERO);
    await Assert.That((long)(await width.ExecuteScalarAsync())!).IsEqualTo(50L)
      .Because("the lane was met for the first time under the configured width");
    await Assert.That((await _epochRowAsync(conn, ZERO, "", "Contracts.EpochWidthProbe", 0)).HasValue).IsTrue();

    _ = await coordinator.CloseDigestEpochsAsync(settleSeconds: 3600, maxEpochs: 100, epochWidth: 70);

    await Assert.That((long)(await width.ExecuteScalarAsync())!).IsEqualTo(50L)
      .Because("a pinned lane keeps its width: a new width would remap every boundary it already sealed");
  }

  [Test]
  public async Task CloseDigestEpochs_StarvedLane_GoesFirstUnderTheBudgetAsync() {
    // #515 sub-fix 1: the closure budget was global and the lane loop UNORDERED, so
    // whichever lanes the hash-agg emitted first ate the whole budget every cycle and
    // later lanes starved deterministically. Lanes now order least-recently-advanced
    // first, so the budget round-robins across cycles by construction.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var starved = Guid.NewGuid();
    var greedy = Guid.NewGuid();
    // Seed the GREEDY lane's events first — an unordered scan tends to emit it first.
    await _seedReceivedAsync(conn, greedy, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedReceivedAsync(conn, greedy, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);
    await _seedReceivedAsync(conn, starved, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedReceivedAsync(conn, starved, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);
    // The starved lane's frontier has not advanced for hours; the greedy lane's just did.
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
        VALUES (@starved, -1, 100, NOW() - INTERVAL '6 hours'),
               (@greedy, -1, 100, NOW() - INTERVAL '1 second')";
      seed.Parameters.AddWithValue("starved", starved);
      seed.Parameters.AddWithValue("greedy", greedy);
      await seed.ExecuteNonQueryAsync();
    }

    var closed = await _closeAsync(conn, maxEpochs: 1);

    await Assert.That(closed).IsEqualTo(1);
    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = @lane";
    q.Parameters.AddWithValue("lane", starved);
    await Assert.That((long)(await q.ExecuteScalarAsync() ?? -1L)).IsEqualTo(0L)
      .Because("one budget slot exists and the lane that has waited LONGEST must take it — "
             + "a frontier frozen for days while other lanes close every cycle was the "
             + "observed starvation");
  }

  /// <summary>
  /// #3087: the maintenance cycle closes one epoch per statement, so a statement whose budget is spent stops there: it
  /// visits no further lane (no frontier pinned, no settled maximum read), and the next statement takes the lane that has
  /// waited longest. Four epochs due across two lanes close in four statements, and a fifth closes nothing.
  /// </summary>
  [Test]
  public async Task CloseDigestEpochs_ABudgetOfOne_ClosesOneEpoch_AndVisitsNoLaneAfterItAsync() {
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var first = Guid.NewGuid();
    var second = Guid.NewGuid();
    foreach (var lane in new[] { first, second }) {
      // Settled maximum 250: epochs 0 and 1 of each lane are due.
      foreach (var seq in new long[] { 5, 150, 250 }) {
        await _seedReceivedAsync(conn, lane, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", seq, settled: true);
      }
    }

    var closed = await _closeAsync(conn, maxEpochs: 1);

    await Assert.That(closed).IsEqualTo(1);
    await Assert.That(await _frontierCountAsync(conn, first, second)).IsEqualTo(1L)
      .Because("the statement's one epoch was closed on the first lane it visited, so it visited no lane after it");

    List<int> rest = [];
    for (var call = 0; call < 4; call++) {
      rest.Add(await _closeAsync(conn, maxEpochs: 1));
    }

    await Assert.That(rest).IsEquivalentTo([1, 1, 1, 0], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each statement closes at most one epoch, and the one after the last closes nothing");
    await Assert.That(await _frontierCountAsync(conn, first, second, closedThrough: 1)).IsEqualTo(2L);
  }

  /// <summary>The frontier rows of <paramref name="a"/> and <paramref name="b"/>, closed through at least
  /// <paramref name="closedThrough"/>.</summary>
  private static async Task<long> _frontierCountAsync(NpgsqlConnection conn, Guid a, Guid b, long closedThrough = -1) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM wh_digest_epoch_frontiers
      WHERE origin_service_id = ANY(@lanes) AND closed_through_epoch >= @through
      """;
    cmd.Parameters.AddWithValue("lanes", new[] { a, b });
    cmd.Parameters.AddWithValue("through", closedThrough);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>
  /// #3087: a lane blocked by an unsettled event is read once per maintenance cycle. It has waited longest, so every
  /// statement that visits lanes in order reaches it first; the statement that finds it blocked reports it, and the
  /// cycle's later statements skip it, so the other lane's three due epochs close without reading it again. The next
  /// cycle reads it once more. Reads are counted where they happen, at the epoch fold's write, which every closure and
  /// every settled check goes through.
  /// </summary>
  [Test]
  public async Task Coordinator_ACycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync() {
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var blocked = Guid.NewGuid();
    var open = Guid.NewGuid();
    // Epoch 0 of the blocked lane is due (settled maximum 150) and holds an event that arrived inside the settle window.
    await _seedReceivedAsync(conn, blocked, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedReceivedAsync(conn, blocked, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 50, settled: false);
    await _seedReceivedAsync(conn, blocked, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);
    // Epochs 0, 1 and 2 of the other lane are due (settled maximum 350).
    foreach (var seq in new long[] { 5, 150, 250, 350 }) {
      await _seedReceivedAsync(conn, open, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", seq, settled: true);
    }
    // The blocked lane waited longest (inside the stall window, so it is not forced through).
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = """
        INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
        VALUES (@blocked, -1, 100, NOW() - INTERVAL '10 minutes'), (@open, -1, 100, NOW() - INTERVAL '5 minutes')
        """;
      seed.Parameters.AddWithValue(nameof(blocked), blocked);
      seed.Parameters.AddWithValue(nameof(open), open);
      await seed.ExecuteNonQueryAsync();
    }
    await _countEpochReadsAsync(conn);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var closed = await coordinator.CloseDigestEpochCycleAsync(settleSeconds: 3600, maxClosures: 64, epochWidth: null);

    await Assert.That(closed).IsEqualTo(3).Because("the other lane's epochs close as before");
    await Assert.That(await _frontierOfAsync(conn, open)).IsEqualTo(2L);
    await Assert.That(await _frontierOfAsync(conn, blocked)).IsEqualTo(-1L).Because("the unsettled event still blocks it");
    await Assert.That(await _epochReadsAsync(conn, blocked)).IsEqualTo(1L)
      .Because("the statement that found the lane blocked reported it, and the cycle's later statements skipped it");

    // With the width the maintenance worker writes each cycle (the lanes' own, so nothing changes).
    var again = await coordinator.CloseDigestEpochCycleAsync(settleSeconds: 3600, maxClosures: 64, epochWidth: 100);

    await Assert.That(again).IsEqualTo(0);
    await Assert.That(await _epochReadsAsync(conn, blocked)).IsEqualTo(2L)
      .Because("the skip list is the cycle's alone: the next cycle reads the blocked lane once again");
  }

  /// <summary>Counts every epoch read in the test's database: <c>_wh_write_epoch_fold</c>, through which every closure and
  /// every settled check of an epoch reads it, is wrapped by a function that records its lane and epoch first.</summary>
  private static async Task _countEpochReadsAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      CREATE TABLE probe_epoch_reads (lane UUID NOT NULL, epoch BIGINT NOT NULL);
      ALTER FUNCTION _wh_write_epoch_fold(UUID, BIGINT, BIGINT, TIMESTAMPTZ, TIMESTAMPTZ) RENAME TO _wh_write_epoch_fold_probed;
      CREATE FUNCTION _wh_write_epoch_fold(
        p_lane UUID, p_epoch BIGINT, p_width BIGINT, p_closed_at TIMESTAMPTZ, p_unsettled_from TIMESTAMPTZ)
      RETURNS BOOLEAN LANGUAGE plpgsql AS $$
      BEGIN
        INSERT INTO probe_epoch_reads (lane, epoch) VALUES (p_lane, p_epoch);
        RETURN _wh_write_epoch_fold_probed(p_lane, p_epoch, p_width, p_closed_at, p_unsettled_from);
      END;
      $$;
      """;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _epochReadsAsync(NpgsqlConnection conn, Guid lane) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM probe_epoch_reads WHERE lane = @lane";
    cmd.Parameters.AddWithValue(nameof(lane), lane);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<long> _frontierOfAsync(NpgsqlConnection conn, Guid lane) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = @lane";
    cmd.Parameters.AddWithValue(nameof(lane), lane);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  [Test]
  public async Task CloseDigestEpochs_PermanentTrickle_StallEscapeClosesAnywayAsync() {
    // #515 sub-fix 2: the fresh-arrival guard is re-armed by every new in-range arrival, so
    // a lane receiving a permanent trickle of old-sequence rows (redelivery, repair) froze
    // its frontier FOREVER. After the stall window (settings key
    // integrity_epoch_max_stall_seconds, default 3600) the epoch closes anyway — the verify
    // sweep recomputes closed epochs and refolds on drift, so a late straggler is corrected
    // by the existing backstop instead of pinning the lane for days.
    await using var conn = await _openAsync();
    await _setWidthAsync(conn, 100);
    var origin = Guid.NewGuid();
    await _seedReceivedAsync(conn, origin, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 5, settled: true);
    await _seedReceivedAsync(conn, origin, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 50, settled: false); // fresh, old seq
    await _seedReceivedAsync(conn, origin, Guid.NewGuid(), Guid.NewGuid(), "Contracts.EpochProbe", 150, settled: true);
    // The lane has been stalled for 2 hours (past the 1-hour default stall window).
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
        VALUES (@lane, -1, 100, NOW() - INTERVAL '2 hours')";
      seed.Parameters.AddWithValue("lane", origin);
      await seed.ExecuteNonQueryAsync();
    }

    var closed = await _closeAsync(conn);

    await Assert.That(closed).IsGreaterThanOrEqualTo(1)
      .Because("a lane stalled past the window closes its blocked epoch anyway — frozen-for-"
             + "days frontiers were observed live while the store ran epochs ahead");
    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT closed_through_epoch FROM wh_digest_epoch_frontiers WHERE origin_service_id = @lane";
    q.Parameters.AddWithValue("lane", origin);
    await Assert.That((long)(await q.ExecuteScalarAsync() ?? -1L)).IsGreaterThanOrEqualTo(0L);
  }

  [Test]
  public async Task CloseDigestEpochs_LedgerOnlyOrigin_GetsAFrontierRowAsync() {
    // #515 sub-fix 3: an origin whose events never landed locally — the LOSS case — had
    // ledger buckets but no frontier row, so verify skipped the lane and rebase no-opped:
    // the one origin most worth flagging was structurally invisible. Lanes now source from
    // the ledger too, so the frontier row exists and downstream machinery sees the lane.
    await using var conn = await _openAsync();
    var ghostOrigin = Guid.NewGuid();
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi)
        VALUES (@origin, '', 'Contracts.GhostEvent', @stream, 1, 2, 0, 0)";
      seed.Parameters.AddWithValue("origin", ghostOrigin);
      seed.Parameters.AddWithValue("stream", Guid.NewGuid());
      await seed.ExecuteNonQueryAsync();
    }

    _ = await _closeAsync(conn);

    await using var q = conn.CreateCommand();
    q.CommandText = "SELECT count(*) FROM wh_digest_epoch_frontiers WHERE origin_service_id = @lane";
    q.Parameters.AddWithValue("lane", ghostOrigin);
    await Assert.That((long)(await q.ExecuteScalarAsync() ?? 0L)).IsEqualTo(1L)
      .Because("an origin with ledger history but no local events is the loss signature — "
             + "it must exist as a lane for verify to flag, not vanish from the audit");
  }

}
