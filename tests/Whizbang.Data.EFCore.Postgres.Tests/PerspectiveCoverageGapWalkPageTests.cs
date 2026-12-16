// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the coverage-gap walk reads a bounded page of the store per statement. With no gap to stop it, one statement
/// walked every stream of the store on every audit, reading each stream's events and probing the work items and cursors
/// per event: 644,231 shared buffers per call on a consumer of 200,000 events, a hundred passes over the event table. The
/// walk now visits at most a fixed number of streams per statement and the coordinator runs the next page after the last
/// stream it visited, so one call still covers the whole store (a gap at its very end is still reported on the audit that
/// first sees it) while no statement's work grows with the store.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveCoverageGapSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class PerspectiveCoverageGapWalkPageTests : EFCoreTestBase {
  private const string PERSPECTIVE = "CoverageWalkPagePerspective";
  private const string OTHER_PERSPECTIVE = "CoverageWalkPageOtherPerspective";
  private const string EVENT_TYPE = "Contracts.CoverageWalkPageEvent";
  private const int STREAMS = 20_000;
  private const int PER_STREAM = 10;
  private static readonly TimeSpan _settle = TimeSpan.FromMinutes(60);

  // The walk's statement, as pg_stat_statements keeps it: every page of it, whatever its parameters.
  private const string WALK_STATEMENTS = """
    SELECT COALESCE(SUM(s.calls), 0)::bigint, COALESCE(SUM(s.shared_blks_hit + s.shared_blks_read), 0)::bigint
    FROM pg_stat_statements s
    WHERE s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
      AND s.toplevel AND s.query LIKE '%WITH RECURSIVE walk(%' AND s.query NOT LIKE '%pg_stat_statements%'
    """;

  [Test]
  [Timeout(600_000)]   // a backstop: the seed writes two hundred thousand events
  public async Task CoverageGaps_OnALargeStoreWithNoGap_ReadAtMostAPagePerStatement_NotTheStoreAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _seedCoveredStoreAsync(conn, cancellationToken);
    var pass = await _scalarAsync(conn, "SELECT pg_relation_size('wh_event_store') / current_setting('block_size')::bigint", cancellationToken);
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var (callsBefore, buffersBefore) = await _walkWorkAsync(conn, cancellationToken);
    var gaps = await coordinator.GetPerspectiveCoverageGapsAsync(_settle, 100, cancellationToken);
    var (callsAfter, buffersAfter) = await _walkWorkAsync(conn, cancellationToken);
    var calls = callsAfter - callsBefore;
    var perCall = (buffersAfter - buffersBefore) / Math.Max(1, calls);
    Console.WriteLine($"coverage walk over {STREAMS} streams: {calls} statement(s), {perCall} buffers per statement, one pass {pass}");

    await Assert.That(gaps).IsEmpty().Because("every stream has its cursor: the store has no gap");
    await Assert.That(calls).IsGreaterThan(0L).Because("the walk must have run, or nothing below means anything");
    await Assert.That(perCall).IsLessThan(pass)
      .Because($"one statement of the walk read {perCall} buffers over {calls} statement(s) against one pass over the event "
        + $"table of {pass}: a statement reads its page of streams, never the store (#3087)");
  }

  [Test]
  public async Task CoverageGaps_AGapPastManyPagesOfCoveredStreams_IsFoundByTheSameCallAsync(CancellationToken cancellationToken) {
    // The bound is per statement, not per audit: a call keeps walking page after page until it has its report cap or the
    // store's end, so a gap is still reported by the first audit that walks it, however far into the store it sits.
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, cancellationToken);
    await _executeAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', '{EVENT_TYPE}', 1, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, 2000)) s
      WHERE s.stream_id <> 'ffffffff-ffff-ffff-ffff-ffffffffffff';
      {_cursorsForEveryStream}
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      VALUES (gen_random_uuid(), 'ffffffff-ffff-ffff-ffff-ffffffffffff', 'ffffffff-ffff-ffff-ffff-ffffffffffff', 'Bulk',
              '{EVENT_TYPE}', 1, NOW() - INTERVAL '3 days', nextval('wh_commit_seq'));
      ANALYZE wh_event_store;
      """, cancellationToken);
    await using var ctx = CreateDbContext();

    var gaps = await _coordinator(ctx).GetPerspectiveCoverageGapsAsync(_settle, 100, cancellationToken);

    await Assert.That(gaps.Select(g => (g.StreamId, g.PerspectiveName)).ToList())
      .IsEquivalentTo([(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), PERSPECTIVE)])
      .Because("the last stream of the store is uncovered; one call walks every page before it to report it");
  }

  [Test]
  public async Task CoverageGaps_WalkedOneStreamPerQuery_NameEveryGapOnceInTheWalksOrderAsync(CancellationToken cancellationToken) {
    // Pages of one stream, a report cap that fills in the middle of a stream, and covered streams between the gaps: the
    // pages still name every gap once, in the order one unbounded walk names them.
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, cancellationToken);
    await _executeAsync(conn, $"""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES ('{EVENT_TYPE}', '{EVENT_TYPE}', 'perspective', '{OTHER_PERSPECTIVE}', 'svc-coverage-walk-page');
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', '{EVENT_TYPE}', 1, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, 8)) s;
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT ranked.stream_id, p.name, ranked.event_id, 0, NOW()
      FROM (SELECT es.stream_id, es.event_id, row_number() OVER (ORDER BY es.stream_id) AS n FROM wh_event_store es) ranked
      CROSS JOIN (VALUES ('{PERSPECTIVE}'), ('{OTHER_PERSPECTIVE}')) AS p(name)
      WHERE ranked.n % 2 = 0;
      """, cancellationToken);
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    var everyGap = await coordinator.GetPerspectiveCoverageGapsAsync(_settle, 100, cancellationToken);
    var paged = new List<PerspectiveCoverageGap>();
    PerspectiveCoverageGap? after = null;
    for (var page = 0; page < 10; page++) {
      var gaps = await coordinator.GetPerspectiveCoverageGapsAsync(_settle, 3, after, 1, cancellationToken);
      paged.AddRange(gaps);
      if (gaps.Count < 3) {
        break;
      }
      after = gaps[^1];
    }

    await Assert.That(everyGap.Count).IsEqualTo(8).Because("four uncovered streams, each owed to two perspectives");
    await Assert.That(paged.ConvertAll(g => $"{g.StreamId}:{g.PerspectiveName}"))
      .IsEquivalentTo(everyGap.Select(g => $"{g.StreamId}:{g.PerspectiveName}").ToList(), TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each query starts after the last stream the previous one visited, and each call after its previous call's " +
               "last gap: every gap is named once, in the walk's order");
  }

  [Test]
  public async Task TheWalksDefaultPage_IsTheOptionsDefaultAsync() {
    await Assert.That(new StreamIntegrityOptions().MaxCoverageWalkStreamsPerQuery)
      .IsEqualTo(PerspectiveCoverageGapSql.DEFAULT_STREAMS_PER_STATEMENT)
      .Because("a caller that names no page size walks the pages the audit's default asks for");
  }

  // ---------------------------------------------------------------------------------------------

  private static string _cursorsForEveryStream => $"""
    INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
    SELECT DISTINCT ON (es.stream_id) es.stream_id, '{PERSPECTIVE}', es.event_id, 0, NOW()
    FROM wh_event_store es
    ORDER BY es.stream_id, es.version DESC;
    """;

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    return conn;
  }

  private static Task _associateAsync(NpgsqlConnection conn, CancellationToken cancellationToken) =>
    _executeAsync(conn, $"""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES ('{EVENT_TYPE}', '{EVENT_TYPE}', 'perspective', '{PERSPECTIVE}', 'svc-coverage-walk-page')
      ON CONFLICT DO NOTHING
      """, cancellationToken);

  /// <summary>
  /// Twenty thousand streams of ten settled, stamped events each, every one folded by the perspective: the shape of the
  /// production-volume cell's consumer store.
  /// </summary>
  private static async Task _seedCoveredStoreAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await _associateAsync(conn, cancellationToken);
    await _executeAsync(conn, $"""
      CREATE EXTENSION IF NOT EXISTS pg_stat_statements;
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence)
      SELECT gen_random_uuid(), s.stream_id, s.stream_id, 'Bulk', '{EVENT_TYPE}', v.version, NOW() - INTERVAL '3 days', nextval('wh_commit_seq')
      FROM (SELECT gen_random_uuid() AS stream_id FROM generate_series(1, {STREAMS})) s
      CROSS JOIN generate_series(1, {PER_STREAM}) AS v(version)
      ORDER BY s.stream_id, v.version;
      {_cursorsForEveryStream}
      ANALYZE wh_event_store;
      ANALYZE wh_perspective_cursors;
      """, cancellationToken);
  }

  private static async Task<(long Calls, long Buffers)> _walkWorkAsync(NpgsqlConnection conn, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(WALK_STATEMENTS, conn);
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    await reader.ReadAsync(cancellationToken);
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 600 };
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, conn);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
  }
}
