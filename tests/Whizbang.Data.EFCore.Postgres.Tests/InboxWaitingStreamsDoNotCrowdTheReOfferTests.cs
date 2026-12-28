// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Priority;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A stream whose leased rows all wait behind a failed row does not take the place of one the drain can dispatch (#3346).
/// </summary>
/// <remarks>
/// <para>
/// Since migration 1800 the drain's fetch returns nothing of such a stream until the failed row's retry. The claim offers
/// held streams most urgent band first, commands before events, and the outstanding budget narrows what it offers to as
/// little as one stream. Offered on every poll and fetched as nothing, a waiting urgent stream kept every stream after it
/// from the drain until its retry: the shape migration 349 fixed for an unstored event
/// (<see cref="HeldBackEventsDoNotCrowdTheReOfferTests"/>).
/// </para>
/// <para>
/// Each poll here is what an instance does: the claim, then the drain's fetch of the streams it offered, then the
/// completion of what was fetched.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#the-re-offer-hands-on-only-what-the-drain-can-fetch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1802_TheReOfferPassesOverAStreamThatWaitsForItsHead.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class InboxWaitingStreamsDoNotCrowdTheReOfferTests : EFCoreTestBase {
  private static Guid _id() => TrackedGuid.New().Value;

  [Test]
  [Arguments(false, false)]
  [Arguments(false, true)]
  [Arguments(true, false)]
  [Arguments(true, true)]
  public async Task AWaitingUrgentStream_DoesNotKeepALeasedDispatchableStreamFromTheDrainAsync(bool waitingIsEvent, bool otherIsEvent) {
    await using var node = await _nodeAsync();
    var waiting = await node.WaitingStreamAsync(waitingIsEvent, WorkPriority.INTERACTIVE);
    var other = await node.InsertAsync(_id(), otherIsEvent, WorkPriority.BACKGROUND, leased: true);

    var dispatched = await node.PollAsync(polls: 5, maxStreams: 1);

    await Assert.That(dispatched).Contains(other)
      .Because("the one place a narrowed claim has must go to a stream the drain can dispatch, not to one that waits for its retry");
    await Assert.That(dispatched.Intersect(waiting)).IsEmpty().Because("the waiting rows still wait for the failed one");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task WaitingCommands_DoNotKeepTheEventsOfTheirOwnBandFromTheDrainAsync(bool sameStream) {
    // Commands are offered before events inside a band, and the two kinds of one stream are ordered apart.
    await using var node = await _nodeAsync();
    var stream = _id();
    _ = await node.WaitingStreamAsync(isEvent: false, WorkPriority.STANDARD, stream);
    var other = await node.InsertAsync(sameStream ? stream : _id(), isEvent: true, WorkPriority.STANDARD, leased: true);

    await Assert.That(await node.PollAsync(polls: 5, maxStreams: 1)).Contains(other);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AWaitingUrgentStream_DoesNotKeepNewWorkFromBeingClaimedAndDispatchedAsync(bool isEvent) {
    await using var node = await _nodeAsync();
    _ = await node.WaitingStreamAsync(isEvent, WorkPriority.INTERACTIVE);
    var fresh = await node.InsertAsync(_id(), isEvent, WorkPriority.BACKGROUND, leased: false);

    await Assert.That(await node.PollAsync(polls: 5, maxStreams: 1)).Contains(fresh);
  }

  /// <summary>
  /// The waiting rows count against the outstanding budget, since they are leased. Here they fill it: the claim is narrowed
  /// by the worker's own budget to one stream and one row, and still leases and dispatches other work on every poll.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task WaitingRowsThatFillTheOutstandingBudget_StopNeitherLeasedNorNewWorkAsync(bool isEvent) {
    const int perClass = 4;
    await using var node = await _nodeAsync();
    var budget = new AdaptiveOutstandingBudget(leaseSeconds: 300, ceiling: 10_000);
    for (var s = 0; s < 60; s++) {
      _ = await node.WaitingStreamAsync(isEvent, WorkPriority.INTERACTIVE);
    }
    var expected = new List<Guid>();
    for (var i = 0; i < perClass; i++) {
      expected.Add(await node.InsertAsync(_id(), isEvent, WorkPriority.BACKGROUND, leased: true));
      expected.Add(await node.InsertAsync(_id(), isEvent, WorkPriority.BACKGROUND, leased: false));
    }
    await Assert.That(await node.HeldAsync()).IsGreaterThan(budget.Current).Because("precondition: the waiting rows alone are over the budget");

    var dispatched = new List<Guid>();
    for (var poll = 0; poll < expected.Count + 2; poll++) {
      var headroom = Math.Max(1, budget.Headroom((int)await node.HeldAsync()));
      dispatched.AddRange(await node.PollAsync(polls: 1, maxStreams: headroom, maxRows: headroom));
    }

    await Assert.That(dispatched.Order()).IsEquivalentTo(expected.Order(), CollectionOrdering.Matching)
      .Because("a budget full of waiting rows still lets a claim take one row, and that row reaches the drain");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AWaitingStream_IsOfferedAgainOnceItsHeadIsDue_AndGoesOutInOrderAsync(bool isEvent) {
    await using var node = await _nodeAsync();
    var stream = _id();
    var waiting = await node.WaitingStreamAsync(isEvent, WorkPriority.INTERACTIVE, stream);
    var whileItWaits = await node.PollAsync(polls: 3, maxStreams: 10);
    await node.ExecAsync($"UPDATE wh_inbox_state SET scheduled_for = NOW() - INTERVAL '1 second' WHERE stream_id = '{stream}' AND scheduled_for IS NOT NULL");

    var onceDue = await node.PollAsync(polls: 1, maxStreams: 1);

    await Assert.That(whileItWaits).IsEmpty();
    await Assert.That(onceDue.Skip(1)).IsEquivalentTo(waiting, CollectionOrdering.Matching)
      .Because("the retry goes first, and the rows that waited for it follow in the same drain");
  }

  /// <summary>
  /// A row leased elsewhere holds its stream too, and a stream whose rows stand partly before the gate is still offered.
  /// </summary>
  [Test]
  public async Task AStreamWithARowBeforeTheOneThatWaits_IsStillOfferedAsync() {
    await using var node = await _nodeAsync();
    var stream = _id();
    var first = await node.InsertAsync(stream, isEvent: false, WorkPriority.STANDARD, leased: true);
    _ = await node.WaitingStreamAsync(isEvent: false, WorkPriority.STANDARD, stream);

    await Assert.That(await node.PollAsync(polls: 1, maxStreams: 1)).IsEquivalentTo([first]);
  }

  /// <summary>
  /// One walk passes over a bounded number of waiting streams. With more than that in an urgent lane, the poll goes on to
  /// the lanes after it.
  /// </summary>
  [Test]
  public async Task MoreWaitingStreamsThanAWalkPassesOver_StillLeaveThePlaceToALaterLaneAsync() {
    await using var node = await _nodeAsync();
    await node.ExecAsync($"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT gen_random_uuid(), 'H', 'T, T', '{"{}"}', '{"{}"}', NOW() - INTERVAL '1 hour' + r * INTERVAL '1 millisecond', md5((r % 1200)::text)::uuid, FALSE, 50
        FROM generate_series(0, 2399) r
        RETURNING message_id, stream_id, received_at, priority, is_event)
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, attempts, partition_number, status, scheduled_for, instance_id, lease_expiry)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0,
             CASE WHEN is_head THEN 32769 ELSE 1 END, CASE WHEN is_head THEN NOW() + INTERVAL '1 hour' END,
             CASE WHEN NOT is_head THEN '{node.Instance}'::uuid END, CASE WHEN NOT is_head THEN NOW() + INTERVAL '5 minutes' END
      FROM (SELECT m.*, row_number() OVER (PARTITION BY stream_id ORDER BY received_at) = 1 AS is_head FROM m) x
      """);
    var other = await node.InsertAsync(_id(), isEvent: false, WorkPriority.BACKGROUND, leased: true);

    await Assert.That(await node.PollAsync(polls: 1, maxStreams: 1)).IsEquivalentTo([other]);
  }

  private async Task<Node> _nodeAsync() {
    var conn = await HolderReleaseFixture.OpenAsync(ConnectionString);
    var node = new Node(_id(), conn, CreateDbContext());
    await HolderReleaseFixture.HeartbeatAsync(conn, node.Instance);
    return node;
  }

  /// <summary>One instance: its claim, its drain's fetch and its completions, through the coordinator.</summary>
  private sealed class Node(Guid instance, NpgsqlConnection conn, WorkCoordinationDbContext dbContext) : IAsyncDisposable {
    private readonly EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator = new(dbContext, JsonContextRegistry.CreateCombinedOptions());
    private int _arrival;

    public Guid Instance => instance;

    /// <summary>A stream whose first row failed and waits for its retry, with two leased rows behind it, which it returns.</summary>
    public async Task<List<Guid>> WaitingStreamAsync(bool isEvent, int priority, Guid? stream = null) {
      var sid = stream ?? _id();
      var head = await InsertAsync(sid, isEvent, priority, leased: true);
      List<Guid> behind = [await InsertAsync(sid, isEvent, priority, leased: true), await InsertAsync(sid, isEvent, priority, leased: true)];
      await _coordinator.ReportFailuresAsync(WorkCategory.Inbox,
        [new MessageFailure { MessageId = head, CompletedStatus = MessageProcessingStatus.Stored, Error = "boom" }]);
      return behind;
    }

    /// <summary>One pending row; an event is stored already.</summary>
    public async Task<Guid> InsertAsync(Guid stream, bool isEvent, int priority, bool leased) {
      var id = _id();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          VALUES (@id, 'H', 'T, T', '{}', '{}', NOW() - INTERVAL '1 minute' + @ord * INTERVAL '1 millisecond', @stream, @event, @priority)
          RETURNING message_id, stream_id, received_at, priority, is_event)
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, chain_emitted_at,
                                    instance_id, lease_expiry)
        SELECT message_id, stream_id, received_at, priority, is_event, 1, CASE WHEN @leased THEN 1 ELSE 0 END, 0, CASE WHEN is_event THEN NOW() END,
               CASE WHEN @leased THEN @inst END, CASE WHEN @leased THEN NOW() + INTERVAL '5 minutes' END FROM m
        """;
      cmd.Parameters.AddWithValue("id", id);
      cmd.Parameters.AddWithValue("ord", _arrival++);
      cmd.Parameters.AddWithValue(nameof(stream), stream);
      cmd.Parameters.AddWithValue("event", isEvent);
      cmd.Parameters.AddWithValue(nameof(priority), priority);
      cmd.Parameters.AddWithValue(nameof(leased), leased);
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteNonQueryAsync();
      return id;
    }

    /// <summary>Claims, fetches what was offered and completes it, <paramref name="polls"/> times; the rows dispatched, in order.</summary>
    public async Task<List<Guid>> PollAsync(int polls, int maxStreams, int maxRows = 1) {
      var dispatched = new List<Guid>();
      for (var i = 0; i < polls; i++) {
        var batch = await _coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "test", "test-host", 1,
          MaxStreams: maxStreams, PartitionCount: 10_000, LeaseSeconds: 300, MaxAcquireRows: maxRows) { DrainStores = true });
        var rows = await _coordinator.FetchInboxBatchStoredAsync(batch.InboxStreamIds, instance, 100, null, 10_000);
        foreach (var row in StreamOrder.InStreamOrder(rows)) {
          await ExecAsync($$"""SELECT process_inbox_completions('[{"MessageId":"{{row.MessageId}}","Status":{{(int)MessageProcessingStatus.EventStored}}}]'::jsonb, NOW())""");
          dispatched.Add(row.MessageId);
        }
      }
      return dispatched;
    }

    public Task<long> HeldAsync() =>
      HolderReleaseFixture.ScalarAsync<long>(conn, "SELECT inbox_rows FROM count_outstanding_work(@i)", ("i", instance));

    public Task ExecAsync(string sql) => HolderReleaseFixture.ExecAsync(conn, sql);

    public async ValueTask DisposeAsync() {
      await dbContext.DisposeAsync();
      await conn.DisposeAsync();
    }
  }
}
