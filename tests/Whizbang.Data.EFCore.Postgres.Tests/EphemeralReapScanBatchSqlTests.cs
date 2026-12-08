// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The ephemeral reap's two candidate scans read a bounded batch (#2916): at most
/// <c>ephemeral_reap_scan_batch_size</c> pointers a call, in the reap index's order, from each scan's own persisted
/// cursor. They were bounded only by the scan floor, which the daily full rescan sent back to the beginning, so a scan
/// then read every ephemeral pointer.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/EphemeralReapScanBatchSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/EphemeralDestructionSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/CoordinatorCatalogSql.cs</code-under-test>
/// <docs>fundamentals/events/ephemeral-events#the-reap-scans-read-in-batches</docs>
[Category("Shard3")]
[Category("Integration")]
public class EphemeralReapScanBatchSqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Whizbang.Tests.ReapScanBatch";
  private const string PERSPECTIVE = "TestApp.ReapScanBatchPerspective";

  [Test]
  public async Task TheDestructionScan_ReadsAtMostItsBatchOfPointers_AndContinuesFromItsCursorAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    // In created_at order: a body, two pointers whose bodies are gone, a body.
    var first = Guid.CreateVersion7();
    var last = Guid.CreateVersion7();
    await _pointerAsync(conn, first, Guid.CreateVersion7(), minutesAgo: 400, withBody: true, cancellationToken);
    await _pointerAsync(conn, Guid.CreateVersion7(), Guid.CreateVersion7(), minutesAgo: 300, withBody: false, cancellationToken);
    await _pointerAsync(conn, Guid.CreateVersion7(), Guid.CreateVersion7(), minutesAgo: 200, withBody: false, cancellationToken);
    await _pointerAsync(conn, last, Guid.CreateVersion7(), minutesAgo: 100, withBody: true, cancellationToken);
    await _batchAsync(conn, 2, cancellationToken);

    var calls = new List<List<Guid>>();
    for (var i = 0; i < 4; i++) {
      calls.Add(await _offeredAsync(conn, cancellationToken));
    }

    await Assert.That(calls[0]).IsEquivalentTo([first])
      .Because("the batch is two pointers read, and the second has no body: the LIMIT is on what is read, not on what passes");
    await Assert.That(calls[1]).IsEquivalentTo([last]).Because("the next call continues after the last pointer the first read");
    await Assert.That(calls[2]).IsEmpty().Because("the lap has reached the end; a call that reads less than its batch ends it");
    await Assert.That(calls[3]).IsEquivalentTo([first]).Because("the next lap starts from the beginning again");
  }

  [Test]
  public async Task TheSnapshotScan_ReadsAtMostItsBatchOfPointers_AndContinuesFromItsOwnCursorAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    await _execAsync(conn,
      "INSERT INTO wh_message_associations (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at) " +
      $"VALUES (gen_random_uuid(), '{EVENT_TYPE}', 'perspective', '{PERSPECTIVE}', 'test', '{EVENT_TYPE}', NOW(), NOW()) ON CONFLICT DO NOTHING",
      cancellationToken);
    var older = Guid.CreateVersion7();
    var newer = Guid.CreateVersion7();
    foreach (var (stream, minutes) in new[] { (older, 200), (newer, 100) }) {
      var eventId = Guid.CreateVersion7();
      await _pointerAsync(conn, eventId, stream, minutes, withBody: true, cancellationToken);
      await using var cursor = new NpgsqlCommand(
        "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@s, @p, @e, 1)", conn);
      cursor.Parameters.AddWithValue("s", stream);
      cursor.Parameters.AddWithValue("p", PERSPECTIVE);
      cursor.Parameters.AddWithValue("e", eventId);
      await cursor.ExecuteNonQueryAsync(cancellationToken);
    }
    await _batchAsync(conn, 1, cancellationToken);

    var first = await _pairsAsync(conn, cancellationToken);
    var offered = await _offeredAsync(conn, cancellationToken);
    var second = await _pairsAsync(conn, cancellationToken);

    await Assert.That(first).IsEquivalentTo([older]);
    await Assert.That(offered).IsEmpty()
      .Because("the destruction scan keeps a cursor of its own, and the bodies it reads are not yet covered by a snapshot");
    await Assert.That(second).IsEquivalentTo([newer]).Because("the snapshot scan continued from its own cursor");
  }

  [Test]
  public async Task AScanWithNoBatchSetting_ReadsTenThousandAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext, cancellationToken);
    await _pointerAsync(conn, Guid.CreateVersion7(), Guid.CreateVersion7(), minutesAgo: 100, withBody: true, cancellationToken);
    await _execAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'ephemeral_reap_scan_batch_size'", cancellationToken);

    await Assert.That(await _offeredAsync(conn, cancellationToken)).Count().IsEqualTo(1);
    await using var cmd = new NpgsqlCommand(
      "SELECT created_at IS NULL FROM wh_ephemeral_reap_scan_cursors WHERE scan = 'destruction'", conn);
    await Assert.That((bool)(await cmd.ExecuteScalarAsync(cancellationToken))!).IsTrue()
      .Because("one pointer is fewer than the default batch of ten thousand, so the lap ends and the cursor goes back to the start");
  }

  private static async Task<List<Guid>> _offeredAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    return [.. (await EphemeralDestructionSql.CollectAboutToReapAsync(cmd, "", cancellationToken)).Select(t => t.EventId)];
  }

  private static async Task<List<Guid>> _pairsAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    return [.. (await CoordinatorCatalogSql.EphemeralPairsNeedingSnapshotAsync(cmd, "", cancellationToken)).Select(t => t.StreamId)];
  }

  private static Task _batchAsync(NpgsqlConnection conn, int size, CancellationToken cancellationToken) =>
    _execAsync(conn,
      "INSERT INTO wh_settings (setting_key, setting_value, value_type, description) " +
      $"VALUES ('ephemeral_reap_scan_batch_size', '{size}', 'integer', 'test') " +
      "ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value", cancellationToken);

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext, CancellationToken cancellationToken) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) {
      await conn.OpenAsync(cancellationToken);
    }
    return conn;
  }

  /// <summary>One ephemeral pointer, consumed and past its grace, with or without its body.</summary>
  private static async Task _pointerAsync(
      NpgsqlConnection conn, Guid eventId, Guid streamId, int minutesAgo, bool withBody, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, created_at, flags)
      VALUES (@id, @stream, @stream, 'TestAggregate', '{EVENT_TYPE}', 1, 1, NOW() - @minutes * INTERVAL '1 minute', 8);
      INSERT INTO wh_event_body (event_id, event_data, metadata) SELECT @id, jsonb_build_object(), jsonb_build_object() WHERE @body;
      """;
    cmd.Parameters.AddWithValue("id", eventId);
    cmd.Parameters.AddWithValue("stream", streamId);
    cmd.Parameters.AddWithValue("minutes", minutesAgo);
    cmd.Parameters.AddWithValue("body", withBody);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
