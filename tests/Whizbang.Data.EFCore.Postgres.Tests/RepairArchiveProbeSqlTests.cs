// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2993: the inbox store's archive probe (is a repaired event already in the database archive?) is part of the repair
/// branch for a stream archived here and nothing else. The inbox store is a hot path: an ordinary delivery reads neither the
/// archive nor the stream lifecycle, exactly as before. Since 1261 (#3044) a repair child the event store lacks also reads
/// the archive once by primary key, live stream or not, so an event a cut archived is never stored live again. When the
/// probe runs, it is one primary-key lookup however large the archive is.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1190_ARepairIntoAnArchivedStreamWaitsForItsRestore.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-repair-into-an-archived-stream-waits-for-its-restore</docs>
[Category("Integration")]
[Category("Shard2")]
public class RepairArchiveProbeSqlTests : EFCoreTestBase {
  [Test]
  public async Task TheArchiveProbe_RunsOnlyForARepairChildOfAStreamArchivedHere_NeverForAnOrdinaryDeliveryAsync() {
    await using var conn = await _openAsync();
    var live = TrackedGuid.New().Value;
    var archived = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES (@s, 'Probe.Archived', NOW(), NOW(), 1, 'Archived')
      """, ("s", archived));

    var ordinary = await _readsOfStoreAsync(conn, [_message(live, repair: false), _message(live, repair: false)]);
    var repairOfALiveStream = await _readsOfStoreAsync(conn, [_message(live, repair: true)]);
    var repairOfAnArchivedStream = await _readsOfStoreAsync(conn, [_message(archived, repair: true)]);

    await Assert.That(ordinary.GetValueOrDefault("wh_event_archive")).IsEqualTo(0L)
      .Because("an ordinary delivery never reaches the repair branch");
    await Assert.That(ordinary.GetValueOrDefault("wh_stream_lifecycle")).IsEqualTo(0L)
      .Because("nor the lifecycle probe the repair branch already had");
    await Assert.That(repairOfALiveStream.GetValueOrDefault("wh_event_archive")).IsEqualTo(1L)
      .Because("since 1261 (#3044) a repair child the event store lacks is looked up in the archive once, by its primary key, "
               + "so one a cut moved there is refused as held, not stored live again; a repair child of a live stream pays that probe");
    await Assert.That(repairOfAnArchivedStream.GetValueOrDefault("wh_event_archive")).IsGreaterThanOrEqualTo(1L)
      .Because("precondition: the measurement sees the probe when the branch is taken (1261's held-archived probe reads it "
               + "first, then the archived-stream branch's own, so more than once)");
  }

  [Test]
  public async Task TheArchiveProbe_IsOnePrimaryKeyLookup_InALargeArchiveAsync() {
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, event_data, metadata, scope, version, created_at)
      SELECT gen_random_uuid(), @s, 'Probe.Archived', '{}'::jsonb, '{}'::jsonb, NULL, g, NOW() FROM generate_series(1, 200000) g;
      ANALYZE wh_event_archive;
      """, ("s", stream));
    var asked = TrackedGuid.New().Value;

    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) SELECT 1 FROM wh_event_archive ea WHERE ea.event_id = @id";
    cmd.Parameters.AddWithValue("id", asked);
    using var plan = JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
    var root = plan.RootElement[0];
    var node = root.GetProperty("Plan");
    Console.WriteLine($"#2993 archive probe over 200000 archived events: node={node.GetProperty("Node Type").GetString()} "
      + $"index={(node.TryGetProperty("Index Name", out var index) ? index.GetString() : "-")} "
      + $"hit={node.GetProperty("Shared Hit Blocks").GetInt64()} read={node.GetProperty("Shared Read Blocks").GetInt64()} "
      + $"execution_ms={root.GetProperty("Execution Time").GetDouble()}");

    await Assert.That(node.GetProperty("Node Type").GetString()).IsIn("Index Only Scan", "Index Scan")
      .Because("the probe reads the archive by its primary key, never a scan of it");
    await Assert.That(node.GetProperty("Shared Hit Blocks").GetInt64() + node.GetProperty("Shared Read Blocks").GetInt64())
      .IsLessThanOrEqualTo(8L).Because("a lookup touches a few index pages, whatever the archive's size");
  }

  // The tables one call of the inbox store reads, measured inside a transaction of its own.
  private static async Task<Dictionary<string, long>> _readsOfStoreAsync(NpgsqlConnection conn, string[] messages) {
    await using var tx = await conn.BeginTransactionAsync();
    await using (var cmd = conn.CreateCommand()) {
      cmd.CommandText = "SELECT count(*) FROM store_inbox_messages(@p::jsonb, NULL, NULL, NOW(), 4)";
      cmd.Parameters.AddWithValue("p", "[" + string.Join(",", messages) + "]");
      _ = await cmd.ExecuteScalarAsync();
    }
    var reads = new Dictionary<string, long>(StringComparer.Ordinal);
    await using (var c = conn.CreateCommand()) {
      c.CommandText = "SELECT relname, COALESCE(seq_scan, 0) + COALESCE(idx_scan, 0) FROM pg_stat_xact_user_tables WHERE schemaname = current_schema()";
      await using var reader = await c.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        reads[reader.GetString(0)] = reader.GetInt64(1);
      }
    }
    await tx.RollbackAsync();
    return reads;
  }

  private static string _message(Guid stream, bool repair) => $$"""
    {"MessageId": "{{TrackedGuid.New().Value}}", "HandlerName": "ProbeHandler", "MessageType": "Probe.Archived, Probe",
     "Envelope": {}, "Metadata": {}, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true,
     "RestoreIfMissing": {{(repair ? "true" : "false")}}}
    """;

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
