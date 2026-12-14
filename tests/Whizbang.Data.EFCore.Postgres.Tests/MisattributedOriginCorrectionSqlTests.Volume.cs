// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: at production volume the correction's batch looked up each of its rows on its own (the first hop's known origin
/// read both name tables, the row's body and its staged form, row by row), so one call of a 5,000-row batch touched about
/// ten times as many buffers as a pass over the whole event table; and the local lane's types were read from every local
/// row above the closed epochs, a pass over the table on each call. Each call now reads its batch once and the types from
/// an index, whatever the lane's size.
/// </summary>
public partial class MisattributedOriginCorrectionSqlTests {
  private const int VOLUME_BATCH = 5000;   // StreamIntegrityOptions.ReattributionBatchSize's default
  private const int VOLUME_ROWS = 20_000;

  [Test]
  public async Task Correct_OnALargeLane_ReadsItsBatch_NotALookupPerRowAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    await _claimAsync(conn, "app.contracts.relay", _relay, "relay-svc");
    // The cell's shape: the owner's events received with their positions (no body, nothing staged), then a local lane
    // as large. Nothing is misattributed, so a call's work is its reading alone.
    await _seedLaneAsync(conn, ORDERS_TYPE, _orders, VOLUME_ROWS);
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, VOLUME_ROWS);
    // The local lane's bodies and some "unknown" answers, as a running store holds them, so the plan meets real tables.
    await _executeAsync(conn, """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT es.event_id, '{}'::jsonb, '{"Hops":[{}]}'::jsonb FROM wh_event_store es WHERE es.origin_service_id IS NULL;
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id)
      SELECT gen_random_uuid(), @origin FROM generate_series(1, 2000);
      ANALYZE wh_event_store;
      ANALYZE wh_event_body;
      ANALYZE wh_origin_position_unknown;
      """, ("origin", _relay));
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    await _correctNextBatchAsync(conn);   // the session's first call plans its statements; the cell runs warm

    var statements = await StatementWorkProbe.MeasureAsync(conn, async () => {
      for (var batch = 0; batch < 3; batch++) {
        await _correctNextBatchAsync(conn);
      }
    });

    var correct = statements.Single(s => s.Query.Contains("wh_integrity_correct_origins(", StringComparison.Ordinal));
    Console.WriteLine($"wh_integrity_correct_origins: {correct.BuffersPerCall} buffers per call over {correct.Calls} calls, bound {pages}");
    await Assert.That(correct.Calls).IsEqualTo(3L).Because("precondition: three batches of received rows were corrected");
    await Assert.That(correct.BuffersPerCall).IsLessThan(pages)
      .Because($"one call reads its batch of {VOLUME_BATCH} rows, never a pass over the event table ({pages} pages)");
    await Assert.That(correct.BuffersPerCall).IsLessThan((long)VOLUME_BATCH)
      .Because("fewer buffers than the batch has rows: no row is looked up on its own");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE origin_service_id = $1", _orders))
      .IsEqualTo((long)VOLUME_ROWS).Because("every received row of a type its origin owns stands");
  }

  [Test]
  public async Task LocalLaneTypes_OnALargeLane_AreReadFromAnIndex_NotTheLaneAsync() {
    await using var conn = await _openAsync();
    const string ownType = "App.Contracts.Local.Made, App.Contracts";
    await _seedLaneAsync(conn, RELAY_TYPE, _relay, VOLUME_ROWS);
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, VOLUME_ROWS);
    await _seedLaneAsync(conn, ownType, origin: null, 10);
    // No local epoch has closed yet, so every local row is above the closed epochs.
    await _executeAsync(conn, """
      INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
      VALUES ('00000000-0000-0000-0000-000000000000', -1, 1000, NOW());
      ANALYZE wh_event_store;
      """);
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    _ = await MisattributedOriginCorrectionStep.LocalLaneTypesAsync(conn, string.Empty, CancellationToken.None);

    List<string> types = [];
    var statements = await StatementWorkProbe.MeasureAsync(conn, async () =>
      types = await MisattributedOriginCorrectionStep.LocalLaneTypesAsync(conn, string.Empty, CancellationToken.None));

    Console.WriteLine($"local lane types: {statements.Select(s => s.BuffersPerCall).DefaultIfEmpty().Max()} buffers per call at most, bound {pages}");
    await Assert.That(types).Contains(ORDERS_TYPE).Because("a local row of the type is in the lane");
    await Assert.That(types).Contains(ownType);
    await Assert.That(statements).IsNotEmpty().Because("precondition: the read was measured");
    await Assert.That(statements.Max(s => s.BuffersPerCall)).IsLessThan(pages)
      .Because($"the lane's types are read from an index, never a pass over the event table ({pages} pages): "
        + string.Join("; ", statements.Select(s => $"{s.BuffersPerCall} {s.Query}")));
  }

  // One window and its correction, as the step runs them, with the received type's owner as the step's map names it.
  private static async Task _correctNextBatchAsync(NpgsqlConnection conn) {
    var (after, through, _) = await _windowAsync(conn, FINGERPRINT, VOLUME_BATCH);
    _ = await _correctAsync(conn, after, through, (ORDERS_TYPE, _orders));
  }

  // Rows written straight to the store in commit order, ten to a stream: received from origin with its positions, or local.
  private static Task _seedLaneAsync(NpgsqlConnection conn, string eventType, Guid? origin, int rows) =>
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
      """, ("type", eventType), ("tenant", TENANT), ("origin", (object?)origin ?? DBNull.Value), ("streams", Math.Max(1, rows / 10)));
}
