// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A message scheduled for later is not part of its stream's publish order until it comes due (#2786): the claim and the
/// continuation skip a row that is not yet due, so it never holds back the rows emitted after it, and it takes its place
/// when it comes due. A retry deferred after a failure is different: it already had its turn, and it still holds the rest
/// of its stream behind it.
/// </summary>
/// <remarks>
/// Every row is seeded on the database clock: "not yet due" is <c>NOW() + 1 hour</c>, and "comes due" is the row's
/// <c>scheduled_for</c> moved into the past, the way the other claim tests make a backoff elapse, so nothing waits.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#scheduled-messages</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/897_AScheduledMessageDoesNotHoldItsStream.sql</code-under-test>
[Category("Shard5")]
public class ScheduledRowStreamOrderSqlTests : EFCoreTestBase {
  // The row's kind, in the stream's emission order.
  private const string DUE = "due";
  private const string LATER = "later";
  private const string RETRY = "retry";

  [Test]
  public async Task ClaimOrphanedOutbox_ADueRowBehindARowNotYetDue_IsClaimedAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    var stream = Guid.CreateVersion7();
    var rows = await _seedAsync(conn, stream, LATER, DUE, DUE);

    await _claimOrphanedAsync(conn, instance, runLength: 10);

    await Assert.That(await _heldAsync(conn, instance)).IsEquivalentTo(rows.Skip(1), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a row scheduled for later is not a gap: the due rows emitted after it are claimed, the first of them as the head");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_ARunWalksPastARowNotYetDue_InEmissionOrderAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    var stream = Guid.CreateVersion7();
    var rows = await _seedAsync(conn, stream, DUE, LATER, DUE, DUE);

    await _claimOrphanedAsync(conn, instance, runLength: 10);

    await Assert.That(await _heldAsync(conn, instance)).IsEquivalentTo([rows[0], rows[2], rows[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the run skips the row scheduled for later and keeps the due rows in their emission order");
  }

  [Test]
  public async Task ClaimOrphanedOutbox_ARetryDeferredAfterAFailure_StillHoldsTheRowsAfterItAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    var walked = Guid.CreateVersion7();
    var headed = Guid.CreateVersion7();
    var walkedRows = await _seedAsync(conn, walked, DUE, RETRY, DUE);
    _ = await _seedAsync(conn, headed, RETRY, DUE);

    await _claimOrphanedAsync(conn, instance, runLength: 10);

    await Assert.That(await _heldAsync(conn, instance)).IsEquivalentTo([walkedRows[0]])
      .Because("a deferred retry already had its turn: a row after it would publish ahead of it, so the run stops at it "
             + "and a stream whose earliest row is the retry has no head");
  }

  [Test]
  public async Task ClaimWork_ARowNotYetDue_TakesItsPlaceWhenItComesDue_AndDueRowsKeepTheirOrderAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    var stream = Guid.CreateVersion7();
    var rows = await _seedAsync(conn, stream, DUE, LATER, DUE, DUE);

    await _claimWorkAsync(conn, instance);
    var first = await _heldAsync(conn, instance);
    await _completeAsync(conn, first);
    await _claimWorkAsync(conn, instance);
    var whileLater = await _heldAsync(conn, instance);
    await _executeAsync(conn, "UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @id", rows[1]);
    await _claimWorkAsync(conn, instance);
    var onceDue = await _heldAsync(conn, instance);

    await Assert.That(first).IsEquivalentTo([rows[0], rows[2], rows[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the due rows publish in their emission order without waiting for the row scheduled for later");
    await Assert.That(whileLater).IsEmpty()
      .Because("a row not yet due is not claimed");
    await Assert.That(onceDue).IsEquivalentTo([rows[1]])
      .Because("once due, the scheduled row is claimed like any other");
  }

  [Test]
  public async Task ClaimWork_AStreamWhoseOnlyRowsAreNotYetDue_YieldsNothingAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    _ = await _seedAsync(conn, Guid.CreateVersion7(), LATER, LATER);

    await _claimWorkAsync(conn, instance);

    await Assert.That(await _heldAsync(conn, instance)).IsEmpty();
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_active_streams")).IsEqualTo(0)
      .Because("a stream with nothing due is not taken: no row leased, no ledger row written");
  }

  [Test]
  public async Task ContinueOutboxStreams_WalksPastARowNotYetDue_InEmissionOrderAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var instance = await _registeredInstanceAsync(conn);
    var stream = Guid.CreateVersion7();
    var rows = await _seedAsync(conn, stream, DUE, LATER, DUE, DUE);
    // The claim leased the first row and the drain published it; the stream's lease is this instance's.
    await _executeAsync(conn, $"""
      UPDATE wh_outbox SET instance_id = '{instance}', lease_expiry = NOW() + INTERVAL '5 minutes', attempts = 1 WHERE message_id = @id;
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, last_activity_at, lease_expiry)
      VALUES ('{stream}', 0, '{instance}', NOW(), NOW() + INTERVAL '5 minutes');
      """, rows[0]);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    var published = await _scalarAsync(conn, $"SELECT emission_position FROM wh_outbox WHERE message_id = '{rows[0]}'");

    var continued = await coordinator.ContinueOutboxStreamsAsync(
      [new OutboxStreamCursor(stream, rows[0]) { LastPublishedPosition = published }], instance, runLength: 10, maxBytes: null);

    await Assert.That(continued.Select(r => r.MessageId)).IsEquivalentTo([rows[2], rows[3]], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the continuation skips the row scheduled for later, as the claim does");
  }

  [Test]
  public async Task CountServiceBacklog_AnOutboxRowNotYetDue_IsNotPendingWork_AndADueOneIsAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    var rows = await _seedAsync(conn, Guid.CreateVersion7(), LATER);

    var later = await coordinator.CountServiceBacklogAsync();
    await _executeAsync(conn, "UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @id", rows[0]);
    var due = await coordinator.CountServiceBacklogAsync();

    await Assert.That(later!.PendingOutboxRows).IsEqualTo(0)
      .Because("a timer days ahead is not work, and counting it read the service as busy and deferred housekeeping");
    await Assert.That(later.NonIntegrityWorkRows).IsEqualTo(0);
    await Assert.That(due!.PendingOutboxRows).IsEqualTo(1)
      .Because("once due, the row is pending work again");
  }

  private static async Task<NpgsqlConnection> _openAsync(DbContext ctx) {
    var connection = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (connection.State != System.Data.ConnectionState.Open) {
      await connection.OpenAsync();
    }
    return connection;
  }

  private static async Task<Guid> _registeredInstanceAsync(NpgsqlConnection conn) {
    var instance = Guid.CreateVersion7();
    await _executeAsync(conn, $"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES ('{instance}', 'test', 'test-host', 1, NOW(), NOW())
      """, Guid.Empty);
    return instance;
  }

  /// <summary>
  /// One stream's rows in emission order: due now, scheduled an hour ahead and never attempted, or a retry deferred an hour
  /// ahead after a failure (the Failed bit set and an attempt charged, as <c>process_outbox_failures</c> leaves it).
  /// </summary>
  private static async Task<Guid[]> _seedAsync(NpgsqlConnection conn, Guid stream, params string[] kinds) {
    var ids = kinds.Select(_ => Guid.CreateVersion7()).ToArray();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number,
         scheduled_for)
      SELECT m.id, 'test-topic', 'TestEvent', '{}', '{}',
             CASE WHEN m.kind = 'retry' THEN 1 | 32768 ELSE 1 END,
             CASE WHEN m.kind = 'retry' THEN 1 ELSE 0 END,
             NOW() - INTERVAL '1 hour' + (m.ord * INTERVAL '1 millisecond'), @stream, 0,
             CASE WHEN m.kind = 'due' THEN NULL ELSE NOW() + INTERVAL '1 hour' END
      FROM unnest(@ids, @kinds) WITH ORDINALITY AS m(id, kind, ord)
      ORDER BY m.ord
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    cmd.Parameters.AddWithValue(nameof(kinds), kinds);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    await cmd.ExecuteNonQueryAsync();
    return ids;
  }

  private static async Task _claimOrphanedAsync(NpgsqlConnection conn, Guid instance, int runLength) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM claim_orphaned_outbox(
        @inst, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 1, NOW() - INTERVAL '10 minutes', 100, @run, 10)
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("run", runLength);
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task _claimWorkAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 10, p_partition_count => 10000, p_lease_seconds => 300,
        p_max_outbox_rows => 100, p_outbox_run_length => 10)
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    _ = await cmd.ExecuteScalarAsync();
  }

  /// <summary>The rows this instance holds under a live lease, in the order the drain publishes them.</summary>
  private static async Task<List<Guid>> _heldAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT message_id FROM wh_outbox
      WHERE instance_id = @inst AND processed_at IS NULL AND lease_expiry > NOW()
      ORDER BY stream_id, emission_position
      """;
    cmd.Parameters.AddWithValue("inst", instance);
    var held = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      held.Add(reader.GetGuid(0));
    }
    return held;
  }

  private static async Task _completeAsync(NpgsqlConnection conn, IEnumerable<Guid> messageIds) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT complete_outbox_published(@ids)";
    cmd.Parameters.AddWithValue("ids", messageIds.ToArray());
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
