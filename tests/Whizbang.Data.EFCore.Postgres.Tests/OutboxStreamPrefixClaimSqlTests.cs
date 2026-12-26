// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What a claim leases of a stream is a prefix of it (#2995): the stream's next rows in emission order, from its first
/// pending row this instance does not already have in flight, ending at the first row it cannot take. A row is never
/// taken on its own because it is one of the oldest claimable rows.
/// </summary>
/// <remarks>
/// <para>
/// The claim reads the oldest claimable rows (its heads) to choose which streams move. It used to lease each head it
/// locked, whatever stood before the head in its stream, so a stream's later row was leased while its earlier row was in
/// another session's or another instance's hands, and two instances could publish the stream out of order. Migration 1340
/// closed the case where the held row is the stream's oldest head (the stream is then skipped whole). It left the others,
/// and each has a test here: a held row between two heads, a first row another instance still leases, a first row the
/// claim's window does not read (another holder's lapsed lease in map mode), and a first row whose arrival time sorts
/// after a later row's.
/// </para>
/// <para>
/// The empty stream id and no stream at all are not streams: those rows are independent messages, each taken on its own.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1690_AClaimLeasesAStreamOnlyFromItsFirstRow.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class OutboxStreamPrefixClaimSqlTests : EFCoreTestBase {
  [Test]
  [Arguments(1)]
  [Arguments(3)]
  public async Task Claim_AStreamWhoseFirstRowAnotherSessionHolds_IsNotClaimedPastItAsync(int runLength) {
    // #2995. E, the stream's first row, is unleased but held by another session (a sibling's claim, a completion of a
    // lapsed lease). L and M behind it are heads too. Leasing L while E is in someone else's hands lets two instances
    // publish the stream out of order. The claim must leave the whole stream alone, without waiting.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 3))[0];

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[0]);

    await using var claimer = await _openAsync();
    await _execAsync(claimer, "SET lock_timeout = '10s'");
    var taken = await _claimAsync(claimer, instance, maxHeads: 3, runLength: runLength);

    await Assert.That(taken).IsEmpty()
      .Because("no row of a stream may be leased past its first row while another session holds that row");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(3)
      .Because("the stream is left untouched: nothing leased, nothing charged");
    await hold.RollbackAsync();
  }

  [Test]
  [Arguments(1)]
  [Arguments(3)]
  public async Task Claim_ARowAnotherSessionHoldsBetweenTwoHeads_EndsTheStreamThereAsync(int runLength) {
    // All three rows are heads. Another session holds the second. The first may be leased; the third may not, because the
    // second is still to be published and is in someone else's hands.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 3))[0];

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[1]);

    var taken = await _claimAsync(conn, instance, maxHeads: 3, runLength: runLength);
    await hold.RollbackAsync();

    await Assert.That(taken).IsEquivalentTo(rows.Take(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream's rows end at the first one another session holds, a head behind it included");
    await Assert.That(await _countAsync(conn, rows.Skip(1).ToList(), "instance_id IS NULL AND attempts = 0")).IsEqualTo(2)
      .Because("the rows from the held one on are neither leased nor charged");
  }

  [Test]
  [Arguments(1)]
  [Arguments(3)]
  public async Task Claim_AStreamWhoseFirstRowAnotherInstanceStillLeases_IsNotClaimedPastItAsync(int runLength) {
    // The first row's lease is live, but its holder is not a live peer (its heartbeat is stale), so the stream is not
    // "owned by a live peer" and the rows behind are claimable heads. The holder may still publish the first row.
    var stale = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _registerAsync(conn, stale, "NOW() - INTERVAL '1 hour'");
    var rows = await _streamAsync(conn, 3, leasedTo: stale, leased: 1);

    var taken = await _claimAsync(conn, instance, maxHeads: 3, runLength: runLength);

    await Assert.That(taken).IsEmpty()
      .Because("the stream's first row is still leased elsewhere, so none of the rows behind it may be leased here");
    await Assert.That(await _countAsync(conn, rows.Skip(1).ToList(), "instance_id IS NULL AND attempts = 0")).IsEqualTo(2);
  }

  [Test]
  public async Task Claim_StreamsHeldByAVanishedInstance_DoNotKeepTheClaimFromTheStreamsBehindThemAsync() {
    // An instance that stopped beating still leases the first row of twelve streams, and the rows behind them are the
    // oldest claimable rows there are. None of them can move until the leases are released, so none may take a head's
    // place: a claim of two heads must reach the two free streams behind them, in this call and not a lease later.
    var stale = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _registerAsync(conn, stale, "NOW() - INTERVAL '1 hour'");
    for (var i = 0; i < 12; i++) {
      _ = await _streamAsync(conn, 2, leasedTo: stale, leased: 1);
    }
    var free = await _seedInterleavedAsync(conn, streams: 2, rowsPerStream: 2);

    var taken = await _claimAsync(conn, instance, maxHeads: 2, runLength: 2);

    await Assert.That(taken.Order()).IsEquivalentTo(free.SelectMany(r => r).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stream that cannot move is passed over for the next one that can");
  }

  [Test]
  public async Task Claim_AVanishedInstancesLeaseBehindAFreeRow_HoldsBackOnlyWhatFollowsItAsync() {
    // The vanished instance leases the second row, not the first: the first can move, and does.
    var stale = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _registerAsync(conn, stale, "NOW() - INTERVAL '1 hour'");
    var rows = await _streamAsync(conn, 3, leasedTo: null, leased: 0);
    await _leaseAsync(conn, rows[1], stale, "NOW() + INTERVAL '5 minutes'");

    var taken = await _claimAsync(conn, instance, maxHeads: 3, runLength: 3);

    await Assert.That(taken).IsEquivalentTo(rows.Take(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the rows before the one leased elsewhere are the stream's prefix, and move");
  }

  [Test]
  public async Task Claim_AFirstRowThatArrivedLast_IsNotPassedWhileAnotherSessionHoldsItAsync() {
    // Emission order decides a stream's order; arrival time comes from the producers' clocks and can disagree. The first
    // row emitted carries the latest arrival time, so the oldest head by arrival is the stream's second row.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _streamAsync(conn, 3, leasedTo: null, leased: 0);
    await _execAsync(conn, $"UPDATE wh_outbox SET created_at = created_at + INTERVAL '1 second' WHERE message_id = '{rows[0]}'");
    await _execAsync(conn, $"UPDATE wh_outbox SET created_at = created_at - INTERVAL '1 minute' WHERE message_id = ANY(ARRAY['{string.Join("','", rows)}']::uuid[])");

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[0]);
    var whileHeld = await _claimAsync(conn, instance, maxHeads: 3, runLength: 3);
    await hold.RollbackAsync();
    var afterwards = await _claimAsync(conn, instance, maxHeads: 3, runLength: 3);

    await Assert.That(whileHeld).IsEmpty()
      .Because("the first row emitted is in another session's hands, whatever its arrival time says");
    await Assert.That(afterwards.Order()).IsEquivalentTo(rows.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("once it is free the whole stream moves, the rows that sort before it included");
  }

  [Test]
  public async Task Claim_InMapMode_AFirstRowUnderAnotherHoldersLapsedLease_GoesFirstAsync() {
    // While the safety sweep runs, a map-mode claim does not read another holder's lapsed leases (1121, C6), so such a
    // first row is not a head and the row behind it is. The stream still moves from its first row.
    var gone = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _soleMapOwnerAsync(conn);
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('lapsed_lease_sweep_at', NOW()::text, 'string', 'test'),
             ('lapsed_lease_sweep_grace_seconds', '60', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var rows = await _streamAsync(conn, 2, leasedTo: null, leased: 0);
    await _leaseAsync(conn, rows[0], gone, "NOW() - INTERVAL '1 minute'");

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[0]);
    var whileHeld = await _claimAsync(conn, _mapOwner, maxHeads: 2, runLength: 1);
    await hold.RollbackAsync();
    var afterwards = await _claimAsync(conn, _mapOwner, maxHeads: 2, runLength: 1);

    await Assert.That(whileHeld).IsEmpty()
      .Because("the lapsed first row is being released or completed by another session, so nothing behind it moves");
    await Assert.That(afterwards).IsEquivalentTo(rows.Take(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stream moves from its first row, whether or not the claim's window read it");
  }

  [Test]
  public async Task Claim_SeveralHeadsOfOneStream_AreAllTakenAtARunOfOneAsync() {
    // A run length of one still takes every head the claim chose, as before: they are the stream's first rows, in order.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 4))[0];

    var taken = await _claimAsync(conn, instance, maxHeads: 3, runLength: 1);

    await Assert.That(taken.Order()).IsEquivalentTo(rows.Take(3).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("three heads of one stream are its first three rows, and a claim of three heads takes them");
  }

  [Test]
  public async Task Claim_AHeldFirstRow_OnceReleased_TheStreamMovesFromIt_InOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 3))[0];

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[0]);
    var whileHeld = await _claimAsync(conn, instance, maxHeads: 3, runLength: 3);
    await hold.RollbackAsync();
    var afterwards = await _claimAsync(conn, instance, maxHeads: 3, runLength: 3);

    await Assert.That(whileHeld).IsEmpty().Because("nothing moves while the first row is held");
    await Assert.That(afterwards.Order()).IsEquivalentTo(rows.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("once released, the stream moves from its first row: a held first row never strands the stream");
  }

  [Test]
  public async Task Claim_SingletonsAndTheEmptyStreamId_AreTakenEachOnItsOwn_AHeldOneBlocksNoOtherAsync() {
    // Rows without a stream (NULL) and rows on the empty stream id are independent messages, not a stream: a held one
    // gates nothing, and each of the others is taken.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var empty = new List<Guid>();
    var none = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      var e = Guid.CreateVersion7();
      await _insertRowAsync(conn, e, Guid.Empty, null);
      empty.Add(e);
      var n = Guid.CreateVersion7();
      await _insertRowAsync(conn, n, null, null);
      none.Add(n);
    }

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, empty[0]);
    await _lockRowAsync(holder, hold, none[0]);

    await using var claimer = await _openAsync();
    await _execAsync(claimer, "SET lock_timeout = '10s'");
    var taken = await _claimAsync(claimer, instance, maxHeads: 25, runLength: 3);

    await Assert.That(taken.Order()).IsEquivalentTo(new[] { empty[1], empty[2], none[1], none[2] }.Order(),
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each singleton is taken on its own; a held one is skipped and holds back no other");
    await hold.RollbackAsync();
  }

  [Test]
  public async Task Claim_ARunRowAnotherSessionHolds_EndsTheRunBeforeIt_AndTheRestIsTakenLaterInOrderAsync() {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 5))[0];

    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, rows[2]);

    await using var claimer = await _openAsync();
    await _execAsync(claimer, "SET lock_timeout = '10s'");
    var first = await _claimAsync(claimer, instance, maxHeads: 1, runLength: 5);

    await Assert.That(first.Order()).IsEquivalentTo(rows.Take(2).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a run is a prefix: it ends before the first row another session holds, never past it");
    await Assert.That(await _countAsync(conn, rows.Skip(2).ToList(), "instance_id IS NULL AND attempts = 0")).IsEqualTo(3)
      .Because("the rows from the held one on are neither leased nor charged");

    await hold.RollbackAsync();
    // The instance now owns the stream (its ledger row), so the next claim continues it from the held row.
    var second = await _claimAsync(claimer, instance, maxHeads: 1, runLength: 5);
    await Assert.That(second.Order()).IsEquivalentTo(rows.Skip(2).Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the rest of the stream is taken on the next claim, in order");
  }

  [Test]
  public async Task TwoClaimsInFlight_NeverLeaseARowTwice_AndNothingIsStrandedAsync() {
    // The first claim is left uncommitted, holding what it locked. The second runs while it is open: it must not wait,
    // must not take any row the first holds, and after the first commits everything left is taken by a later claim.
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, first);
    await _registerAsync(conn, second);
    var rows = await _seedInterleavedAsync(conn, streams: 6, rowsPerStream: 3);
    var all = rows.SelectMany(r => r).ToList();

    await using var a = await _openAsync();
    await using var aTx = await a.BeginTransactionAsync();
    var takenByFirst = await _claimAsync(a, first, maxHeads: 3, runLength: 3, tx: aTx);

    await using var b = await _openAsync();
    await _execAsync(b, "SET lock_timeout = '10s'");
    var takenBySecond = await _claimAsync(b, second, maxHeads: 3, runLength: 3);

    await Assert.That(takenByFirst.Intersect(takenBySecond)).IsEmpty()
      .Because("two claims in flight never lease one row");
    await aTx.CommitAsync();

    var later = await _claimAsync(b, second, maxHeads: 25, runLength: 3);
    var leased = takenByFirst.Concat(takenBySecond).Concat(later).ToList();
    await Assert.That(leased.Distinct().Count()).IsEqualTo(leased.Count)
      .Because("no row is leased twice across the three claims");
    await Assert.That(leased.Order()).IsEquivalentTo(all.Order(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every row is leased by one of them: none is stranded by a lock the first claim held");
    await Assert.That(await _countAsync(conn, all, "attempts = 1")).IsEqualTo(all.Count)
      .Because("each row is charged one attempt, by the claim that leased it");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_OnAHotStream_TheLockPassProbesThePrimaryKey_NotTheBacklogAsync() {
    // The pass is priced by the batch: a primary-key probe per row it may take. Fed by an IN over the walk's CTEs, the
    // planner could not see the run share (a subquery), estimated a hot stream's whole backlog, and hashed the ids
    // against a sequential scan of the outbox: 56,000 buffers for 1,000 rows at 1,000,000 rows on 50 hot streams, on
    // every claim. One stream deep enough, with statistics, to put the estimate there.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = @"
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                               stream_id, partition_number)
        SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0,
               TIMESTAMPTZ '2026-01-01' + r * INTERVAL '1 millisecond', @stream, 0
        FROM generate_series(1, 20000) r;
        ANALYZE wh_outbox;";
      seed.Parameters.AddWithValue("stream", Guid.NewGuid());
      await seed.ExecuteNonQueryAsync();
    }

    var plans = await ExecutedPlans.CaptureAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = @"SELECT count(*) FROM claim_orphaned_outbox(
        @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, 100, 25)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    var outboxLocks = plans
      .SelectMany(p => ExecutedPlans.Nodes(p.GetProperty("Plan")))
      .Where(n => _nodeType(n) == "LockRows" && ExecutedPlans.Nodes(n).Any(_readsOutbox))
      .ToList();
    await Assert.That(outboxLocks).IsNotEmpty().Because("the claim locks the rows it takes");
    // Each read of the outbox under the passes, with the index it reads through: an index scan names its index, a bitmap
    // heap scan reads through the bitmap index scans beneath it.
    var scans = outboxLocks.SelectMany(l => ExecutedPlans.Nodes(l))
      .Where(_readsOutbox)
      .Select(n => {
        var indexes = ExecutedPlans.Nodes(n)
          .Where(x => x.TryGetProperty("Index Name", out _))
          .Select(x => x.GetProperty("Index Name").GetString())
          .Distinct();
        return $"{_nodeType(n)} using {string.Join("+", indexes)}";
      })
      .ToList();
    string[] byPrimaryKey = ["Index Scan using wh_outbox_pkey", "Bitmap Heap Scan using wh_outbox_pkey"];
    await Assert.That(scans).IsNotEmpty().Because("the lock pass reads the rows it locks from the outbox");
    await Assert.That(scans.All(byPrimaryKey.Contains)).IsTrue()
      .Because($"the lock pass must read the outbox by primary key, one probe per row it may take, never the backlog; it read: {string.Join(", ", scans)}");
  }

  [Test]
  public async Task Claim_OnADeepStream_IsEstimatedByItsBounds_AndNeverCompiledByJitAsync() {
    // The walk stops at the run, but its bound depends on the streams chosen, so the planner cannot see it and took a tenth
    // of the stream instead. On a deep backlog that estimate alone passed jit_above_cost, and compiling the claim cost many
    // times what running it did. The walk carries a bound the planner reads: at the server's own threshold a claim of deep
    // streams is not compiled.
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _execAsync(conn, """
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
                             stream_id, partition_number)
      SELECT gen_random_uuid(), 'test-topic', 'TestEvent', '{}', '{}', 0, 0,
             TIMESTAMPTZ '2026-01-01' + r * INTERVAL '1 millisecond', md5((r % 4)::text)::uuid, 0
      FROM generate_series(1, 100000) r;
      ANALYZE wh_outbox;
      SET jit = on;
      SET jit_above_cost = 100000;
      SET plan_cache_mode = force_custom_plan;
      """);

    var plans = await ExecutedPlans.CaptureAsync(conn, async () =>
      await Assert.That((await _claimAsync(conn, instance, maxHeads: 25, runLength: 1)).Count).IsEqualTo(25));

    var walks = plans.Where(p => p.GetProperty("Query Text").GetString()!.Contains("run_walk", StringComparison.Ordinal)).ToList();
    await Assert.That(walks).IsNotEmpty().Because("the premise: the claim's statement was reported");
    await Assert.That(walks.Any(p => p.TryGetProperty("JIT", out _))).IsFalse()
      .Because($"the claim is priced by its bounds, not by the backlog; its cost was {string.Join(", ", walks.Select(p => p.GetProperty("Plan").GetProperty("Total Cost").GetDouble()))}");
  }

  // --- helpers -----------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _insertRowAsync(NpgsqlConnection conn, Guid messageId, Guid? stream, Guid? leasedTo) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
         partition_number, instance_id, lease_expiry)
      VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0, clock_timestamp(), @stream, 0,
              @inst, CASE WHEN @inst IS NULL THEN NULL ELSE NOW() + INTERVAL '5 minutes' END)";
    cmd.Parameters.AddWithValue("id", messageId);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter("inst", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)leasedTo ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>
  /// Unowned rows on <paramref name="streams"/> streams, interleaved in arrival order (each stream's first row, then
  /// each one's second, ...), so the oldest rows are the streams' heads in turn. Returns each stream's rows in order.
  /// </summary>
  private static async Task<List<List<Guid>>> _seedInterleavedAsync(NpgsqlConnection conn, int streams, int rowsPerStream) {
    var ids = Enumerable.Range(0, streams).Select(_ => Guid.NewGuid()).ToArray();
    var rows = ids.Select(_ => new List<Guid>()).ToList();
    for (var r = 0; r < rowsPerStream; r++) {
      for (var s = 0; s < streams; s++) {
        var id = Guid.CreateVersion7();
        await _insertRowAsync(conn, id, ids[s], null);
        rows[s].Add(id);
      }
    }
    return rows;
  }

  private static async Task _lockRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT message_id FROM wh_outbox WHERE message_id = @id FOR UPDATE";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<Guid>> _claimAsync(
      NpgsqlConnection conn, Guid instance, int maxHeads, int runLength, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_outbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', 100, @run, @heads)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("run", runLength);
    cmd.Parameters.AddWithValue("heads", maxHeads);
    var taken = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      taken.Add(reader.GetGuid(0));
    }
    return taken;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_outbox WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static Task _registerAsync(NpgsqlConnection conn, Guid instanceId, string heartbeatAt = "NOW()") =>
    _execAsync(conn, $"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES ('{instanceId}', 'test', 'test-host', 1, {heartbeatAt}, {heartbeatAt})
      """);

  /// <summary>One stream's rows in emission order, the first <paramref name="leased"/> under a live lease.</summary>
  private static async Task<List<Guid>> _streamAsync(NpgsqlConnection conn, int count, Guid? leasedTo, int leased) {
    var stream = Guid.CreateVersion7();
    var rows = new List<Guid>();
    for (var i = 0; i < count; i++) {
      var id = Guid.CreateVersion7();
      await _insertRowAsync(conn, id, stream, i < leased ? leasedTo : null);
      rows.Add(id);
    }
    return rows;
  }

  private static Task _leaseAsync(NpgsqlConnection conn, Guid messageId, Guid instance, string expiry) =>
    _execAsync(conn, $"UPDATE wh_outbox SET instance_id = '{instance}', lease_expiry = {expiry} WHERE message_id = '{messageId}'");

  private static readonly Guid _mapOwner = new("00000000-0000-0000-0000-0000000000a1");

  /// <summary>Map mode with <see cref="_mapOwner"/> as the map's one member: it owns every partition.</summary>
  private static async Task _soleMapOwnerAsync(NpgsqlConnection conn) {
    const string role = Whizbang.Core.Workers.PartitionAssignerOptions.ROLE;
    await _execAsync(conn, $$"""
      SELECT record_heartbeat('{{_mapOwner}}', 'test', 'test-host', 1, '{"partition_ownership_level":1}'::jsonb, NULL, NULL, NULL, 'pooled');
      DO $do$
      DECLARE v_epoch BIGINT;
      BEGIN
        SELECT v.epoch INTO STRICT v_epoch
        FROM wh_vote_role('{{role}}', '{{_mapOwner}}', INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v
        WHERE v.outcome = 'granted';
        PERFORM wh_publish_partition_assignment('{{role}}', '{{_mapOwner}}', v_epoch, ARRAY['{{_mapOwner}}']::uuid[], INTERVAL '1 hour');
        IF wh_open_partition_ownership_by_map('{{role}}', '{{_mapOwner}}', v_epoch) <> 'opened' THEN
          RAISE EXCEPTION 'precondition: the switch did not turn on';
        END IF;
      END $do$;
      """);
  }

  private static string _nodeType(JsonElement node) => node.GetProperty("Node Type").GetString()!;

  private static bool _readsOutbox(JsonElement node) =>
    node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "wh_outbox";
}
