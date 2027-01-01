// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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
/// The drain's fetch and continuation return the version each event's origin appended it at (#2800), stamped or not, so
/// an event published before its commit-order stamp (the default bounded hold running out first, or
/// SequenceIntegrity.None) still goes out with a position. An event written here returns its own stream version; a
/// received event forwarded from here returns its origin's version, never this store's.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
[Category("Shard2")]
public class OutboxOriginVersionSqlTests : EFCoreTestBase {
  private const string FAR_PAST = "NOW() - INTERVAL '1 hour'";

  [Test]
  public async Task Fetch_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    var stamped = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    await _stampAsync(conn);
    // Published before its stamp: the default bounded hold has run out, and nothing has stamped it.
    var unstamped = await _eventAsync(conn, instance, stream, "OrderShipped", FAR_PAST);

    var rows = await _coordinator(dbContext).FetchOutboxBatchAsync([stream], instance, 100, null);

    var unstampedRow = rows.Single(r => r.MessageId == unstamped);
    await Assert.That(unstampedRow.CommitSequence).IsNull().Because("precondition: it goes out before its stamp");
    await Assert.That(unstampedRow.OriginStreamVersion).IsEqualTo(await _versionAsync(conn, unstamped))
      .Because("the version is assigned when the event is appended, so it goes out whether or not the stamp has landed");
    await Assert.That(rows.Single(r => r.MessageId == stamped).OriginStreamVersion).IsEqualTo(await _versionAsync(conn, stamped));
  }

  [Test]
  public async Task Fetch_AReceivedEventForwardedFromHere_ReturnsItsOriginsVersion_NotThisStoresAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    var forwarded = await _eventAsync(conn, instance, stream, "OrderImported", hold: null, origin: (Guid)TrackedGuid.New(), originVersion: 41);
    var olderOrigin = await _eventAsync(conn, instance, stream, "OrderImported", hold: null, origin: (Guid)TrackedGuid.New());

    var rows = await _coordinator(dbContext).FetchOutboxBatchAsync([stream], instance, 100, null);

    await Assert.That(rows.Single(r => r.MessageId == forwarded).OriginStreamVersion).IsEqualTo(41L)
      .Because("a forwarded event's position belongs to its origin, which this store's versions do not number");
    await Assert.That(rows.Single(r => r.MessageId == olderOrigin).OriginStreamVersion).IsNull()
      .Because("an origin that sent no version has none to forward");
  }

  [Test]
  public async Task Continue_AnEventWrittenHere_ReturnsItsStreamVersion_StampedOrNotAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var instance = await _instanceAsync(conn);
    var stream = (Guid)TrackedGuid.New();
    await _ownStreamAsync(conn, stream, instance);
    var first = await _eventAsync(conn, instance, stream, "OrderCreated", hold: null);
    var second = await _eventAsync(conn, instance, stream, "OrderShipped", FAR_PAST);

    var rows = await _coordinator(dbContext).ContinueOutboxStreamsAsync(
      [new OutboxStreamCursor(stream, Guid.Empty)], instance, runLength: 10, maxBytes: null);

    await Assert.That(rows.Single(r => r.MessageId == first).OriginStreamVersion).IsEqualTo(await _versionAsync(conn, first));
    await Assert.That(rows.Single(r => r.MessageId == second).OriginStreamVersion).IsEqualTo(await _versionAsync(conn, second))
      .Because("the drain continues a stream through this function, so it must carry what the fetch carries");
  }

  // ============================================================================
  // helpers
  // ============================================================================

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext dbContext) =>
    new(dbContext, JsonContextRegistry.CreateCombinedOptions());

  private static async Task<Guid> _eventAsync(
      NpgsqlConnection conn, Guid instance, Guid stream, string type, string? hold, Guid? origin = null, long? originVersion = null) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $$"""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
         created_at, stream_id, partition_number, instance_id, lease_expiry, is_event, sequence_hold_until)
      VALUES (@id, 'orders', @type, 'TestEnvelope', '{"payload":1}', '{"hop":1}', 1, 1,
              NOW(), @stream, 0, @inst, NOW() + INTERVAL '5 minutes', true, {{hold ?? "NULL"}});
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, origin_service_id,
         origin_commit_sequence, origin_stream_version)
      VALUES
        (@id, @stream, @stream, 'TestAggregate',
         (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
         @type, NULL, NOW(), @origin, CASE WHEN @origin IS NULL THEN NULL ELSE 5 END, @originVersion);
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue(nameof(type), type);
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
    cmd.Parameters.Add(new NpgsqlParameter(nameof(originVersion), NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)originVersion ?? DBNull.Value });
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task<long> _versionAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _stampAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stamp_pending_commit_sequences(100)";
    _ = await cmd.ExecuteScalarAsync();
  }

  private static async Task<Guid> _instanceAsync(NpgsqlConnection conn) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'test-svc', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
      """;
    cmd.Parameters.AddWithValue(nameof(id), id);
    await cmd.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _ownStreamAsync(NpgsqlConnection conn, Guid stream, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      VALUES (@stream, 0, @inst, NOW() + INTERVAL '5 minutes', NOW())
      """;
    cmd.Parameters.AddWithValue(nameof(stream), stream);
    cmd.Parameters.AddWithValue("inst", instance);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }
}
