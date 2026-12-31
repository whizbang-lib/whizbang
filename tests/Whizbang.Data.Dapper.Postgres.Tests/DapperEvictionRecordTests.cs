// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3444 on a database the Dapper runner migrated: an eviction, a drained journal row and the correction of a record an
/// earlier release stored all name the highest commit sequence the evicted row had folded, as they do under EF Core. This
/// driver has no coverage audit, so the record is what it leaves; the EF Core twin, <c>EvictedRowCoverageSqlTests</c>,
/// reads it through the audit.
/// </summary>
/// <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1955_AnEvictionRecordCoversTheHighestCommitSequenceFolded.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1956_AnEarlierEvictionRecordIsCorrectedWhenItIsRead.sql</code-under-test>
[Category("Integration")]
public class DapperEvictionRecordTests : PostgresTestBase {
  private const string TABLE = "wh_per_dapper_evict_record";
  private const string SERVICE = "svc-dapper-evict-record";
  private const string MODEL = "TestApp.Retention+DapperEvictRecordModel";
  private const string PERSPECTIVE = "TestApp.Retention+DapperEvictRecordPerspective";
  private const string EVENT_TYPE = "Contracts.DapperEvictRecordEvent";

  [Test]
  public async Task AnEviction_RecordsTheHighestCommitSequenceFolded_NotTheLastVersionsAsync() {
    await using var conn = await _arrangeAsync();
    var (stream, last, highest) = await _seedInvertedAsync(conn);
    await conn.ExecuteAsync($$"""
      INSERT INTO {{TABLE}} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@stream, '{}'::jsonb, '{}'::jsonb, '{}'::jsonb, NOW(), NOW(), 1);
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      VALUES (@stream, @name, @last, 0, NOW());
      """, new { stream, name = PERSPECTIVE, last });

    var deleted = await conn.ExecuteScalarAsync<int>(
      "SELECT cascade_delete_perspective_rows(@Table, @Ids)", new { Table = TABLE, Ids = new[] { stream } });

    await Assert.That(deleted).IsEqualTo(1);
    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(highest);
  }

  [Test]
  public async Task ADrainedJournalRow_RecordsTheHighestCommitSequenceFoldedAsync() {
    await using var conn = await _arrangeAsync();
    var (stream, _, highest) = await _seedInvertedAsync(conn);
    await conn.ExecuteAsync("INSERT INTO wh_row_eviction_journal (table_name, row_id, evicted_at) VALUES (@Table, @stream, NOW())",
      new { Table = TABLE, stream });

    await new DapperWorkCoordinator(ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions())
      .DrainRowEvictionJournalAsync(10);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(highest);
  }

  [Test]
  public async Task AnEarlierRecord_IsCorrected_OnlyWhereEveryEventWasStoredBeforeTheEvictionAsync() {
    await using var conn = await _arrangeAsync();
    var (before, _, beforeHighest) = await _seedInvertedAsync(conn);
    var (after, _, afterHighest) = await _seedInvertedAsync(conn);
    // Each record as an earlier release wrote it: version 2's commit sequence, one below version 1's.
    await conn.ExecuteAsync("""
      INSERT INTO wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
      SELECT stream_id, @name, commit_sequence, NOW() - CASE WHEN stream_id = @before THEN INTERVAL '1 hour' ELSE INTERVAL '9 hours' END
      FROM wh_event_store WHERE version = 2 AND stream_id IN (@before, @after)
      """, new { name = PERSPECTIVE, before, after });

    var corrected = await conn.ExecuteScalarAsync<int>(
      "SELECT _wh_correct_eviction_records(@Streams, @Names, INTERVAL '1 hour')",
      new { Streams = new[] { before, after }, Names = new[] { PERSPECTIVE, PERSPECTIVE } });

    await Assert.That(corrected).IsEqualTo(1);
    await Assert.That(await _foldedThroughAsync(conn, before)).IsEqualTo(beforeHighest);
    await Assert.That(await _foldedThroughAsync(conn, after)).IsEqualTo(afterHighest - 1)
      .Because("the first version was stored after that eviction, so the evicted row never folded it");
  }

  private async Task<NpgsqlConnection> _arrangeAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await conn.ExecuteAsync($"""
      CREATE TABLE {TABLE} (
        id UUID NOT NULL PRIMARY KEY,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        expires_at TIMESTAMPTZ, version INTEGER NOT NULL);
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES ('{EVENT_TYPE}', '{EVENT_TYPE}', 'perspective', '{PERSPECTIVE}', '{SERVICE}');
      """);
    var payload = $$"""
      [{"ClrTypeName":"{{MODEL}}","TableName":"{{TABLE}}","SchemaJson":{},"SchemaHash":"h","ServiceName":"{{SERVICE}}","PerspectiveName":"{{PERSPECTIVE}}"}]
      """;
    await conn.ExecuteAsync("SELECT * FROM reconcile_perspective_registry(@Payload::jsonb, @Service)",
      new { Payload = payload, Service = SERVICE });
    return conn;
  }

  /// <summary>Two events the perspective folds, version 2 stored first and version 1 after it, so version 1 holds the
  /// highest commit sequence.</summary>
  private static async Task<(Guid Stream, Guid Last, long Highest)> _seedInvertedAsync(NpgsqlConnection conn) {
    var stream = Guid.CreateVersion7();
    var last = Guid.CreateVersion7();
    const string insert = """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      VALUES (@id, @stream, @stream, 'TestAggregate', @type, '{}'::jsonb, @version, nextval('wh_commit_seq'), 0, NOW() - make_interval(hours => @hours))
      RETURNING commit_sequence
      """;
    await conn.ExecuteScalarAsync<long>(insert, new { id = last, stream, type = EVENT_TYPE, version = 2, hours = 12 });
    var highest = await conn.ExecuteScalarAsync<long>(insert,
      new { id = Guid.CreateVersion7(), stream, type = EVENT_TYPE, version = 1, hours = 6 });
    return (stream, last, highest);
  }

  private static Task<long?> _foldedThroughAsync(NpgsqlConnection conn, Guid stream) =>
    conn.ExecuteScalarAsync<long?>(
      "SELECT folded_through FROM wh_perspective_evictions WHERE stream_id = @stream AND perspective_name = @name",
      new { stream, name = PERSPECTIVE });
}
