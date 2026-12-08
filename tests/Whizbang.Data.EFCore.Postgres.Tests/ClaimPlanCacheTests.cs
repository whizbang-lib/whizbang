// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The claim poll's probes keep their plans between polls (#2919), and every other statement of the poll is still planned
/// per call (157): every instance polls several times a second, and planning the probes again on every call was most of
/// a poll that found nothing to take.
/// </summary>
/// <remarks>
/// Measured before the change, over 20,000 rows per queue held by a live peer: 4.2 ms per poll, about 3 ms of it
/// planning. Custom plans were forced (157) because a plan kept from a poll of empty tables scanned them once they
/// filled; since 207 the poll refreshes stale queue statistics itself, which replaces every kept plan of the table. Left
/// to the plan cache, the acquisitions and the re-offer walks ran half again slower on their kept plans, and the
/// expired-lease guards kept a plan that scanned every held row; so only the probes keep their plans, in helpers of
/// their own, and the lease guard they keep compares the earliest lease with the poll's time.
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop#planning</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1016_TheClaimPollKeepsThePlansOfItsProbes.sql</code-under-test>
[Category("Shard2")]
[Category("Integration")]
[NotInParallel("claim-plan-cache")] // reads the server's pg_stat_statements counts, which other cases' claim polls would add to
public class ClaimPlanCacheTests : EFCoreTestBase {
  private const int ROWS = 20_000;
  private const int WARM_POLLS = 8;
  private const int POLLS = 20;
  /// <summary>Tuples a poll that finds nothing to take may read from one queue table: a few, never the backlog.</summary>
  private const long READ_BUDGET_PER_TABLE = 100;


  private static readonly string[] _probes = [
    "_wh_claim_has_work", "_wh_claim_idle_oldest", "_wh_claim_rank", "_wh_claim_acquisition_open",
    // 1120 (#2958): the short-circuit and the guards ask this instead of _wh_claim_has_work and _wh_claim_acquisition_open.
    // (_wh_claim_holds_work, the held-work probe, is planned per call: a plan kept for a holder id reads a peer's holdings.)
    "_wh_claimable_candidates",
  ];
  private static readonly string[] _queueTables = ["wh_outbox", "wh_inbox_state", "wh_perspective_events"];

  // Each probe's statement a steady poll runs, by its text in its helper. 1120 (#2958): a poll with nothing to take ends at
  // the short-circuit, which asks whether the caller holds work (planned per call), then for one candidate row of each
  // queue, then the idle band's age; the rank and the acquisition guards run past it, so a steady poll of this shape does
  // not run them.
  private static readonly (string Probe, string Fragment)[] _probeStatements = [
    ("idle band", "MIN(pe.created_at)"),
    ("outbox candidates", "o.instance_id IS NULL AND COALESCE(o.scheduled_for"),
    ("inbox candidates", "i.instance_id IS NULL AND i.priority <= 399"),
    ("perspective candidates", "pe.instance_id IS NULL AND COALESCE(pe.scheduled_for"),
  ];

  [Test]
  public async Task TheProbes_KeepTheirPlans_AndEverythingElsePlansPerCallAsync(CancellationToken cancellationToken) {
    await using var connection = await _openAsync(cancellationToken);

    foreach (var probe in _probes) {
      await Assert.That(await _settingsAsync(connection, probe, cancellationToken)).Contains("plan_cache_mode=auto")
        .Because($"{probe} keeps its plan between polls, whatever plan cache mode the calling session or claim_work asks for");
    }
    await Assert.That(await _settingsAsync(connection, "claim_work", cancellationToken)).Contains("plan_cache_mode=force_custom_plan")
      .Because("the acquisitions and the re-offer walks ran half again slower on kept plans; their best plan follows the tables");
  }

  [Test]
  [Arguments((short)0, "wh_outbox")]
  [Arguments((short)2, "wh_perspective_events")]
  public async Task TheAcquisitionGuard_OpensForAnUnownedRow_AndForALeaseThatRanOut_AndOnlyThenAsync(
      short queue, string table, CancellationToken cancellationToken) {
    await using var connection = await _openAsync(cancellationToken);
    var holder = Guid.CreateVersion7();

    var empty = await _openGuardAsync(connection, queue, cancellationToken);
    var row = await _insertQueueRowAsync(connection, table, holder, "NOW() + INTERVAL '5 minutes'", cancellationToken);
    var live = await _openGuardAsync(connection, queue, cancellationToken);
    await _execAsync(connection, $"UPDATE {table} SET lease_expiry = NULL WHERE {_key(table)} = '{row}'", cancellationToken);
    var heldWithoutALease = await _openGuardAsync(connection, queue, cancellationToken);
    await _execAsync(connection, $"UPDATE {table} SET lease_expiry = NOW() - INTERVAL '1 second' WHERE {_key(table)} = '{row}'", cancellationToken);
    var expired = await _openGuardAsync(connection, queue, cancellationToken);
    await _execAsync(connection, $"UPDATE {table} SET instance_id = NULL, lease_expiry = NULL WHERE {_key(table)} = '{row}'", cancellationToken);
    var unowned = await _openGuardAsync(connection, queue, cancellationToken);
    await _execAsync(connection, $"UPDATE {table} SET processed_at = NOW() WHERE {_key(table)} = '{row}'", cancellationToken);
    var processed = await _openGuardAsync(connection, queue, cancellationToken);

    await Assert.That(empty).IsFalse();
    await Assert.That(live).IsFalse().Because("a lease that has not run out leaves nothing to take");
    await Assert.That(heldWithoutALease).IsFalse().Because("a held row with no lease never matched lease_expiry < now");
    await Assert.That(expired).IsTrue().Because("a lease that ran out is an orphan the acquisition takes");
    await Assert.That(unowned).IsTrue().Because("an unowned pending row is work the acquisition takes");
    await Assert.That(processed).IsFalse().Because("a processed row is no work at all");
  }

  [Test]
  [Timeout(600000)]
  public async Task ASteadyPoll_PlansItsProbesOnce_AndReadsNoBacklogAsync(CancellationToken cancellationToken) {
    var poller = Guid.CreateVersion7();
    var holder = Guid.CreateVersion7();
    await using (var setup = await _openAsync(cancellationToken)) {
      await _execAsync(setup, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements", cancellationToken);
      await _heartbeatAsync(setup, poller, cancellationToken);
      await _heartbeatAsync(setup, holder, cancellationToken);
      await _fillHeldAsync(setup, holder, cancellationToken);
      // As the maintenance step builds them after the migrations, before the first poll.
      foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => _queueTables.Contains(i.Table))) {
        await ConcurrentIndexBuild.EnsureAsync(setup, "public", index, 300, cancellationToken: cancellationToken);
      }
      await _execAsync(setup, "VACUUM (ANALYZE) wh_outbox, wh_inbox, wh_inbox_state, wh_perspective_events", cancellationToken);
    }
    await using var session = await _openAsync(cancellationToken);
    await _execAsync(session, "SET pg_stat_statements.track = 'all'", cancellationToken);
    await _execAsync(session, "SET pg_stat_statements.track_planning = on", cancellationToken);
    for (var i = 0; i < WARM_POLLS; i++) {
      await _claimAsync(session, poller, cancellationToken);
    }
    await _execAsync(session, "SELECT pg_stat_statements_reset()", cancellationToken);
    var before = await _tuplesReadAsync(session, cancellationToken);

    for (var i = 0; i < POLLS; i++) {
      await _claimAsync(session, poller, cancellationToken);
    }
    var after = await _tuplesReadAsync(session, cancellationToken);
    foreach (var (probe, fragment) in _probeStatements) {
      var (calls, plans) = await _callsAndPlansAsync(session, fragment, cancellationToken);
      await Assert.That(calls).IsGreaterThanOrEqualTo((long)POLLS).Because($"precondition: the {probe} probe ran on every steady poll");
      await Assert.That(plans).IsLessThanOrEqualTo(1L)
        .Because($"the {probe} probe was planned {plans} times in {POLLS} steady polls; a probe that keeps its plan is planned once");
    }
    foreach (var (table, read) in after) {
      await Assert.That((read - before.GetValueOrDefault(table)) / POLLS).IsLessThan(READ_BUDGET_PER_TABLE)
        .Because($"a poll with nothing to take read {(read - before.GetValueOrDefault(table)) / POLLS} tuples of {table} on average, "
          + $"with {ROWS} rows held by a live peer: a kept plan that reads the backlog costs more than the planning it saves");
    }
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false, CommandTimeout = 300 }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<string[]> _settingsAsync(NpgsqlConnection connection, string function, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      SELECT coalesce(array_agg(c), '{}') FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace, unnest(coalesce(p.proconfig, '{}')) c
      WHERE n.nspname = 'public' AND p.proname = @name
      """, connection);
    cmd.Parameters.AddWithValue("name", function);
    return (string[])(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  private static async Task _heartbeatAsync(NpgsqlConnection connection, Guid instanceId, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'test', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
      """, connection);
    cmd.Parameters.AddWithValue("id", instanceId);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task _claimAsync(NpgsqlConnection connection, Guid instanceId, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      SELECT count(*) FROM claim_work(p_instance_id => @id, p_service_name => 'test', p_host_name => 'test-host',
        p_process_id => 1, p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
      """, connection);
    cmd.Parameters.AddWithValue("id", instanceId);
    _ = await cmd.ExecuteScalarAsync(cancellationToken);
  }

  // Wide rows leased by a live peer, so a poll finds nothing to take and pays only its overhead.
  private static async Task _fillHeldAsync(NpgsqlConnection connection, Guid holder, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, instance_id, lease_expiry)
      SELECT gen_random_uuid(), 'topic', 'TestEvent', jsonb_build_object('pad', repeat('x', 1500)), '{}',
             0, 0, NOW(), gen_random_uuid(), 0, @holder, NOW() + INTERVAL '5 minutes'
      FROM generate_series(1, @n);
      WITH m AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id)
        SELECT gen_random_uuid(), 'TestHandler', 'TestEvent', jsonb_build_object('pad', repeat('x', 1500)), '{}',
               NOW(), gen_random_uuid()
        FROM generate_series(1, @n)
        RETURNING message_id, stream_id, received_at, priority, is_event
      )
      INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts,
        partition_number, instance_id, lease_expiry)
      SELECT message_id, stream_id, received_at, priority, is_event, 0, 0, 0, @holder, NOW() + INTERVAL '5 minutes' FROM m;
      INSERT INTO wh_perspective_events (stream_id, perspective_name, event_id, status, attempts, created_at, instance_id, lease_expiry)
      SELECT gen_random_uuid(), 'TestPerspective', gen_random_uuid(), 0, 0, NOW(), @holder, NOW() + INTERVAL '5 minutes'
      FROM generate_series(1, @n * 10);
      """, connection);
    cmd.Parameters.AddWithValue(nameof(holder), holder);
    cmd.Parameters.AddWithValue("n", ROWS);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private async Task<Dictionary<string, long>> _tuplesReadAsync(NpgsqlConnection reporter, CancellationToken cancellationToken) {
    // The polling session's counters reach the shared statistics when it flushes, forced here; another session reads them.
    await _execAsync(reporter, "SELECT pg_stat_force_next_flush()", cancellationToken);
    await using var observer = await _openAsync(cancellationToken);
    var result = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var cmd = new NpgsqlCommand("""
      SELECT relname, coalesce(seq_tup_read, 0) + coalesce(idx_tup_fetch, 0) FROM pg_stat_user_tables
      WHERE relname IN ('wh_outbox', 'wh_inbox', 'wh_inbox_state', 'wh_perspective_events')
      """, observer);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      result[reader.GetString(0)] = reader.GetInt64(1);
    }
    return result;
  }

  // Calls and plans of the nested statements whose text holds the fragment (whitespace runs read as one space).
  private static async Task<(long Calls, long Plans)> _callsAndPlansAsync(NpgsqlConnection connection, string fragment,
      CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      SELECT coalesce(sum(calls), 0)::bigint, coalesce(sum(plans), 0)::bigint FROM pg_stat_statements
      WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
        AND NOT toplevel AND strpos(regexp_replace(query, '\s+', ' ', 'g'), @fragment) > 0
      """, connection);
    cmd.Parameters.AddWithValue(nameof(fragment), fragment);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    await reader.ReadAsync(cancellationToken);
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task<bool> _openGuardAsync(NpgsqlConnection connection, short queue, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("SELECT _wh_claim_acquisition_open(@queue, NOW())", connection);
    cmd.Parameters.AddWithValue(nameof(queue), queue);
    return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  private static string _key(string table) => table == "wh_outbox" ? "message_id" : "event_work_id";

  private static async Task<Guid> _insertQueueRowAsync(NpgsqlConnection connection, string table, Guid holder, string lease,
      CancellationToken cancellationToken) {
    var id = Guid.CreateVersion7();
    var sql = table == "wh_outbox"
      ? $$"""
        INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
          stream_id, partition_number, instance_id, lease_expiry)
        VALUES (@id, 'topic', 'TestEvent', '{}', '{}', 0, 0, NOW(), gen_random_uuid(), 0, @holder, {{lease}})
        """
      : $$"""
        INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at,
          instance_id, lease_expiry)
        VALUES (@id, gen_random_uuid(), 'TestPerspective', gen_random_uuid(), 0, 0, NOW(), @holder, {{lease}})
        """;
    await using var cmd = new NpgsqlCommand(sql, connection);
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue(nameof(holder), holder);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
    return id;
  }
}
