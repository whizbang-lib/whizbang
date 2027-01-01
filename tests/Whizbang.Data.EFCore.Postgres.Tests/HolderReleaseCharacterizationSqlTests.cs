// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What each path that releases a whole holder's leases does today, locked before those paths are moved onto one release
/// function (#2958, round 6 C6): the reap and the graceful deregistration release every unprocessed row the instance holds
/// on the three queues and its ledger rows, keeping the attempts spent; the handover acknowledgement releases the old
/// owner's rows in the partitions it flipped with the attempt refunded; the deadline sweep releases them with the attempts
/// kept. Rows of any other holder, and of any partition not named, are left alone. A lease that ran out on another
/// holder's row is reclaimed by the partition owner's claim, which charges an attempt and stamps 740's diagnostic.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/463_UnusedCoordinationTablesAreDropped.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/610_WritersHoldTheEpochKeyAndFlipsNeverWait.sql</code-under-test>
[Category("Shard5")]
public class HolderReleaseCharacterizationSqlTests : EFCoreTestBase {
  [Test]
  public async Task Reap_ReleasesEveryUnprocessedRowTheDeadInstanceHeld_KeepingItsAttempts_AndNothingElseAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, C);
    var dead = await HoldAsync(conn, C, KEPT, attempts: 2);
    var live = await HoldAsync(conn, A, KEPT, attempts: 2);
    await KillAsync(conn, C);

    await ExecAsync(conn, "SELECT count(*) FROM cleanup_stale_instances(NULL, NULL)");

    await _assertReleasedAsync(conn, dead, attempts: 2);
    await _assertHeldAsync(conn, live, A, attempts: 2);
  }

  [Test]
  public async Task Deregister_ReleasesEveryUnprocessedRowTheInstanceHeld_KeepingItsAttempts_AndNothingElseAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, C);
    var leaving = await HoldAsync(conn, C, KEPT, attempts: 2);
    var staying = await HoldAsync(conn, A, KEPT, attempts: 2);

    await ExecAsync(conn, "SELECT deregister_instance(@c)", ("c", C));

    await _assertReleasedAsync(conn, leaving, attempts: 2);
    await _assertHeldAsync(conn, staying, A, attempts: 2);
    await Assert.That(await ScalarAsync<long>(conn, "SELECT count(*) FROM wh_service_instances WHERE instance_id = @c", ("c", C)))
      .IsEqualTo(0L);
  }

  [Test]
  public async Task Ack_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_WithTheAttemptRefundedAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var moved = await HoldAsync(conn, A, MOVED, attempts: 1);
    var kept = await HoldAsync(conn, A, KEPT, attempts: 1);
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);

    await _assertReleasedAsync(conn, moved, attempts: 0);
    await _assertHeldAsync(conn, kept, A, attempts: 1);
  }

  [Test]
  public async Task DeadlineSweep_ReleasesTheOldOwnersRowsOnEveryQueueInTheFlippedPartitions_KeepingTheAttemptsAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var moved = await HoldAsync(conn, A, MOVED, attempts: 1);
    var kept = await HoldAsync(conn, A, KEPT, attempts: 1);
    await PublishAsync(conn, role, [A, B]);
    await MakeHandoverDueAsync(conn, MOVED);

    _ = await ExpireHandoversAsync(conn, role);

    await _assertReleasedAsync(conn, moved, attempts: 1);
    await _assertHeldAsync(conn, kept, A, attempts: 1);
  }

  [Test]
  public async Task ALapsedLeaseOfAnotherHolder_IsReclaimedByThePartitionOwnersClaim_ChargedAndStampedAsync() {
    // The per-poll expired lane (740): what a row released by the safety sweep must look like once it is claimed again.
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var stray = await HoldAsync(conn, C, MOVED, attempts: 1, leaseAge: TimeSpan.FromMinutes(1));
    var expected = await ExpectedLeaseExpiredTextAsync(conn, 1, C, stray.Inbox);

    await ClaimAsync(conn, B);

    var inbox = await InboxAsync(conn, stray.Inbox);
    await Assert.That(inbox.Holder).IsEqualTo(B);
    await Assert.That(inbox.Attempts).IsEqualTo(2).Because("the claim charges the attempt the lapsed lease ended");
    await Assert.That(inbox.FailureReason).IsEqualTo(LEASE_EXPIRED);
    await Assert.That(inbox.Error).IsEqualTo(expected);
  }

  [Test]
  public async Task Ack_RefundingALaterClaim_KeepsTheFirstClaimsScheme_AndStampsNothingEvenOnALapsedLeaseAsync() {
    // A refund caller: the rows were never started, so no attempt ended without an outcome.
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var moved = await HoldAsync(conn, A, MOVED, attempts: 2, leaseAge: TimeSpan.FromMinutes(1), scheme: 1);
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);

    var inbox = await InboxAsync(conn, moved.Inbox);
    await Assert.That(inbox.Attempts).IsEqualTo(1);
    await Assert.That(inbox.Scheme).IsEqualTo((short)1).Because("the first claim ran the row, and its scheme stands");
    await Assert.That(inbox.FailureReason).IsEqualTo(UNKNOWN);
    await Assert.That(inbox.Error).IsNull();
  }

  [Test]
  public async Task Reap_WakesEveryLiveInstanceItself_AndQueuesNoDoorbellAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    _ = await HoldAsync(conn, C, MOVED);
    await KillAsync(conn, C);
    await ClearDoorbellsAsync(conn);

    await ExecAsync(conn, "SELECT count(*) FROM cleanup_stale_instances(NULL, NULL)");

    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEmpty();
    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEmpty()
      .Because("the reap notifies every live instance with 'orphan' at commit (CleanupStaleInstancesOrphanNotifySqlTests)");
  }

  [Test]
  public async Task DeadlineSweep_ALeaseStillRunning_IsReleasedWithoutAStampAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var moved = await HoldAsync(conn, A, MOVED, attempts: 1);
    await PublishAsync(conn, role, [A, B]);
    await MakeHandoverDueAsync(conn, MOVED);

    _ = await ExpireHandoversAsync(conn, role);

    var inbox = await InboxAsync(conn, moved.Inbox);
    await Assert.That(inbox.Holder).IsNull();
    await Assert.That(inbox.FailureReason).IsEqualTo(UNKNOWN);
    await Assert.That(inbox.Error).IsNull();
  }

  private static async Task _assertReleasedAsync(Npgsql.NpgsqlConnection conn, HeldRows rows, int attempts) {
    foreach (var (queue, state) in new[] {
      ("outbox", await OutboxAsync(conn, rows.Outbox)),
      ("inbox", await InboxAsync(conn, rows.Inbox)),
      ("perspective", await PerspectiveAsync(conn, rows.Perspective)),
    }) {
      await Assert.That(state.Holder).IsNull().Because($"the {queue} row goes back unowned");
      await Assert.That(state.Leased).IsFalse().Because($"the {queue} row's lease is cleared");
      await Assert.That(state.Attempts).IsEqualTo(attempts).Because($"the {queue} row's attempts");
    }
    await Assert.That(await LedgerOwnerAsync(conn, rows.Stream)).IsNull().Because("the ledger row is released too");
  }

  private static async Task _assertHeldAsync(Npgsql.NpgsqlConnection conn, HeldRows rows, Guid holder, int attempts) {
    foreach (var (queue, state) in new[] {
      ("outbox", await OutboxAsync(conn, rows.Outbox)),
      ("inbox", await InboxAsync(conn, rows.Inbox)),
      ("perspective", await PerspectiveAsync(conn, rows.Perspective)),
    }) {
      await Assert.That(state.Holder).IsEqualTo(holder).Because($"the {queue} row is not this release's");
      await Assert.That(state.Leased).IsTrue();
      await Assert.That(state.Attempts).IsEqualTo(attempts);
    }
    await Assert.That(await LedgerOwnerAsync(conn, rows.Stream)).IsEqualTo(holder);
  }
}
