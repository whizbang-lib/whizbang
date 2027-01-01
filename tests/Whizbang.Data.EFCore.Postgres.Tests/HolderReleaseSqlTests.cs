// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Recovery from one place (#2958, round 6 C6). Every path that releases a whole holder's leases (the reap, the graceful
/// deregistration, the handover acknowledgement and the deadline sweep) goes through one function,
/// <c>wh_release_holder_leases</c>, which also stamps 740's LeaseExpired diagnostic on an inbox row whose lease had run
/// out (for the callers that keep the attempt), un-records the derivation scheme of a row refunded back to no claim (740,
/// #2633), and queues one doorbell for each live owner of what it released, never the holder. A safety sweep on the
/// maintenance path, <c>wh_release_lapsed_leases</c>, releases through the same function the leases that ran out more
/// than a grace ago on a partition their holder does not own, and records that it ran, so a claim can trust it
/// (<c>wh_lapsed_lease_sweep_is_fresh</c>).
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#handover</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1140_EveryReleaseGoesThroughOneFunction.sql</code-under-test>
[Category("Shard5")]
public partial class HolderReleaseSqlTests : EFCoreTestBase {
  private static readonly TimeSpan _grace = TimeSpan.FromMinutes(10);

  // --- refunds un-record the scheme (740 applied to the acknowledgement) ----------------------------------------

  [Test]
  public async Task Ack_ARowRefundedBackToNoClaim_UnrecordsItsDerivationSchemeAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var moved = await HoldAsync(conn, A, MOVED, attempts: 1, scheme: 1);
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);

    var inbox = await InboxAsync(conn, moved.Inbox);
    await Assert.That(inbox.Attempts).IsEqualTo(0);
    await Assert.That(inbox.Scheme).IsNull()
      .Because("the refunded claim never ran the row, so its first real claim must record the scheme it runs under (#2633)");
  }

  // --- the stamp ------------------------------------------------------------------------------------------------

  [Test]
  public async Task DeadlineSweep_AnInboxRowWhoseLeaseRanOut_IsStampedAs740sLapsedLaneStampsItAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var lapsed = await HoldAsync(conn, A, MOVED, attempts: 1, leaseAge: TimeSpan.FromMinutes(1));
    var expected = await ExpectedLeaseExpiredTextAsync(conn, 1, A, lapsed.Inbox);
    await PublishAsync(conn, role, [A, B]);
    await MakeHandoverDueAsync(conn, MOVED);

    _ = await ExpireHandoversAsync(conn, role);

    var inbox = await InboxAsync(conn, lapsed.Inbox);
    await Assert.That(inbox.Holder).IsNull();
    await Assert.That(inbox.Attempts).IsEqualTo(1);
    await Assert.That(inbox.FailureReason).IsEqualTo(LEASE_EXPIRED);
    await Assert.That(inbox.Error).IsEqualTo(expected);
  }

  [Test]
  public async Task Reap_AnInboxRowWhoseLeaseRanOut_IsStamped_AndOneStillLeasedIsNotAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, C);
    var lapsed = await HoldAsync(conn, C, KEPT, attempts: 3, leaseAge: TimeSpan.FromMinutes(1));
    var leased = await HoldAsync(conn, C, KEPT, attempts: 3);
    var expected = await ExpectedLeaseExpiredTextAsync(conn, 3, C, lapsed.Inbox);
    await KillAsync(conn, C);

    await ExecAsync(conn, "SELECT count(*) FROM cleanup_stale_instances(NULL, NULL)");

    var stamped = await InboxAsync(conn, lapsed.Inbox);
    var silent = await InboxAsync(conn, leased.Inbox);
    await Assert.That(stamped.FailureReason).IsEqualTo(LEASE_EXPIRED);
    await Assert.That(stamped.Error).IsEqualTo(expected);
    await Assert.That(silent.Holder).IsNull();
    await Assert.That(silent.FailureReason).IsEqualTo(UNKNOWN).Because("a lease still running did not lapse, as today");
    await Assert.That(silent.Error).IsNull();
  }

  // --- the ring -------------------------------------------------------------------------------------------------

  [Test]
  public async Task Ack_RingsTheNewOwnerOnce_AndNeverTheOldOwnerAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await HoldAsync(conn, A, MOVED);
    await PublishAsync(conn, role, [A, B]);
    await ClearDoorbellsAsync(conn);

    await HandOverAllAsync(conn, A);

    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"])
      .Because("the new owner may claim the flipped partitions now: one lossy wake, no payload");
    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEmpty();
  }

  [Test]
  public async Task Ack_WithNothingHeld_StillRingsTheNewOwner_ForWhatArrivedWhileNobodyCouldClaimAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    await PublishAsync(conn, role, [A, B]);
    await ClearDoorbellsAsync(conn);

    await HandOverAllAsync(conn, A);

    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"]);
  }

  [Test]
  public async Task DeadlineSweep_RingsTheNewOwnerOnceAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await HoldAsync(conn, A, MOVED);
    await PublishAsync(conn, role, [A, B]);
    await MakeHandoverDueAsync(conn, MOVED);
    await ClearDoorbellsAsync(conn);

    _ = await ExpireHandoversAsync(conn, role);

    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"]);
    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEmpty();
  }

  [Test]
  public async Task Deregister_RingsTheLiveOwnerOfWhatItReleased_AndNotItselfAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    _ = await HoldAsync(conn, C, MOVED);
    await ClearDoorbellsAsync(conn);

    await ExecAsync(conn, "SELECT deregister_instance(@c)", ("c", C));

    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"]);
    await Assert.That(await QueuedDoorbellsAsync(conn, C)).IsEmpty();
    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEmpty().Because("A owns no partition C released anything in");
  }

  // --- the safety sweep -----------------------------------------------------------------------------------------

  [Test]
  public async Task TheMaintenanceSweep_ReleasesALeaseExpiredPastTheGrace_WithTheLeaseExpiredStampAsync() {
    // C is live and stalled: it still holds a row in B's partition whose lease ran out long ago, which a release missed.
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var stray = await HoldAsync(conn, C, MOVED, attempts: 1, leaseAge: TimeSpan.FromMinutes(20));
    var expected = await ExpectedLeaseExpiredTextAsync(conn, 1, C, stray.Inbox);
    await ClearDoorbellsAsync(conn);

    var released = await _sweepAsync(conn);

    await Assert.That(released).IsEqualTo(3).Because("the outbox, inbox and perspective rows");
    foreach (var state in new[] { await OutboxAsync(conn, stray.Outbox), await InboxAsync(conn, stray.Inbox), await PerspectiveAsync(conn, stray.Perspective) }) {
      await Assert.That(state.Holder).IsNull();
      await Assert.That(state.Attempts).IsEqualTo(1).Because("the row may have been started, so its attempt stands");
    }
    var inbox = await InboxAsync(conn, stray.Inbox);
    await Assert.That(inbox.FailureReason).IsEqualTo(LEASE_EXPIRED);
    await Assert.That(inbox.Error).IsEqualTo(expected);
    await Assert.That(await LedgerOwnerAsync(conn, stray.Stream)).IsNull();
    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["orphan"]);
    await Assert.That(await QueuedDoorbellsAsync(conn, C)).IsEmpty();
  }

  [Test]
  public async Task TheMaintenanceSweep_AFlipWhoseReleaseWasSkipped_IsRecoveredAsync() {
    // The flip moved the partition but the old owner's rows stayed leased to it (a release that failed or never ran).
    await using var conn = await OpenAsync(ConnectionString);
    _ = await MapModeAsync(conn);
    var skipped = await HoldAsync(conn, A, MOVED, attempts: 1, leaseAge: TimeSpan.FromMinutes(20));
    await ExecAsync(conn, "UPDATE wh_partition_ownership SET owner_instance_id = @b, epoch = epoch + 1 WHERE partition_number = @p",
      ("b", B), ("p", MOVED));

    _ = await _sweepAsync(conn);

    await Assert.That((await InboxAsync(conn, skipped.Inbox)).Holder).IsNull();
    await Assert.That((await OutboxAsync(conn, skipped.Outbox)).Holder).IsNull();
    await Assert.That((await PerspectiveAsync(conn, skipped.Perspective)).Holder).IsNull();
  }

  [Test]
  public async Task TheMaintenanceSweep_LeavesALeaseThatRanOutWithinTheGrace_OneStillRunning_AndOneInItsHoldersOwnPartitionAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var recent = await HoldAsync(conn, C, MOVED, leaseAge: TimeSpan.FromMinutes(1));
    var running = await HoldAsync(conn, C, MOVED);
    var own = await HoldAsync(conn, A, KEPT, leaseAge: TimeSpan.FromMinutes(20));

    var released = await _sweepAsync(conn);

    await Assert.That(released).IsEqualTo(0);
    await Assert.That((await InboxAsync(conn, recent.Inbox)).Holder).IsEqualTo(C).Because("inside the grace, as the design's D4");
    await Assert.That((await InboxAsync(conn, running.Inbox)).Holder).IsEqualTo(C);
    await Assert.That((await InboxAsync(conn, own.Inbox)).Holder).IsEqualTo(A)
      .Because("only its owner may claim it, so releasing it recovers nothing; the owner renews it without an attempt (462)");
  }

  [Test]
  public async Task TheMaintenanceSweep_InLegacyMode_ReleasesNothing_TheClaimsStillReadEveryLapsedLeaseAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, C);
    var stray = await HoldAsync(conn, C, MOVED, leaseAge: TimeSpan.FromMinutes(20));

    var released = await _sweepAsync(conn);

    await Assert.That(released).IsEqualTo(0);
    await Assert.That((await InboxAsync(conn, stray.Inbox)).Holder).IsEqualTo(C);
  }

  [Test]
  public async Task ARowReleasedByTheSweep_IsClaimedWithTheAttemptsAndStampOfTheLapsedLaneAsync() {
    // The same row, the same outcome as HolderReleaseCharacterizationSqlTests' lapsed lane (I10), with every ring lost:
    // the doorbells are thrown away and the owner's next poll claims it.
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var stray = await HoldAsync(conn, C, MOVED, attempts: 1, leaseAge: TimeSpan.FromMinutes(20));
    var expected = await ExpectedLeaseExpiredTextAsync(conn, 1, C, stray.Inbox);

    _ = await _sweepAsync(conn);
    await ClearDoorbellsAsync(conn);
    await ClaimAsync(conn, B);

    var inbox = await InboxAsync(conn, stray.Inbox);
    await Assert.That(inbox.Holder).IsEqualTo(B);
    await Assert.That(inbox.Attempts).IsEqualTo(2);
    await Assert.That(inbox.FailureReason).IsEqualTo(LEASE_EXPIRED);
    await Assert.That(inbox.Error).IsEqualTo(expected);
  }

  // --- the marker a claim trusts ----------------------------------------------------------------------------------

  [Test]
  public async Task TheFreshnessRead_IsFalseBeforeAnySweep_TrueAfterOne_AndFalseOnceTwoGracesHavePassedAsync() {
    await using var conn = await OpenAsync(ConnectionString);

    var never = await _freshAsync(conn);
    _ = await _sweepAsync(conn);
    var justSwept = await _freshAsync(conn);
    await _ageMarkerAsync(conn, TimeSpan.FromMinutes(19));
    var withinTwoGraces = await _freshAsync(conn);
    await _ageMarkerAsync(conn, TimeSpan.FromMinutes(21));
    var pastTwoGraces = await _freshAsync(conn);

    await Assert.That(never).IsFalse().Because("no maintainer has swept, so the claims reclaim lapsed leases as before");
    await Assert.That(justSwept).IsTrue();
    await Assert.That(withinTwoGraces).IsTrue();
    await Assert.That(pastTwoGraces).IsFalse().Because("a maintainer that stopped sweeping (or an older one) turns the narrowing off");
  }

  [Test]
  public async Task TheSweep_RecordsThatItRan_EvenInLegacyModeAsync() {
    await using var conn = await OpenAsync(ConnectionString);

    _ = await _sweepAsync(conn);

    await Assert.That(await _freshAsync(conn)).IsTrue();
  }

  // --- one function ---------------------------------------------------------------------------------------------

  // The safety sweep is not one of them since 1714 (#3108): it releases every holder's rows at once, table by table, so it
  // writes them itself. That it stamps, keeps the attempts and rings as this function does is held by the sweep's tests
  // above and by LapsedLeaseReleaseLockOrderSqlTests.
  [Test]
  [Arguments("cleanup_stale_instances")]
  [Arguments("deregister_instance")]
  [Arguments("wh_acknowledge_handover")]
  [Arguments("wh_complete_expired_handovers")]
  public async Task EveryWholeHolderRelease_GoesThroughTheOneReleaseFunction_AndWritesNoLeaseOfItsOwnAsync(string function) {
    await using var conn = await OpenAsync(ConnectionString);
    var definition = await ScalarAsync<string>(conn, """
      SELECT pg_get_functiondef(p.oid) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
      WHERE p.proname = @f AND n.nspname = current_schema()
      """, ("f", function));

    await Assert.That(definition).Contains("wh_release_holder_leases(");
    await Assert.That(_clearsALease().IsMatch(definition))
      .IsFalse().Because("a release that clears a lease itself bypasses the stamp, the refund rule and the ring");
  }

  // --- lock order -------------------------------------------------------------------------------------------------

  [Test]
  public async Task TheSweep_ClaimsAndAReap_RunTogetherOverTheSameRows_AndNeverDeadlockAsync() {
    // I13: each round seeds a stalled holder's lapsed rows across the owners' partitions and then releases, on one
    // signal, the sweep, both owners' claims and a reap of a dead holder, each on its own session. A deadlock is recorded,
    // not thrown, and there must be none.
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    await HeartbeatAsync(conn, C);
    var deadlocks = new System.Collections.Concurrent.ConcurrentBag<string>();
    for (var round = 0; round < 8; round++) {
      for (var i = 0; i < 6; i++) {
        _ = await HoldAsync(conn, C, i % 2 == 0 ? MOVED : MOVED + 2, attempts: 1, leaseAge: TimeSpan.FromMinutes(20));
      }
      var dead = (Guid)Whizbang.Core.ValueObjects.TrackedGuid.New();
      await HeartbeatAsync(conn, dead);
      for (var i = 0; i < 4; i++) {
        _ = await HoldAsync(conn, dead, i % 2 == 0 ? KEPT : MOVED, attempts: 1);
      }
      await KillAsync(conn, dead);
      var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var actors = new[] {
        "SELECT wh_release_lapsed_leases(INTERVAL '10 minutes')",
        $"SELECT count(*) FROM claim_work(p_instance_id => '{B}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1, p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)",
        $"SELECT count(*) FROM claim_work(p_instance_id => '{A}', p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1, p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)",
        "SELECT count(*) FROM cleanup_stale_instances(NULL, NULL)",
      }.Select(async sql => {
        await using var session = await OpenAsync(ConnectionString);
        await start.Task;
        try {
          await ExecAsync(session, sql);
        } catch (Npgsql.PostgresException ex) when (ex.SqlState == "40P01") {
          deadlocks.Add($"{sql}: {ex.MessageText}");
        }
      }).ToArray();
      start.SetResult();
      await Task.WhenAll(actors);
    }

    await Assert.That(deadlocks).IsEmpty();
  }

  // --- helpers ---------------------------------------------------------------------------------------------------

  /// <summary>A statement that clears a lease itself (not next_owner_instance_id or assigned_instance_id).</summary>
  [System.Text.RegularExpressions.GeneratedRegex(@"(?<![a-z_])instance_id\s*=\s*NULL", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
  private static partial System.Text.RegularExpressions.Regex _clearsALease();

  private static Task<int> _sweepAsync(NpgsqlConnection conn) =>
    ScalarAsync<int>(conn, "SELECT wh_release_lapsed_leases(@grace)", ("grace", _grace));

  private static Task<bool> _freshAsync(NpgsqlConnection conn) =>
    ScalarAsync<bool>(conn, "SELECT wh_lapsed_lease_sweep_is_fresh()");

  /// <summary>Moves the recorded sweep back in time, as if the last one ran that long ago.</summary>
  private static Task _ageMarkerAsync(NpgsqlConnection conn, TimeSpan age) =>
    ExecAsync(conn, "UPDATE wh_settings SET setting_value = (clock_timestamp() - @age)::text WHERE setting_key = 'lapsed_lease_sweep_at'",
      ("age", age));
}
