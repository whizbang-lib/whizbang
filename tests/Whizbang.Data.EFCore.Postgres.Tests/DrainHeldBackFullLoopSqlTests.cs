// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The whole loop of a held-back event (#2958, round 6 D5) when the drain stores what it fetches: claim_work with
/// p_drain_stores = TRUE runs no store pass of its own, the drain's fetch (fetch_inbox_batch_stored) holds the event back
/// behind its stream's head and gives back its first charge once (1144). Since 1711 (#3325) a claim no longer acquires an
/// event behind a head another instance holds, so an event waits this way only when it was leased before the head was
/// taken elsewhere. Every later claim renews its lease as it lapses and charges nothing (462), so however long it waits it
/// never runs out of attempts and is never dead-lettered for waiting. Once the head is released and claimed, the drain stores and dispatches both in stream order.
/// </summary>
/// <remarks>
/// Written after the pieces were integrated (claim side 1120 and 1121, drain side 1142 and 1144); it passed on its first
/// run, so it characterizes the integrated behavior rather than driving a change.
/// </remarks>
/// <docs>fundamentals/work-coordinator/per-stream-drain#a-waiting-event-is-not-charged</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1120_AClaimAsksOnlyForWorkItCouldTakeNow.sql</code-under-test>
[Category("Shard5")]
public class DrainHeldBackFullLoopSqlTests : EFCoreTestBase {
  private const int AWAITING_STREAM_HEAD = 30;
  /// <summary>More claims than any attempts limit a deployment would set, so a charge per claim would exhaust one.</summary>
  private const int CLAIMS_WHILE_WAITING = 12;

  [Test]
  public async Task AHeldBackEvent_IsNeverChargedForWaiting_AndIsStoredAndDispatchedOnceItsHeadLandsAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    // A alone is live, so in the legacy mode every partition is A's share: with a second live instance the partitions are
    // split by rank and the event's stream would fall in A's share or not by chance. C's live lease on the head still
    // keeps it from A until it lapses.
    await HeartbeatAsync(conn, A);
    var stream = (Guid)TrackedGuid.New();
    var head = Received(stream);
    var waiting = Received(stream);
    await StoreAsync(dbContext, conn, head, waiting);
    // A's claim takes both. Before its drain runs, another instance holds the stream's head, unstored (its drain has not
    // stored it yet): the head's lease lapsed and was taken over.
    await _claimAsync(conn);
    await ExecAsync(conn, "UPDATE wh_inbox_state SET instance_id = @c, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @h",
      ("c", C), ("h", head.MessageId));

    var first = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(first.Holder).IsEqualTo(A).Because("precondition: A's claim acquired the stream");
    await Assert.That(first.Attempts).IsEqualTo(1).Because("its first claim charges it, as any acquisition does");
    await Assert.That(await StoredCountAsync(conn, waiting.MessageId)).IsEqualTo(0L)
      .Because("a claim whose drain stores what it fetches runs no store pass");

    var fetched = await FetchStoredAsync(conn, A, stream);
    await Assert.That(fetched).IsEmpty().Because("an event behind an unstored head is held back, not dispatched");
    var held = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(held.Attempts).IsEqualTo(0).Because("the drain gives back the charge as the event starts waiting");
    await Assert.That(held.FailureReason).IsEqualTo(AWAITING_STREAM_HEAD);

    for (var claim = 1; claim <= CLAIMS_WHILE_WAITING; claim++) {
      await _lapseAsync(conn, waiting.MessageId);
      await _claimAsync(conn);
      _ = await FetchStoredAsync(conn, A, stream);
      var row = await InboxAsync(conn, waiting.MessageId);
      await Assert.That(row.Holder).IsEqualTo(A).Because($"claim {claim} renewed the lease A let run out");
      await Assert.That(row.Attempts).IsEqualTo(0).Because($"claim {claim}: waiting is not failing, so nothing is charged");
      await Assert.That(row.FailureReason).IsEqualTo(AWAITING_STREAM_HEAD);
    }

    // The head's holder lets it go; A's next claim takes it, and its drain stores and dispatches both in order.
    await _lapseAsync(conn, head.MessageId);
    await _lapseAsync(conn, waiting.MessageId);
    await _claimAsync(conn);
    var dispatched = await FetchStoredAsync(conn, A, stream);

    await Assert.That(dispatched).IsEquivalentTo([head.MessageId, waiting.MessageId]);
    await Assert.That(await _versionAsync(conn, head.MessageId)).IsLessThan(await _versionAsync(conn, waiting.MessageId))
      .Because("the waiting event is stored after its head, in stream order");
    var done = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(done.Attempts).IsEqualTo(0).Because("the wait was never charged");
    await Assert.That(done.FailureReason).IsEqualTo(UNKNOWN).Because("a stored event no longer waits");
    await Assert.That(done.Error).IsNull();
    await Assert.That(await ScalarAsync<long>(conn, "SELECT count(*) FROM wh_inbox_state WHERE message_id = @m AND processed_at IS NULL",
      ("m", waiting.MessageId))).IsEqualTo(1L).Because("dispatched to its receptor, not dead-lettered");
  }

  private static Task _claimAsync(Npgsql.NpgsqlConnection conn) =>
    ExecAsync(conn, """
      SELECT count(*) FROM claim_work(
        p_instance_id => @a, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 10, p_partition_count => 10000, p_lease_seconds => 300, p_drain_stores => TRUE)
      """, ("a", A));

  private static Task _lapseAsync(Npgsql.NpgsqlConnection conn, Guid messageId) =>
    ExecAsync(conn, "UPDATE wh_inbox_state SET lease_expiry = NOW() - INTERVAL '1 second' WHERE message_id = @m", ("m", messageId));

  private static Task<int> _versionAsync(Npgsql.NpgsqlConnection conn, Guid eventId) =>
    ScalarAsync<int>(conn, "SELECT version FROM wh_event_store WHERE event_id = @e", ("e", eventId));
}
