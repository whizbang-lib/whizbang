// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// What an outbox claim costs, and how fast claims drain an outbox, measured around migration 1340, which made the claim
/// take its heads and runs in one ordered lock pass (#2845).
/// </summary>
/// <remarks>
/// <para>
/// Three measurements on the same backlog (400 streams of eight unowned rows; a claim of 25 heads, runs of three, 60
/// rows): the latency of one claim, rolled back so every call sees the same backlog; the rate at which one registered
/// claimer drains the backlog (claim, then complete what it leased); and the rate at which four claimers that see no
/// live peer drain it together. The last is the case the one pass costs something in: their windows overlap, so a head
/// one of them holds is not replaced by another's call.
/// </para>
/// <para>
/// A report, never a gate: the numbers go to the test output for the before and after comparison in the pull request.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
[Category("Benchmark")]
[NotInParallel] // A measurement: runs alone so it measures the code, not its neighbors.
[Category("Performance")]
public class OutboxClaimLockPassCostScenarioTests : EFCoreTestBase {
  private const int STREAMS = 400;
  private const int ROWS_PER_STREAM = 8;
  private const int LATENCY_CALLS = 300;
  private const int CLAIMERS = 4;

  [Test]
  [Timeout(1800000)]
  public async Task OutboxClaim_LatencyAndDrainRate_ReportAsync(CancellationToken cancellationToken) {
    var instance = Guid.CreateVersion7();
    await using var conn = await _openAsync(cancellationToken);
    await _execAsync(conn, $"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at)
      VALUES ('{instance}', 'bench', 'bench-host', 1, NOW(), NOW())
      """);

    // 1. Latency of one claim against the same backlog: each call rolled back.
    await _seedAsync(conn);
    _ = await _claimAsync(conn, instance, commit: false);
    var latencies = new List<double>(LATENCY_CALLS);
    var leasedPerCall = 0;
    for (var i = 0; i < LATENCY_CALLS; i++) {
      var watch = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it or asserts it
      leasedPerCall = (await _claimAsync(conn, instance, commit: false)).Count;
      latencies.Add(watch.Elapsed.TotalMilliseconds);
    }
    latencies.Sort();

    // 2. One registered claimer drains that backlog: claim, then complete what it leased.
    var (singleRows, singleClaims, singleElapsed) = await _drainAsync([instance], cancellationToken);

    // 3. Four claimers that see no live peer (nobody registered) drain a fresh backlog together; their windows overlap.
    await _execAsync(conn, "DELETE FROM wh_service_instances");
    await _seedAsync(conn);
    var unregistered = Enumerable.Range(0, CLAIMERS).Select(_ => Guid.CreateVersion7()).ToArray();
    var (contendedRows, contendedClaims, contendedElapsed) = await _drainAsync(unregistered, cancellationToken);

    // 4. The same, with eight candidate heads per head (#2845's OutboxHeadOverfetch): more streams to move on to. Measured
    // only where the claim takes the setting, so the report also runs against a schema from before it, for a comparison.
    var overfetchable = await _scalarAsync(conn,
      "SELECT count(*) FROM pg_proc WHERE proname = 'claim_work' AND 'p_outbox_head_overfetch' = ANY(proargnames)") > 0;
    (int Rows, int Claims, TimeSpan Elapsed) wider = (STREAMS * ROWS_PER_STREAM, 0, TimeSpan.Zero);
    if (overfetchable) {
      await _seedAsync(conn);
      wider = await _drainAsync([.. Enumerable.Range(0, CLAIMERS).Select(_ => Guid.CreateVersion7())], cancellationToken, overfetch: 8);
    }

    var report = string.Join(Environment.NewLine,
      "BENCH outbox claim (#2845): 400 streams x 8 rows, 25 heads, runs of 3, 60 rows",
      string.Create(CultureInfo.InvariantCulture,
        $"BENCH latency ms over {LATENCY_CALLS} calls: p50 {_percentile(latencies, 0.50):F3}, p95 {_percentile(latencies, 0.95):F3}, mean {latencies.Average():F3}; rows per call {leasedPerCall}"),
      string.Create(CultureInfo.InvariantCulture,
        $"BENCH drain, 1 registered claimer: {singleRows} rows in {singleElapsed.TotalMilliseconds:F0} ms, {singleClaims} claims, {singleRows / singleElapsed.TotalSeconds:F0} rows/s"),
      string.Create(CultureInfo.InvariantCulture,
        $"BENCH drain, {CLAIMERS} unregistered claimers: {contendedRows} rows in {contendedElapsed.TotalMilliseconds:F0} ms, {contendedClaims} claims, {contendedRows / contendedElapsed.TotalSeconds:F0} rows/s"),
      overfetchable
        ? string.Create(CultureInfo.InvariantCulture,
          $"BENCH drain, {CLAIMERS} unregistered claimers, overfetch 8: {wider.Rows} rows in {wider.Elapsed.TotalMilliseconds:F0} ms, {wider.Claims} claims, {wider.Rows / wider.Elapsed.TotalSeconds:F0} rows/s")
        : "BENCH drain, overfetch 8: this schema's claim does not take the setting");
    Console.WriteLine(report);

    await Assert.That(leasedPerCall).IsEqualTo(60).Because("the premise: every measured claim filled its row bound");
    await Assert.That(singleRows).IsEqualTo(STREAMS * ROWS_PER_STREAM).Because("the premise: the claimer drained the backlog");
    await Assert.That(contendedRows).IsEqualTo(STREAMS * ROWS_PER_STREAM).Because("the premise: the claimers drained the backlog");
    await Assert.That(wider.Rows).IsEqualTo(STREAMS * ROWS_PER_STREAM).Because("the premise: the claimers drained the backlog");
  }

  private async Task<(int Rows, int Claims, TimeSpan Elapsed)> _drainAsync(
      Guid[] claimers, CancellationToken cancellationToken, int? overfetch = null) {
    var connections = new List<NpgsqlConnection>();
    foreach (var _ in claimers) {
      connections.Add(await _openAsync(cancellationToken));
    }
    var rows = 0;
    var claims = 0;
    var watch = Stopwatch.StartNew(); // review-checks:allow: a measurement records elapsed time; nothing waits on it or asserts it
    try {
      await Task.WhenAll(claimers.Select(async (claimer, i) => {
        var conn = connections[i];
        // A claimer stops after a claim that leased nothing while nothing is left unleased; its peers drain the rest.
        while (true) {
          var leased = await _claimAsync(conn, claimer, commit: true, overfetch);
          Interlocked.Increment(ref claims);
          if (leased.Count == 0) {
            if (await _scalarAsync(conn, "SELECT count(*) FROM wh_outbox WHERE processed_at IS NULL AND instance_id IS NULL") == 0) {
              return;
            }
            continue;
          }
          await using var complete = conn.CreateCommand();
          complete.CommandText = "SELECT complete_outbox_published(@ids)";
          complete.Parameters.AddWithValue("ids", leased.ToArray());
          Interlocked.Add(ref rows, Convert.ToInt32(await complete.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture));
        }
      }));
    } finally {
      foreach (var conn in connections) {
        await conn.DisposeAsync();
      }
    }
    return (rows, claims, watch.Elapsed);
  }

  /// <summary>One claim_work; returns the outbox rows it leased to the claimer in this call.</summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, Guid instance, bool commit, int? overfetch = null) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.Transaction = tx;
      cmd.CommandText = $@"
        SELECT count(*) FROM claim_work(
          p_instance_id => @inst, p_service_name => 'bench', p_host_name => 'bench-host', p_process_id => 1,
          p_max_streams => 25, p_partition_count => 10000, p_lease_seconds => 300,
          p_max_outbox_rows => 60, p_outbox_run_length => 3{(overfetch is null ? "" : ", p_outbox_head_overfetch => @overfetch")})";
      cmd.Parameters.AddWithValue("inst", instance);
      if (overfetch is not null) {
        cmd.Parameters.AddWithValue(nameof(overfetch), overfetch.Value);
      }
      cmd.CommandTimeout = 120;
      await cmd.ExecuteScalarAsync();
    }
    var leased = new List<Guid>();
    await using (var read = conn.CreateCommand()) {
      // Leased in this transaction: the claim's xid wrote them.
      read.Transaction = tx;
      read.CommandText = @"SELECT message_id FROM wh_outbox
        WHERE instance_id = @inst AND processed_at IS NULL AND xmin = pg_current_xact_id()::xid";
      read.Parameters.AddWithValue("inst", instance);
      await using var reader = await read.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        leased.Add(reader.GetGuid(0));
      }
    }
    if (commit) {
      await tx.CommitAsync();
    } else {
      await tx.RollbackAsync();
    }
    return leased;
  }

  private static async Task _seedAsync(NpgsqlConnection conn) {
    await _execAsync(conn, $$"""
      INSERT INTO wh_outbox
        (message_id, destination, message_type, event_data, metadata, status, attempts, created_at, stream_id, partition_number)
      SELECT gen_random_uuid(), 'bench-topic', 'BenchEvent', '{}', '{}', 0, 0,
             clock_timestamp() + (g.n * INTERVAL '1 microsecond'), s.stream, abs(hashtext(s.stream::text)) % 10000
      FROM (SELECT gen_random_uuid() AS stream, row_number() OVER () AS k FROM generate_series(1, {{STREAMS}})) s
      CROSS JOIN LATERAL (SELECT (r - 1) * {{STREAMS}} + s.k AS n FROM generate_series(1, {{ROWS_PER_STREAM}}) r) g;
      ANALYZE wh_outbox;
      """);
  }

  private static double _percentile(List<double> sorted, double p) =>
    sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.CommandTimeout = 300;
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
