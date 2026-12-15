// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: at production volume the restore looked up each row of its batch on its own (a probe of its body, and one of the
/// "unknown" answers whether or not the row could be ambiguous), so one call of a 5,000-row batch touched more buffers than
/// a pass over the whole event table. Each call now reads its batch once and looks up what it needs for the batch together.
/// </summary>
public partial class WrittenHereOriginRestorationSqlTests {
  private const int VOLUME_BATCH = 5000;   // StreamIntegrityOptions.ReattributionBatchSize's default
  private const int VOLUME_ROWS = 20_000;

  [Test]
  public async Task Restore_OnALargeLane_ReadsItsBatch_NotALookupPerRowAsync() {
    await using var conn = await _openAsync();
    // The cell's shape: another service's events received with their positions (no body, nothing staged), then a local
    // lane as large. None was written here, so a call's work is its reading alone.
    await _seedVolumeLaneAsync(conn, _billing, VOLUME_ROWS);
    await _seedVolumeLaneAsync(conn, origin: null, VOLUME_ROWS);
    // The local lane's bodies and some "unknown" answers, as a running store holds them, so the plan meets real tables.
    await _executeAsync(conn, """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT es.event_id, '{}'::jsonb, '{"Hops":[{}]}'::jsonb FROM wh_event_store es WHERE es.origin_service_id IS NULL;
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id)
      SELECT gen_random_uuid(), @origin FROM generate_series(1, 2000);
      ANALYZE wh_event_store;
      ANALYZE wh_event_body;
      ANALYZE wh_origin_position_unknown;
      """, ("origin", _billing));
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    await _restoreNextBatchAsync(conn);   // the session's first call plans its statements; the cell runs warm

    var statements = await StatementWorkProbe.MeasureAsync(conn, async () => {
      for (var batch = 0; batch < 3; batch++) {
        await _restoreNextBatchAsync(conn);
      }
    });

    var restore = statements.Single(s => s.Query.Contains("wh_restore_written_here_origins(", StringComparison.Ordinal));
    Console.WriteLine($"wh_restore_written_here_origins: {restore.BuffersPerCall} buffers per call over {restore.Calls} calls, bound {pages}");
    await Assert.That(restore.Calls).IsEqualTo(3L).Because("precondition: three batches of received rows were walked");
    await Assert.That(restore.BuffersPerCall).IsLessThan(pages)
      .Because($"one call reads its batch of {VOLUME_BATCH} rows, never a pass over the event table ({pages} pages)");
    await Assert.That(restore.BuffersPerCall).IsLessThan((long)VOLUME_BATCH)
      .Because("fewer buffers than the batch has rows: no row is looked up on its own");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE origin_service_id = $1", _billing))
      .IsEqualTo((long)VOLUME_ROWS).Because("nothing proves a received row was written here, so every one stays");
  }

  private static async Task _restoreNextBatchAsync(NpgsqlConnection conn) {
    var (after, through) = await _windowAsync(conn, _ordersName, VOLUME_BATCH);
    _ = await _restoreAsync(conn, after, through, _ordersName);
  }

  // Rows written straight to the store in commit order, ten to a stream: received from origin with its positions, or local.
  private static Task _seedVolumeLaneAsync(NpgsqlConnection conn, Guid? origin, int rows) =>
    _executeAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, created_at,
         origin_service_id, origin_commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', @type, jsonb_build_object('t', @tenant::text), v.version,
             nextval('wh_commit_seq'), NOW() - INTERVAL '3 days', @origin,
             CASE WHEN @origin::uuid IS NULL THEN NULL ELSE s.n * 10 + v.version END
      FROM (SELECT gen_random_uuid() AS stream_id, n FROM generate_series(1, @streams) AS n) s
      CROSS JOIN generate_series(1, 10) AS v(version)
      ORDER BY s.n, v.version
      """, ("type", REACTION_TYPE), ("tenant", TENANT), ("origin", (object?)origin ?? DBNull.Value), ("streams", rows / 10));
}
