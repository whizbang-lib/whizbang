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

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Every waiting writer of <c>wh_inbox_state</c> locks its rows in <c>message_id</c> order, the claim locks its batch
/// in that order in one pass, and a stream leases only a prefix of what the claim cut for it (#3002, migrations 1710 and 1711).
/// </summary>
/// <remarks>
/// <para>
/// Before, each writer locked in the order its input or its plan produced: the claim in lane order, with the renewal of
/// the caller's own lapsed leases as a second pass in the same transaction; the failure flush in its caller's order,
/// row by row; renewals and releases in plan order. Two flushes over the same rows in opposite orders deadlocked with
/// no engine race at all (the first two tests reproduce it with step-gated sessions), and the claim, whose
/// <c>SKIP LOCKED</c> pass can wait (#2845), was half of a cycle with any of them.
/// </para>
/// <para>
/// A claim also leased a stream's later row while an earlier one was in another session's hands. For an event not yet
/// stored the store pass holds the later one back; for a command, and for a stored event whose lapsed lease is taken
/// over, nothing did, and the later row was dispatched first. The claim's one pass now locks every row it cut and a
/// stream leases only up to its first cut row the pass did not take.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/failure-and-recovery#one-lock-order-per-work-table</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1710_InboxAndPerspectiveWritersLockInOneOrder.sql</code-under-test>
[Category("Shard5")]
public class InboxCanonicalLockOrderSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_inbox_state";
  private const string KEY = "message_id";
  private const int FAILED = 32768;

  // --- the deadlocks, reproduced -----------------------------------------------------------------------

  [Test]
  public async Task TwoFailureFlushes_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync() {
    // Rows 0, 1, 2 leased. Another session holds row 0. A failure flush over [2, 0, 1] took 2 and waited on 0; a second
    // over [1, 2] took 1 and waited on 2; row 0 released, the first asked for 1: 40P01, one flush lost. Two flushes
    // meet on the same rows when a handler outlives its lease and another instance runs the message again.
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedLeasedAsync(setup, instance, 3);

    var deadlock = await _raceAsync(rows[0],
      first: conn => _reportFailuresAsync(conn, null, [rows[2], rows[0], rows[1]]),
      second: conn => _reportFailuresAsync(conn, null, [rows[1], rows[2]]));

    await Assert.That(deadlock).IsNull()
      .Because("both flushes take their rows in message_id order, so neither holds a row the other waits for");
    await Assert.That(await _countAsync(setup, rows, $"instance_id IS NULL AND (status & {FAILED}) <> 0")).IsEqualTo(3)
      .Because("every failure is recorded and every lease released");
  }

  [Test]
  public async Task AFailureFlushAndACompletion_OverTheSameRowsInOppositeOrders_DoNotDeadlockAsync() {
    // The same shape with a handler commit as the second writer: the commit takes its rows in message_id order (1, then
    // 2); the flush over [2, 0, 1] held 2 while it waited on 0, then asked for 1.
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedLeasedAsync(setup, instance, 3);

    var deadlock = await _raceAsync(rows[0],
      first: conn => _reportFailuresAsync(conn, null, [rows[2], rows[0], rows[1]]),
      second: conn => _commitAsync(conn, instance, [rows[2], rows[1]]));

    await Assert.That(deadlock).IsNull()
      .Because("the flush takes its rows in message_id order, the order the commit takes them in");
  }

  // --- the order each waiting writer takes its rows in ----------------------------------------------------

  [Test]
  public async Task ProcessInboxFailures_WritesItsRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedLeasedAsync(setup, instance, 6);

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, TABLE, KEY, rows, held: 3,
      (conn, tx) => _reportFailuresAsync(conn, tx, [rows[5], rows[0], rows[3], rows[4], rows[1], rows[2]]));

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList())
      .Because("waiting on its fourth row in message_id order, the flush must hold exactly the three before it; "
        + $"it held rows {string.Join(", ", held.Select(id => rows.IndexOf(id)))}");
  }

  [Test]
  public async Task ProcessInboxCompletions_WritesItsRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var setup = await _openAsync();
    var rows = await _seedLeasedAsync(setup, instance, 6);
    Guid[] scrambled = [rows[5], rows[0], rows[3], rows[4], rows[1], rows[2]];

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, TABLE, KEY, rows, held: 3,
      async (conn, tx) => {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT count(*) FROM process_inbox_completions(@c::jsonb, NOW())";
        cmd.Parameters.AddWithValue("c", JsonSerializer.Serialize(scrambled.Select(id => new { MessageId = id, Status = 2 })));
        await cmd.ExecuteNonQueryAsync();
      });

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList())
      .Because("waiting on its fourth row in message_id order, the completion must hold exactly the three before it; "
        + $"it held rows {string.Join(", ", held.Select(id => rows.IndexOf(id)))}");
  }

  [Test]
  public async Task CommitHandlerBatch_SortsByTheIdsText_WhichIsTheIdsOwnOrderAsync() {
    // commit_handler_batch orders its results by the completion's MessageId as text (029). That is message_id order
    // only if an id's text sorts as the id does under the database's collation; locked here so the hottest completion
    // path needs no change to share the order.
    await using var conn = await _openAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH ids AS (SELECT gen_random_uuid() AS id FROM generate_series(1, 10000))
      SELECT (SELECT array_agg(id ORDER BY id) FROM ids) = (SELECT array_agg(id ORDER BY id::text) FROM ids)
      """;
    await Assert.That((bool)(await cmd.ExecuteScalarAsync())!).IsTrue()
      .Because("commit_handler_batch sorts by the id's text and every other writer by the id");
  }

  [Test]
  public async Task RenewHeldLeases_LocksItsInboxRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_renew_held_leases('inbox', @inst, @ids, 300)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "wh_renew_held_leases");
    await Assert.That(await _countAsync(conn, rows, "lease_expiry > NOW() + INTERVAL '4 minutes'")).IsEqualTo(5);
  }

  [Test]
  public async Task RenewLeases_LocksItsInboxRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5, leaseSeconds: 30);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT renew_leases('inbox', @ids, 300)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "renew_leases");
    await Assert.That(await _countAsync(conn, rows, "lease_expiry > NOW() + INTERVAL '4 minutes'")).IsEqualTo(5);
  }

  [Test]
  public async Task ReleaseHolderLeases_LocksItsInboxRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_release_holder_leases(@inst, NULL, TRUE, FALSE)";
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "wh_release_holder_leases");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(5)
      .Because("every lease of the holder is released and its attempt refunded");
  }

  [Test]
  public async Task ReleaseUnprocessedInbox_LocksItsRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5);
    var others = await _seedLeasedAsync(conn, TrackedGuid.New().Value, 1);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT release_unprocessed_inbox(@inst, @ids)";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("ids", rows.Concat(others).Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "release_unprocessed_inbox");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(5);
    await Assert.That(await _countAsync(conn, others, "instance_id IS NOT NULL")).IsEqualTo(1)
      .Because("a row another instance holds is not released");
  }

  [Test]
  public async Task ReleaseUnstartedLeases_LocksItsInboxRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5, stream: stream);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT * FROM release_unstarted_leases(@inst, @streams, ARRAY[]::uuid[])";
      cmd.Parameters.AddWithValue("inst", instance);
      cmd.Parameters.AddWithValue("streams", new[] { stream });
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "release_unstarted_leases");
    await Assert.That(await _countAsync(conn, rows, "instance_id IS NULL AND attempts = 0")).IsEqualTo(5);
  }

  [Test]
  public async Task DropExhaustedInboxRows_LocksItsRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var rows = await _seedLeasedAsync(conn, instance, 5, attempts: 9);
    var fresh = await _seedLeasedAsync(conn, instance, 1);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_drop_exhausted_inbox_rows(@ids, 5)";
      cmd.Parameters.AddWithValue("ids", rows.Concat(fresh).Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    // The delete takes the message rows; each one's state row goes with it through the cascade, in the same order.
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_inbox", WorkTableLockOrder.InboxKey, "wh_drop_exhausted_inbox_rows");
    await Assert.That(await _countAsync(conn, rows)).IsEqualTo(0).Because("the exhausted rows are dropped");
    await Assert.That(await _countAsync(conn, fresh)).IsEqualTo(1).Because("a row within its attempts is kept");
  }

  [Test]
  public async Task DropExhaustedInboxRows_InDebugMode_LocksItsRowsInMessageIdOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _execAsync(conn, "UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");
    var rows = await _seedLeasedAsync(conn, instance, 5, attempts: 9);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT wh_drop_exhausted_inbox_rows(@ids, 5)";
      cmd.Parameters.AddWithValue("ids", rows.AsEnumerable().Reverse().ToArray());
      await cmd.ExecuteNonQueryAsync();
    });

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "wh_drop_exhausted_inbox_rows (debug mode)");
    await Assert.That(await _countAsync(conn, rows, "processed_at IS NOT NULL AND instance_id IS NULL")).IsEqualTo(5)
      .Because("debug mode keeps the rows, marked processed");
  }

  // --- the claim: one message_id pass ------------------------------------------------------------------

  [Test]
  public async Task ClaimOrphanedInbox_LocksItsBatchInOneMessageIdPassAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _seedInterleavedAsync(conn, streams: 3, rowsPerStream: 3, isEvent: false);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimAsync(conn, instance, 100));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "claim_orphaned_inbox");
  }

  [Test]
  public async Task ClaimWork_TheInboxAcquisitionAndItsRenewal_LockInOneMessageIdPassAsync() {
    // The poll both acquires (unowned rows) and renews (the caller's own lapsed leases, beyond the acquisition's
    // batch). Before, that was two passes in one transaction: the acquisition's in lane order, then the renewal's by
    // row address.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await _seedInterleavedAsync(conn, streams: 3, rowsPerStream: 2, isEvent: false);
    var lapsed = await _seedLeasedAsync(conn, instance, 6, leaseSeconds: -60);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimWorkAsync(conn, instance, maxRows: 4));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "claim_work");
    await Assert.That(await _countAsync(conn, lapsed, "lease_expiry > NOW()")).IsEqualTo(6)
      .Because("the caller's lapsed leases are live again, acquired or renewed, after the one pass");
  }

  [Test]
  public async Task ClaimWork_RenewsTheCallersLapsedLeases_WithoutAnAttempt_InTheAcquisitionsPassAsync() {
    // Two unowned commands fill the acquisition's batch of two; the caller's four lapsed leases are beyond it and are
    // renewed: the lease moves, no attempt is charged, no failure recorded.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var fresh = (await _seedInterleavedAsync(conn, streams: 2, rowsPerStream: 1, isEvent: false, interactive: true)).SelectMany(s => s).ToList();
    var lapsed = await _seedLeasedAsync(conn, instance, 4, leaseSeconds: -60);

    await _claimWorkAsync(conn, instance, maxRows: 2);

    await Assert.That(await _countAsync(conn, fresh, "instance_id = @inst AND attempts = 1", instance)).IsEqualTo(2)
      .Because("the acquisition takes its batch and charges each row its attempt");
    await Assert.That(await _countAsync(conn, lapsed, "instance_id = @inst AND lease_expiry > NOW() AND attempts = 1 AND error IS NULL", instance))
      .IsEqualTo(4).Because("a renewed row waited, it did not fail: its lease moves and nothing else");
  }

  [Test]
  public async Task ClaimWork_WithNothingToAcquire_StillRenewsTheCallersLapsedLeasesAsync() {
    // The caller may not acquire (its working set is full), so the acquisition's lanes do not run; the renewal does,
    // and it is the poll's only pass over the inbox rows.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var unowned = (await _seedInterleavedAsync(conn, streams: 2, rowsPerStream: 1, isEvent: false)).SelectMany(s => s).ToList();
    var lapsed = await _seedLeasedAsync(conn, instance, 3, leaseSeconds: -60);

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimWorkAsync(conn, instance, maxRows: 10, acquireInbox: false));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "claim_work without acquisition");
    await Assert.That(await _countAsync(conn, lapsed, "lease_expiry > NOW() AND attempts = 1")).IsEqualTo(3);
    await Assert.That(await _countAsync(conn, unowned, "instance_id IS NULL")).IsEqualTo(2)
      .Because("a caller that may not acquire leases nothing new");
  }

  [Test]
  public async Task ClaimOrphanedInbox_OnADeepStream_TheLockPassProbesThePrimaryKey_NotTheBacklogAsync() {
    // The pass is priced by the batch: one primary-key probe per row it may take, whatever the backlog. One stream deep
    // enough, with statistics, for a join over the queue to look cheap to a planner that cannot see the batch's size.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = """
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event)
          SELECT gen_random_uuid(), 'TestHandler', 'TestCommand', '{}', '{}',
                 TIMESTAMPTZ '2026-01-01' + r * INTERVAL '1 millisecond', @stream, FALSE
          FROM generate_series(1, 20000) r
          RETURNING message_id, stream_id, received_at)
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
        SELECT message_id, stream_id, received_at, 150, FALSE, 1, 0, 0 FROM m;
        ANALYZE wh_inbox_state;
        """;
      seed.Parameters.AddWithValue("stream", TrackedGuid.New().Value);
      await seed.ExecuteNonQueryAsync();
    }

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, async () => await _claimAsync(conn, instance, 100));

    var scans = WorkTableLockOrder.ScansUnderLockPasses(plans, TABLE);
    string[] byPrimaryKey = ["Index Scan using wh_inbox_state_pkey", "Bitmap Heap Scan using wh_inbox_state_pkey"];
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, TABLE, WorkTableLockOrder.InboxKey, "claim_orphaned_inbox");
    await Assert.That(scans).IsNotEmpty().Because("the lock pass reads the rows it locks");
    await Assert.That(WorkTableLockOrder.CtesJoinedIntoLockPasses(plans, TABLE)).IsEmpty()
      .Because("the batch's id array joined to the locked rows is copied beside each of them");
    await Assert.That(scans.All(byPrimaryKey.Contains)).IsTrue()
      .Because($"the lock pass must read the queue by primary key, one probe per row it may take, never the backlog; it read: {string.Join(", ", scans)}");
  }

  // --- the claim: held rows, and a stream's prefix ----------------------------------------------------------

  [Test]
  public async Task Claim_ARowAnotherSessionHolds_IsSkippedNotWaitedOnNotReplaced_AndTakenOnALaterClaimAsync() {
    // Four streams of one command each, a batch of two: the two oldest are cut. Another session holds the oldest. The
    // claim does not wait for it, and does not take a third row in its place (the claim is the hot path: it keeps
    // going); once it is released a later claim takes it.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    List<Guid> rows = [.. (await _seedInterleavedAsync(conn, streams: 4, rowsPerStream: 1, isEvent: false)).Select(s => s[0])];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, rows[0]);

    var taken = await _claimAsync(conn, instance, maxRows: 2);

    List<Guid> expected1 = [rows[1]];
    await Assert.That(taken).IsEquivalentTo(expected1)
      .Because("the held row is skipped and the batch is not refilled: the next poll takes what was left");

    await hold.RollbackAsync();
    var later = await _claimAsync(conn, instance, maxRows: 2);
    List<Guid> expected2 = [rows[0], rows[2]];
    await Assert.That(later).IsEquivalentTo(expected2)
      .Because("released, the skipped row is the oldest claimable and is taken first");
  }

  [Test]
  public async Task Claim_AStreamWhoseEarlierCommandAnotherSessionHolds_LeasesNothingPastItAsync() {
    // One stream, three commands. Another session holds the first. Before, the claim leased the second and third and
    // the fetch returned them for dispatch while the first was in another session's hands.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 3, isEvent: false))[0];
    var elsewhere = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 1, isEvent: false))[0];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, stream[0]);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEquivalentTo(elsewhere)
      .Because("a stream whose earlier row another session holds leases nothing past it; other streams move");
    await Assert.That(await _fetchAsync(conn, instance, stream)).IsEmpty()
      .Because("nothing of the stream is dispatched ahead of the row another session holds");
  }

  [Test]
  public async Task Claim_AStreamWhoseEarlierStoredEventAnotherSessionHolds_LeasesNothingPastItAsync() {
    // Two events already stored, their holder's leases lapsed (a handler that outlived its lease). Another session holds
    // the first (the late holder reporting its outcome). The store pass guards only events not yet stored, so before,
    // the second was leased and its receptors ran ahead of the first's.
    var instance = TrackedGuid.New().Value;
    var late = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var rows = await _seedLeasedAsync(conn, late, 2, leaseSeconds: -60, stream: stream, isEvent: true, stored: true);

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, rows[0]);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEmpty().Because("the stream's later event is not leased while its earlier one is held");
    await Assert.That(await _fetchAsync(conn, instance, [.. rows])).IsEmpty();
  }

  [Test]
  public async Task Claim_AnUnstoredEventBehindAHeldOne_WasAlreadyHeldBackByTheStore_AndNowIsNotLeasedAsync() {
    // The guard that already existed, kept: through claim_work an event received after one that is neither stored nor
    // held by the claimer is never dispatched. Before 1711 it was leased and marked as waiting for its stream's head
    // (failure reason 30); now it is not leased at all. Either way the fetch returns nothing of the stream.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 2, isEvent: true))[0];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, stream[0]);

    await _claimWorkAsync(conn, instance, maxRows: 100, drainStores: false);

    await Assert.That(await _fetchAsync(conn, instance, stream)).IsEmpty()
      .Because("a later event is never dispatched while its stream's earlier event is in another session's hands");
    await Assert.That(await _countAsync(conn, stream, "chain_emitted_at IS NOT NULL")).IsEqualTo(0)
      .Because("and it is not stored ahead of it");
  }

  [Test]
  public async Task Claim_RowsWithNoStream_AreTakenEachOnItsOwn_AHeldOneBlocksNoOtherAsync() {
    // Rows with no stream, and rows on the empty stream id, are independent messages: no order ties them.
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var none = new List<Guid>();
    var empty = new List<Guid>();
    for (var i = 0; i < 3; i++) {
      none.Add(await _insertAsync(conn, null, null, isEvent: false, order: i * 2));
      empty.Add(await _insertAsync(conn, Guid.Empty, null, isEvent: false, order: (i * 2) + 1));
    }

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, none[0]);
    await _lockRowAsync(other, hold, empty[0]);

    var taken = await _claimAsync(conn, instance, maxRows: 100);

    await Assert.That(taken).IsEquivalentTo(none.Skip(1).Concat(empty.Skip(1)).ToList())
      .Because("each streamless row is taken on its own; a held one holds back no other");
  }

  [Test]
  public async Task Claim_AHeldEarlierRow_OnceReleased_TheStreamMovesFromIt_InOrderAsync() {
    var instance = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    await _registerAsync(conn, instance);
    var stream = (await _seedInterleavedAsync(conn, streams: 1, rowsPerStream: 4, isEvent: false))[0];

    await using var other = await _openAsync();
    await using var hold = await other.BeginTransactionAsync();
    await _lockRowAsync(other, hold, stream[1]);

    var first = await _claimAsync(conn, instance, maxRows: 100);
    List<Guid> expected3 = [stream[0]];
    await Assert.That(first).IsEquivalentTo(expected3)
      .Because("the stream leases up to the row another session holds, and nothing past it");

    await hold.RollbackAsync();
    var second = await _claimAsync(conn, instance, maxRows: 100);
    await Assert.That(second).IsEquivalentTo(stream.Skip(1).ToList()).Because("released, the rest of the stream is taken");
    await Assert.That(await _fetchAsync(conn, instance, stream)).IsEquivalentTo(stream, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("and the stream is dispatched in its order");
  }

  [Test]
  public async Task TwoClaimsInFlight_NeverLeaseARowTwice_AndNothingIsStrandedAsync() {
    // Two instances claim the same rows at once (the overlap a fleet meets when ownership is in doubt). The first
    // claim's transaction stays open; the second skips everything the first holds. Nothing is leased twice, and what
    // neither took is taken by the next claim.
    var a = TrackedGuid.New().Value;
    var b = TrackedGuid.New().Value;
    await using var connA = await _openAsync();
    await using var connB = await _openAsync();
    await _registerAsync(connA, a);
    var rows = (await _seedInterleavedAsync(connA, streams: 6, rowsPerStream: 2, isEvent: false)).SelectMany(s => s).ToList();

    await using var txA = await connA.BeginTransactionAsync();
    var tookA = await _claimAsync(connA, a, maxRows: 5, tx: txA);
    var tookB = await _claimAsync(connB, b, maxRows: 100);
    await txA.CommitAsync();

    await Assert.That(tookA.Intersect(tookB)).IsEmpty().Because("a row is leased to one instance");
    await Assert.That(tookA.Count).IsEqualTo(5);
    // What neither took is behind a row the first claim leased, on streams that are now the first instance's: its next
    // claim takes them.
    var rest = await _claimAsync(connA, a, maxRows: 100);
    await Assert.That(tookA.Concat(tookB).Concat(rest).Order()).IsEquivalentTo(rows.Order())
      .Because("every row is leased once the claims have run: a skipped row is taken later, never stranded");
    await Assert.That(await _countAsync(connA, rows, "attempts = 1 AND instance_id IS NOT NULL")).IsEqualTo(rows.Count)
      .Because("and each was charged one attempt, by the claim that leased it");
  }

  // --- helpers ---------------------------------------------------------------------------------------

  private Task<NpgsqlConnection> _openAsync() => WorkTableLockOrder.OpenAsync(ConnectionString);

  /// <summary>
  /// Holds <paramref name="heldRow"/>, starts <paramref name="first"/> (which must come to wait), then
  /// <paramref name="second"/> (which waits or finishes), releases the row, and returns the deadlock either lost, or null.
  /// </summary>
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
    cmd.CommandText = "SELECT report_failures('inbox', @f::jsonb)";
    cmd.Parameters.AddWithValue("f", JsonSerializer.Serialize(ids.Select(id => new { MessageId = id, CompletedStatus = 0, Error = "failed", Reason = 1 })));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _commitAsync(NpgsqlConnection conn, Guid instance, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM commit_handler_batch(@r::jsonb)";
    cmd.Parameters.AddWithValue("r", JsonSerializer.Serialize(ids.Select(id => new {
      handler_id = Guid.NewGuid(),
      instance_id = instance,
      inbox_completion = new { MessageId = id, Status = 2 },
    })));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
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

  /// <summary>One pending inbox row. <paramref name="order"/> places it in arrival order (a millisecond apart).</summary>
  private static async Task<Guid> _insertAsync(
      NpgsqlConnection conn, Guid? stream, Guid? leasedTo, bool isEvent, int order, int leaseSeconds = 300, int attempts = 0,
      bool stored = false, bool interactive = false, Guid? withId = null) {
    var messageId = withId ?? TrackedGuid.New().Value;
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES (@id, 'TestHandler', 'TestMessage', '{}', '{}', TIMESTAMPTZ '2026-01-01' + @ord * INTERVAL '1 millisecond', @stream, @event, @priority)
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, instance_id,
                                  lease_expiry, partition_number, chain_emitted_at)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, @att, @inst,
             CASE WHEN @inst IS NULL THEN NULL ELSE NOW() + @lease * INTERVAL '1 second' END, 0,
             CASE WHEN @stored THEN NOW() END
      FROM m
      """;
    cmd.Parameters.AddWithValue("id", messageId);
    cmd.Parameters.AddWithValue("ord", order);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
    cmd.Parameters.AddWithValue("event", isEvent);
    cmd.Parameters.AddWithValue("priority", interactive ? 50 : 150);
    cmd.Parameters.AddWithValue("att", attempts);
    cmd.Parameters.Add(new NpgsqlParameter("inst", NpgsqlDbType.Uuid) { Value = (object?)leasedTo ?? DBNull.Value });
    cmd.Parameters.AddWithValue("lease", leaseSeconds);
    cmd.Parameters.AddWithValue(nameof(stored), stored);
    await cmd.ExecuteNonQueryAsync();
    return messageId;
  }

  /// <summary>
  /// Rows leased to the instance (one attempt charged, as a claim leaves them), each on its own stream unless one is
  /// given, returned in message_id order.
  /// </summary>
  private static async Task<List<Guid>> _seedLeasedAsync(
      NpgsqlConnection conn, Guid instance, int count, int leaseSeconds = 300, Guid? stream = null, int attempts = 1,
      bool isEvent = false, bool stored = false) {
    var ids = Enumerable.Range(0, count).Select(_ => TrackedGuid.New().Value).Order().ToList();
    for (var i = 0; i < ids.Count; i++) {
      await _insertAsync(conn, stream ?? TrackedGuid.New().Value, instance, isEvent, order: i, leaseSeconds, attempts, stored, withId: ids[i]);
    }
    return ids;
  }

  /// <summary>
  /// Unowned rows on <paramref name="streams"/> new streams, interleaved in arrival order (each stream's first row, then
  /// each one's second, ...). Returns each stream's rows in order. Each call's rows arrive after the previous call's.
  /// </summary>
  private async Task<List<List<Guid>>> _seedInterleavedAsync(
      NpgsqlConnection conn, int streams, int rowsPerStream, bool isEvent, bool interactive = false) {
    var ids = Enumerable.Range(0, streams).Select(_ => TrackedGuid.New().Value).ToArray();
    var rows = ids.Select(_ => new List<Guid>()).ToList();
    for (var r = 0; r < rowsPerStream; r++) {
      for (var s = 0; s < streams; s++) {
        rows[s].Add(await _insertAsync(conn, ids[s], null, isEvent, order: 1000 + _arrival++, interactive: interactive));
      }
    }
    return rows;
  }

  private int _arrival;

  private static async Task _lockRowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid messageId) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT message_id FROM wh_inbox_state WHERE message_id = @id FOR UPDATE";
    cmd.Parameters.AddWithValue("id", messageId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The acquisition alone, as a single instance that owns every partition; the rows it leased.</summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance, int maxRows, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = @"SELECT message_id FROM claim_orphaned_inbox(
      @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '1 minute', @rows)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("rows", maxRows);
    var taken = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      taken.Add(reader.GetGuid(0));
    }
    return taken;
  }

  // No minimum share: the renewal then takes its whole window beside a full batch, so a poll both acquires and renews
  // (InboxStreamPrefixClaimSqlTests.ClaimWork_RenewsOnlyWhatTheBatchLeavesOfTheRowBoundAsync has the bound).
  private static async Task _claimWorkAsync(
      NpgsqlConnection conn, Guid instance, int maxRows, bool acquireInbox = true, bool drainStores = true) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT count(*) FROM claim_work(
      p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
      p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => @rows,
      p_acquire_inbox => @acquire, p_drain_stores => @stores, p_minimum_share => 0)";
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("rows", maxRows);
    cmd.Parameters.AddWithValue("acquire", acquireInbox);
    cmd.Parameters.AddWithValue("stores", drainStores);
    await cmd.ExecuteScalarAsync();
  }

  /// <summary>What the drain's fetch returns of the streams (or streamless rows) for the instance, in dispatch order.</summary>
  private static async Task<List<Guid>> _fetchAsync(NpgsqlConnection conn, Guid instance, List<Guid> rows) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      SELECT f.message_id
      FROM fetch_inbox_batch_in_stream_order(
        ARRAY(SELECT DISTINCT COALESCE(s.stream_id, s.message_id) FROM wh_inbox_state s WHERE s.message_id = ANY(@ids)), @inst) f
      ORDER BY f.stream_id, f.stream_position";
    cmd.Parameters.AddWithValue("ids", rows.ToArray());
    cmd.Parameters.AddWithValue("inst", instance);
    var fetched = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      fetched.Add(reader.GetGuid(0));
    }
    return fetched;
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate = "TRUE", Guid? instance = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT count(*) FROM wh_inbox_state WHERE message_id = ANY(@ids) AND {predicate}";
    cmd.Parameters.AddWithValue(nameof(ids), ids.ToArray());
    if (instance is { } inst) {
      cmd.Parameters.AddWithValue(nameof(inst), inst);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
