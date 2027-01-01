// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The intake owner (#2958, round 6 C7, option A): in map mode the inbox store records on each new row the instance its
/// partition belongs to (<c>wh_inbox_state.intake_owner</c>), in the insert it already makes, so a claimer's intake
/// window can read its own rows first. A flip rewrites it for every pending row of the moved partitions, leased or not;
/// the maintainer's sweep re-stamps a row a store wrote under the old owner while the flip committed; a renumbering of
/// partitions clears it. A NULL intake owner (legacy mode, an older writer, a renumbered row) is read by every claimer.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1141_AnInboxRowNamesItsIntakeOwner.sql</code-under-test>
[Category("Shard5")]
public class IntakeOwnerSqlTests : EFCoreTestBase {
  [Test]
  public async Task Store_InMapMode_RecordsEachRowsPartitionOwner_AsItsIntakeOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var even = await StreamOnAsync(conn, odd: false);

    var toB = await StoreAsync(conn, odd);
    var toA = await StoreAsync(conn, even);

    await Assert.That(await IntakeOwnerAsync(conn, toB)).IsEqualTo(B);
    await Assert.That(await IntakeOwnerAsync(conn, toA)).IsEqualTo(A);
  }

  [Test]
  public async Task Store_InLegacyMode_RecordsNoIntakeOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var stream = await StreamOnAsync(conn, odd: true);

    var id = await StoreAsync(conn, stream);

    await Assert.That(await IntakeOwnerAsync(conn, id)).IsNull().Because("legacy mode reads one window for everyone, as today");
  }

  [Test]
  public async Task Ack_RewritesTheIntakeOwnerOfEveryPendingRowOfTheMovedPartitions_LeasedOrNotAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var even = await StreamOnAsync(conn, odd: false);
    var unowned = await StoreAsync(conn, odd);
    var leased = await StoreAsync(conn, odd);
    var kept = await StoreAsync(conn, even);
    await ExecAsync(conn, "UPDATE wh_inbox_state SET instance_id = @a, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @m",
      ("a", A), ("m", leased));
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);

    await Assert.That(await IntakeOwnerAsync(conn, unowned)).IsEqualTo(B);
    await Assert.That(await IntakeOwnerAsync(conn, leased)).IsEqualTo(B)
      .Because("a leased row released later (#724, a failure, a reap) must land in the real owner's window");
    await Assert.That(await IntakeOwnerAsync(conn, kept)).IsEqualTo(A);
  }

  [Test]
  public async Task DeadlineSweep_RewritesTheIntakeOwnerOfThePartitionsItFlipsAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    var row = await StoreAsync(conn, odd);
    await PublishAsync(conn, role, [A, B]);
    await ExecAsync(conn, "UPDATE wh_partition_ownership SET handover_deadline = NOW() - INTERVAL '1 second' WHERE state = 'handing_over'");

    _ = await ExpireHandoversAsync(conn, role);

    await Assert.That(await IntakeOwnerAsync(conn, row)).IsEqualTo(B);
  }

  [Test]
  public async Task AStoreThatCommitsAfterAFlip_LeavesItsRowUnderTheOldOwner_UntilTheMaintainersSweepReStampsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    await PublishAsync(conn, role, [A, B]);
    await using var storer = await OpenAsync(ConnectionString);
    await using var store = await storer.BeginTransactionAsync();
    var raced = await StoreAsync(storer, odd, store);

    await HandOverAllAsync(conn, A);
    await store.CommitAsync();
    var afterTheFlip = await IntakeOwnerAsync(conn, raced);
    _ = await ScalarAsync<int>(conn, "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')");

    await Assert.That(afterTheFlip).IsEqualTo(A).Because("the store read A, and the flip could not see a row not yet committed");
    await Assert.That(await IntakeOwnerAsync(conn, raced)).IsEqualTo(B).Because("the maintainer re-stamps it within one tick");
  }

  [Test]
  public async Task TheReStamp_ReadsOnlyRowsReceivedSinceTenMinutesBeforeTheFlipAwayFromTheirOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    // The bounded check for rows no flip leads to (#3440) reads one row here, the first, which A still owns.
    await ExecAsync(conn, "INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('intake_check_rows', '1', 'integer', 'test')");
    _ = await StoreAsync(conn, await StreamOnAsync(conn, odd: false));
    var odd = await StreamOnAsync(conn, odd: true);
    var recent = await StoreAsync(conn, odd);
    var old = await StoreAsync(conn, odd);
    await ExecAsync(conn, """
      UPDATE wh_inbox_state SET intake_owner = @a WHERE message_id IN (@recent, @old);
      UPDATE wh_inbox_state SET received_at = NOW() - INTERVAL '2 hours' WHERE message_id = @old;
      UPDATE wh_inbox_state SET received_at = NOW() - INTERVAL '12 minutes' WHERE message_id = @recent;
      UPDATE wh_partition_flips SET flipped_at = NOW() - INTERVAL '5 minutes' WHERE old_owner_instance_id = @a;
      """, ("a", A), ("recent", recent), ("old", old));

    _ = await ScalarAsync<int>(conn, "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')");

    await Assert.That(await IntakeOwnerAsync(conn, recent)).IsEqualTo(B);
    await Assert.That(await IntakeOwnerAsync(conn, old)).IsEqualTo(A)
      .Because("a row committed before the flip was rewritten by it, so the flip's re-stamp does not read back to it; the bounded check finds any other (IntakeRestampSqlTests)");
  }

  [Test]
  public async Task Recompute_ARenumberedRow_LosesItsIntakeOwner_SoEveryClaimerReadsItAsync() {
    // A row stored under one partition count and renumbered under another keeps an owner of a partition it is no longer
    // in, which the new partition's owner never reads; cleared, it is in the window every claimer reads.
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var stream = await StreamOnAsync(conn, odd: true);
    while (await ScalarAsync<bool>(conn, "SELECT compute_partition(@s, 4) = compute_partition(@s, 10000)", ("s", stream))) {
      stream = await StreamOnAsync(conn, odd: true);
    }
    var row = await StoreAsync(conn, stream, partitionCount: 4);
    var storedUnder = await IntakeOwnerAsync(conn, row);

    await ExecAsync(conn, "SELECT count(*) FROM recompute_partition_numbers(10000)");

    await Assert.That(storedUnder.HasValue).IsTrue();
    await Assert.That(await IntakeOwnerAsync(conn, row)).IsNull();
  }
}
