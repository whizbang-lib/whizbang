// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The store pass writes the inbox rows its caller leases in message_id order, as every other waiting writer of
/// <c>wh_inbox_state</c> has since migration 1710 (#3346): each of its three writes, stopped at a row another session
/// holds, holds exactly the rows that sort before it.
/// </summary>
/// <remarks>
/// The rows are written to the table in descending id order first, so a write that takes them as the table or an index of
/// the instance's rows hands them over takes the last one first.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1801_TheStorePassWritesItsRowsInMessageIdOrder.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class StorePassLockOrderSqlTests : EFCoreTestBase {
  private const int HELD = 3;

  [Test]
  public async Task TheStampOfEventsItStores_TakesItsRowsInMessageIdOrderAsync() {
    var (rows, conn) = await _leasedDescendingAsync(headElsewhere: false);
    await conn.DisposeAsync();

    var held = await _heldWhenItWaitsAsync(rows);

    await Assert.That(held).IsEquivalentTo(rows.Take(HELD), CollectionOrdering.Matching)
      .Because("a pass that waits for a row must hold only rows that sort before it");
  }

  [Test]
  public async Task TheStampOfEventsAlreadyStored_TakesItsRowsInMessageIdOrderAsync() {
    // Every event is in the store and no row says so: the pass has nothing to copy and only marks the rows.
    var (rows, conn) = await _leasedDescendingAsync(headElsewhere: false);
    await using (conn) {
      await ExecAsync(conn, "SELECT _wh_emit_received_events(@a, NOW() + INTERVAL '5 minutes', NOW())", ("a", A));
      await _rewriteDescendingAsync(conn, rows, "chain_emitted_at = NULL");
    }

    var held = await _heldWhenItWaitsAsync(rows);

    await Assert.That(held).IsEquivalentTo(rows.Take(HELD), CollectionOrdering.Matching)
      .Because("a pass that waits for a row must hold only rows that sort before it");
  }

  [Test]
  public async Task TheRefundOfHeldBackEvents_TakesItsRowsInMessageIdOrderAsync() {
    // The stream's head is leased elsewhere, unstored: the pass stores nothing and records the wait on the rows behind it.
    var (rows, conn) = await _leasedDescendingAsync(headElsewhere: true);
    await conn.DisposeAsync();

    var held = await _heldWhenItWaitsAsync(rows);

    await Assert.That(held).IsEquivalentTo(rows.Take(HELD), CollectionOrdering.Matching)
      .Because("a pass that waits for a row must hold only rows that sort before it");
  }

  /// <summary>
  /// The order comes from the primary key, on a cached generic plan and a custom one, and with a queue whose partial indexes
  /// would be the cheaper read; no lock pass is made for it, since marking a row locked is a write.
  /// </summary>
  [Test]
  [Arguments("force_generic_plan")]
  [Arguments("force_custom_plan")]
  public async Task TheWrites_ReadThroughThePrimaryKeyIndex_AndLockNoRowBeforeTheyWriteItAsync(string planCacheMode) {
    var (stored, conn) = await _leasedDescendingAsync(headElsewhere: false);
    await using var _ = conn;
    var (heldBack, second) = await _leasedDescendingAsync(headElsewhere: true);
    await second.DisposeAsync();
    await ExecAsync(conn, "ANALYZE wh_inbox_state");
    await ExecAsync(conn, $"SET plan_cache_mode = {planCacheMode}");

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, () =>
      ExecAsync(conn, "SELECT _wh_emit_received_events(@a, (SELECT max(lease_expiry) FROM wh_inbox_state WHERE instance_id = @a), NOW())", ("a", A)));

    var writes = plans.SelectMany(p => WorkTableLockOrder.Nodes(p.GetProperty("Plan")))
      .Where(n => WorkTableLockOrder.NodeType(n) == "ModifyTable" && n.GetProperty("Relation Name").GetString() == "wh_inbox_state")
      .ToList();
    await Assert.That(writes.Count).IsEqualTo(2).Because("one stamp of the rows it stored, one refund of the rows it held back");
    foreach (var scan in writes.Select(w => w.GetProperty("Plans").EnumerateArray().First())) {
      await Assert.That(WorkTableLockOrder.NodeType(scan)).IsEqualTo("Index Scan").Because(scan.GetRawText());
      await Assert.That(scan.GetProperty("Index Name").GetString()).IsEqualTo("wh_inbox_state_pkey");
      await Assert.That(scan.GetProperty("Scan Direction").GetString()).IsEqualTo("Forward");
    }
    await Assert.That(WorkTableLockOrder.LockPasses(plans, "wh_inbox_state")).IsEmpty();
    await Assert.That(await _countAsync(conn, stored, "chain_emitted_at IS NOT NULL AND attempts = 1")).IsEqualTo(stored.Count);
    await Assert.That(await _countAsync(conn, heldBack, "chain_emitted_at IS NULL AND attempts = 0 AND failure_reason = 30")).IsEqualTo(heldBack.Count);
  }

  /// <summary>Rows the caller stopped holding after it read them, and no rows at all, are not written.</summary>
  [Test]
  public async Task TheWrites_ChangeNothingTheCallerNoLongerHoldsAsync() {
    var (rows, conn) = await _leasedDescendingAsync(headElsewhere: false);
    await using var _ = conn;

    async Task<int> stampAsync(Guid instance, Guid[]? ids) =>
      await ScalarAsync<int>(conn, "SELECT _wh_stamp_received_events_stored(@i, @ids::uuid[], NOW())", ("i", instance), ("ids", (object?)ids ?? DBNull.Value));
    await Assert.That(await stampAsync(C, [.. rows])).IsEqualTo(0).Because("another instance holds them");
    await Assert.That(await stampAsync(A, null)).IsEqualTo(0);
    await Assert.That(await stampAsync(A, [])).IsEqualTo(0);
    await ExecAsync(conn, "SELECT _wh_hold_back_received_events(@i, @ids, NULL, NOW())", ("i", C), ("ids", rows.ToArray()));
    await ExecAsync(conn, "SELECT _wh_hold_back_received_events(@i, NULL, NULL, NOW())", ("i", A));

    await Assert.That(await _countAsync(conn, rows, "chain_emitted_at IS NULL AND attempts = 1 AND error IS NULL")).IsEqualTo(rows.Count);
  }

  // --- helpers ---------------------------------------------------------------------------------------

  /// <summary>
  /// One stream's received events leased to A, unstored, in id order; with <paramref name="headElsewhere"/>, behind a head C
  /// leases, which is not among the rows returned.
  /// </summary>
  private async Task<(List<Guid> Rows, NpgsqlConnection Conn)> _leasedDescendingAsync(bool headElsewhere) {
    await using var dbContext = CreateDbContext();
    var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    InboxMessage[] messages = [.. Enumerable.Range(0, 6).Select(_ => Received(stream))];
    await StoreAsync(dbContext, conn, messages);
    await LeaseAsync(conn, A, messages[0]);
    // One lease for the whole run, as one claim sets.
    await ExecAsync(conn, "UPDATE wh_inbox_state SET instance_id = @a, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE stream_id = @s",
      ("a", A), ("s", stream));
    if (headElsewhere) {
      await ExecAsync(conn, "UPDATE wh_inbox_state SET instance_id = @c WHERE message_id = @m", ("c", C), ("m", messages[0].MessageId));
    }
    List<Guid> rows = [.. messages.Skip(headElsewhere ? 1 : 0).Select(m => m.MessageId).Order()];
    await _rewriteDescendingAsync(conn, rows, "lease_expiry = lease_expiry");
    return (rows, conn);
  }

  /// <summary>Writes the rows one at a time, the last id first, into fresh pages, so the table holds them in that order; and measures it, as a live queue is.</summary>
  private static async Task _rewriteDescendingAsync(NpgsqlConnection conn, List<Guid> rows, string assignment) {
    foreach (var id in rows.OrderDescending()) {
      await ExecAsync(conn, $"UPDATE wh_inbox_state SET {assignment} WHERE message_id = @id", ("id", id));
    }
    await ExecAsync(conn, "VACUUM (FULL, ANALYZE) wh_inbox_state");
  }

  /// <summary>Another session holds the row at <see cref="HELD"/>; the rows the pass holds once it waits there.</summary>
  private Task<List<Guid>> _heldWhenItWaitsAsync(List<Guid> rows) =>
    WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, "wh_inbox_state", "message_id", rows, HELD, async (conn, tx) => {
      await using var cmd = conn.CreateCommand();
      cmd.Transaction = tx;
      cmd.CommandText = "SELECT _wh_emit_received_events(@a, (SELECT max(lease_expiry) FROM wh_inbox_state WHERE instance_id = @a), NOW())";
      cmd.Parameters.AddWithValue("a", A);
      await cmd.ExecuteNonQueryAsync();
    });

  private static Task<long> _countAsync(NpgsqlConnection conn, List<Guid> ids, string predicate) =>
    ScalarAsync<long>(conn, $"SELECT count(*) FROM wh_inbox_state WHERE message_id = ANY(@ids) AND {predicate}", ("ids", ids.ToArray()));
}
