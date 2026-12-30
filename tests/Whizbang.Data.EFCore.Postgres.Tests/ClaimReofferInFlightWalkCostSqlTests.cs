// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Performance;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the claim's re-offer walk reads when the streams it passes over are in flight (#3218): one probe per held
/// stream, in flight or not, never a read of every held row of a stream whose drain is running.
/// </summary>
/// <remarks>
/// <para>
/// A claim does not re-offer a stream whose drain, rewind or dispatch is in flight on its instance (#3194). The streams
/// in flight are the deep ones: under a bulk import a stream's drain is running because the stream holds a backlog. 1486
/// tested the in-flight list inside the walk's per-step probe, where it is no index condition, so a step that met an
/// in-flight stream read its held rows one by one until it reached the next stream: a claim read in proportion to the
/// in-flight backlog, the cost #1461 had removed. The walk is one probe per stream only while the probe is what it was;
/// the in-flight streams are dropped where the walk's results are selected.
/// </para>
/// <para>
/// Each re-offer is measured in rows read (<see cref="RowsRead"/>, on a database this test alone uses) over the same
/// streams twice: in-flight streams <see cref="DEPTH"/> held rows deep, then four times as deep. A walk priced by the
/// streams reads the same either way; one priced by the held rows reads four times as much of the in-flight backlog.
/// Every row is held under a live lease from the fill, so the claim acquires nothing and leaves nothing dead, and the
/// batch is larger than the streams held, so each walk enumerates every stream and where it starts does not matter.
/// </para>
/// </remarks>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1500_AClaimPassesOverAStreamInFlightInOneProbe.sql</code-under-test>
[Category("Shard5")]
[Category("Integration")]
[Category("Performance")]
[NotInParallel] // A measurement: runs alone so it measures the code, not its neighbors.
public class ClaimReofferInFlightWalkCostSqlTests : EFCoreTestBase {
  /// <summary>Held streams not in flight, one row each: what the claim re-offers.</summary>
  private const int IDLE_STREAMS = 100;

  /// <summary>Held streams in flight: what the claim passes over.</summary>
  private const int IN_FLIGHT_STREAMS = 25;

  /// <summary>Held rows on each in-flight stream in the shallower measurement.</summary>
  private const int DEPTH = 40;

  /// <summary>
  /// Rows a re-offer claim may read per held stream: the walk's probe, the watermark's lease probe and its event-store
  /// lookup, with room for the guards and the lane probes, which read a few entries per claim.
  /// </summary>
  private const int ROWS_PER_HELD_STREAM = 6;

  private static readonly Guid _instance = new("00000000-0000-0000-0000-000000003218");

  /// <summary>Where every re-offer walk starts; the batch covers every stream, so it changes nothing but is fixed anyway.</summary>
  private const string WALK_SEED = "00000000-0000-0000-0000-000000003218";

  /// <summary>The tables the claim reads or writes in these measurements.</summary>
  private static readonly string[] _measuredTables = [
    "wh_perspective_events", "wh_inbox_state", "wh_inbox", "wh_active_streams", "wh_event_store", "wh_event_body",
  ];

  [Test]
  [Arguments("force_custom_plan")]
  [Arguments("force_generic_plan")]
  [Timeout(600000)]
  public async Task PerspectiveReOffer_PassingOverDeepStreamsInFlight_ReadsOneProbePerStream_NotEveryHeldRowAsync(
      string planMode, CancellationToken cancellationToken) {
    await _assertPricedByTheStreamsAsync(planMode, "perspective_stream", _fillPerspectiveAsync, cancellationToken);
  }

  [Test]
  [Arguments("force_custom_plan")]
  [Arguments("force_generic_plan")]
  [Timeout(600000)]
  public async Task InboxReOffer_PassingOverDeepStreamsInFlight_ReadsOneProbePerStream_NotEveryHeldRowAsync(
      string planMode, CancellationToken cancellationToken) {
    await _assertPricedByTheStreamsAsync(planMode, "inbox", _fillInboxAsync, cancellationToken);
  }

  /// <summary>
  /// Measures the re-offer with the in-flight streams <see cref="DEPTH"/> rows deep and four times as deep, and requires
  /// the deeper to read no more than the shallower plus one row per in-flight stream, and no more than
  /// <see cref="ROWS_PER_HELD_STREAM"/> rows per stream held.
  /// </summary>
  private async Task _assertPricedByTheStreamsAsync(
      string planMode, string source, Func<NpgsqlConnection, int, CancellationToken, Task> fill,
      CancellationToken cancellationToken) {
    await _prepareAsync(cancellationToken);

    var shallow = await _measureAsync(planMode, source, DEPTH, fill, cancellationToken);
    var deep = await _measureAsync(planMode, source, 4 * DEPTH, fill, cancellationToken);
    var story = $"in-flight streams {DEPTH} rows deep: {shallow}; {4 * DEPTH} rows deep: {deep}";
    Console.WriteLine($"MEASURE {source} {planMode} {story}");

    await Assert.That(deep.Total).IsLessThanOrEqualTo(shallow.Total + IN_FLIGHT_STREAMS)
      .Because($"a stream in flight costs the walk one probe however many rows it holds ({source}, {planMode}): {story}");
    await Assert.That(deep.Total).IsLessThanOrEqualTo((long)ROWS_PER_HELD_STREAM * (IDLE_STREAMS + IN_FLIGHT_STREAMS))
      .Because($"the walk reads one probe per held stream ({source}, {planMode}): {story}");
  }

  /// <summary>
  /// Registers the instance, builds the indexes the maintenance step builds before the first poll, and turns autovacuum
  /// off on the measured tables, so no analyze moves the plans between the two measurements.
  /// </summary>
  private async Task _prepareAsync(CancellationToken cancellationToken) {
    await using var setup = new NpgsqlConnection(ConnectionString);
    await setup.OpenAsync(cancellationToken);
    await HeldHorizon.DisableAutovacuumAsync(setup, _measuredTables, cancellationToken);
    await _executeAsync(setup, $$"""
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES ('{{_instance}}', 'perf', 'perf-host', 1, NOW(), NOW(), '{}'::jsonb)
      """, cancellationToken);
    // As the maintenance step builds them after the migrations, before the first poll.
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table == "wh_inbox_state")) {
      _ = await ConcurrentIndexBuild.EnsureAsync(setup, "public", index, 300, cancellationToken: cancellationToken);
    }
  }

  /// <summary>
  /// Empties the queues, fills <see cref="IDLE_STREAMS"/> held streams of one row and <see cref="IN_FLIGHT_STREAMS"/>
  /// held streams of <paramref name="depth"/> rows, every lease live, analyzes them, and measures one claim on a fresh
  /// connection in <paramref name="planMode"/> that names the deep streams in flight.
  /// </summary>
  private async Task<RowsReadResult> _measureAsync(
      string planMode, string source, int depth, Func<NpgsqlConnection, int, CancellationToken, Task> fill,
      CancellationToken cancellationToken) {
    await using (var setup = new NpgsqlConnection(ConnectionString)) {
      await setup.OpenAsync(cancellationToken);
      await _executeAsync(setup, "TRUNCATE wh_perspective_events, wh_inbox_state, wh_inbox, wh_active_streams, wh_event_store, wh_event_body CASCADE", cancellationToken);
      await fill(setup, depth, cancellationToken);
      await _executeAsync(setup, "VACUUM ANALYZE wh_perspective_events, wh_inbox_state, wh_inbox, wh_active_streams, wh_event_store, wh_event_body", cancellationToken);
    }
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _executeAsync(conn, $"SET plan_cache_mode = {planMode}", cancellationToken);
    List<Guid> offered = [];
    var read = await RowsRead.MeasureAsync(
      conn, async () => offered = await _claimAsync(conn, source, cancellationToken), commit: true, cancellationToken);

    await Assert.That(offered.Count).IsEqualTo(IDLE_STREAMS)
      .Because($"the claim re-offers every held stream not in flight ({source}), or it measured nothing");
    await Assert.That(offered.Intersect(_inFlight()).ToList()).IsEmpty()
      .Because($"a stream in flight is not re-offered ({source})");
    return read;
  }

  /// <summary>The deep streams, which every measured claim names in flight.</summary>
  private static Guid[] _inFlight() =>
    [.. Enumerable.Range(1, IN_FLIGHT_STREAMS).Select(n => _md5Guid($"inflight-walk-deep-stream-{n}"))];

  /// <summary>The uuid PostgreSQL's <c>md5(text)::uuid</c> makes of <paramref name="text"/>.</summary>
  private static Guid _md5Guid(string text) {
#pragma warning disable CA5351 // Not a security use: the fill derives its ids with md5 in SQL, and the test names the same ids.
    var hex = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351
    return Guid.Parse(hex);
  }

  /// <summary>
  /// One claim with a batch larger than the streams held, its walks started at <see cref="WALK_SEED"/>, naming the deep
  /// streams in flight for <paramref name="source"/>; returns the streams of <paramref name="source"/> it re-offered.
  /// </summary>
  private static async Task<List<Guid>> _claimAsync(NpgsqlConnection conn, string source, CancellationToken cancellationToken) {
    await using var claim = conn.CreateCommand();
    claim.CommandTimeout = 300;
    claim.CommandText = $"""
      SET whizbang.claim_walk_seed = '{WALK_SEED}';
      SELECT work_stream_id FROM claim_work(
        p_instance_id => @instance, p_service_name => 'perf', p_host_name => 'perf-host', p_process_id => 1,
        p_max_streams => @streams, p_partition_count => 10000, p_lease_seconds => 300, p_max_rows => @streams,
        p_drain_stores => TRUE,
        p_in_flight_inbox_streams => @in_flight_inbox,
        p_in_flight_perspective_streams => @in_flight_perspective)
      WHERE source = @source
      """;
    claim.Parameters.AddWithValue(nameof(source), source);
    claim.Parameters.AddWithValue("instance", _instance);
    claim.Parameters.AddWithValue("streams", 2 * (IDLE_STREAMS + IN_FLIGHT_STREAMS));
    var inFlight = _inFlight();
    claim.Parameters.AddWithValue("in_flight_inbox", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      source == "inbox" ? inFlight : DBNull.Value);
    claim.Parameters.AddWithValue("in_flight_perspective", NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      source == "perspective_stream" ? inFlight : DBNull.Value);
    List<Guid> offered = [];
    await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      offered.Add(reader.GetGuid(0));
    }
    return offered;
  }

  /// <summary>
  /// The held perspective work: one stored event on each idle stream and <paramref name="depth"/> on each in-flight
  /// stream, every work row leased to the instance under a live lease, and each stream's ledger row.
  /// </summary>
  private static Task _fillPerspectiveAsync(NpgsqlConnection conn, int depth, CancellationToken cancellationToken) =>
    _executeAsync(conn, """
      WITH streams AS MATERIALIZED (
        SELECT md5('inflight-walk-idle-stream-' || n)::uuid AS stream_id, 1 AS rows_held, n FROM generate_series(1, @idle) n
        UNION ALL
        SELECT md5('inflight-walk-deep-stream-' || n)::uuid, @depth, @idle + n FROM generate_series(1, @in_flight) n
      ),
      s AS MATERIALIZED (
        SELECT st.stream_id, md5('inflight-walk-event-' || st.n || '-' || k)::uuid AS event_id, k AS version,
               (st.n * 100000) + k AS seq
        FROM streams st CROSS JOIN LATERAL generate_series(1, st.rows_held) k
      ),
      es AS (
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
                                    created_at, flags, commit_sequence)
        SELECT event_id, stream_id, stream_id, 'perf', 'Perf.OrderCreated, Perf', NULL, version, NOW(), 0, seq FROM s
        RETURNING 1
      ),
      eb AS (
        INSERT INTO wh_event_body (event_id, event_data, metadata)
        SELECT event_id, '{"Amount":1}'::jsonb, '{"Hops":[]}'::jsonb FROM s
        RETURNING 1
      ),
      pe AS (
        INSERT INTO wh_perspective_events (stream_id, perspective_name, event_id, instance_id, lease_expiry,
                                           partition_number, status, priority, created_at)
        SELECT stream_id, 'Perf.OrderPerspective', event_id, @instance, NOW() + INTERVAL '1 hour',
               compute_partition(stream_id, 10000), 1, 150, NOW()
        FROM s
        RETURNING 1
      )
      INSERT INTO wh_active_streams (stream_id, partition_number, assigned_instance_id, created_at, last_activity_at)
      SELECT stream_id, compute_partition(stream_id, 10000), @instance, NOW(), NOW() FROM streams
      """, depth, cancellationToken);

  /// <summary>
  /// The held inbox work: one command on each idle stream and <paramref name="depth"/> on each in-flight stream, every
  /// row held by the instance under a live lease, never tried.
  /// </summary>
  private static Task _fillInboxAsync(NpgsqlConnection conn, int depth, CancellationToken cancellationToken) =>
    _executeAsync(conn, """
      WITH streams AS MATERIALIZED (
        SELECT md5('inflight-walk-idle-stream-' || n)::uuid AS stream_id, 1 AS rows_held, n FROM generate_series(1, @idle) n
        UNION ALL
        SELECT md5('inflight-walk-deep-stream-' || n)::uuid, @depth, @idle + n FROM generate_series(1, @in_flight) n
      ),
      inserted AS (
        INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
        SELECT md5('inflight-walk-message-' || st.n || '-' || k)::uuid, 'TestHandler', 'TestCommand', '{}', '{}',
               NOW() - INTERVAL '2 hours' + (((st.n * 100000) + k) * INTERVAL '1 microsecond'), st.stream_id, FALSE, 150
        FROM streams st CROSS JOIN LATERAL generate_series(1, st.rows_held) k
        RETURNING message_id, stream_id, received_at
      )
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, instance_id, lease_expiry)
      SELECT i.message_id, i.stream_id, i.received_at, 150, FALSE, 0, 0, compute_partition(i.stream_id, 10000),
             @instance, NOW() + INTERVAL '1 hour'
      FROM inserted i
      """, depth, cancellationToken);

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandTimeout = 300;
    cmd.CommandText = sql;
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>Runs a fill whose in-flight streams hold <paramref name="depth"/> rows each.</summary>
  private static async Task _executeAsync(NpgsqlConnection conn, string sql, int depth, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandTimeout = 300;
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("idle", IDLE_STREAMS);
    cmd.Parameters.AddWithValue("in_flight", IN_FLIGHT_STREAMS);
    cmd.Parameters.AddWithValue(nameof(depth), depth);
    cmd.Parameters.AddWithValue("instance", _instance);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
  }
}
