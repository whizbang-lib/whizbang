// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The bulk writers of the work tables take their rows in each table's one lock order, so none can deadlock against a
/// completion (#3004, migration 1713): the partition-count recompute and the stream purge wait in that order, and the
/// intake-owner rewrite of a partition flip never waits at all. The recompute and the rewrite work in bounded batches,
/// each a transaction of its own.
/// </summary>
/// <docs>fundamentals/work-coordinator/failure-and-recovery</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1713_BulkWritersLockTheirRowsInOrder.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class BulkWriterLockOrderSqlTests : EFCoreTestBase {
  private const string BATCH_SETTING = "bulk_writer_batch_rows";

  // --- the deadlock, reproduced ----------------------------------------------------------------------------

  /// <summary>
  /// Rows 0, 1, 2 in canonical order, written to the heap in reverse, so a statement that takes them as it reads them takes
  /// 2 first. Another session holds row 1. The bulk writer took 2 and waited on 1; a completion over 0 and 2 took 0 and
  /// waited on 2; row 1 released, the bulk writer asked for 0: 40P01.
  /// </summary>
  [Test]
  [Arguments("SELECT count(*) FROM recompute_partition_numbers(10000)")]
  [Arguments("SELECT count(*) FROM wh_recompute_partition_batch(10000, 'wh_outbox')")]
  [Arguments("SELECT count(*) FROM wh_purge_streams(ARRAY(SELECT DISTINCT stream_id FROM wh_outbox), FALSE, gen_random_uuid(), 0, 'test', 'test')")]
  public async Task ABulkWriterAndACompletion_OverTheSameOutboxRows_DoNotDeadlockAsync(string bulk) {
    await using var setup = await OpenAsync(ConnectionString);
    var rows = await _seedOutboxInReverseAsync(setup, 3);

    await using var holder = await OpenAsync(ConnectionString);
    await using var hold = await holder.BeginTransactionAsync();
    await _execAsync(holder, $"SELECT 1 FROM wh_outbox WHERE message_id = '{rows[1]}' FOR UPDATE", hold);
    await using var one = await OpenAsync(ConnectionString);
    await using var two = await OpenAsync(ConnectionString);
    var writing = _execAsync(one, bulk);
    await WorkTableLockOrder.WaitUntilWaitingOnALockAsync(ConnectionString, one.ProcessID, writing);
    var completing = _execAsync(two, $"SELECT count(*) FROM complete_outbox_published(ARRAY['{rows[0]}', '{rows[2]}']::uuid[])");
    await WorkTableLockOrder.WaitUntilWaitingOnALockOrDoneAsync(ConnectionString, two.ProcessID, completing);
    await hold.RollbackAsync();

    string? deadlock = null;
    foreach (var running in new[] { writing, completing }) {
      try {
        await running;
      } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected) {
        deadlock = $"{ex.MessageText} {ex.Detail}";
      }
    }
    await Assert.That(deadlock).IsNull()
      .Because("both take the outbox's rows in (stream_id, created_at, message_id) order, so neither holds a row the other waits for");
  }

  [Test]
  [Arguments("SELECT count(*) FROM recompute_partition_numbers(10000)")]
  [Arguments("SELECT count(*) FROM wh_recompute_partition_batch(10000, 'wh_outbox')")]
  [Arguments("SELECT count(*) FROM wh_purge_streams(ARRAY(SELECT DISTINCT stream_id FROM wh_outbox), FALSE, gen_random_uuid(), 0, 'test', 'test')")]
  public async Task TheRecomputeAndThePurge_TakeTheirOutboxRowsInCanonicalOrderAsync(string bulk) {
    await using var setup = await OpenAsync(ConnectionString);
    var rows = await _seedOutboxInReverseAsync(setup, 6);

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, "wh_outbox", "message_id", rows, held: 3,
      (conn, tx) => _execAsync(conn, bulk, tx));

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList())
      .Because($"waiting on its fourth row it must hold exactly the three before it; it held rows {string.Join(", ", held.Select(id => rows.IndexOf(id)))}");
  }

  [Test]
  [Arguments("SELECT count(*) FROM recompute_partition_numbers(10000)")]
  [Arguments("SELECT count(*) FROM wh_recompute_partition_batch(10000, 'wh_inbox_state')")]
  [Arguments("SELECT count(*) FROM wh_purge_streams(ARRAY(SELECT DISTINCT stream_id FROM wh_inbox_state), FALSE, gen_random_uuid(), 0, 'test', 'test')")]
  public async Task TheRecomputeAndThePurge_TakeTheirInboxRowsInMessageIdOrderAsync(string bulk) {
    await using var setup = await OpenAsync(ConnectionString);
    var rows = await _seedInboxInReverseAsync(setup, 6);

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, "wh_inbox_state", "message_id", rows, held: 3,
      (conn, tx) => _execAsync(conn, bulk, tx));

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList())
      .Because($"waiting on its fourth row it must hold exactly the three before it; it held rows {string.Join(", ", held.Select(id => rows.IndexOf(id)))}");
  }

  [Test]
  public async Task ThePurge_TakesItsPerspectiveRowsInCanonicalOrderAsync() {
    await using var setup = await OpenAsync(ConnectionString);
    var rows = await _seedPerspectiveInReverseAsync(setup, 6);

    var held = await WorkTableLockOrder.HeldWhenItWaitsAsync(ConnectionString, "wh_perspective_events", "event_work_id", rows, held: 3,
      (conn, tx) => _execAsync(conn,
        "SELECT count(*) FROM wh_purge_streams(ARRAY(SELECT DISTINCT stream_id FROM wh_perspective_events), FALSE, gen_random_uuid(), 0, 'test', 'test')", tx));

    await Assert.That(held).IsEquivalentTo(rows.Take(3).ToList());
  }

  // --- the flip's rewrite: never waits, bounded, finished afterwards ------------------------------------------

  /// <summary>
  /// The rewrite runs in the flip's transaction, after the release, holding rows of every work table. It must not wait for
  /// an outbox row there: it passes over a row another session holds, and the row takes its new owner afterwards.
  /// </summary>
  [Test]
  public async Task Ack_ARowAnotherSessionHolds_IsPassedOverWithoutWaiting_AndRewrittenAfterwardsAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    var rows = await _seedIntakeAsync(conn, outbox: 3, inbox: 2, perspective: 2);
    await PublishAsync(conn, role, [A, B]);

    await using var holder = await OpenAsync(ConnectionString);
    await using var hold = await holder.BeginTransactionAsync();
    await _execAsync(holder, $"SELECT 1 FROM wh_outbox WHERE message_id = '{rows[0]}' FOR UPDATE", hold);
    await using var flipper = await OpenAsync(ConnectionString);
    await _execAsync(flipper, "SET lock_timeout = '10s'");
    await HandOverAllAsync(flipper, A);
    var whileHeld = await _ownedByAsync(conn, A);
    var nothingToDo = await ScalarAsync<int>(flipper, "SELECT wh_finish_intake_rewrites()");
    await hold.RollbackAsync();
    var finished = await ScalarAsync<int>(flipper, "SELECT wh_finish_intake_rewrites()");
    var again = await ScalarAsync<int>(flipper, "SELECT wh_finish_intake_rewrites()");

    await Assert.That(whileHeld).IsEqualTo(1).Because("only the held row still names its former owner");
    await Assert.That(nothingToDo).IsEqualTo(0).Because("the row is still held, so there is nothing to do yet, and no wait");
    await Assert.That(finished).IsEqualTo(1);
    await Assert.That(again).IsEqualTo(0).Because("the flip's rewrite is finished and is not looked at again");
    await Assert.That(await _ownedByAsync(conn, B)).IsEqualTo(7);
  }

  [Test]
  public async Task Ack_OfMoreRowsThanABatch_RewritesABatch_AndTheRestFollowsInBatchesOfItsOwnAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await _seedIntakeAsync(conn, outbox: 3, inbox: 3, perspective: 3);
    await _setBatchAsync(conn, 2);
    await PublishAsync(conn, role, [A, B]);

    await HandOverAllAsync(conn, A);
    var afterTheFlip = await _ownedByAsync(conn, B);
    var batches = new List<int>();
    int rewritten;
    while ((rewritten = await ScalarAsync<int>(conn, "SELECT wh_finish_intake_rewrites()")) > 0) {
      batches.Add(rewritten);
    }

    await Assert.That(afterTheFlip).IsEqualTo(2).Because("the flip's own transaction rewrites one batch");
    await Assert.That(batches).IsEquivalentTo([2, 2, 2, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the rest follows a batch at a time, each its own transaction");
    await Assert.That(await _ownedByAsync(conn, B)).IsEqualTo(9);
    await Assert.That(await _ownedByAsync(conn, A)).IsEqualTo(0);
  }

  [Test]
  public async Task TheRewrite_LocksEachTablesRowsInItsOrder_BeforeItWritesThemAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    _ = await _seedIntakeAsync(conn, outbox: 3, inbox: 3, perspective: 3);
    await _execAsync(conn, $"UPDATE wh_outbox SET intake_owner = '{A}'; UPDATE wh_inbox_state SET intake_owner = '{A}'; UPDATE wh_perspective_events SET intake_owner = '{A}'");

    var plans = await WorkTableLockOrder.ExecutedPlansAsync(conn, () =>
      _execAsync(conn, $"SELECT rewritten FROM _wh_rewrite_intake_owner('{A}', NULL, NULL)"));

    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_outbox", WorkTableLockOrder.OutboxKey, "_wh_rewrite_intake_owner");
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_inbox_state", WorkTableLockOrder.InboxKey, "_wh_rewrite_intake_owner");
    await WorkTableLockOrder.AssertLockedInOrderAsync(plans, "wh_perspective_events", WorkTableLockOrder.PerspectiveKey, "_wh_rewrite_intake_owner");
    await Assert.That(await _ownedByAsync(conn, B)).IsEqualTo(9);
  }

  [Test]
  public async Task TheRewrite_OfNoInstance_RewritesNothingAsync() {
    await using var conn = await OpenAsync(ConnectionString);

    await Assert.That(await ScalarAsync<int>(conn, "SELECT rewritten FROM _wh_rewrite_intake_owner(NULL, NULL, NULL)")).IsEqualTo(0);
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT complete FROM _wh_rewrite_intake_owner(NULL, NULL, NULL)")).IsTrue();
  }

  /// <summary>A flip whose process died before it finished, or that an older build made: the safety sweep finishes it.</summary>
  [Test]
  public async Task AFlipLeftUnfinished_IsFinishedByTheSafetySweep_ThroughTheCoordinatorAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await _seedIntakeAsync(conn, outbox: 3, inbox: 3, perspective: 3);
    await _setBatchAsync(conn, 2);
    await PublishAsync(conn, role, [A, B]);
    await HandOverAllAsync(conn, A);
    var before = await _ownedByAsync(conn, A);

    await using var context = CreateDbContext();
    _ = await _coordinator(context).ReleaseLapsedLeasesAsync(TimeSpan.FromMinutes(10));

    await Assert.That(before).IsEqualTo(7).Because("precondition: the flip rewrote one batch of two");
    await Assert.That(await _ownedByAsync(conn, B)).IsEqualTo(9);
  }

  [Test]
  public async Task AcknowledgeHandover_ThroughTheCoordinator_FinishesTheRewriteOfALargeFlipAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await _seedIntakeAsync(conn, outbox: 3, inbox: 3, perspective: 3);
    await _setBatchAsync(conn, 2);
    await PublishAsync(conn, role, [A, B]);

    await using var context = CreateDbContext();
    var coordinator = _coordinator(context);
    var handing = await coordinator.GetPartitionsHandingOverAsync(A);
    var flipped = await coordinator.AcknowledgeHandoverAsync(A, handing);

    await Assert.That(flipped).IsNotEmpty();
    await Assert.That(await _ownedByAsync(conn, B)).IsEqualTo(9).Because("the new owner finds every row of the partitions it was handed");
  }

  /// <summary>The flip is committed and its record says it is unfinished, so a failure afterwards costs the caller nothing.</summary>
  [Test]
  public async Task FinishingARewrite_ThatFails_IsLogged_AndLeavesTheFlipToTheNextSweepAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    var role = await MapModeAsync(conn);
    _ = await _seedIntakeAsync(conn, outbox: 3, inbox: 3, perspective: 3);
    await _setBatchAsync(conn, 2);
    await PublishAsync(conn, role, [A, B]);
    await _execAsync(conn, "ALTER FUNCTION wh_finish_intake_rewrites() RENAME TO wh_finish_intake_rewrites_away");
    var log = new WarningLogger();

    await using var context = CreateDbContext();
    var logged = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(), log);
    var handing = await logged.GetPartitionsHandingOverAsync(A);
    var flipped = await logged.AcknowledgeHandoverAsync(A, [handing[0]]);
    var unlogged = await _coordinator(context).AcknowledgeHandoverAsync(A, [.. handing.Skip(1)]);

    await Assert.That(flipped).IsEquivalentTo([handing[0].Partition]).Because("the acknowledgement stands");
    await Assert.That(unlogged.Count).IsEqualTo(handing.Count - 1).Because("and so does one by a coordinator with no logger");
    await Assert.That(log.Warnings).Count().IsEqualTo(1);
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT rewrite_pending FROM wh_partition_flips WHERE old_owner_instance_id = @a", ("a", A))).IsTrue();
  }

  // --- the recompute, in batches ------------------------------------------------------------------------------

  [Test]
  public async Task Recompute_ThroughTheCoordinator_RenumbersEveryTableInBatches_AndCountsEachRowOnceAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await _seedOutboxInReverseAsync(conn, 5);
    // One stream with more rows than a batch, so a batch ends inside it.
    var hot = (Guid)TrackedGuid.New();
    for (var i = 0; i < 5; i++) {
      await _insertOutboxAsync(conn, (Guid)TrackedGuid.New(), hot, i);
    }
    _ = await _seedInboxInReverseAsync(conn, 5);
    await _execAsync(conn, "INSERT INTO wh_active_streams (stream_id, partition_number, last_activity_at) SELECT DISTINCT stream_id, -1, NOW() FROM wh_outbox");
    await _setBatchAsync(conn, 2);

    await using var context = CreateDbContext();
    var result = await _coordinator(context).RecomputePartitionNumbersAsync(10000);
    var again = await _coordinator(context).RecomputePartitionNumbersAsync(10000);

    await Assert.That(result.OutboxRowsRecomputed).IsEqualTo(10);
    await Assert.That(result.InboxRowsRecomputed).IsEqualTo(5);
    await Assert.That(result.ActiveStreamsRowsRecomputed).IsEqualTo(6);
    await Assert.That(again.OutboxRowsRecomputed + again.InboxRowsRecomputed + again.ActiveStreamsRowsRecomputed).IsEqualTo(0);
    await Assert.That(await ScalarAsync<long>(conn, """
      SELECT (SELECT count(*) FROM wh_outbox WHERE partition_number <> compute_partition(stream_id, 10000))
           + (SELECT count(*) FROM wh_inbox_state WHERE partition_number <> compute_partition(stream_id, 10000))
           + (SELECT count(*) FROM wh_active_streams WHERE partition_number <> compute_partition(stream_id, 10000))
      """)).IsEqualTo(0L);
  }

  [Test]
  public async Task ARecomputeBatch_StopsAtItsBound_AndNamesTheStreamToGoOnFromAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await _seedOutboxInReverseAsync(conn, 3);
    await _setBatchAsync(conn, 2);

    var rows = await ScalarAsync<long>(conn, "SELECT rows_recomputed FROM wh_recompute_partition_batch(10000, 'wh_outbox')");
    var next = await ScalarAsync<object>(conn, "SELECT next_stream FROM wh_recompute_partition_batch(10000, 'wh_outbox')");

    await Assert.That(rows).IsEqualTo(2L).Because("a batch renumbers at most its bound");
    await Assert.That(next).IsEqualTo(DBNull.Value).Because("the second batch found fewer than its bound, so nothing is left");
  }

  [Test]
  [Arguments("SELECT wh_recompute_partition_batch(0, 'wh_outbox')", "partition_count")]
  [Arguments("SELECT wh_recompute_partition_batch(10000, 'wh_nothing')", "unknown table")]
  public async Task ARecomputeBatch_RefusesWhatItCannotDoAsync(string sql, string message) {
    await using var conn = await OpenAsync(ConnectionString);

    var refused = await Assert.That(async () => await _execAsync(conn, sql)).Throws<PostgresException>();

    await Assert.That(refused!.MessageText).Contains(message);
  }

  private sealed class WarningLogger : ILogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>> {
    public List<string> Warnings { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        Warnings.Add(formatter(state, exception));
      }
    }
  }

  // --- helpers --------------------------------------------------------------------------------------------------

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext context) =>
    new(context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private static Task _setBatchAsync(NpgsqlConnection conn, int rows) => ExecAsync(conn, """
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, 'integer', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
    """, ("k", BATCH_SETTING), ("v", rows.ToString(CultureInfo.InvariantCulture)));

  /// <summary>
  /// Unleased rows on odd partitions, stored while A owns every partition, as their stores leave them. Returns the message
  /// and work ids, the outbox's first.
  /// </summary>
  private static async Task<List<Guid>> _seedIntakeAsync(NpgsqlConnection conn, int outbox, int inbox, int perspective) {
    var ids = new List<Guid>();
    for (var i = 0; i < outbox; i++) {
      ids.Add((Guid)TrackedGuid.New());
      await _insertOutboxAsync(conn, ids[^1], await StreamOnAsync(conn, odd: true), i);
    }
    for (var i = 0; i < inbox; i++) {
      ids.Add((Guid)TrackedGuid.New());
      await _insertInboxAsync(conn, ids[^1], await StreamOnAsync(conn, odd: true));
    }
    for (var i = 0; i < perspective; i++) {
      ids.Add((Guid)TrackedGuid.New());
      await _insertPerspectiveAsync(conn, ids[^1], await StreamOnAsync(conn, odd: true));
    }
    await _execAsync(conn, $"""
      UPDATE wh_outbox SET partition_number = compute_partition(stream_id, 10000), intake_owner = '{A}';
      UPDATE wh_inbox_state SET partition_number = compute_partition(stream_id, 10000), intake_owner = '{A}';
      UPDATE wh_perspective_events SET partition_number = compute_partition(stream_id, 10000), intake_owner = '{A}';
      """);
    return ids;
  }

  private static async Task<long> _ownedByAsync(NpgsqlConnection conn, Guid owner) => await ScalarAsync<long>(conn, """
    SELECT (SELECT count(*) FROM wh_outbox WHERE intake_owner = @o) + (SELECT count(*) FROM wh_inbox_state WHERE intake_owner = @o)
         + (SELECT count(*) FROM wh_perspective_events WHERE intake_owner = @o)
    """, ("o", owner));

  private static List<Guid> _ascending(int count) => [.. Enumerable.Range(0, count).Select(_ => (Guid)TrackedGuid.New()).Order()];

  /// <summary>Rows on a stream each, returned in canonical order and written to the heap in reverse.</summary>
  private static async Task<List<Guid>> _seedOutboxInReverseAsync(NpgsqlConnection conn, int count) {
    var streams = _ascending(count);
    var rows = _ascending(count);
    for (var i = count - 1; i >= 0; i--) {
      await _insertOutboxAsync(conn, rows[i], streams[i], i);
    }
    return rows;
  }

  private static async Task<List<Guid>> _seedInboxInReverseAsync(NpgsqlConnection conn, int count) {
    var rows = _ascending(count);
    for (var i = count - 1; i >= 0; i--) {
      await _insertInboxAsync(conn, rows[i], (Guid)TrackedGuid.New());
    }
    return rows;
  }

  private static async Task<List<Guid>> _seedPerspectiveInReverseAsync(NpgsqlConnection conn, int count) {
    var streams = _ascending(count);
    var rows = _ascending(count);
    for (var i = count - 1; i >= 0; i--) {
      await _insertPerspectiveAsync(conn, rows[i], streams[i]);
    }
    return rows;
  }

  // Each row on partition -1, which no count of partitions gives a stream, so a recompute renumbers it.
  private static Task _insertOutboxAsync(NpgsqlConnection conn, Guid id, Guid stream, int order) => ExecAsync(conn, """
    INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
    VALUES (@id, 'test-topic', 'TestEvent', '{}', '{}', 0, 0, NOW() + @ord * INTERVAL '1 millisecond', @s, -1)
    """, ("id", id), ("s", stream), ("ord", order));

  private static Task _insertInboxAsync(NpgsqlConnection conn, Guid id, Guid stream) => ExecAsync(conn, """
    INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
    VALUES (@id, 'TestHandler', 'TestCommand', '{}', '{}', NOW(), @s);
    INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
    VALUES (@id, @s, NOW(), 150, FALSE, 1, 0, -1);
    """, ("id", id), ("s", stream));

  private static Task _insertPerspectiveAsync(NpgsqlConnection conn, Guid id, Guid stream) => ExecAsync(conn, """
    INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
    VALUES (@id, @s, 'Test.Perspective', @e, -1, 0, 0, NOW())
    """, ("id", id), ("s", stream), ("e", (Guid)TrackedGuid.New()));

  private static async Task _execAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
