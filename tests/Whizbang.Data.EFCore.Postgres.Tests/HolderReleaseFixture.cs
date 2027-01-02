// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Shared SQL for the tests of the release paths (#2958, round 6 C6): a holder's leases on each of the three work queues
/// and the stream ledger, the instances and the partition map they run under, and what each row looks like afterwards.
/// </summary>
/// <remarks>
/// Instances <c>A</c>, <c>B</c> and <c>C</c> sort in that order and report support for ownership by map; <c>A</c> holds
/// the assigner role. In map mode the map [A] gives A everything, and [A, B] then hands the odd partitions to B.
/// Leases are judged on the database's clock, never the host's.
/// </remarks>
internal static class HolderReleaseFixture {
  public const string PERSPECTIVE = "HolderRelease.Perspective";
  public const string SUPPORTS_MAP = """{"partition_ownership_level":1}""";

  /// <summary>An odd partition: A's under the map [A], handed over to B under [A, B].</summary>
  public const int MOVED = 1;

  /// <summary>An even partition: A's under either map.</summary>
  public const int KEPT = 2;

  /// <summary>740's stamp for an attempt that ended without a reported outcome (MessageFailureReason.LeaseExpired).</summary>
  public const int LEASE_EXPIRED = 6;

  /// <summary>The failure reason a row that has not failed records (MessageFailureReason.Unknown).</summary>
  public const int UNKNOWN = 99;

  public static readonly Guid A = new("00000000-0000-0000-0000-00000000000a");
  public static readonly Guid B = new("00000000-0000-0000-0000-00000000000b");
  public static readonly Guid C = new("00000000-0000-0000-0000-00000000000c");

  /// <summary>One row on each queue and its stream's ledger row, all held by the same instance in one partition.</summary>
  public sealed record HeldRows(Guid Outbox, Guid Inbox, Guid Perspective, Guid Stream);

  /// <summary>What a work row looks like: its holder, lease, attempts and the inbox's diagnostic columns.</summary>
  public sealed record RowState(Guid? Holder, bool Leased, int Attempts, int? FailureReason, string? Error, short? Scheme);

  public static async Task<NpgsqlConnection> OpenAsync(string connectionString) {
    var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    return connection;
  }

  public static Task HeartbeatAsync(NpgsqlConnection conn, Guid instance) =>
    ExecAsync(conn, "SELECT record_heartbeat(@inst, 'test', 'test-host', 1, @metadata::jsonb, NULL, NULL, NULL, 'pooled')",
      ("inst", instance), ("metadata", SUPPORTS_MAP));

  /// <summary>Makes an instance not live by the one rule: its heartbeat an hour old.</summary>
  public static Task KillAsync(NpgsqlConnection conn, Guid instance) =>
    ExecAsync(conn, "UPDATE wh_service_instances SET last_heartbeat_at = NOW() - INTERVAL '1 hour' WHERE instance_id = @i",
      ("i", instance));

  /// <summary>A and B live, the map [A] published and the switch turned on. Returns the assigner's role epoch.</summary>
  public static async Task<long> MapModeAsync(NpgsqlConnection conn) {
    await HeartbeatAsync(conn, A);
    await HeartbeatAsync(conn, B);
    var epoch = await VoteAsync(conn);
    await PublishAsync(conn, epoch, [A]);
    var answer = await ScalarAsync<string>(conn, "SELECT wh_open_partition_ownership_by_map(@role, @a, @epoch)",
      ("role", PartitionAssignerOptions.ROLE), ("a", A), ("epoch", epoch));
    if (answer != "opened") {
      throw new InvalidOperationException($"precondition: the switch did not turn on ({answer})");
    }
    return epoch;
  }

  /// <summary>Map mode with the odd partitions already flipped to B: A owns the even ones, B the odd ones.</summary>
  public static async Task<long> SplitMapModeAsync(NpgsqlConnection conn) {
    var role = await MapModeAsync(conn);
    await PublishAsync(conn, role, [A, B]);
    await HandOverAllAsync(conn, A);
    return role;
  }

  public static async Task<long> VoteAsync(NpgsqlConnection conn) =>
    Convert.ToInt64(await ScalarAsync<object>(conn,
      "SELECT epoch FROM wh_vote_role(@role, @a, INTERVAL '30 seconds', INTERVAL '5 seconds', NULL, ARRAY[1, 0], NULL) v WHERE v.outcome = 'granted'",
      ("role", PartitionAssignerOptions.ROLE), ("a", A)), System.Globalization.CultureInfo.InvariantCulture);

  public static async Task PublishAsync(NpgsqlConnection conn, long epoch, Guid[] members) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_publish_partition_assignment(@role, @a, @epoch, @members, INTERVAL '90 seconds')";
    cmd.Parameters.AddWithValue("role", PartitionAssignerOptions.ROLE);
    cmd.Parameters.AddWithValue("a", A);
    cmd.Parameters.AddWithValue(nameof(epoch), epoch);
    cmd.Parameters.Add(new NpgsqlParameter(nameof(members), NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = members });
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>The owner acknowledges every partition it is handing over, as its handover worker does once it has finished.</summary>
  public static Task HandOverAllAsync(NpgsqlConnection conn, Guid owner) =>
    ExecAsync(conn, """
      SELECT count(*) FROM wh_acknowledge_handover(@owner,
        (SELECT array_agg(h.partition_number) FROM wh_partitions_handing_over(@owner) h),
        (SELECT array_agg(h.epoch) FROM wh_partitions_handing_over(@owner) h))
      """, ("owner", owner));

  public static Task<long> EpochAsync(NpgsqlConnection conn, int partition) =>
    ScalarAsync<long>(conn, "SELECT epoch FROM wh_partition_ownership WHERE partition_number = @p", ("p", partition));

  public static Task<int> ExpireHandoversAsync(NpgsqlConnection conn, long role) =>
    ScalarAsync<int>(conn, "SELECT wh_complete_expired_handovers(@role, @a, @epoch)",
      ("role", PartitionAssignerOptions.ROLE), ("a", A), ("epoch", role));

  public static Task MakeHandoverDueAsync(NpgsqlConnection conn, int partition) =>
    ExecAsync(conn, "UPDATE wh_partition_ownership SET handover_deadline = NOW() - INTERVAL '1 second' WHERE partition_number = @p",
      ("p", partition));

  /// <summary>
  /// One pending row on each queue and the stream's ledger row, held by <paramref name="holder"/> in
  /// <paramref name="partition"/>, each with <paramref name="attempts"/> spent. <paramref name="leaseAge"/> is how long ago
  /// the leases ran out (negative: they still have that long to run). The inbox row is a command (no event-store copy) and
  /// records <paramref name="scheme"/> as the scheme its first claim ran under.
  /// </summary>
  public static async Task<HeldRows> HoldAsync(
      NpgsqlConnection conn, Guid holder, int partition, int attempts = 1, TimeSpan? leaseAge = null, short? scheme = 1) {
    var stream = (Guid)TrackedGuid.New();
    var outbox = (Guid)TrackedGuid.New();
    var inbox = (Guid)TrackedGuid.New();
    var perspective = (Guid)TrackedGuid.New();
    var age = leaseAge ?? TimeSpan.FromMinutes(-5);
    await ExecAsync(conn, """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id,
         partition_number, instance_id, lease_expiry)
      VALUES (@outbox, 'test-topic', 'TestEvent', '{}', '{}', 0, @attempts, NOW() - INTERVAL '1 minute', @stream, @p,
              @holder, NOW() - @age);

      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
      VALUES (@inbox, 'TestHandler', 'TestCommand', '{}', '{}', NOW() - INTERVAL '1 minute', @stream);
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id,
         lease_expiry, error, failure_reason, derivation_scheme)
      VALUES (@inbox, @stream, NOW() - INTERVAL '1 minute', 150, FALSE, 1, @attempts, @p, @holder, NOW() - @age,
              NULL, 99, @scheme);

      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at,
         instance_id, lease_expiry)
      VALUES (@perspective, @stream, @name, @event, @p, 0, @attempts, NOW() - INTERVAL '1 minute', @holder, NOW() - @age);

      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, lease_expiry, last_activity_at)
      VALUES (@stream, @p, @holder, NOW() - @age, NOW());
      """,
      ("outbox", outbox), ("inbox", inbox), ("perspective", perspective), ("event", (Guid)TrackedGuid.New()),
      ("stream", stream), ("p", partition), ("holder", holder), ("attempts", attempts), ("age", age),
      ("scheme", scheme is { } s ? s : DBNull.Value), ("name", PERSPECTIVE));
    return new HeldRows(outbox, inbox, perspective, stream);
  }

  /// <summary>Marks every row of <paramref name="rows"/> processed, as a completion in debug mode leaves it.</summary>
  public static Task ProcessAsync(NpgsqlConnection conn, HeldRows rows) =>
    ExecAsync(conn, """
      UPDATE wh_outbox SET processed_at = NOW(), published_at = NOW() WHERE message_id = @o;
      UPDATE wh_inbox_state SET processed_at = NOW() WHERE message_id = @i;
      UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_work_id = @w;
      """, ("o", rows.Outbox), ("i", rows.Inbox), ("w", rows.Perspective));

  public static Task<RowState> OutboxAsync(NpgsqlConnection conn, Guid id) =>
    _stateAsync(conn, "SELECT instance_id, lease_expiry IS NOT NULL, attempts, NULL::int, NULL::text, NULL::smallint FROM wh_outbox WHERE message_id = @id", id);

  public static Task<RowState> InboxAsync(NpgsqlConnection conn, Guid id) =>
    _stateAsync(conn, "SELECT instance_id, lease_expiry IS NOT NULL, attempts, failure_reason, error, derivation_scheme FROM wh_inbox_state WHERE message_id = @id", id);

  public static Task<RowState> PerspectiveAsync(NpgsqlConnection conn, Guid id) =>
    _stateAsync(conn, "SELECT instance_id, lease_expiry IS NOT NULL, attempts, NULL::int, NULL::text, NULL::smallint FROM wh_perspective_events WHERE event_work_id = @id", id);

  /// <summary>The stream's ledger owner, or null.</summary>
  public static async Task<Guid?> LedgerOwnerAsync(NpgsqlConnection conn, Guid stream) =>
    await ScalarAsync<object>(conn, "SELECT assigned_instance_id FROM wh_active_streams WHERE stream_id = @s", ("s", stream)) is Guid owner
      ? owner : null;

  /// <summary>The doorbells queued for <paramref name="instance"/> (rung after commit by the driver), as (payload) rows.</summary>
  public static async Task<List<string>> QueuedDoorbellsAsync(NpgsqlConnection conn, Guid instance) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT payload FROM wh_doorbell_queue WHERE channel = 'wh_work_i_' || @i::text ORDER BY id";
    cmd.Parameters.AddWithValue("i", instance);
    var payloads = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      payloads.Add(reader.GetString(0));
    }
    return payloads;
  }

  public static Task ClearDoorbellsAsync(NpgsqlConnection conn) => ExecAsync(conn, "DELETE FROM wh_doorbell_queue");

  /// <summary>One claim poll by <paramref name="instance"/>, with the claim worker's arguments.</summary>
  public static Task ClaimAsync(NpgsqlConnection conn, Guid instance) =>
    ExecAsync(conn, """
      SELECT count(*) FROM claim_work(
        p_instance_id => @inst, p_service_name => 'test', p_host_name => 'test-host', p_process_id => 1,
        p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
      """, ("inst", instance));

  /// <summary>740's text for an attempt that ended without a reported outcome, as the claim's lapsed-lease branch writes it.</summary>
  public static Task<string> ExpectedLeaseExpiredTextAsync(NpgsqlConnection conn, int attempts, Guid holder, Guid inbox) =>
    ScalarAsync<string>(conn, """
      SELECT 'Attempt ' || @attempts || ' ended without a reported outcome: lease held by instance '
             || @holder::text || ' expired at ' || (SELECT lease_expiry FROM wh_inbox_state WHERE message_id = @id)::text
             || ' (process terminated mid-dispatch, or the handler outran its lease). '
             || 'No dispatch failure was recorded for that attempt.'
      """, ("attempts", attempts), ("holder", holder), ("id", inbox));

  /// <summary>A stream whose partition under 10,000 partitions is odd (B's under [A, B]) or even (A's).</summary>
  public static async Task<Guid> StreamOnAsync(NpgsqlConnection conn, bool odd) {
    while (true) {
      var stream = (Guid)TrackedGuid.New();
      var partition = await ScalarAsync<int>(conn, "SELECT compute_partition(@s, 10000)", ("s", stream));
      if (partition % 2 == (odd ? 1 : 0)) {
        return stream;
      }
    }
  }

  /// <summary>Stores one inbox command on <paramref name="stream"/> through the store, returning its id.</summary>
  public static async Task<Guid> StoreAsync(NpgsqlConnection conn, Guid stream, NpgsqlTransaction? transaction = null, int partitionCount = 10000) {
    var id = (Guid)TrackedGuid.New();
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = transaction;
    cmd.CommandText = "SELECT count(*) FROM store_inbox_messages(@p::jsonb, @inst, NULL, NOW(), @count)";
    cmd.Parameters.AddWithValue("p", $$"""
      [{"MessageId":"{{id}}","HandlerName":"TestHandler","MessageType":"TestMessage",
        "Envelope":{},"Metadata":{},"Scope":null,"StreamId":"{{stream}}","IsEvent":false}]
      """);
    cmd.Parameters.AddWithValue("inst", A);
    cmd.Parameters.AddWithValue("count", partitionCount);
    _ = await cmd.ExecuteScalarAsync();
    return id;
  }

  public static async Task<Guid?> IntakeOwnerAsync(NpgsqlConnection conn, Guid message) =>
    await ScalarAsync<object>(conn, "SELECT intake_owner FROM wh_inbox_state WHERE message_id = @m", ("m", message)) is Guid owner
      ? owner : null;

  public static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  public static Task ExecAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) =>
    _execAsync(conn, sql, commandTimeout: null, parameters);

  /// <summary>Arranges a large store: bounded as setup is, because how long storing it takes is not what a test asserts on.</summary>
  public static Task SeedStoreAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) =>
    _execAsync(conn, sql, PerTestDatabaseFactory.SETUP_STATEMENT_GUARD_SECONDS, parameters);

  private static async Task _execAsync(NpgsqlConnection conn, string sql, int? commandTimeout, (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = commandTimeout ?? cmd.CommandTimeout;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<RowState> _stateAsync(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException($"no row {id}");
    }
    return new RowState(
      await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0),
      reader.GetBoolean(1),
      reader.GetInt32(2),
      await reader.IsDBNullAsync(3) ? null : reader.GetInt32(3),
      await reader.IsDBNullAsync(4) ? null : reader.GetString(4),
      await reader.IsDBNullAsync(5) ? null : reader.GetInt16(5));
  }
}
