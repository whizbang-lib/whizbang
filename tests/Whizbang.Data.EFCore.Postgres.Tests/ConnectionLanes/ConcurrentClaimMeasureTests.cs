// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// Concurrent claim throughput with maintenance running beside it (#2910), before and after the maintenance lane: eight
/// claimers poll <c>claim_work</c> on the pooled data source while a maintenance loop runs the maintenance pass either on
/// the same pool (before) or on a maintenance-lane slot, recycled after each pass (after). A third shape holds the pool to
/// three connections, as a transaction-mode pooler with a small pool_size would, so a claim that finds no connection
/// queues: the run counts its failures (none expected) and reports the wait as latency. A measurement, not a gate; the
/// report is <c>concurrent-claim-&lt;shape&gt;.txt</c> beside the test assembly.
/// </summary>
[Category("Benchmark")]
[NotInParallel("backend-memory-measurement")] // a measurement: other cases' load on the server would skew it
public class ConcurrentClaimMeasureTests : EFCoreTestBase {
  private const int CLAIMERS = 8;
  private const int CLAIMS_PER_CLAIMER = 1500;
  private const int ROWS = 5_000;

  [Test]
  [Explicit]
  [Timeout(60 * 60 * 1000)]
  [Arguments("pooled", 16)]
  [Arguments("lane", 16)]
  [Arguments("lane", 3)]
  public async Task Measure_ConcurrentClaimThroughputAsync(string maintenanceOn, int poolSize, CancellationToken cancellationToken) {
    var holder = Guid.CreateVersion7();
    await using (var setup = new NpgsqlConnection(ConnectionString)) {
      await setup.OpenAsync(cancellationToken);
      await _execAsync(setup, $"INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata) VALUES ('{holder}', 'test', 'test-host', 1, NOW(), NOW(), '{{}}'::jsonb)", cancellationToken);
      await _fillAsync(setup, holder, cancellationToken);
      await _execAsync(setup, "ANALYZE", cancellationToken);
    }
    var pooled = new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = poolSize, ApplicationName = "claim-bench" }.ConnectionString;
    await using var pool = _dataSource(pooled);

    using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var passes = 0;
    var maintenance = Task.Run(async () => {
      await using var slot = new RecyclingLaneConnection(ConnectionString, "maintenance-2",
        new LaneConnectionRecyclePolicy(LaneConnectionRecycleSettings.Default), new FakeTimeProvider(), _configure);
      while (!stop.IsCancellationRequested) {
        if (maintenanceOn == "lane") {
          await _maintenanceOnAsync(await slot.AcquireAsync(stop.Token), stop.Token);
          _ = await slot.EndCycleAsync(heavyCycleEnded: true);
        } else {
          await using var connection = await pool.OpenConnectionAsync(stop.Token);
          await _maintenanceOnAsync(connection, stop.Token);
        }
        passes++;
      }
    }, CancellationToken.None);

    var latencies = new List<double>[CLAIMERS];
    var failures = 0;
    var clock = Stopwatch.StartNew(); // review-checks:allow an explicit benchmark: it measures elapsed time and asserts nothing on it
    await Task.WhenAll(Enumerable.Range(0, CLAIMERS).Select(i => Task.Run(async () => {
      var instance = Guid.CreateVersion7();
      latencies[i] = new List<double>(CLAIMS_PER_CLAIMER);
      for (var n = 0; n < CLAIMS_PER_CLAIMER; n++) {
        var started = Stopwatch.GetTimestamp(); // review-checks:allow measures a claim's latency for the report
        try {
          await using var connection = await pool.OpenConnectionAsync(cancellationToken);
          await _claimAsync(connection, instance, cancellationToken);
        } catch (NpgsqlException) {
          Interlocked.Increment(ref failures);
        }
        latencies[i].Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds); // review-checks:allow measures a claim's latency for the report
      }
    }, cancellationToken)));
    clock.Stop();
    await stop.CancelAsync();
    try {
      await maintenance;
    } catch (OperationCanceledException) {
      // the loop's own stop
    }

    var all = latencies.SelectMany(l => l).Order().ToList();
    var total = CLAIMERS * CLAIMS_PER_CLAIMER;
    var report = new StringBuilder()
      .AppendLine(CultureInfo.InvariantCulture, $"maintenance on: {maintenanceOn}; pool size: {poolSize}; claimers: {CLAIMERS}; claims: {total}")
      .AppendLine(CultureInfo.InvariantCulture, $"throughput: {total / clock.Elapsed.TotalSeconds:F0} claims/s over {clock.Elapsed.TotalSeconds:F1} s")
      .AppendLine(CultureInfo.InvariantCulture, $"latency ms: p50 {_at(all, 0.50):F2}, p95 {_at(all, 0.95):F2}, p99 {_at(all, 0.99):F2}, max {all[^1]:F2}")
      .AppendLine(CultureInfo.InvariantCulture, $"failures: {failures}; maintenance passes alongside: {passes}")
      .ToString();
    Console.WriteLine(report);
    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, $"concurrent-claim-{maintenanceOn}-{poolSize}.txt"), report, cancellationToken);
  }

  private static double _at(List<double> sorted, double quantile) => sorted[(int)Math.Min(sorted.Count - 1, quantile * sorted.Count)];

  private static void _configure(NpgsqlDataSourceBuilder builder) {
    builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    builder.EnableDynamicJson();
  }

  private static NpgsqlDataSource _dataSource(string connectionString) {
    var builder = new NpgsqlDataSourceBuilder(connectionString);
    _configure(builder);
    return builder.Build();
  }

  private static async Task _maintenanceOnAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    var options = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(connection, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    await using var context = new WorkCoordinationDbContext(options);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());
    _ = await coordinator.PerformMaintenanceAsync(cancellationToken);
  }

  private static async Task _claimAsync(NpgsqlConnection connection, Guid instanceId, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      SELECT count(*) FROM claim_work(p_instance_id => @id, p_service_name => 'test', p_host_name => 'test-host',
        p_process_id => 1, p_max_streams => 100, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => 100)
      """, connection);
    cmd.Parameters.AddWithValue("id", instanceId);
    _ = await cmd.ExecuteScalarAsync(cancellationToken);
  }

  private static async Task _execAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  // Rows leased by a live peer, so a claim pays its whole overhead and takes nothing (the shape the claim planning
  // measurement uses).
  private static async Task _fillAsync(NpgsqlConnection connection, Guid holder, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO wh_outbox (message_id, destination, message_type, event_data, metadata, status, attempts, created_at,
        stream_id, partition_number, instance_id, lease_expiry)
      SELECT gen_random_uuid(), 'topic', 'TestEvent', jsonb_build_object('pad', repeat('x', 500)), '{}',
             0, 0, NOW(), gen_random_uuid(), 0, @holder, NOW() + INTERVAL '30 minutes'
      FROM generate_series(1, @n);
      INSERT INTO wh_perspective_events (stream_id, perspective_name, event_id, status, attempts, created_at, instance_id, lease_expiry)
      SELECT gen_random_uuid(), 'TestPerspective', gen_random_uuid(), 0, 0, NOW(), @holder, NOW() + INTERVAL '30 minutes'
      FROM generate_series(1, @n);
      """, connection);
    cmd.Parameters.AddWithValue(nameof(holder), holder);
    cmd.Parameters.AddWithValue("n", ROWS);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
