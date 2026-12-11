// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// What the fair share (#3007, migration 1232) adds to one inbox acquisition, measured against the definition it replaced
/// (1121) on the same table at volume: blocks touched and execution time, from <c>EXPLAIN (ANALYZE, BUFFERS)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The share writes nothing. What it reads beyond 1121 is each window row's attempts (the window already fetches every
/// row's heap page), a second ranking of each head-mode event lane's rows (the rows the lane already reads whole for its
/// predecessor probe) and one more ranking of the pick's candidates (at most four bounds of rows). The table holds both
/// classes at depth: twenty thousand re-taken events on two thousand streams whose leases lapsed, twenty thousand fresh
/// interactive commands and twenty thousand fresh standard events.
/// </para>
/// <para>
/// Each call runs in a transaction that is rolled back, so every measurement reads the same rows; the 1121 definition is
/// put back for its measurement by its own reversal file, inside the transaction. Blocks are the measure the ceiling holds
/// to; time is reported beside them.
/// </para>
/// </remarks>
[Category("Benchmark")]
[NotInParallel] // A measurement: runs alone so it measures the code, not its neighbors.
[Category("Performance")]
public class HeldSetFairShareCostScenarioTests : EFCoreTestBase {
  private const int RUNS = 5;
  private static readonly Guid _claimer = Guid.Parse("01a20000-0000-7000-8000-000000003007");

  [Test]
  [Arguments(100, true)]
  [Arguments(1000, true)]
  [Arguments(100, false)]
  [Arguments(1000, false)]
  public async Task TheShare_ReadsAboutWhatTheLanesAlreadyRead_AndWritesNothingMoreAsync(int bound, bool bothClasses) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await _seedAsync(conn, bothClasses);
    await _executeAsync(conn, "ANALYZE wh_inbox_state");

    var (shared, before) = await _measureAsync(conn, bound);

    Console.WriteLine($"#3007 acquisition at bound {bound}, {(bothClasses ? "both classes" : "fresh work only")}: 1121 {before.Blocks} blocks, {before.Milliseconds:F1} ms, "
      + $"{before.Rows} rows; 1232 {shared.Blocks} blocks, {shared.Milliseconds:F1} ms, {shared.Rows} rows "
      + $"(median of {RUNS}, warm)");
    await Assert.That(shared.Rows).IsEqualTo(before.Rows).Because("both lease the whole bound");
    await Assert.That(shared.Blocks).IsLessThanOrEqualTo(before.Blocks * 3 / 2)
      .Because($"the share ranks rows the lanes already read; 1121 touched {before.Blocks} blocks, 1232 {shared.Blocks}");
  }

  private sealed record Measure(long Blocks, double Milliseconds, long Rows);

  /// <summary>
  /// Medians of <see cref="RUNS"/> warm calls of each definition, taken alternately (1232, then 1121, each run) so a
  /// machine whose load drifts during the measurement weighs on both alike.
  /// </summary>
  private static async Task<(Measure Shared, Measure Before)> _measureAsync(NpgsqlConnection conn, int bound) {
    var reversal = await _reversalOf1232Async();
    var shared = new List<(long Blocks, double Milliseconds, long Rows)>();
    var before = new List<(long Blocks, double Milliseconds, long Rows)>();
    for (var run = 0; run < RUNS + 1; run++) {
      var s = await _callAsync(conn, bound, reversal: null);
      var b = await _callAsync(conn, bound, reversal);
      if (run > 0) { // the first run warms the cache and the plans
        shared.Add(s);
        before.Add(b);
      }
    }
    return (_median(shared), _median(before));
  }

  private static Measure _median(List<(long Blocks, double Milliseconds, long Rows)> runs) =>
    new(runs.Select(r => r.Blocks).Order().ElementAt(RUNS / 2), runs.Select(r => r.Milliseconds).Order().ElementAt(RUNS / 2), runs[0].Rows);

  /// <summary>One call in a transaction that is rolled back; with a reversal, under the definition it restores.</summary>
  private static async Task<(long Blocks, double Milliseconds, long Rows)> _callAsync(NpgsqlConnection conn, int bound, string? reversal) {
    await using var tx = await conn.BeginTransactionAsync();
    if (reversal is not null) {
      await _executeAsync(conn, reversal, tx);
    }
    await using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = $"""
      EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)
      SELECT count(*) FROM claim_orphaned_inbox(
        '{_claimer}', 0, 1, NOW() + INTERVAL '300 seconds', NOW(), 10000, NOW() - INTERVAL '10 minutes', {bound}, FALSE, 0, TRUE)
      """;
    var plan = JsonElement.Parse((string)(await cmd.ExecuteScalarAsync())!)[0];
    await tx.RollbackAsync();
    var top = plan.GetProperty("Plan");
    return (top.GetProperty("Shared Hit Blocks").GetInt64() + top.GetProperty("Shared Read Blocks").GetInt64(),
      plan.GetProperty("Execution Time").GetDouble(),
      (long)top.GetProperty("Plans")[0].GetProperty("Actual Rows").GetDouble());
  }

  private static async Task<string> _reversalOf1232Async() {
    await using var down = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres.MigrationReversals.1232_FreshAndReTakenWorkEachGetAShareOfTheClaim.down.sql")
      ?? throw new InvalidOperationException("1232 ships its reverse");
    using var reader = new StreamReader(down);
    return Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }

  private static async Task _seedAsync(NpgsqlConnection conn, bool bothClasses) {
    if (bothClasses) {
      await _executeAsync(conn, $$"""
        WITH m AS (
          INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
          SELECT md5('held' || g)::uuid, 'Projection', 'Held.Event', '{}', '{}', NOW() - INTERVAL '1 hour' + g * INTERVAL '1 ms',
                 md5('held-stream' || (g % 2000))::uuid, TRUE, 150
          FROM generate_series(1, 20000) g
          RETURNING message_id, stream_id, received_at)
        INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number,
          instance_id, lease_expiry)
        SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 0, 1, compute_partition(m.stream_id, 10000),
               '{{_claimer}}', NOW() - INTERVAL '1 second'
        FROM m
        """);
    }
    await _executeAsync(conn, """
    WITH m AS (
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      SELECT md5('cmd' || g)::uuid, 'Handler', 'Fresh.Command', '{}', '{}', NOW() + g * INTERVAL '1 ms',
             md5('cmd-stream' || g)::uuid, FALSE, 50
      FROM generate_series(1, 20000) g
      RETURNING message_id, stream_id, received_at)
    INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
    SELECT m.message_id, m.stream_id, m.received_at, 50, FALSE, 0, 0, compute_partition(m.stream_id, 10000) FROM m;
    WITH m AS (
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      SELECT md5('evt' || g)::uuid, 'Projection', 'Fresh.Event', '{}', '{}', NOW() + g * INTERVAL '1 ms',
             md5('evt-stream' || g)::uuid, TRUE, 150
      FROM generate_series(1, 20000) g
      RETURNING message_id, stream_id, received_at)
    INSERT INTO wh_inbox_state (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number)
    SELECT m.message_id, m.stream_id, m.received_at, 150, TRUE, 0, 0, compute_partition(m.stream_id, 10000) FROM m;
    """);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx = null) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Transaction = tx;
    await cmd.ExecuteNonQueryAsync();
  }
}
