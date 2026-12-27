// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The safety sweep releases every holder's lapsed leases table by table, each table's rows locked in one pass in its one
/// order (#3108, migration 1714). It released holder by holder, so the second holder's outbox rows were asked for with the
/// first one's inbox, perspective and ledger rows held, and with outbox rows held that sort after them.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#the-safety-sweep</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1714_LapsedLeasesAreReleasedTableByTable.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class LapsedLeaseReleaseLockOrderSqlTests : EFCoreTestBase {
  private const string SWEEP = "SELECT wh_release_lapsed_leases(INTERVAL '10 seconds')";
  private static readonly TimeSpan _lapsed = TimeSpan.FromMinutes(1);

  [Test]
  public async Task TheSweep_LocksEachTableOnce_InItsOrder_WhoeverHeldTheRowsAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var rows = await _lapsedOfTwoHoldersAsync(conn);
    // The map's own flips, an hour ago: the re-stamp of a recent flip's rows is a pass of its own, which never waits.
    await ExecAsync(conn, "UPDATE wh_partition_flips SET flipped_at = NOW() - INTERVAL '1 hour'");

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, () => ExecAsync(conn, SWEEP));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_outbox", WorkTableLockOrder.OutboxKey, "wh_release_lapsed_leases");
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_inbox_state", WorkTableLockOrder.InboxKey, "wh_release_lapsed_leases");
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_perspective_events", WorkTableLockOrder.PerspectiveKey, "wh_release_lapsed_leases");
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_active_streams", ["stream_id"], "wh_release_lapsed_leases");
    foreach (var held in rows) {
      await Assert.That((await OutboxAsync(conn, held.Outbox)).Holder).IsNull();
      await Assert.That((await InboxAsync(conn, held.Inbox)).Holder).IsNull();
      await Assert.That((await PerspectiveAsync(conn, held.Perspective)).Holder).IsNull();
      await Assert.That(await LedgerOwnerAsync(conn, held.Stream)).IsNull();
    }
  }

  /// <summary>
  /// While the row that sorts first waits, the sweep holds nothing. Holder by holder it already held every row of the
  /// holder whose id sorts first, whatever its rows' place in the tables.
  /// </summary>
  [Test]
  public async Task TheSweep_WaitingOnTheFirstOutboxRow_HoldsNoOtherRowAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var rows = await _lapsedOfTwoHoldersAsync(conn);
    // C's stream is made to sort first and A's last, so C's outbox row is the first in the table's order.
    await ExecAsync(conn, "UPDATE wh_outbox SET stream_id = '00000000-0000-0000-0000-000000000001' WHERE message_id = @m", ("m", rows[1].Outbox));

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, "wh_outbox", "message_id",
      [rows[1].Outbox, rows[0].Outbox], held: 0, async (writer, tx) => {
        await using var cmd = writer.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = SWEEP;
        await cmd.ExecuteNonQueryAsync();
      });

    await Assert.That(held).IsEmpty().Because("the first row in the table's order is the first the sweep asks for, whoever held it");
  }

  [Test]
  public async Task TheSweep_RingsEachOwnerOfAReleasedPartition_NeverTheHolderAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    _ = await HoldAsync(conn, A, MOVED, leaseAge: _lapsed);
    _ = await HoldAsync(conn, C, MOVED, leaseAge: _lapsed);
    _ = await HoldAsync(conn, B, KEPT, leaseAge: _lapsed);
    await ClearDoorbellsAsync(conn);

    var released = await ScalarAsync<int>(conn, SWEEP);

    await Assert.That(released).IsEqualTo(9).Because("three queue rows of each of the three holders");
    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"]).Because("B owns the odd partition, released by two holders, and hears it once");
    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEquivalentTo(["orphan"]).Because("A owns the even partition B left behind");
    await Assert.That(await QueuedDoorbellsAsync(conn, C)).IsEmpty();
  }

  /// <summary>Lapsed rows on the odd partition, B's, held by A and by C, in that order.</summary>
  private static async Task<List<HeldRows>> _lapsedOfTwoHoldersAsync(NpgsqlConnection conn) =>
    [await HoldAsync(conn, A, MOVED, leaseAge: _lapsed), await HoldAsync(conn, C, MOVED, leaseAge: _lapsed)];
}
