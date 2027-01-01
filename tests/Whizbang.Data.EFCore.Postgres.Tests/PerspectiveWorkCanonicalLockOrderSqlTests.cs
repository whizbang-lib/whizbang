// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Every waiting writer of <c>wh_perspective_events</c> locks its rows in stream, perspective and event order
/// (<c>stream_id, perspective_name, event_id</c>), the claim and the worker's read lock in that order in one pass, and
/// a stream's perspective leases only a prefix of what the claim cut for it (#3003, migrations 1710 and 1712).
/// </summary>
/// <remarks>
/// <para>
/// Before, each writer locked in the order its input or its plan produced: the claim by key lookup in no order (and by
/// event id before its indexes are built), the worker's read by work id, completions in the plan order of a bare
/// <c>DELETE</c>, the failure flush in its caller's order, row by row. Two flushes over the same rows in opposite
/// orders deadlocked (the first test reproduces it with step-gated sessions).
/// </para>
/// <para>
/// A claim also leased a later event of a stream's perspective while an earlier one was in another session's hands; the
/// worker applied it and the cursor had to rewind. The claim's one pass now locks every row it cut and a pair leases
/// only up to its first cut row the pass did not take. The worker's own read still leases whatever is claimable on the
/// streams it is handed, and the cursor's rewind is its guard, as the last test shows.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/failure-and-recovery#one-lock-order-per-work-table</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1712_APerspectiveClaimLocksItsRowsInOnePass.sql</code-under-test>
[Category("Shard5")]
public class PerspectiveWorkCanonicalLockOrderSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_perspective_events";
  private const string KEY = "event_work_id";
  private const string P = "Test.PerspectiveA";
  private const string Q = "Test.PerspectiveB";
  private const int FAILED = 32768;
  private const int REWIND_REQUIRED = 32;

  // --- the deadlocks, reproduced -----------------------------------------------------------------------

  [Test]
  public async Task TwoFailureFlushes_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync() {
    // Rows 0, 1, 2 leased. Another session holds row 0. A failure flush over [2, 0, 1] took 2 and waited on 0; a second
    // over [1, 2] took 1 and waited on 2; row 0 released, the first asked for 1: 40P01, one flush lost.
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedPairAsync(setup, TrackedGuid.New().Value, P, 3, instance);

    var deadlock = await _raceAsync(rows[0],
      first: conn => _reportFailuresAsync(conn, null, [rows[2], rows[0], rows[1]]),
      second: conn => _reportFailuresAsync(conn, null, [rows[1], rows[2]]));

    await Assert.That(deadlock).IsNull()
      .Because("both flushes take their rows in the canonical order, so neither holds a row the other waits for");
    await Assert.That(await _countAsync(setup, rows, $"instance_id IS NULL AND (status & {FAILED}) <> 0 AND failures = 1")).IsEqualTo(3)
      .Because("every failure is recorded once and every lease released");
  }

  [Test]
  public async Task AFailureFlushAndACompletion_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync() {
    // The same shape with a completion as the second writer: it retires rows 1 and 2 while the flush over [2, 0, 1]
    // held 2 and waited on 0, then asked for 1.
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedPairAsync(setup, TrackedGuid.New().Value, P, 3, instance);

    var deadlock = await _raceAsync(rows[0],
      first: conn => _reportFailuresAsync(conn, null, [rows[2], rows[0], rows[1]]),
      second: async conn => {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT complete_perspective_events(@ids)";
        cmd.Parameters.AddWithValue("ids", new[] { rows[1], rows[2] });
        await cmd.ExecuteNonQueryAsync();
      });

    await Assert.That(deadlock).IsNull()
      .Because("the flush and the completion take their rows in one order");
    await Assert.That(await _countAsync(setup, [rows[1], rows[2]])).IsEqualTo(0).Because("the completed rows are retired");
    await Assert.That(await _countAsync(setup, [rows[0]], $"(status & {FAILED}) <> 0")).IsEqualTo(1)
      .Because("the failure of the row that remained is recorded");
  }

  [Test]
  public async Task CompletePerspectiveCursorWork_AndAFlushOfTheSamePair_DoNotDeadlockAsync() {
    // The two completion paths took a pair's cursor and its work rows in opposite orders: the batched flush retires the
    // work rows and then moves the cursor; the immediate path locked the cursor and then marked the work rows. Here the
    // flush has retired the pair's row and waits on another stream's row; the immediate path, completing the same pair,
    // held the cursor and waited on the retired row; released, the flush asked for the cursor: 40P01. The immediate
    // path now locks the pair's work rows first.
    var instance = TrackedGuid.New().Value;
    var streams = new[] { TrackedGuid.New().Value, TrackedGuid.New().Value }.Order().ToArray();
    await using var setup = await _openAsync();
    var first = _eventIds(1);
    var second = _eventIds(1);
    await _storeEventsAsync(setup, streams[0], first);
    await _storeEventsAsync(setup, streams[1], second);
    var pair = await _seedPairAsync(setup, streams[0], P, 1, instance, first);
    var other = await _seedPairAsync(setup, streams[1], P, 1, instance, second);
    await using (var cursor = setup.CreateCommand()) {
      cursor.CommandText = "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES (@s, @p, 0)";
      cursor.Parameters.AddWithValue("s", streams[0]);
      cursor.Parameters.AddWithValue("p", P);
      await cursor.ExecuteNonQueryAsync();
    }

    var deadlock = await _raceAsync(other[0],
      first: async conn => {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT flush_completions(NULL::uuid[], @cursors::jsonb, @ids, NULL::jsonb)";
        cmd.Parameters.AddWithValue("cursors", JsonSerializer.Serialize(new[] {
          new { StreamId = streams[0], PerspectiveName = P, LastEventId = first[0], Status = 2 },
        }));
        cmd.Parameters.AddWithValue("ids", new[] { pair[0], other[0] });
        await cmd.ExecuteNonQueryAsync();
      },
      second: conn => _completeCursorWorkAsync(conn, streams[0], P, first[0], first, generation: null));

    await Assert.That(deadlock).IsNull()
      .Because("both completion paths take a pair's work rows before its cursor");
    await Assert.That(await _countAsync(setup, [pair[0], other[0]])).IsEqualTo(0).Because("the flush retired both rows");
  }

  // --- the order each waiting writer takes its rows in ----------------------------------------------------

  [Test]
  public async Task ProcessPerspectiveEventFailures_WritesItsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedSpreadAsync(setup, instance);
    Guid[] scrambled = [rows[5], rows[0], rows[3], rows[4], rows[1], rows[2]];

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, TABLE, KEY, rows, held: 3,
      (conn, tx) => _reportFailuresAsync(conn, tx, scrambled));

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList())
      .Because("waiting on its fourth row in (stream_id, perspective_name, event_id) order, the flush must hold exactly "
        + $"the three before it; it held rows {string.Join(", ", held.Select(id => rows.IndexOf(id)))}");
  }

  [Test]
  public async Task ProcessPerspectiveEventFailures_ARowThatIsGone_IsPassedOverAsync() {
    // The loop reads each named row's key to sort; a row completed since (or never there) has none and is not written.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedPairAsync(conn, TrackedGuid.New().Value, P, 2, instance);

    await _reportFailuresAsync(conn, null, [rows[1], TrackedGuid.New().Value, rows[0]]);

    await Assert.That(await _countAsync(conn, rows, $"instance_id IS NULL AND (status & {FAILED}) <> 0 AND failures = 1")).IsEqualTo(2)
      .Because("the rows that are there are failed; the one that is gone is passed over, as before");
  }

  [Test]
  public async Task CompletePerspectiveEvents_LocksItsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT complete_perspective_events(@ids)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "complete_perspective_events");
    await Assert.That(await _countAsync(conn, rows)).IsEqualTo(0).Because("the completed rows leave the queue");
  }

  [Test]
  public async Task CompletePerspectiveEvents_InDebugMode_LocksItsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT complete_perspective_events(@ids, TRUE)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "complete_perspective_events (debug mode)");
    await Assert.That(await _countAsync(conn, rows, "processed_at IS NOT NULL AND instance_id IS NULL")).IsEqualTo(6)
      .Because("debug mode keeps the rows, marked processed");
  }

  [Test]
  public async Task FlushCompletions_RetiresItsPerspectiveRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT flush_completions(NULL::uuid[], NULL::jsonb, @ids, NULL::jsonb)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "flush_completions");
    await Assert.That(await _countAsync(conn, rows)).IsEqualTo(0).Because("the completed rows leave the queue");
  }

  [Test]
  public async Task CompletePerspective_InDebugMode_RetiresItsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT complete_perspective('[]'::jsonb, @ids, TRUE)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "complete_perspective (debug mode)");
    await Assert.That(await _countAsync(conn, rows, "processed_at IS NOT NULL AND instance_id IS NULL")).IsEqualTo(6);
  }

  [Test]
  public async Task CompletePerspectiveCursorWork_LocksThePairsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var events = _eventIds(4);
    var rows = await _seedPairAsync(conn, stream, P, 4, instance, events);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () =>
      await _completeCursorWorkAsync(conn, stream, P, events[3], events.AsEnumerable().Reverse(), generation: null));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "complete_perspective_cursor_work",
      fixedLeading: 2);
    await Assert.That(await _countAsync(conn, rows, "processed_at IS NOT NULL")).IsEqualTo(4)
      .Because("the events the run applied are marked processed");
  }

  [Test]
  public async Task CompletePerspectiveCursorWork_ForARunOfAnOlderGeneration_LocksThePairsRowsInCanonicalOrderAsync() {
    // A run that read an older cursor generation only marks its events processed (902); the same ordered lock.
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var events = _eventIds(4);
    var rows = await _seedPairAsync(conn, stream, P, 4, instance, events);
    await using (var cursor = conn.CreateCommand()) {
      cursor.CommandText = "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status, generation) VALUES (@s, @p, 0, 7)";
      cursor.Parameters.AddWithValue("s", stream);
      cursor.Parameters.AddWithValue("p", P);
      await cursor.ExecuteNonQueryAsync();
    }

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () =>
      await _completeCursorWorkAsync(conn, stream, P, events[3], events.AsEnumerable().Reverse(), generation: 3));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "complete_perspective_cursor_work (older generation)",
      fixedLeading: 2);
    await Assert.That(await _countAsync(conn, rows, "processed_at IS NOT NULL")).IsEqualTo(4);
  }

  [Test]
  public async Task RenewHeldLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance, leaseSeconds: 30);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_renew_held_leases('perspective_event', @inst, @ids, 300)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "wh_renew_held_leases");
    await Assert.That(await _countAsync(conn, rows, "lease_expiry > NOW() + INTERVAL '4 minutes'")).IsEqualTo(6);
  }

  [Test]
  public async Task RenewLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance, leaseSeconds: 30);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT renew_leases('perspective_event', @ids, 300)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "renew_leases");
    await Assert.That(await _countAsync(conn, rows, "lease_expiry > NOW() + INTERVAL '4 minutes'")).IsEqualTo(6);
  }

  [Test]
  public async Task ReleaseHolderLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_release_holder_leases(@inst, NULL, TRUE, FALSE)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "wh_release_holder_leases");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(6)
      .Because("every lease of the holder is released and its attempt refunded");
  }

  [Test]
  public async Task ReleaseUnstartedLeases_LocksItsPerspectiveRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = @"SELECT * FROM release_unstarted_leases(@inst, ARRAY[]::uuid[],
        ARRAY(SELECT DISTINCT stream_id FROM wh_perspective_events WHERE event_work_id = ANY(@ids)))";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("ids", rows.ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "release_unstarted_leases");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(6);
  }

  [Test]
  public async Task ReapExhaustedOrphanedPerspectiveRows_LocksItsRowsInCanonicalOrderAsync() {
    // Rows leased to the instance, past their attempts, whose events the store does not hold.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedSpreadAsync(conn, instance, attempts: 9);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = @"SELECT reap_exhausted_orphaned_perspective_rows(@inst,
        ARRAY(SELECT DISTINCT stream_id FROM wh_perspective_events WHERE event_work_id = ANY(@ids)), 5)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("ids", rows.ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "reap_exhausted_orphaned_perspective_rows");
    await Assert.That(await _countAsync(conn, rows)).IsEqualTo(0).Because("the exhausted orphans are deleted");
  }

  [Test]
  public async Task RemoveUnreadPerspectiveRows_LocksItsRowsInCanonicalOrderAsync() {
    // #3478: P and Q read another type now, and the one live instance says so.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await using (var announce = new NpgsqlCommand(
        "UPDATE wh_service_instances SET metadata = jsonb_build_object('perspective_reads', 'digest') WHERE instance_id = $1", conn)) {
      announce.Parameters.AddWithValue(instance);
      await announce.ExecuteNonQueryAsync();
    }
    var (first, second) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (firstEvents, secondEvents) = (_eventIds(2), _eventIds(2));
    await _storeEventsAsync(conn, first, firstEvents);
    await _storeEventsAsync(conn, second, secondEvents);
    var rows = new List<Guid>();
    rows.AddRange(await _seedPairAsync(conn, second, Q, 2, instance, secondEvents));
    rows.AddRange(await _seedPairAsync(conn, first, P, 2, leasedTo: null, firstEvents));
    rows.AddRange(await _seedPairAsync(conn, second, P, 2, instance, secondEvents));
    rows.AddRange(await _seedPairAsync(conn, first, Q, 2, leasedTo: null, firstEvents));

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = new NpgsqlCommand("""
        SELECT * FROM wh_remove_unread_perspective_rows('test', 'digest', ARRAY[$1, $2], ARRAY['Test.Other, Test', 'Test.Other, Test'],
          INTERVAL '-1 minute', 100)
        """, conn);
      cmd.Parameters.AddWithValue(P);
      cmd.Parameters.AddWithValue(Q);
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "wh_remove_unread_perspective_rows");
    await Assert.That(await _countAsync(conn, rows)).IsEqualTo(0).Because("no live instance reads the type, whoever held the rows");
  }

  [Test]
  public async Task ClaimAndFetchPendingPerspectiveEvents_LocksItsRowsInCanonicalOrderAsync() {
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var events = _eventIds(4);
    await _storeEventsAsync(conn, stream, events);
    var rows = await _seedPairAsync(conn, stream, P, 4, leasedTo: null, events);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT count(*) FROM claim_and_fetch_pending_perspective_events(@s, @p, @inst, NOW() + INTERVAL '5 minutes', NOW())";
      cmd.Parameters.AddWithValue("s", stream);
      cmd.Parameters.AddWithValue("p", P);
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "claim_and_fetch_pending_perspective_events",
      fixedLeading: 2);
    await Assert.That(await _countAsync(conn, rows, "instance_id = @inst", instance)).IsEqualTo(4);
  }

  [Test]
  [Arguments("get_stream_events_with_origin_order")]
  [Arguments("get_stream_events_in_stream_order")]
  [Arguments("get_stream_events_with_cursor_generation")]
  public async Task TheWorkersStreamReads_LockTheirRowsInCanonicalOrderAsync(string function) {
    // The worker's read leases the claimable rows of the streams it is handed, SKIP LOCKED. A skip-locked pass can wait
    // (#2845), so it takes its rows in the order every waiting writer does.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var streams = new[] { TrackedGuid.New().Value, TrackedGuid.New().Value };
    var rows = new List<Guid>();
    foreach (var stream in streams) {
      var events = _eventIds(3);
      await _storeEventsAsync(conn, stream, events);
      rows.AddRange(await _seedPairAsync(conn, stream, P, 3, leasedTo: null, events));
      rows.AddRange(await _seedPairAsync(conn, stream, Q, 3, leasedTo: null, events));
    }

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = $"SELECT count(*) FROM {function}(@inst, @streams)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue(nameof(streams), streams);
      await cmd.ExecuteScalarAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, function);
    await Assert.That(await _countAsync(conn, rows, "instance_id = @inst", instance)).IsEqualTo(12)
      .Because("the read leases the streams' claimable rows");
  }

  // --- the claim: one canonical pass ------------------------------------------------------------------

  [Test]
  public async Task ClaimOrphanedPerspectiveEvents_LocksItsBatchInOneCanonicalPassAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _buildStreamOrderIndexesAsync(conn);
    await _seedStreamsAsync(conn, streams: 3, eventsPerStream: 3);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimAsync(conn, instance, 25, 100));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "claim_orphaned_perspective_events");
  }

  [Test]
  public async Task ClaimOrphanedPerspectiveEvents_BeforeItsIndexesAreBuilt_LocksItsBatchInOneCanonicalPassAsync() {
    // Until the stream-order indexes are built (concurrently, after the migrations) the claim runs its earlier shape,
    // which locked in event_id order.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _seedStreamsAsync(conn, streams: 3, eventsPerStream: 3);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimAsync(conn, instance, 25, 100));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey,
      "claim_orphaned_perspective_events (before its indexes are built)");
  }

  [Test]
  public async Task ClaimWork_ThePerspectiveAcquisition_LocksInOneCanonicalPassAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _buildStreamOrderIndexesAsync(conn);
    var rows = (await _seedStreamsAsync(conn, streams: 3, eventsPerStream: 3)).SelectMany(s => s).ToList();

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = @"SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteScalarAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "claim_work's perspective acquisition");
    await Assert.That(await _countAsync(conn, rows, "instance_id = @inst", instance)).IsEqualTo(rows.Count);
  }

  [Test]
  public async Task ClaimOrphanedPerspectiveEvents_OnADeepStream_TheLockPassProbesThePrimaryKey_NotTheBacklogAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _buildStreamOrderIndexesAsync(conn);
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = """
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority, stream_version)
        SELECT gen_random_uuid(), @stream, 'Test.PerspectiveA', ('01900000-0000-7000-8000-' || lpad(to_hex(r), 12, '0'))::uuid, 0, 0, 0, NOW(), 150, r
        FROM generate_series(1, 20000) r;
        ANALYZE wh_perspective_events;
        """;
      seed.Parameters.AddWithValue("stream", TrackedGuid.New().Value);
      await seed.ExecuteNonQueryAsync();
    }

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimAsync(conn, instance, 25, 100));

    var scans = WorkTableLockOrder.ScansUnderLockPasses(plans, TABLE);
    string[] byPrimaryKey = ["Index Scan using wh_perspective_events_pkey", "Bitmap Heap Scan using wh_perspective_events_pkey"];
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.PerspectiveKey, "claim_orphaned_perspective_events");
    await Assert.That(scans).IsNotEmpty().Because("the lock pass reads the rows it locks");
    await Assert.That(WorkTableLockOrder.CtesJoinedIntoLockPasses(plans, TABLE)).IsEmpty()
      .Because("the batch's id array joined to the locked rows is copied beside each of them");
    await Assert.That(scans.All(byPrimaryKey.Contains)).IsTrue()
      .Because($"the lock pass must read the queue by primary key, one probe per row it may take, never the backlog; it read: {string.Join(", ", scans)}");
  }

  // --- the claim: held rows, and a pair's prefix -----------------------------------------------------------

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Claim_ARowAnotherSessionHolds_IsSkippedNotWaitedOnNotReplaced_AndTakenOnALaterClaimAsync(bool indexesBuilt) {
    // Four streams of one event each, a row bound of two: the two oldest are cut. Another session holds the oldest. The
    // claim does not wait for it and does not take a third in its place; released, a later claim takes it.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    if (indexesBuilt) {
      await _buildStreamOrderIndexesAsync(conn);
    }
    List<Guid> rows = [.. (await _seedStreamsAsync(conn, streams: 4, eventsPerStream: 1)).Select(s => s[0])];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, rows[0]);

    var taken = await _claimAsync(conn, instance, maxStreams: 4, maxRows: 2);

    List<Guid> expected1 = [rows[1]];
    await Assert.That(taken).IsEquivalentTo(expected1)
      .Because("the held row is skipped and the batch is not refilled: the next poll takes what was left");

    await hold.RollbackAsync();
    var later = await _claimAsync(conn, instance, maxStreams: 4, maxRows: 2);
    List<Guid> expected2 = [rows[0], rows[2]];
    await Assert.That(later).IsEquivalentTo(expected2)
      .Because("released, the skipped row is the oldest claimable and is taken first");
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Claim_APairWhoseEarlierEventAnotherSessionHolds_LeasesNothingPastItAsync(bool indexesBuilt) {
    // One stream and perspective, three events. Another session holds the first. Before, the claim leased the second
    // and third, the worker applied them, and the cursor had to rewind for the first.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    if (indexesBuilt) {
      await _buildStreamOrderIndexesAsync(conn);
    }
    var pair = (await _seedStreamsAsync(conn, streams: 1, eventsPerStream: 3))[0];
    var elsewhere = (await _seedStreamsAsync(conn, streams: 1, eventsPerStream: 2))[0];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, pair[0]);

    var taken = await _claimAsync(conn, instance, 25, 100);

    await Assert.That(taken).IsEquivalentTo(elsewhere)
      .Because("a pair whose earlier event another session holds leases nothing past it; other streams move");
  }

  /// <summary>
  /// #3325, the case the issue left open: two instances, one stream and perspective. The first claim, in flight, has taken
  /// the first event and not committed. The second instance was leased the events behind it, so both applied the stream at
  /// once and the later events first; the first one's completion then rewound the cursor. Now it is leased nothing.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task TwoInstances_WhileOneHoldsAPairsFirstEvent_TheOtherIsLeasedNothingBehindItAsync(bool indexesBuilt) {
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, first);
    await _registerAsync(conn, second);
    if (indexesBuilt) {
      await _buildStreamOrderIndexesAsync(conn);
    }
    var pair = (await _seedStreamsAsync(conn, streams: 1, eventsPerStream: 3))[0];

    await using var a = await _openAsync();
    await using var inFlight = await a.BeginTransactionAsync();
    var takenByFirst = await _claimAsync(a, first, maxStreams: 1, maxRows: 1, inFlight);
    var takenBySecond = await _claimAsync(conn, second, 25, 100);
    await inFlight.CommitAsync();

    await Assert.That(takenByFirst).IsEquivalentTo(pair.Take(1).ToList()).Because("precondition: the first instance holds the pair's first event");
    await Assert.That(takenBySecond).IsEmpty()
      .Because("two instances must not hold one stream and perspective at once, the second one's events after the first's");
  }

  [Test]
  public async Task Claim_AHeldEventOfOnePerspective_DoesNotStopTheStreamsOtherPerspectiveAsync() {
    // The order is per stream and perspective: each perspective applies the stream on its own cursor.
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _buildStreamOrderIndexesAsync(conn);
    var events = _eventIds(3);
    var p = await _seedPairAsync(conn, stream, P, 3, leasedTo: null, events);
    var q = await _seedPairAsync(conn, stream, Q, 3, leasedTo: null, events);

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, p[1]);

    var taken = await _claimAsync(conn, instance, 25, 100);

    await Assert.That(taken).IsEquivalentTo(q.Append(p[0]).ToList())
      .Because("the held event stops its own perspective after the rows before it, and leaves the other perspective alone");
  }

  [Test]
  public async Task Claim_AHeldEarlierEvent_OnceReleased_ThePairMovesFromIt_InOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _buildStreamOrderIndexesAsync(conn);
    var pair = (await _seedStreamsAsync(conn, streams: 1, eventsPerStream: 4))[0];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, pair[1]);

    var first = await _claimAsync(conn, instance, 25, 100);
    List<Guid> expected3 = [pair[0]];
    await Assert.That(first).IsEquivalentTo(expected3)
      .Because("the pair leases up to the row another session holds, and nothing past it");

    // The rest follows once the first is applied: a pair's later work is not leased while an earlier row is in flight.
    await hold.RollbackAsync();
    await using (var done = conn.CreateCommand()) {
      done.CommandText = "SELECT complete_perspective_events(@ids)";
      done.Parameters.AddWithValue("ids", first.ToArray());
      await done.ExecuteNonQueryAsync();
    }
    var second = await _claimAsync(conn, instance, 25, 100);
    await Assert.That(second).IsEquivalentTo(pair.Skip(1).ToList()).Because("released, the rest of the pair is taken");
  }

  [Test]
  public async Task TwoClaimsInFlight_NeverLeaseARowTwice_AndNothingIsStrandedAsync() {
    var a = TrackedGuid.New().Value;
    var b = TrackedGuid.New().Value;
    await using var connA = await _openAsync();
    await using var connB = await _openAsync();
    await _registerAsync(connA, a);
    await _buildStreamOrderIndexesAsync(connA);
    var rows = (await _seedStreamsAsync(connA, streams: 6, eventsPerStream: 2)).SelectMany(s => s).ToList();

    await using var txA = await connA.BeginTransactionAsync();
    var tookA = await _claimAsync(connA, a, maxStreams: 6, maxRows: 5, tx: txA);
    var tookB = await _claimAsync(connB, b, maxStreams: 6, maxRows: 100);
    await txA.CommitAsync();

    await Assert.That(tookA.Intersect(tookB)).IsEmpty().Because("a row is leased to one instance");
    await Assert.That(tookA.Count).IsEqualTo(5);
    await Assert.That(await _countAsync(connA, rows, "attempts > 1")).IsEqualTo(0).Because("no row was leased twice");
    // What neither took (rows behind one the first claim held) is leased to no one, on streams that are now the first
    // instance's: it is claimable as soon as the rows before it are done. Complete what is leased and let each instance
    // claim again, until the queue is empty.
    var leased = tookA.Concat(tookB).ToList();
    for (var round = 0; round < 4 && leased.Count < rows.Count; round++) {
      await using (var done = connA.CreateCommand()) {
        done.CommandText = "SELECT complete_perspective_events(@ids)";
        done.Parameters.AddWithValue("ids", leased.ToArray());
        await done.ExecuteNonQueryAsync();
      }
      leased.AddRange(await _claimAsync(connA, a, maxStreams: 6, maxRows: 100));
      leased.AddRange(await _claimAsync(connB, b, maxStreams: 6, maxRows: 100));
    }
    await Assert.That(leased.Order()).IsEquivalentTo(rows.Order())
      .Because("every row is leased exactly once across the claims: a skipped row is taken later, never stranded");
  }

  // --- the guard that remains: the cursor ---------------------------------------------------------------

  [Test]
  public async Task TheWorkersRead_ALaterEventLeasedWhileTheEarlierIsHeld_IsRepairedByARewindAsync() {
    // The worker's own read leases whatever is claimable on the streams it is handed, in no stream order, so it can
    // still take a later event while an earlier one is in another session's hands. Its guard is the cursor: the run's
    // completion finds the earlier row pending below the cursor and flags a rewind from it, which replays in order.
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var events = _eventIds(2);
    await _storeEventsAsync(conn, stream, events);
    var rows = await _seedPairAsync(conn, stream, P, 2, leasedTo: null, events);

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, rows[0]);
    var read = new List<Guid>();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT out_event_id FROM get_stream_events_with_origin_order(@inst, @streams)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("streams", new[] { stream });
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        read.Add(reader.GetGuid(0));
      }
    }
    await hold.RollbackAsync();
    List<Guid> expected4 = [events[1]];
    await Assert.That(read).IsEquivalentTo(expected4)
      .Because("the read skips the held row and still leases the later one");

    await _completeCursorWorkAsync(conn, stream, P, events[1], [events[1]], generation: null);

    await using var check = conn.CreateCommand();
    check.CommandText = "SELECT (status & @flag) <> 0, rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = @s AND perspective_name = @p";
    check.Parameters.AddWithValue("flag", REWIND_REQUIRED);
    check.Parameters.AddWithValue("s", stream);
    check.Parameters.AddWithValue("p", P);
    await using var cursor = await check.ExecuteReaderAsync();
    await Assert.That(await cursor.ReadAsync()).IsTrue().Because("the completion places the pair's cursor");
    await Assert.That(cursor.GetBoolean(0)).IsTrue().Because("the earlier event is pending below the cursor, so the cursor is flagged for a rewind");
    await Assert.That(cursor.GetGuid(1)).IsEqualTo(events[0]).Because("the rewind starts at the event that was passed over");
  }

  // --- helpers ---------------------------------------------------------------------------------------

  private Task<NpgsqlConnection> _openAsync() => WorkTableLockOrder.OpenAsync(ConnectionString);

  private async Task<string?> _raceAsync(Guid heldRow, Func<NpgsqlConnection, Task> first, Func<NpgsqlConnection, Task> second) {
    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await _lockRowAsync(holder, hold, heldRow);

    await using var one = await _openAsync();
    await using var two = await _openAsync();
    var firstRunning = first(one);
    await WorkTableLockOrder.WaitUntilWaitingOnALockAsync(ConnectionString, one.ProcessID, firstRunning);
    var secondRunning = second(two);
    await WorkTableLockOrder.WaitUntilWaitingOnALockOrDoneAsync(ConnectionString, two.ProcessID, secondRunning);
    await hold.RollbackAsync();

    string? deadlock = null;
    foreach (var (name, running) in new[] { ("the first writer", firstRunning), ("the second writer", secondRunning) }) {
      try {
        await running;
      } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
        deadlock = $"{name} lost a deadlock (40P01): {ex.MessageText} {ex.Detail}";
      }
    }
    return deadlock;
  }

  private static async Task _reportFailuresAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT report_failures('perspective_event', @f::jsonb)";
    cmd.Parameters.AddWithValue("f", JsonSerializer.Serialize(ids.Select(id => new { MessageId = id, CompletedStatus = 0, Error = "failed", Reason = 1 })));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _completeCursorWorkAsync(
      NpgsqlConnection conn, Guid stream, string perspective, Guid lastEvent, IEnumerable<Guid> processed, long? generation) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT complete_perspective_cursor_work(@s, @p, @last, @ids::jsonb, 2::smallint, NULL, NULL, @gen)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("p", perspective);
    cmd.Parameters.AddWithValue("last", lastEvent);
    cmd.Parameters.AddWithValue("ids", JsonSerializer.Serialize(processed));
    cmd.Parameters.Add(new NpgsqlParameter("gen", NpgsqlDbType.Bigint) { Value = (object?)generation ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _registerAsync(NpgsqlConnection conn, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES (@inst, 'test', 'test-host', 1, NOW(), NOW())
      ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = NOW()";
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The claim's stream-order indexes, which a running service builds after the migrations.</summary>
  private static async Task _buildStreamOrderIndexesAsync(NpgsqlConnection conn) {
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table == TABLE)) {
      await ConcurrentIndexBuild.EnsureAsync(conn, "public", index, 300);
    }
  }

  private int _nextEvent;

  /// <summary>Event ids in ascending order, later than every id this test made before.</summary>
  private List<Guid> _eventIds(int count) =>
    [.. Enumerable.Range(0, count).Select(_ => Guid.Parse($"01900000-0000-7000-8000-{++_nextEvent:x12}"))];

  private static async Task _storeEventsAsync(NpgsqlConnection conn, Guid stream, List<Guid> events) {
    for (var i = 0; i < events.Count; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at) "
        + "VALUES (@e, @s, @s, 'TestAggregate', 'Test.Event, Test', @v, NOW())";
      cmd.Parameters.AddWithValue("e", events[i]);
      cmd.Parameters.AddWithValue("s", stream);
      cmd.Parameters.AddWithValue("v", i + 1);
      await cmd.ExecuteNonQueryAsync();
    }
    await using var stamp = conn.CreateCommand();
    stamp.CommandText = "SELECT stamp_pending_commit_sequences(10000, false)";
    _ = await stamp.ExecuteScalarAsync();
  }

  /// <summary>
  /// The work rows of one stream and perspective, one per event, in the stream's order (which is their canonical order).
  /// Leased rows carry one attempt, as a claim leaves them.
  /// </summary>
  private async Task<List<Guid>> _seedPairAsync(
      NpgsqlConnection conn, Guid stream, string perspective, int count, Guid? leasedTo, List<Guid>? events = null,
      int leaseSeconds = 300, int? attempts = null) {
    events ??= _eventIds(count);
    // Work ids ascend with the events, so a plan that reads by work id and one that reads the heap agree on the order.
    var ids = Enumerable.Range(0, count).Select(_ => TrackedGuid.New().Value).Order().ToList();
    for (var i = 0; i < count; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts,
                                           created_at, priority, stream_version, instance_id, lease_expiry)
        VALUES (@id, @stream, @perspective, @event, 0, 0, @att, NOW(), 150, @version, @inst,
                CASE WHEN @inst IS NULL THEN NULL ELSE NOW() + @lease * INTERVAL '1 second' END)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue(nameof(stream), stream);
      cmd.Parameters.AddWithValue(nameof(perspective), perspective);
      cmd.Parameters.AddWithValue("event", events[i]);
      cmd.Parameters.AddWithValue("att", attempts ?? (leasedTo is null ? 0 : 1));
      cmd.Parameters.AddWithValue("version", (long)(i + 1));
      cmd.Parameters.Add(new NpgsqlParameter("inst", NpgsqlDbType.Uuid) { Value = (object?)leasedTo ?? DBNull.Value });
      cmd.Parameters.AddWithValue("lease", leaseSeconds);
      await cmd.ExecuteNonQueryAsync();
    }
    return ids;
  }

  /// <summary>
  /// Six rows leased to the instance over two streams and two perspectives, returned in canonical order as the database
  /// sorts it: (stream_id, perspective_name, event_id).
  /// </summary>
  private async Task<List<Guid>> _seedSpreadAsync(NpgsqlConnection conn, Guid instance, int leaseSeconds = 300, int? attempts = null) {
    var all = new List<Guid>();
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    all.AddRange(await _seedPairAsync(conn, first, Q, 1, instance, leaseSeconds: leaseSeconds, attempts: attempts));
    all.AddRange(await _seedPairAsync(conn, second, P, 2, instance, leaseSeconds: leaseSeconds, attempts: attempts));
    all.AddRange(await _seedPairAsync(conn, first, P, 2, instance, leaseSeconds: leaseSeconds, attempts: attempts));
    all.AddRange(await _seedPairAsync(conn, second, Q, 1, instance, leaseSeconds: leaseSeconds, attempts: attempts));
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_work_id FROM wh_perspective_events WHERE event_work_id = ANY(@ids) ORDER BY stream_id, perspective_name, event_id";
    cmd.Parameters.AddWithValue("ids", all.ToArray());
    var ordered = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ordered.Add(reader.GetGuid(0));
    }
    return ordered;
  }

  /// <summary>
  /// Unowned work for one perspective on new streams, the events interleaved in time (each stream's first, then each
  /// one's second, ...), so the oldest work is the streams' heads in turn. Returns each stream's rows in order.
  /// </summary>
  private async Task<List<List<Guid>>> _seedStreamsAsync(NpgsqlConnection conn, int streams, int eventsPerStream) {
    var ids = Enumerable.Range(0, streams).Select(_ => TrackedGuid.New().Value).ToArray();
    var events = ids.Select(_ => new List<Guid>()).ToList();
    for (var e = 0; e < eventsPerStream; e++) {
      for (var s = 0; s < streams; s++) {
        events[s].AddRange(_eventIds(1));
      }
    }
    var rows = new List<List<Guid>>();
    for (var s = 0; s < streams; s++) {
      rows.Add(await _seedPairAsync(conn, ids[s], P, eventsPerStream, leasedTo: null, events[s]));
    }
    return rows;
  }

  private static async Task _lockRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid workId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT event_work_id FROM wh_perspective_events WHERE event_work_id = @id FOR UPDATE";
    cmd.Parameters.AddWithValue("id", workId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The acquisition alone, as a single instance that owns every partition; the rows it leased.</summary>
  private static async Task<List<Guid>> _claimAsync(
      NpgsqlConnection conn, Guid instance, int maxStreams, int maxRows, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT event_work_id FROM claim_orphaned_perspective_events(@inst, NOW() + INTERVAL '5 minutes', NOW(), @streams, 0, 1, @rows)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("streams", maxStreams);
    cmd.Parameters.AddWithValue("rows", maxRows);
    var taken = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      taken.Add(reader.GetGuid(0));
    }
    return taken;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate = "TRUE", Guid? instance = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_perspective_events WHERE event_work_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    if (instance is { } inst) {
      cmd.Parameters.AddWithValue(nameof(inst), inst);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
