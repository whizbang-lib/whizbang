// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: the return of other services' events from the local lane is a repair of history written before the
/// misattribution fix, so it is a resumable walk: each call reads one bounded page of the store's commit order from a
/// persisted resume key, evaluates the page's first hops together, and at the lane's end parks at the high-water, after
/// which a call reads only the rows written since. At production volume (the volume cell) one call read ten batches of
/// the lane and looked up each local row's first hop on its own, about 800,000 buffers per call against a bound of one
/// pass over the event table.
/// </summary>
public partial class MisattributedOriginCorrectionSqlTests {
  private const string RETURN_CURSOR_KEY = "integrity_returned_to_writers_cursor";
  private const string RETURN_PAGE_STATEMENT = "wh_integrity_return_to_writers_page(";
  private const int RETURN_WALK_LANE = 80_000;
  private const int WALK_BATCH = 1_000;

  [Test]
  public async Task ReturnWalk_OnALargeLocalLaneTheOriginWroteNoneOf_ReadsOnePagePerCall_UnderAPassOverTheTableAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    // The cell's shape: the owner's events received with their positions, then a local lane of the owner's type that the
    // owner wrote none of: most rows carry no body, every twentieth one a first hop naming this service.
    await _seedLaneAsync(conn, ORDERS_TYPE, _orders, 2_000);
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, RETURN_WALK_LANE);
    await _writtenHereBodiesAsync(conn, every: 20);
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    var options = new StreamIntegrityOptions { MaxReattributionBatchesPerPass = 1 };
    var services = _services(options);
    var step = new MisattributedOriginCorrectionStep(NullLogger.Instance);
    _ = await step.CorrectAsync(services, CancellationToken.None);   // the session's first call plans its statements

    var statements = await StatementWorkProbe.MeasureAsync(conn, async () => {
      for (var cycle = 0; cycle < 3; cycle++) {
        _ = await step.CorrectAsync(services, CancellationToken.None);
      }
    });

    var page = statements.Single(s => s.Query.Contains(RETURN_PAGE_STATEMENT, StringComparison.Ordinal));
    Console.WriteLine($"return page: {page.BuffersPerCall} buffers per call over {page.Calls} calls, bound {pages}");
    await Assert.That(page.BuffersPerCall).IsLessThan(pages)
      .Because($"one call reads one page of the lane and its first hops together, never a pass over the event table ({pages} pages)");
    await Assert.That(await _returnCursorAsync(conn)).IsEqualTo(await _sequenceAtAsync(conn, 4 * options.ReattributionBatchSize))
      .Because("each call reads one batch of the commit order and the key moves by exactly that page");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store WHERE origin_service_id IS NULL"))
      .IsEqualTo((long)RETURN_WALK_LANE).Because("nothing in the lane was written by the origin, so nothing moved");
  }

  [Test]
  public async Task ReturnWalk_ResumesWhereItStopped_AcrossCallsAndANewStepAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 20_000);
    var options = new StreamIntegrityOptions { ReattributionBatchSize = WALK_BATCH, MaxReattributionBatchesPerPass = 1 };
    var first = new MisattributedOriginCorrectionStep(NullLogger.Instance);

    _ = await first.CorrectAsync(_services(options), CancellationToken.None);
    await Assert.That(await _returnCursorAsync(conn)).IsEqualTo(await _sequenceAtAsync(conn, WALK_BATCH))
      .Because("the first call reads one page and keeps where it stopped");
    _ = await first.CorrectAsync(_services(options), CancellationToken.None);
    await Assert.That(await _returnCursorAsync(conn)).IsEqualTo(await _sequenceAtAsync(conn, 2 * WALK_BATCH))
      .Because("the next call resumes there");

    // A restart: every pooled session gone and a new step over new services, as a new process builds them.
    NpgsqlConnection.ClearAllPools();
    var restarted = new MisattributedOriginCorrectionStep(NullLogger.Instance);
    _ = await restarted.CorrectAsync(_services(options), CancellationToken.None);

    await Assert.That(await _returnCursorAsync(conn)).IsEqualTo(await _sequenceAtAsync(conn, 3 * WALK_BATCH))
      .Because("the resume key is persisted: a restarted process goes on from it, never from the lane's start");
  }

  [Test]
  public async Task ReturnWalk_AMisattributedRowAnywhereInTheLane_IsReturnedWithinOnePassOfPagesAsync() {
    await using var conn = await _openAsync();
    await using var elsewhere = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    var stream = TrackedGuid.New().Value;
    var atStart = await _storeWrittenByAsync(conn, stream, 1, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 10_000);
    var inTheMiddle = await _storeWrittenByAsync(conn, stream, 2, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 10_000);
    var atTheEnd = await _storeWrittenByAsync(conn, stream, 3, "orders-svc");
    var lane = await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store");
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    var options = new StreamIntegrityOptions { ReattributionBatchSize = WALK_BATCH, MaxReattributionBatchesPerPass = 1 };
    // The step's sessions come from a data source of the test's own, as a running service's sessions outlive a schema
    // initialization in another process. A pool clear in this process (any schema initialization in the suite calls
    // NpgsqlConnection.ClearAllPools()) reaches only the pools connection strings make, so the calls measured below run on
    // the session the first call planned, and the bound counts the walk's reads, never a new session's one-time catalog
    // and plan loading (about 490 buffers for a page, 1,400 for a first move).
    await using var sessions = NpgsqlDataSource.Create(ConnectionString);
    var backends = new ConcurrentBag<int>();
    var services = _services(options, connection: _sessionsOf(sessions, backends));
    var step = new MisattributedOriginCorrectionStep(NullLogger.Instance);
    var calls = (int)((lane + WALK_BATCH - 1) / WALK_BATCH);
    // The first call plans the walk's statements on the step's session and reads the lane's first page; the cell runs warm.
    var returned = (await step.CorrectAsync(services, CancellationToken.None)).ReturnedToWriters;
    var planned = backends.ToHashSet();
    backends.Clear();

    var statements = await StatementWorkProbe.MeasureAsync(conn, async () => {
      for (var cycle = 1; cycle < calls; cycle++) {
        // Every pooled session the process's connection strings made gone, as a schema initialization anywhere in the
        // process leaves them.
        NpgsqlConnection.ClearAllPools();
        await _churnTheCatalogAsync(elsewhere);
        returned += (await step.CorrectAsync(services, CancellationToken.None)).ReturnedToWriters;
      }
    });

    await Assert.That(backends.ToHashSet().IsSubsetOf(planned)).IsTrue()
      .Because("precondition: every measured call ran on a session the first call planned, whatever cleared the process's pools");
    var page = statements.Single(s => s.Query.Contains(RETURN_PAGE_STATEMENT, StringComparison.Ordinal));
    Console.WriteLine($"return page: {page.BuffersPerCall} buffers per call over {page.Calls} calls, bound {pages}");
    await Assert.That(page.BuffersPerCall).IsLessThan(pages)
      .Because($"every call of the walk reads one page, never a pass over the event table ({pages} pages)");
    await Assert.That(await _returnCursorAsync(conn))
      .IsEqualTo(await _scalarAsync<long>(conn, "SELECT max(commit_sequence) FROM wh_event_store"))
      .Because($"{calls} pages of {WALK_BATCH}, one per cycle, read the lane through");
    await Assert.That(returned).IsEqualTo(3L).Because($"a lane of {lane} rows is walked in {calls} pages of {WALK_BATCH}");
    foreach (var id in new[] { atStart, inTheMiddle, atTheEnd }) {
      await Assert.That((await _originOfAsync(conn, id)).Origin).IsEqualTo(_orders)
        .Because("its first hop names orders, which wrote it, wherever it stands in the lane");
    }
  }

  [Test]
  public async Task ReturnWalk_ParkedAtTheLanesEnd_ReadsOnlyTheRowsWrittenSinceAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 5_000);
    var options = new StreamIntegrityOptions { ReattributionBatchSize = WALK_BATCH };
    var services = _services(options);
    var step = new MisattributedOriginCorrectionStep(NullLogger.Instance);
    _ = await step.CorrectAsync(services, CancellationToken.None);
    var parkedAt = await _returnCursorAsync(conn);
    await Assert.That(parkedAt).IsEqualTo(await _scalarAsync<long>(conn, "SELECT max(commit_sequence) FROM wh_event_store"))
      .Because("precondition: one cycle's budget reads the lane through and parks at its high-water");

    // A row written after the walk parked is read by the next cycle, and only it.
    var late = await _storeWrittenByAsync(conn, TrackedGuid.New().Value, 1, "orders-svc");
    var next = await step.CorrectAsync(services, CancellationToken.None);
    await Assert.That(next.ReturnedToWriters).IsEqualTo(1L).Because("a parked walk still reads what is written above its key");
    await Assert.That((await _originOfAsync(conn, late)).Origin).IsEqualTo(_orders);

    var idle = await step.CorrectAsync(services, CancellationToken.None);
    await Assert.That((idle.ReturnedToWriters, await _returnCursorAsync(conn)))
      .IsEqualTo((0L, await _scalarAsync<long>(conn, "SELECT max(commit_sequence) FROM wh_event_store")))
      .Because("with nothing written since, a parked cycle reads nothing and stays at the high-water");

    for (var version = 2; version <= 4; version++) {
      _ = await _storeAsync(conn, TrackedGuid.New().Value, version, ORDERS_TYPE, origin: null, originSequence: null);
    }
    var fingerprint = await _scalarAsync<string>(conn,
      "SELECT split_part(setting_value, '|', 1) FROM wh_settings WHERE setting_key = $1", RETURN_CURSOR_KEY);
    var plans = await _plansAsync(conn, () => _executeAsync(conn,
      "SELECT * FROM wh_integrity_return_to_writers_page(ARRAY[@type], @limit, @limit, @fingerprint)",
      ("type", ORDERS_TYPE), ("limit", WALK_BATCH), ("fingerprint", fingerprint)));
    await Assert.That(plans.Where(p => p.Relation == "wh_event_store").Max(p => p.RowsReturned)).IsEqualTo(3L)
      .Because("parked, a call reads only the three rows written since, never the lane below its key");
  }

  [Test]
  public async Task ReturnWalk_WithNoTypeAnotherServiceOwns_ReadsNoPageAsync() {
    await using var conn = await _openAsync();
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    var own = await _storeAsync(conn, TrackedGuid.New().Value, 1, "App.Contracts.Local.Made, App.Contracts", origin: null, originSequence: null);
    await _executeAsync(conn, """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      VALUES (@id, '{}'::jsonb, jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', 'orders-svc')))))
      """, ("id", own));

    var result = await new MisattributedOriginCorrectionStep(NullLogger.Instance)
      .CorrectAsync(_services(new StreamIntegrityOptions()), CancellationToken.None);

    await Assert.That(result.ReturnedToWriters).IsEqualTo(0L);
    await Assert.That((await _originOfAsync(conn, own)).Origin).IsNull()
      .Because("no other service owns its type, so the walk has nothing it may move");
    await Assert.That(await _returnCursorAsync(conn)).IsEqualTo(0L).Because("with no type to look among, no page is read");
  }

  /// <summary>Gives every <paramref name="every"/>th local row a body whose first hop names this service.</summary>
  private static Task _writtenHereBodiesAsync(NpgsqlConnection conn, int every) =>
    _executeAsync(conn, """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      SELECT es.event_id, '{}'::jsonb,
             jsonb_build_object('Hops', jsonb_build_array(jsonb_build_object('si', jsonb_build_object('sn', 'this-svc'))))
      FROM wh_event_store es
      WHERE es.origin_service_id IS NULL AND es.commit_sequence % @every = 0;
      ANALYZE wh_event_store;
      ANALYZE wh_event_body;
      """, ("every", (long)every));

  /// <summary>
  /// Catalog changes on another session, as the other databases on a shared server make them (a suite creates and drops
  /// a database per test): enough invalidations that every idle session's catalog caches are reset, so its next statement
  /// reloads the catalog entries and plans it uses before it reads a row.
  /// </summary>
  private static Task _churnTheCatalogAsync(NpgsqlConnection elsewhere) =>
    _executeAsync(elsewhere, """
      DO $$
      BEGIN
        FOR i IN 1..600 LOOP
          EXECUTE 'CREATE TEMP TABLE return_walk_churn (x int)';
          EXECUTE 'DROP TABLE return_walk_churn';
        END LOOP;
      END $$;
      """);

  /// <summary>The step's sessions from <paramref name="sessions"/>, each one's backend process recorded in <paramref name="backends"/>.</summary>
  private static PostgresArchiveConnection _sessionsOf(NpgsqlDataSource sessions, ConcurrentBag<int> backends) =>
    new(async ct => {
      var connection = await sessions.OpenConnectionAsync(ct);
      backends.Add(connection.ProcessID);
      return connection;
    }, "public");

  /// <summary>The commit sequence the return walk's persisted key stands at (0 before its first call).</summary>
  private static Task<long> _returnCursorAsync(NpgsqlConnection conn) =>
    _scalarAsync<long>(conn,
      "SELECT COALESCE((SELECT split_part(setting_value, '|', 2)::bigint FROM wh_settings WHERE setting_key = $1), 0)",
      RETURN_CURSOR_KEY);

  /// <summary>The commit sequence of the store's <paramref name="position"/>th row in commit order.</summary>
  private static Task<long> _sequenceAtAsync(NpgsqlConnection conn, int position) =>
    _scalarAsync<long>(conn, "SELECT commit_sequence FROM wh_event_store ORDER BY commit_sequence OFFSET $1 LIMIT 1", (long)(position - 1));
}
