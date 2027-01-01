// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3194: claim cycles skip re-offering leased work whose drain, rewind, or dispatch is actively in flight on the
/// caller's instance. An array parameter per store (<c>p_in_flight_outbox_streams</c>,
/// <c>p_in_flight_inbox_streams</c>, <c>p_in_flight_perspective_streams</c>, each defaulting to <c>NULL</c>) excludes
/// only those active streams from the re-offer walk while leaving held streams not in flight re-offered and older
/// callers passing <c>NULL</c> unchanged.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1486_AClaimDoesNotReOfferStreamsInFlight.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ClaimInFlightReofferSqlTests : EFCoreTestBase {
  [Test]
  public async Task LeasedPerspectiveStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);

    var inFlightStream = Guid.CreateVersion7();
    var idleHeldStream = Guid.CreateVersion7();
    await _perspectiveEventAsync(conn, inFlightStream, instance);
    await _perspectiveEventAsync(conn, idleHeldStream, instance);

    var offered = await _claimAsync(
      conn, instance, inFlightPerspectiveStreams: [inFlightStream]);

    await Assert.That(offered.Where(x => x.Source == "perspective_stream").Select(x => x.StreamId))
      .Contains(idleHeldStream)
      .Because("held streams not in flight must still be re-offered");
    await Assert.That(offered.Where(x => x.Source == "perspective_stream").Select(x => x.StreamId))
      .DoesNotContain(inFlightStream)
      .Because("a stream actively draining or rewinding on this instance must not be re-offered every cycle");
  }

  [Test]
  public async Task LeasedInboxStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);

    var inFlightStream = Guid.CreateVersion7();
    var idleHeldStream = Guid.CreateVersion7();
    await _inboxEventAsync(conn, inFlightStream, instance);
    await _inboxEventAsync(conn, idleHeldStream, instance);

    var offered = await _claimAsync(
      conn, instance, inFlightInboxStreams: [inFlightStream]);

    await Assert.That(offered.Where(x => x.Source == "inbox").Select(x => x.StreamId))
      .Contains(idleHeldStream)
      .Because("held inbox streams not in flight must still be re-offered");
    await Assert.That(offered.Where(x => x.Source == "inbox").Select(x => x.StreamId))
      .DoesNotContain(inFlightStream)
      .Because("an inbox stream already draining or dispatched in flight must not be re-offered");
  }

  [Test]
  public async Task LeasedOutboxStreamInFlight_IsSkippedOnReoffer_WhileIdleHeldStreamIsReturnedAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);

    var inFlightStream = Guid.CreateVersion7();
    var idleHeldStream = Guid.CreateVersion7();
    await _outboxMessageAsync(conn, inFlightStream, instance);
    await _outboxMessageAsync(conn, idleHeldStream, instance);

    var offered = await _claimAsync(
      conn, instance, inFlightOutboxStreams: [inFlightStream]);

    await Assert.That(offered.Where(x => x.Source == "outbox").Select(x => x.StreamId))
      .Contains(idleHeldStream)
      .Because("held outbox streams not in flight must still be re-offered");
    await Assert.That(offered.Where(x => x.Source == "outbox").Select(x => x.StreamId))
      .DoesNotContain(inFlightStream)
      .Because("an outbox stream already draining on this instance must not be re-offered");
  }

  [Test]
  public async Task OmittedInFlightArrays_StillReofferAllHeldStreamsAsync() {
    await using var conn = await _openAsync();
    var instance = Guid.CreateVersion7();
    await _registerAsync(conn, instance);

    var perspectiveStream = Guid.CreateVersion7();
    var inboxStream = Guid.CreateVersion7();
    var outboxStream = Guid.CreateVersion7();
    await _perspectiveEventAsync(conn, perspectiveStream, instance);
    await _inboxEventAsync(conn, inboxStream, instance);
    await _outboxMessageAsync(conn, outboxStream, instance);

    var offered = await _claimAsync(conn, instance);

    await Assert.That(offered).Contains(("perspective_stream", perspectiveStream));
    await Assert.That(offered).Contains(("inbox", inboxStream));
    await Assert.That(offered).Contains(("outbox", outboxStream));
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static Task _registerAsync(NpgsqlConnection conn, Guid instance) =>
    _execAsync(conn, $$$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{{instance}}}', 'InFlightSvc', 'host', 1, NOW(), NOW(), '{}'::jsonb)
      """);

  private static Task _perspectiveEventAsync(NpgsqlConnection conn, Guid stream, Guid holder) =>
    _execAsync(conn, $$$"""
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
      VALUES
        ('{{{Guid.CreateVersion7()}}}', '{{{stream}}}', 'TestPerspective', '{{{Guid.CreateVersion7()}}}', '{{{holder}}}', NOW() + INTERVAL '5 minutes', 1, 1, 1, NOW() - INTERVAL '1 minute')
      """);

  private static Task _inboxEventAsync(NpgsqlConnection conn, Guid stream, Guid holder) {
    var msgId = Guid.CreateVersion7();
    return _execAsync(conn, $$$"""
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        VALUES ('{{{msgId}}}', 'TestHandler', 'Test.Domain.ThingHappened, Test', '{"p": {}}', '{}', NOW() - INTERVAL '2 minutes',
                '{{{stream}}}', TRUE, 150)
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
        instance_id, lease_expiry, failure_reason)
      SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 1, 1, 3, '{{{holder}}}', NOW() + INTERVAL '5 minutes', 99
      FROM m
      """);
  }

  private static Task _outboxMessageAsync(NpgsqlConnection conn, Guid stream, Guid holder) =>
    _execAsync(conn, $$$"""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number, instance_id, lease_expiry)
      VALUES
        ('{{{Guid.CreateVersion7()}}}', 'topic', 'TestEvent', 'TestEnvelope', '{}', '{}', 1, 1, NOW() - INTERVAL '1 minute', '{{{stream}}}', 1, '{{{holder}}}', NOW() + INTERVAL '5 minutes')
      """);

  private static async Task<List<(string Source, Guid StreamId)>> _claimAsync(
      NpgsqlConnection conn,
      Guid instance,
      Guid[]? inFlightOutboxStreams = null,
      Guid[]? inFlightInboxStreams = null,
      Guid[]? inFlightPerspectiveStreams = null) {
    var results = new List<(string, Guid)>();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT source, work_stream_id FROM claim_work(
        p_instance_id => @instance,
        p_service_name => 'InFlightSvc',
        p_host_name => 'host',
        p_process_id => 1,
        p_max_streams => 100,
        p_partition_count => 10000,
        p_lease_seconds => 300,
        p_max_rows => 100,
        p_drain_stores => TRUE,
        p_in_flight_outbox_streams => @in_flight_outbox,
        p_in_flight_inbox_streams => @in_flight_inbox,
        p_in_flight_perspective_streams => @in_flight_perspective)
      """;
    cmd.Parameters.AddWithValue(nameof(instance), instance);
    cmd.Parameters.AddWithValue("in_flight_outbox", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, (object?)inFlightOutboxStreams ?? DBNull.Value);
    cmd.Parameters.AddWithValue("in_flight_inbox", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, (object?)inFlightInboxStreams ?? DBNull.Value);
    cmd.Parameters.AddWithValue("in_flight_perspective", NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, (object?)inFlightPerspectiveStreams ?? DBNull.Value);
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      if (!reader.IsDBNull(1)) {
        results.Add((reader.GetString(0), reader.GetGuid(1)));
      }
    }
    return results;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync();
  }
}
