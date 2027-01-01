// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Two composite commits whose children share streams never deadlock (#2896): <c>store_inbox_messages</c> writes every
/// message row before it pins any stream, so each commit takes its locks in one order.
/// </summary>
/// <remarks>
/// <para>
/// Two repair answers carrying the same missing events commit as two composites, and their children are stored by one
/// call each. The call sorts its children by stream and id, which orders the per-message rows, but it pinned each stream
/// (<c>wh_active_streams</c>) at the first new child it stored on that stream. A child both answers carry is a message
/// row both write; the stream pin sits before it in one commit and after it in the other whenever one answer carries an
/// earlier child on the stream that the other does not. The first commit then held the pin and waited on the shared row,
/// the second held the shared row and waited on the pin, and Postgres aborted one with 40P01 while inserting into
/// <c>wh_active_streams</c>.
/// </para>
/// <para>
/// The interleaving is built, not hoped for: a third session holds the shared child's inbox row uncommitted, so the
/// second commit stops right after it wrote the shared child's deduplication row; the first commit is then started and
/// runs until it waits on that row; the hold is released. Each step waits on the server's own report that the session is
/// waiting on a lock.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/handler-commit#lock-order</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/994_AnInboxStorePinsItsStreamsAfterItsMessages.sql</code-under-test>
[Category("Shard4")]
public class CompositeCommitLockOrderSqlTests : EFCoreTestBase {

  private static readonly TimeSpan _signalDeadline = TimeSpan.FromSeconds(30);

  [Test]
  public async Task ConcurrentCompositeCommits_WhoseChildrenShareStreamsInOppositeOrders_BothCommitWithoutADeadlockAsync() {
    // Two streams, each carrying one event both answers bring (shared) and one only one of them brings (own). On the
    // first stream the first composite's own child sorts before the shared one; on the second, the second composite's.
    var instance = Guid.CreateVersion7();
    var streams = _ascending(2);
    var shared = _ascending(2).Select(id => _after(id)).ToArray();
    var ownOfFirst = _before(shared[0]);
    var ownOfSecond = _before(shared[1]);
    var firstComposite = Guid.CreateVersion7();
    var secondComposite = Guid.CreateVersion7();
    await using var setup = await _openAsync();
    await _compositeRowAsync(setup, firstComposite, instance);
    await _compositeRowAsync(setup, secondComposite, instance);

    // The first composite lists its children in stream order, the second in the reverse order.
    var firstRequest = _commitRequest(instance, firstComposite,
      [(ownOfFirst, streams[0]), (shared[0], streams[0]), (shared[1], streams[1])]);
    var secondRequest = _commitRequest(instance, secondComposite,
      [(shared[1], streams[1]), (ownOfSecond, streams[1]), (shared[0], streams[0])]);

    // A third session holds the first shared child's inbox row, uncommitted.
    await using var holder = await _openAsync();
    await using var hold = await holder.BeginTransactionAsync();
    await using (var held = holder.CreateCommand()) {
      held.Transaction = hold;
      held.CommandText = @"INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
        VALUES (@id, 'TestHandler', 'TestEvent', '{}', '{}', NOW(), @stream)";
      held.Parameters.AddWithValue("id", shared[0]);
      held.Parameters.AddWithValue("stream", streams[0]);
      await held.ExecuteNonQueryAsync();
    }

    await using var second = await _openAsync();
    var secondCommit = _commitAsync(second, secondRequest);
    // The second commit has written the shared child's deduplication row and waits on its inbox row.
    await _waitUntilWaitingOnALockAsync(second.ProcessID, secondCommit);

    await using var first = await _openAsync();
    var firstCommit = _commitAsync(first, firstRequest);
    // The first commit has stored its own child on the first stream and waits on the shared child's deduplication row.
    await _waitUntilWaitingOnALockAsync(first.ProcessID, firstCommit);

    await hold.RollbackAsync();
    var outcomes = await Task.WhenAll(firstCommit, secondCommit);

    await Assert.That(outcomes.All(sqlState => sqlState is null)).IsTrue()
      .Because("two composite commits on shared streams take their locks in one order, so neither is aborted as a "
        + $"deadlock; they ended with [{string.Join(", ", outcomes.Select(o => o ?? "committed"))}]");
    await Assert.That(await _countAsync(setup, "SELECT count(*) FROM wh_inbox WHERE message_id = ANY(@ids)",
        [ownOfFirst, ownOfSecond, shared[0], shared[1]])).IsEqualTo(4L)
      .Because("every child is stored once");
    await Assert.That(await _countAsync(setup, "SELECT count(*) FROM wh_inbox WHERE message_id = ANY(@ids)",
        [firstComposite, secondComposite])).IsEqualTo(0L)
      .Because("both composites completed");
    await Assert.That(await _countAsync(setup, "SELECT count(*) FROM wh_active_streams WHERE stream_id = ANY(@ids)", streams))
      .IsEqualTo(2L)
      .Because("each stream is still pinned by the store");
  }

  // --- helpers -------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  /// <summary>Runs the commit; returns the SQLSTATE it failed with, or null when it committed.</summary>
  private static async Task<string?> _commitAsync(NpgsqlConnection conn, string request) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT commit_handler_result(@req::jsonb)";
    cmd.Parameters.AddWithValue("req", request);
    try {
      await cmd.ExecuteScalarAsync();
      return null;
    } catch (PostgresException ex) {
      return ex.SqlState;
    }
  }

  /// <summary>A composite's own inbox row, claimed by the instance: what the commit completes.</summary>
  private static async Task _compositeRowAsync(NpgsqlConnection conn, Guid compositeId, Guid instanceId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
        VALUES (@id, 'TestHandler', 'TestComposite', '{}', '{}', NOW(), @stream)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, instance_id,
                                  lease_expiry, partition_number)
      SELECT message_id, stream_id, received_at, priority, is_event, 1, 0, @inst, NOW() + INTERVAL '60 seconds', 0 FROM m";
    cmd.Parameters.AddWithValue("id", compositeId);
    cmd.Parameters.AddWithValue("stream", Guid.CreateVersion7());
    cmd.Parameters.AddWithValue("inst", instanceId);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The composite's completion and its children, as a repair answer's children are stored.</summary>
  private static string _commitRequest(Guid instanceId, Guid compositeId, (Guid Id, Guid Stream)[] children) =>
    JsonSerializer.Serialize(new Dictionary<string, object> {
      ["instance_id"] = instanceId,
      ["partition_count"] = 10000,
      ["inbox_completion"] = new Dictionary<string, object> { ["MessageId"] = compositeId, ["Status"] = 2 },
      ["new_inbox_messages"] = children.Select(c => new Dictionary<string, object?> {
        ["MessageId"] = c.Id,
        ["StreamId"] = c.Stream,
        ["HandlerName"] = "TestHandler",
        ["EnvelopeType"] = "TestEnvelope",
        ["MessageType"] = "TestEvent",
        ["IsEvent"] = true,
        ["RestoreIfMissing"] = true,
        ["Envelope"] = new Dictionary<string, object>(),
        ["Metadata"] = new Dictionary<string, object>(),
      }).ToArray(),
    });

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  /// <summary>Ids in the order Postgres sorts uuids: bytewise, which is their text order.</summary>
  private static Guid[] _ascending(int count) =>
    [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).OrderBy(g => g.ToString(), StringComparer.Ordinal)];

  /// <summary>An id that sorts right after <paramref name="id"/> (its last byte raised, kept below the top).</summary>
  private static Guid _after(Guid id) => _withLastByte(id, 0xF0);

  /// <summary>An id that sorts right before <paramref name="id"/>: the same leading bytes, a lower last byte.</summary>
  private static Guid _before(Guid id) => _withLastByte(id, 0x01);

  private static Guid _withLastByte(Guid id, byte last) {
    var text = id.ToString();
    return Guid.Parse(string.Concat(text.AsSpan(0, text.Length - 2), last.ToString("x2", CultureInfo.InvariantCulture)));
  }

  /// <summary>
  /// The signal a statement cannot give itself: the server's own report that its session is waiting on a lock.
  /// Bounded; a statement that finishes without ever waiting breaks the test's premise.
  /// </summary>
  private async Task _waitUntilWaitingOnALockAsync(int pid, Task<string?> running) {
    await using var watch = await _openAsync();
    await using var cmd = watch.CreateCommand();
    cmd.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = 'Lock'";
    cmd.Parameters.AddWithValue(nameof(pid), pid);
    // A safety net only, never a timing assumption: the loop ends on the signal or on the premise breaking.
    using var bound = new CancellationTokenSource(_signalDeadline);
    while (!bound.IsCancellationRequested) {
      if (running.IsCompleted) {
        throw new InvalidOperationException(
          $"The commit finished ({await running ?? "committed"}) without waiting on the held row; the test's premise is broken.");
      }
      if (Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0) {
        return;
      }
    }
    throw new TimeoutException($"The commit's session never waited on a lock within {_signalDeadline}.");
  }
}
