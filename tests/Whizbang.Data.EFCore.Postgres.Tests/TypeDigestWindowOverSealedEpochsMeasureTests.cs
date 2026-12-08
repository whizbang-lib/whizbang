// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What an origin's answer to a wide type-level window costs over a large sealed history: the time, the shared buffers
/// and the event-store rows one call of <c>compute_type_digests_epoch_window</c> reads, for an aligned window over sealed
/// epochs, the same window unaligned (an asker before the epoch-aligned ask) and a window reaching the open head. A
/// measurement, not a gate: <see cref="TypeDigestWindowOverSealedEpochsReadTests"/> is the gate.
/// </summary>
/// <remarks>
/// The store is 3,000,000 events of this service's own lane (their pointer rows: bodies live in <c>wh_event_body</c>, which
/// the fold never reads), each about 400 bytes wide with its scope, sealed into epochs of 100,000 (the default width). Each window is folded under the generic plan a function's queries settle on, after one
/// warming call, in a transaction of its own. The report is <c>type-window-cost.txt</c> beside the test assembly.
/// </remarks>
[Category("Benchmark")]
[NotInParallel("type-window-measurement")] // a measurement: other cases' load on the server would skew it
public class TypeDigestWindowOverSealedEpochsMeasureTests : EFCoreTestBase {
  private const int ROWS = 3_000_000;
  private const int WIDTH = 100_000;
  private readonly StringBuilder _report = new();

  [Test]
  [Explicit]
  [Timeout(60 * 60 * 1000)]
  public async Task Measure_AWideTypeWindowOverSealedEpochsAsync(CancellationToken cancellationToken) {
    await using (var seed = new NpgsqlConnection(ConnectionString)) {
      await seed.OpenAsync(cancellationToken);
      await using var cmd = seed.CreateCommand();
      cmd.CommandTimeout = 3600;
      cmd.CommandText = """
        INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
        VALUES ('integrity_epoch_width', @width, 'integer', 'measure')
        ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
        -- The lane's frontier, as the sealing pins it on first contact with a lane it finds through its digests.
        INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
        VALUES ('00000000-0000-0000-0000-000000000000', -1, @width::bigint, NOW())
        ON CONFLICT (origin_service_id) DO NOTHING;
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
           scope, origin_service_id, origin_commit_sequence)
        SELECT x.id, x.sid, x.sid, 'Probe', normalize_event_type('Contracts.Probe' || (g % 12) || ', Contracts'),
               1, g, 0, NOW() - interval '1 day',
               jsonb_build_object('t', 'tenant-' || (g % 4), 'u', x.sid, 'r', repeat('r', 240)), NULL, NULL
        FROM generate_series(1, @rows) AS g,
             LATERAL (SELECT gen_random_uuid() AS id, gen_random_uuid() AS sid, g AS n) x;
        ANALYZE wh_event_store;
        SELECT close_digest_epochs(NOW(), 0, 1000);
        """;
      cmd.Parameters.AddWithValue("width", WIDTH.ToString(CultureInfo.InvariantCulture));
      cmd.Parameters.AddWithValue("rows", ROWS);
      await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
    _line($"store: {ROWS:N0} local events, epochs {WIDTH:N0} wide, frontier {await _frontierAsync(cancellationToken)}");

    await _measureAsync("aligned 500,000 over sealed epochs", 1_000_000, 1_500_000, cancellationToken);
    await _measureAsync("unaligned 500,000 over sealed epochs", 1_028_190, 1_528_190, cancellationToken);
    await _measureAsync("aligned 100,000 over one sealed epoch", 2_000_000, 2_100_000, cancellationToken);
    await _measureAsync("the last sealed epoch and the open head above it", 2_900_000, ROWS + 1, cancellationToken);

    var report = _report.ToString();
    Console.WriteLine(report);
    await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "type-window-cost.txt"), report, cancellationToken);
  }

  private async Task<long> _frontierAsync(CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = """
      SELECT closed_through_epoch FROM wh_digest_epoch_frontiers
      WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'
      """;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken) ?? -1L, CultureInfo.InvariantCulture);
  }

  private async Task _measureAsync(string name, long since, long until, CancellationToken cancellationToken) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    await _execAsync(connection, transaction, "SET LOCAL plan_cache_mode = force_generic_plan", cancellationToken);
    var call = $"SELECT * FROM compute_type_digests_epoch_window(NULL, NULL, {since}, {until}, NOW(), 0)";
    await _execAsync(connection, transaction, call, cancellationToken); // warms the function's plans
    var before = await _readSoFarAsync(connection, transaction, cancellationToken);
    await using var explain = connection.CreateCommand();
    explain.Transaction = transaction;
    explain.CommandTimeout = 3600;
    explain.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + call;
    using var plan = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(cancellationToken))!);
    var read = await _readSoFarAsync(connection, transaction, cancellationToken) - before;
    await transaction.RollbackAsync(cancellationToken);
    var root = plan.RootElement[0];
    var node = root.GetProperty("Plan");
    _line($"{name} [{since:N0}, {until:N0}): {root.GetProperty("Execution Time").GetDouble():F0} ms, "
      + $"shared hit {node.GetProperty("Shared Hit Blocks").GetInt64():N0}, read {node.GetProperty("Shared Read Blocks").GetInt64():N0}, "
      + $"event-store rows read {read:N0}");
  }

  private static async Task _execAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
      CancellationToken cancellationToken) {
    await using var cmd = connection.CreateCommand();
    cmd.Transaction = transaction;
    cmd.CommandTimeout = 3600;
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<long> _readSoFarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
      CancellationToken cancellationToken) {
    await using var stats = connection.CreateCommand();
    stats.Transaction = transaction;
    stats.CommandText = """
      SELECT COALESCE(SUM(COALESCE(seq_tup_read, 0) + COALESCE(idx_tup_fetch, 0)), 0)::bigint
      FROM pg_stat_xact_user_tables WHERE relname = 'wh_event_store'
      """;
    return (long)(await stats.ExecuteScalarAsync(cancellationToken) ?? 0L);
  }

  private void _line(string text) => _report.AppendLine(text);
}
