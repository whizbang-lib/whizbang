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

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// An outbox stream whose leased rows all wait behind a row this instance does not hold does not take the place of one the
/// drain can send (#3365), as <see cref="InboxWaitingStreamsDoNotCrowdTheReOfferTests"/> states for the inbox (#3346).
/// </summary>
/// <remarks>
/// Each poll here is what an instance does: the claim, then the drain's fetch of the streams it offered, then the completion
/// of what was fetched.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#the-re-offer-hands-on-only-what-the-drain-can-fetch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1980_TheOutboxReOfferPassesOverAStreamThatWaits.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class OutboxWaitingStreamsDoNotCrowdTheReOfferTests : EFCoreTestBase {
  // What the first row of a waiting stream is: a failed row waiting for its retry, or a row another instance leases.
  private const string RETRY = "status = 32768, attempts = 1, scheduled_for = NOW() + INTERVAL '1 hour'";
  private const string LEASED_ELSEWHERE = "instance_id = '00000000-0000-7000-8000-0000000000ff', lease_expiry = NOW() + INTERVAL '5 minutes'";

  private static Guid _id() => TrackedGuid.New().Value;

  [Test]
  [Arguments(RETRY)]
  [Arguments(LEASED_ELSEWHERE)]
  public async Task AWaitingUrgentStream_DoesNotKeepALeasedDispatchableStreamFromTheDrainAsync(string head) {
    await using var node = await _nodeAsync();
    var waiting = await node.WaitingStreamAsync(head);
    var other = await node.InsertAsync(_id(), WorkPriority.BACKGROUND, leased: true);

    var sent = await node.PollAsync(polls: 5, maxStreams: 1);

    await Assert.That(sent).IsEquivalentTo([other])
      .Because("the one place a narrowed claim has must go to a stream the drain can send, not to one that waits");
    await Assert.That(await node.PendingAsync()).IsGreaterThanOrEqualTo(waiting.Count);
  }

  [Test]
  public async Task AWaitingUrgentStream_DoesNotKeepNewWorkFromBeingClaimedAndSentAsync() {
    await using var node = await _nodeAsync();
    _ = await node.WaitingStreamAsync(RETRY);
    var fresh = await node.InsertAsync(_id(), WorkPriority.BACKGROUND, leased: false);

    await Assert.That(await node.PollAsync(polls: 5, maxStreams: 1)).Contains(fresh);
  }

  /// <summary>The re-offer reads a batch of held rows, most urgent first. Here the waiting rows alone are many times that batch.</summary>
  [Test]
  public async Task WaitingRowsThatFillTheBatch_StopNeitherLeasedNorNewWorkAsync() {
    await using var node = await _nodeAsync();
    for (var s = 0; s < 60; s++) {
      _ = await node.WaitingStreamAsync(RETRY);
    }
    var expected = new List<Guid>();
    for (var i = 0; i < 4; i++) {
      expected.Add(await node.InsertAsync(_id(), WorkPriority.BACKGROUND, leased: true));
      expected.Add(await node.InsertAsync(_id(), WorkPriority.BACKGROUND, leased: false));
    }

    var sent = await node.PollAsync(polls: expected.Count + 2, maxStreams: 1);

    await Assert.That(sent.Order()).IsEquivalentTo(expected.Order(), CollectionOrdering.Matching);
  }

  [Test]
  public async Task AWaitingStream_IsOfferedAgainOnceItsHeadIsDue_AndGoesOutInOrderAsync() {
    await using var node = await _nodeAsync();
    var stream = _id();
    var waiting = await node.WaitingStreamAsync(RETRY, stream);
    var whileItWaits = await node.PollAsync(polls: 3, maxStreams: 10);
    await node.ExecAsync($"UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE stream_id = '{stream}' AND scheduled_for IS NOT NULL");

    var onceDue = await node.PollAsync(polls: 2, maxStreams: 1);

    await Assert.That(whileItWaits).IsEmpty();
    await Assert.That(onceDue.Skip(1)).IsEquivalentTo(waiting, CollectionOrdering.Matching)
      .Because("the retry goes first, and the rows that waited for it follow");
  }

  [Test]
  public async Task AStreamWithARowBeforeTheOneThatWaits_IsStillOfferedAsync() {
    await using var node = await _nodeAsync();
    var stream = _id();
    var first = await node.InsertAsync(stream, WorkPriority.STANDARD, leased: true);
    _ = await node.WaitingStreamAsync(RETRY, stream);

    await Assert.That(await node.PollAsync(polls: 1, maxStreams: 1)).IsEquivalentTo([first]);
  }

  /// <summary>A row parked for good, or only scheduled for later, holds back nothing, so its stream is offered.</summary>
  [Test]
  [Arguments("status = 32768, scheduled_for = 'infinity'")]
  [Arguments("scheduled_for = NOW() + INTERVAL '1 hour'")]
  public async Task AStreamWhoseFirstRowHoldsBackNothing_IsOfferedAsync(string head) {
    await using var node = await _nodeAsync();
    var behind = await node.WaitingStreamAsync(head);

    await Assert.That(await node.PollAsync(polls: 1, maxStreams: 1)).IsEquivalentTo(behind);
  }

  /// <summary>#3426: a row that needs a transport holds back nothing on an instance that has none.</summary>
  [Test]
  [Arguments(true, 0)]
  [Arguments(false, 1)]
  public async Task ARowThatNeedsATransport_HoldsItsStreamBack_OnlyWhereThereIsOneAsync(bool hasTransport, int offered) {
    await using var node = await _nodeAsync();
    var stream = _id();
    var head = await node.InsertAsync(stream, WorkPriority.STANDARD, leased: false);
    await node.ExecAsync($"UPDATE wh_outbox SET {LEASED_ELSEWHERE} WHERE message_id = '{head}'");
    var local = await node.InsertAsync(stream, WorkPriority.STANDARD, leased: true);
    await node.ExecAsync($"UPDATE wh_outbox SET destination = NULL WHERE message_id = '{local}'");

    await Assert.That(await node.OfferedAsync(maxStreams: 1, hasTransport)).Count().IsEqualTo(offered);
  }

  /// <summary>A row with no stream is ordered behind nothing.</summary>
  [Test]
  public async Task RowsWithNoStream_AreOfferedAsync() {
    await using var node = await _nodeAsync();
    _ = await node.InsertAsync(null, WorkPriority.STANDARD, leased: true);
    _ = await node.InsertAsync(Guid.Empty, WorkPriority.STANDARD, leased: true);

    await Assert.That(await node.OfferedAsync(maxStreams: 10, hasTransport: true)).Count().IsEqualTo(2);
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

    /// <summary>An urgent stream whose first row is as given, with two rows leased behind it, which it returns.</summary>
    public async Task<List<Guid>> WaitingStreamAsync(string head, Guid? stream = null) {
      var sid = stream ?? _id();
      var first = await InsertAsync(sid, WorkPriority.INTERACTIVE, leased: false);
      await ExecAsync($"UPDATE wh_outbox SET {head} WHERE message_id = '{first}'");
      return [await InsertAsync(sid, WorkPriority.INTERACTIVE, leased: true), await InsertAsync(sid, WorkPriority.INTERACTIVE, leased: true)];
    }

    /// <summary>One pending row.</summary>
    public async Task<Guid> InsertAsync(Guid? stream, int priority, bool leased) {
      var id = _id();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
                               partition_number, priority, instance_id, lease_expiry)
        VALUES (@id, 'topic', 'T, T', '{}', '{}', 0, 0, NOW() - INTERVAL '1 minute' + @ord * INTERVAL '1 millisecond', @stream, 0, @priority,
                CASE WHEN @leased THEN @inst END, CASE WHEN @leased THEN NOW() + INTERVAL '5 minutes' END)
        """;
      cmd.Parameters.AddWithValue("id", id);
      cmd.Parameters.AddWithValue("ord", _arrival++);
      cmd.Parameters.Add(new NpgsqlParameter(nameof(stream), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)stream ?? DBNull.Value });
      cmd.Parameters.AddWithValue(nameof(priority), priority);
      cmd.Parameters.AddWithValue(nameof(leased), leased);
      cmd.Parameters.AddWithValue("inst", instance);
      await cmd.ExecuteNonQueryAsync();
      return id;
    }

    /// <summary>The streams one claim offers the outbox drain.</summary>
    public async Task<IReadOnlyList<Guid>> OfferedAsync(int maxStreams, bool hasTransport) =>
      [.. (await _coordinator.ClaimWorkAsync(new ClaimWorkRequest(instance, "test", "test-host", 1, MaxStreams: maxStreams,
        PartitionCount: 10_000, LeaseSeconds: 300, MaxAcquireRows: 1) { HasTransport = hasTransport })).OutboxStreamIds];

    /// <summary>Claims, fetches what was offered and completes it, <paramref name="polls"/> times; the rows sent, in order.</summary>
    public async Task<List<Guid>> PollAsync(int polls, int maxStreams) {
      var sent = new List<Guid>();
      for (var i = 0; i < polls; i++) {
        var rows = await _coordinator.FetchOutboxBatchAsync(await OfferedAsync(maxStreams, hasTransport: true), instance, 100);
        foreach (var row in rows) {
          await ExecAsync($"DELETE FROM wh_outbox WHERE message_id = '{row.MessageId}'");
          sent.Add(row.MessageId);
        }
      }
      return sent;
    }

    public Task<long> PendingAsync() =>
      HolderReleaseFixture.ScalarAsync<long>(conn, "SELECT count(*) FROM wh_outbox WHERE processed_at IS NULL");

    public Task ExecAsync(string sql) => HolderReleaseFixture.ExecAsync(conn, sql);

    public async ValueTask DisposeAsync() {
      await dbContext.DisposeAsync();
      await conn.DisposeAsync();
    }
  }
}
