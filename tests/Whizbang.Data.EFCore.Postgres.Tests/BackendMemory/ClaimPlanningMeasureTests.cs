// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Npgsql;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// What a claim poll spends planning against executing (#2919), statement by statement, read from
/// <c>pg_stat_statements</c> with nested statements and planning tracked; and what a session that first polled empty
/// tables pays once they fill, the case custom plans were forced for (157). A measurement, not a gate.
/// </summary>
/// <remarks>
/// <c>WHIZBANG_MEMORY_EXPERIMENT</c> names a SQL file applied before measuring, so a change to the claim is priced on the
/// same machine as the definition it replaces, in the same run: the test runs once without it and once with it, each on a
/// database of its own. The reports are <c>claim-planning-before.txt</c> and <c>claim-planning-after.txt</c> beside the
/// test assembly.
/// </remarks>
[Category("Benchmark")]
[NotInParallel("backend-memory-measurement")] // a measurement: other cases' load on the server would skew it
public class ClaimPlanningMeasureTests : EFCoreTestBase {
  private const int ROWS = 20_000;
  private const int POLLS = 200;
  private readonly StringBuilder _report = new();

  [Test]
  [Explicit]
  [Timeout(60 * 60 * 1000)]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Measure_ClaimPlanningAsync(bool withExperiment, CancellationToken cancellationToken) {
    var experiment = withExperiment ? Environment.GetEnvironmentVariable("WHIZBANG_MEMORY_EXPERIMENT") : null;
    if (withExperiment && string.IsNullOrEmpty(experiment)) {
      return;
    }
    await using (var setup = await _openAsync(cancellationToken)) {
      await _execAsync(setup, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements", cancellationToken);
      // The fill scenario must not be rescued by an autovacuum's analyze in the middle of it.
      await _execAsync(setup, """
        ALTER TABLE wh_outbox SET (autovacuum_enabled = false);
        ALTER TABLE wh_inbox SET (autovacuum_enabled = false);
        ALTER TABLE wh_inbox_state SET (autovacuum_enabled = false);
        ALTER TABLE wh_perspective_events SET (autovacuum_enabled = false);
        """, cancellationToken);
      if (!string.IsNullOrEmpty(experiment)) {
        await _execAsync(setup, await File.ReadAllTextAsync(experiment, cancellationToken), cancellationToken);
        _line($"== experiment applied: {Path.GetFileName(experiment)}");
      }
    }
    var poller = Guid.CreateVersion7();
    var holder = Guid.CreateVersion7();

    // 1. A session that polls empty tables, then polls again after they fill (no analyze between).
    await using (var session = await _openAsync(cancellationToken)) {
      await _heartbeatAsync(session, poller, cancellationToken);
      await _heartbeatAsync(session, holder, cancellationToken);
      for (var i = 0; i < 8; i++) {
        await _claimAsync(session, poller, cancellationToken);
      }
      await using (var fill = await _openAsync(cancellationToken)) {
        await _fillAsync(fill, holder, cancellationToken);
      }
      var before = await _tuplesReadAsync(session, cancellationToken);
      var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
      await _claimAsync(session, poller, cancellationToken);
      clock.Stop();
      var after = await _tuplesReadAsync(session, cancellationToken);
      _line(string.Create(CultureInfo.InvariantCulture,
        $"== polled empty, then filled ({ROWS} rows per queue, held by a live peer, not analyzed): one poll {clock.Elapsed.TotalMilliseconds:F1} ms, " +
        $"tuples read {string.Join(", ", after.Select(kv => $"{kv.Key}={kv.Value - before.GetValueOrDefault(kv.Key)}"))}"));
    }

    // 2. Steady state on the filled, analyzed tables: per-poll latency, and planning against execution per statement.
    await using (var analyze = await _openAsync(cancellationToken)) {
      // As the maintenance step builds them after the migrations, before the first poll.
      foreach (var index in Whizbang.Data.Postgres.ConcurrentIndexBuild.FrameworkIndexes
                 .Where(i => i.Table is "wh_outbox" or "wh_inbox_state" or "wh_perspective_events")) {
        await Whizbang.Data.Postgres.ConcurrentIndexBuild.EnsureAsync(analyze, "public", index, 600, cancellationToken: cancellationToken);
      }
      await _execAsync(analyze, "VACUUM (ANALYZE) wh_outbox, wh_inbox, wh_inbox_state, wh_perspective_events, wh_event_store", cancellationToken);
    }
    await using (var session = await _openAsync(cancellationToken)) {
      await _execAsync(session, "SET pg_stat_statements.track = 'all'; SET pg_stat_statements.track_planning = on", cancellationToken);
      for (var i = 0; i < 10; i++) {
        await _claimAsync(session, poller, cancellationToken);
      }
      await _execAsync(session, "SELECT pg_stat_statements_reset()", cancellationToken);
      var samples = new List<double>();
      for (var i = 0; i < POLLS; i++) {
        var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
        await _claimAsync(session, poller, cancellationToken);
        samples.Add(clock.Elapsed.TotalMilliseconds);
      }
      samples.Sort();
      _line(string.Create(CultureInfo.InvariantCulture,
        $"== steady poll over {ROWS} held rows per queue ({POLLS} polls): p50={samples[POLLS / 2]:F2} ms p95={samples[POLLS * 95 / 100]:F2} ms mean={samples.Average():F2} ms"));
      await _statementsAsync(session, cancellationToken);
    }

    // 2b. Candidate statement shapes, each planned generic and custom on the filled, analyzed tables: the plan chosen,
    // and what executing it reads. $1 is the poll's time, $2 an instance holding nothing.
    var shapes = Environment.GetEnvironmentVariable("WHIZBANG_PLAN_SHAPES");
    if (!string.IsNullOrEmpty(shapes)) {
      await using var session = await _openAsync(cancellationToken);
      foreach (var line in (await File.ReadAllLinesAsync(shapes, cancellationToken)).Where(l => l.Contains('|', StringComparison.Ordinal))) {
        var parts = line.Split('|', 2);
        var parameters = parts[1].Contains("$2", StringComparison.Ordinal) ? "(timestamptz, uuid)" : "(timestamptz)";
        var arguments = parts[1].Contains("$2", StringComparison.Ordinal) ? $"(now(), '{poller}')" : "(now())";
        await _execAsync(session, $"PREPARE shape{parameters} AS {parts[1]}", cancellationToken);
        foreach (var mode in new[] { "force_generic_plan", "force_custom_plan" }) {
          await _execAsync(session, $"SET plan_cache_mode = {mode}", cancellationToken);
          await using var explain = new NpgsqlCommand(
            $"EXPLAIN (ANALYZE, BUFFERS, COSTS OFF, TIMING OFF, SUMMARY ON) EXECUTE shape{arguments}", session);
          var plan = new List<string>();
          await using (var reader = await explain.ExecuteReaderAsync(cancellationToken)) {
            while (await reader.ReadAsync(cancellationToken)) {
              plan.Add(reader.GetString(0).Trim());
            }
          }
          _line($"  [{mode,-18}] {parts[0]}");
          foreach (var p in plan.Where(p => !p.StartsWith("Planning:", StringComparison.Ordinal))) {
            _line($"      {p}");
          }
        }
        await _execAsync(session, "RESET plan_cache_mode; DEALLOCATE shape", cancellationToken);
      }
    }

    // 3. An acquiring poll over an unowned backlog, each poll rolled back so the backlog stays the same size.
    await using (var unowned = await _openAsync(cancellationToken)) {
      await _execAsync(unowned, """
        UPDATE wh_outbox SET instance_id = NULL, lease_expiry = NULL;
        UPDATE wh_inbox_state SET instance_id = NULL, lease_expiry = NULL;
        UPDATE wh_perspective_events SET instance_id = NULL, lease_expiry = NULL;
        """, cancellationToken);
      await _execAsync(unowned, "VACUUM (ANALYZE) wh_outbox, wh_inbox, wh_inbox_state, wh_perspective_events", cancellationToken);
    }
    await using (var session = await _openAsync(cancellationToken)) {
      await _execAsync(session, "SET pg_stat_statements.track = 'all'; SET pg_stat_statements.track_planning = on", cancellationToken);
      for (var i = 0; i < 5; i++) {
        await _rolledBackClaimAsync(session, poller, cancellationToken);
      }
      await _execAsync(session, "SELECT pg_stat_statements_reset()", cancellationToken);
      var samples = new List<double>();
      for (var i = 0; i < POLLS / 2; i++) {
        var clock = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it
        await _rolledBackClaimAsync(session, poller, cancellationToken);
        samples.Add(clock.Elapsed.TotalMilliseconds);
      }
      samples.Sort();
      _line(string.Create(CultureInfo.InvariantCulture,
        $"== acquiring poll over an unowned backlog ({samples.Count} polls, each rolled back): p50={samples[samples.Count / 2]:F2} ms p95={samples[samples.Count * 95 / 100]:F2} ms mean={samples.Average():F2} ms"));
      await _statementsAsync(session, cancellationToken);
    }

    var text = _report.ToString();
    Console.WriteLine(text);
    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"claim-planning-{(withExperiment ? "after" : "before")}.txt"), text, cancellationToken);
  }

  private async Task _statementsAsync(NpgsqlConnection session, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      SELECT calls, plans, total_plan_time, total_exec_time, left(regexp_replace(query, '\s+', ' ', 'g'), 110)
      FROM pg_stat_statements WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
      ORDER BY total_plan_time + total_exec_time DESC LIMIT 25
      """, session);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    _line("   calls  plans  plan_ms/call  exec_ms/call  statement");
    while (await reader.ReadAsync(cancellationToken)) {
      var calls = Math.Max(1, reader.GetInt64(0));
      _line(string.Create(CultureInfo.InvariantCulture,
        $"  {reader.GetInt64(0),6} {reader.GetInt64(1),6} {reader.GetDouble(2) / calls,12:F3} {reader.GetDouble(3) / calls,12:F3}  {reader.GetString(4)}"));
    }
  }

  private static async Task _rolledBackClaimAsync(NpgsqlConnection connection, Guid instanceId, CancellationToken cancellationToken) {
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    await _claimAsync(connection, instanceId, cancellationToken);
    await transaction.RollbackAsync(cancellationToken);
  }

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Pooling = false, CommandTimeout = 600 }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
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

  // Wide rows leased by a live peer, so a poll finds nothing to take and pays only its overhead (the shape
  // ClaimWorkPlanShapeTests uses).
  private static async Task _fillAsync(NpgsqlConnection connection, Guid holder, CancellationToken cancellationToken) {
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
    await using (var flush = new NpgsqlCommand("SELECT pg_stat_force_next_flush()", reporter)) {
      await flush.ExecuteNonQueryAsync(cancellationToken);
    }
    await using var connection = await _openAsync(cancellationToken);
    var result = new Dictionary<string, long>(StringComparer.Ordinal);
    await using var cmd = new NpgsqlCommand("""
      SELECT relname, coalesce(seq_tup_read, 0) + coalesce(idx_tup_fetch, 0) FROM pg_stat_user_tables
      WHERE relname IN ('wh_outbox', 'wh_inbox', 'wh_inbox_state', 'wh_perspective_events')
      """, connection);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      result[reader.GetString(0)] = reader.GetInt64(1);
    }
    return result;
  }

  private void _line(string text) => _report.AppendLine(text);
}
