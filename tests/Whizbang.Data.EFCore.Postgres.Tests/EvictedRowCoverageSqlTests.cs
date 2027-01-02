// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2726: a row that retention evicted is not a coverage gap. The eviction removes the row's cursor (#1483), and the gap
/// query read "events, no cursor" as a perspective that never folded the stream, so every evicted row was reported, and
/// auto-repair would have rebuilt it, undoing retention. The eviction now leaves a record of how far the row had folded;
/// the pair is covered while no event it would fold lies past that point, and owed again once one does.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/854_AnEvictedRowIsNoCoverageGap.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveCoverageGapSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PerspectiveRowRetentionSql.cs</code-under-test>
[Category("Integration")]
[NotInParallel("EvictedRowCoverage")]   // every test drops and recreates the one fixed perspective table and its registry row
[Category("Shard4")]
public partial class EvictedRowCoverageSqlTests : EFCoreTestBase {
  private const string TABLE = "wh_per_evicted_coverage";
  private const string SERVICE = "svc-evicted-coverage";
  private const string MODEL = "TestApp.Retention+EvictedCoverageModel";
  private const string PERSPECTIVE = "TestApp.Retention+EvictedCoveragePerspective";
  private const string EVENT_TYPE = "Contracts.EvictedCoverageEvent";

  [Test]
  public async Task ATtlEvictedRow_IsNoCoverageGap_UntilAnEventPastTheEvictionArrivesAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    await _seedEventAsync(conn, stream, 1, minutesAgo: 240);
    var last = await _seedEventAsync(conn, stream, 2, minutesAgo: 240);
    await _seedRowAsync(conn, stream, updatedDaysAgo: 90);
    await _seedCursorAsync(conn, stream, last);

    await _executeAsync(conn, "SELECT reap_enrolled_perspective_rows()");
    var afterEviction = await _gapsAsync(ctx);
    await _seedEventAsync(conn, stream, 3, minutesAgo: 120);
    var afterANewEvent = await _gapsAsync(ctx);

    await Assert.That(await _rowExistsAsync(conn, stream)).IsFalse()
      .Because("the arrangement must actually evict the row, or nothing below means anything");
    await Assert.That(afterEviction).IsEmpty()
      .Because("the row was evicted by retention after folding every event it holds: its absence is the policy at work");
    await Assert.That(afterANewEvent).IsEquivalentTo([stream])
      .Because("an event past the eviction that no work item carries is owed to the perspective again");
  }

  [Test]
  public async Task ARowEvictedAgain_IsCoveredThroughThePositionOfItsLatestEvictionAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    var first = await _seedEventAsync(conn, stream, 1, minutesAgo: 240);
    await _seedRowAsync(conn, stream, updatedDaysAgo: 90);
    await _seedCursorAsync(conn, stream, first);
    await _executeAsync(conn, "SELECT reap_enrolled_perspective_rows()");

    // The runner rebuilt the row on a later event (#1483) and wrote its cursor again; retention evicts it once more.
    var second = await _seedEventAsync(conn, stream, 2, minutesAgo: 120);
    await _seedRowAsync(conn, stream, updatedDaysAgo: 90);
    await _seedCursorAsync(conn, stream, second);
    await _executeAsync(conn, "SELECT reap_enrolled_perspective_rows()");

    await Assert.That(await _gapsAsync(ctx)).IsEmpty()
      .Because("the second eviction moves the record to the position the rebuilt row had folded through");
  }

  [Test]
  public async Task AnEvictionOnlyTheJournalRemembers_IsRecordedWhenTheJournalIsDrainedAsync() {
    // An eviction made before the record existed left its cursor gone and a journal row behind. Draining the journal
    // records it as covered through the events stored before the eviction, and empties the journal.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var covered = TrackedGuid.New().Value;
    var owed = TrackedGuid.New().Value;
    await _seedEventAsync(conn, covered, 1, minutesAgo: 300);
    await _seedEventAsync(conn, owed, 1, minutesAgo: 300);
    await _seedEventAsync(conn, owed, 2, minutesAgo: 120);
    await _journalAsync(conn, covered, minutesAgo: 180);
    await _journalAsync(conn, owed, minutesAgo: 180);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var drained = await coordinator.DrainRowEvictionJournalAsync(10);

    await Assert.That(drained.Select(d => d.RowId).ToList()).IsEquivalentTo([covered, owed]);
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_row_eviction_journal")).IsEqualTo(0L);
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([owed])
      .Because("events stored before the eviction were in the evicted row; one stored after it is owed");
  }

  // ---------------------------------------------------------------------------------------------

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task<List<Guid>> _gapsAsync(WorkCoordinationDbContext ctx, int max = 100) {
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
    var gaps = await coordinator.GetPerspectiveCoverageGapsAsync(TimeSpan.FromMinutes(60), max);
    return [.. gaps.Where(g => g.PerspectiveName == PERSPECTIVE).Select(g => g.StreamId)];
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Arranges a large store: bounded as setup is, because how long storing it takes is not what a test asserts on.</summary>
  private static async Task _seedStoreAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = PerTestDatabaseFactory.SETUP_STATEMENT_GUARD_SECONDS };
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task _arrangeAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, $@"
      DROP TABLE IF EXISTS {TABLE};
      CREATE TABLE {TABLE} (
        id UUID NOT NULL PRIMARY KEY,
        data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL,
        sys_created_at TIMESTAMPTZ, sys_updated_at TIMESTAMPTZ,
        expires_at TIMESTAMPTZ, version INTEGER NOT NULL);
      DELETE FROM wh_perspective_registry WHERE table_name = '{TABLE}';
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES ('{EVENT_TYPE}', '{EVENT_TYPE}', 'perspective', '{PERSPECTIVE}', '{SERVICE}')
      ON CONFLICT DO NOTHING;");

    await using (var reconcile = new NpgsqlCommand("SELECT * FROM reconcile_perspective_registry(@p::jsonb, @svc)", conn)) {
      reconcile.Parameters.AddWithValue("p",
        $$"""[{"ClrTypeName":"{{MODEL}}","TableName":"{{TABLE}}","SchemaJson":{},"SchemaHash":"h","ServiceName":"{{SERVICE}}","PerspectiveName":"{{PERSPECTIVE}}"}]""");
      reconcile.Parameters.AddWithValue("svc", SERVICE);
      await reconcile.ExecuteNonQueryAsync();
    }
    await _executeAsync(conn,
      "UPDATE wh_perspective_registry SET row_retention_enrolled = TRUE, retention_enforcement_acknowledged = TRUE, " +
      $"row_ttl_seconds = {60 * 60 * 24 * 60} WHERE table_name = '{TABLE}'");
  }

  /// <summary>
  /// A stamped event the perspective folds (or one of <paramref name="eventType"/>), stored on the database clock. It takes
  /// the next commit sequence, as the stamper gives one, unless the test names it.
  /// </summary>
  private static async Task<Guid> _seedEventAsync(
      NpgsqlConnection conn, Guid stream, int version, int minutesAgo, string eventType = EVENT_TYPE, long? commitSequence = null) {
    var eventId = TrackedGuid.New().Value;
    await using var cmd = new NpgsqlCommand(@"
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      VALUES (@e, @s, @s, 'TestAggregate', @t, '{}'::jsonb, @v, COALESCE(@c, nextval('wh_commit_seq')), 0, NOW() - make_interval(mins => @m))", conn);
    cmd.Parameters.AddWithValue("e", eventId);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("t", eventType);
    cmd.Parameters.AddWithValue("v", version);
    cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)commitSequence ?? DBNull.Value });
    cmd.Parameters.AddWithValue("m", minutesAgo);
    await cmd.ExecuteNonQueryAsync();
    return eventId;
  }

  private static async Task _seedRowAsync(NpgsqlConnection conn, Guid id, int updatedDaysAgo) {
    await using var cmd = new NpgsqlCommand($@"
      INSERT INTO {TABLE} (id, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, '{{}}'::jsonb, '{{}}'::jsonb, '{{}}'::jsonb,
              NOW() - make_interval(days => @d), NOW() - make_interval(days => @d), 1)", conn);
    cmd.Parameters.AddWithValue(nameof(id), id);
    cmd.Parameters.AddWithValue("d", updatedDaysAgo);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _seedCursorAsync(NpgsqlConnection conn, Guid stream, Guid lastEventId) {
    await using var cmd = new NpgsqlCommand(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at) " +
      "VALUES (@s, @n, @e, 0, NOW())", conn);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("n", PERSPECTIVE);
    cmd.Parameters.AddWithValue("e", lastEventId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task _journalAsync(NpgsqlConnection conn, Guid stream, int minutesAgo) {
    await using var cmd = new NpgsqlCommand(
      "INSERT INTO wh_row_eviction_journal (table_name, row_id, evicted_at) VALUES (@t, @r, NOW() - make_interval(mins => @m))", conn);
    cmd.Parameters.AddWithValue("t", TABLE);
    cmd.Parameters.AddWithValue("r", stream);
    cmd.Parameters.AddWithValue("m", minutesAgo);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<bool> _rowExistsAsync(NpgsqlConnection conn, Guid id) {
    await using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {TABLE} WHERE id = @id", conn);
    cmd.Parameters.AddWithValue(nameof(id), id);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0;
  }
}
