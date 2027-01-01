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
/// A received event the drain's store pass holds back (#2958, round 6 D5) waits without being charged for it: the pass
/// gives back the attempt its claim charged when the row first goes into the held-back state (failure_reason 30,
/// AwaitingStreamHead, or 32, AwaitingPredecessor, with chain_emitted_at NULL), never again for a row already waiting,
/// and stores it, clearing the state, once what it waits for is stored.
/// </summary>
/// <docs>fundamentals/work-coordinator/per-stream-drain#the-drain-stores-what-it-fetches</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1144_AWaitingEventIsRefundedOnceByTheDrain.sql</code-under-test>
[Category("Shard5")]
public class DrainHeldBackSqlTests : EFCoreTestBase {
  private const int AWAITING_STREAM_HEAD = 30;

  [Test]
  public async Task AnEventHeldBackForTheFirstTime_GivesBackTheAttemptItsClaimChargedAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    var (stream, _, waiting) = await _headHeldElsewhereAsync(dbContext, conn);

    var fetched = await FetchStoredAsync(conn, A, stream);

    var row = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(fetched).IsEmpty().Because("an unstored event is never fetched");
    await Assert.That(row.Attempts).IsEqualTo(0).Because("waiting behind its stream's head is not failing");
    await Assert.That(row.FailureReason).IsEqualTo(AWAITING_STREAM_HEAD);
  }

  [Test]
  public async Task AnEventAlreadyWaiting_IsNotRefundedAgain_HoweverOftenTheDrainFetchesItsStreamAsync() {
    // A row already in the held-back state carries no charge to give back: a claim does not charge a waiting row, and a
    // lease renewed in place (462) charges nothing. A second refund would undercount attempts that really ran.
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    var (stream, _, waiting) = await _headHeldElsewhereAsync(dbContext, conn);
    _ = await FetchStoredAsync(conn, A, stream);
    await ExecAsync(conn, "UPDATE wh_inbox_state SET attempts = 1 WHERE message_id = @m", ("m", waiting.MessageId));

    _ = await FetchStoredAsync(conn, A, stream);
    _ = await FetchStoredAsync(conn, A, stream);

    var row = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(row.Attempts).IsEqualTo(1);
    await Assert.That(row.FailureReason).IsEqualTo(AWAITING_STREAM_HEAD);
  }

  [Test]
  public async Task AWaitingEvent_IsStoredAndFetchedOnceItsHeadIs_InStreamOrder_ItsStateClearedAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    var (stream, head, waiting) = await _headHeldElsewhereAsync(dbContext, conn);
    _ = await FetchStoredAsync(conn, A, stream);
    // The head's holder lets it go and this instance takes it, as a claim does after a release.
    await LeaseAsync(conn, A, head);

    var fetched = await FetchStoredAsync(conn, A, stream);

    await Assert.That(fetched).IsEquivalentTo([head.MessageId, waiting.MessageId]);
    await Assert.That(await ScalarAsync<int>(conn, "SELECT version FROM wh_event_store WHERE event_id = @e", ("e", head.MessageId)))
      .IsLessThan(await ScalarAsync<int>(conn, "SELECT version FROM wh_event_store WHERE event_id = @e", ("e", waiting.MessageId)));
    var row = await InboxAsync(conn, waiting.MessageId);
    await Assert.That(row.Attempts).IsEqualTo(0).Because("the wait was never charged");
    await Assert.That(row.FailureReason).IsEqualTo(UNKNOWN).Because("a stored row no longer waits");
    await Assert.That(row.Error).IsNull();
  }

  /// <summary>
  /// Two received events of one stream: the head leased to another instance (C), unstored; the next leased to A with the
  /// attempt its claim charged, so A's pass must hold it back behind the head.
  /// </summary>
  private static async Task<(Guid Stream, Whizbang.Core.Messaging.InboxMessage Head, Whizbang.Core.Messaging.InboxMessage Waiting)>
      _headHeldElsewhereAsync(WorkCoordinationDbContext dbContext, Npgsql.NpgsqlConnection conn) {
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, C);
    var stream = (Guid)TrackedGuid.New();
    var head = Received(stream);
    var waiting = Received(stream);
    await DrainStorePassFixture.StoreAsync(dbContext, conn, head);
    await DrainStorePassFixture.StoreAsync(dbContext, conn, waiting);
    await ExecAsync(conn, """
      UPDATE wh_inbox_state SET instance_id = @c, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @h;
      UPDATE wh_inbox_state SET instance_id = @a, lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @w;
      """, ("c", C), ("a", A), ("h", head.MessageId), ("w", waiting.MessageId));
    return (stream, head, waiting);
  }
}
