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
/// pass over the event table. Each call is metered by its own plan (<see cref="StatementWorkProbe"/>).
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
    await using var elsewhere = await _openAsync();
    await using var sessions = NpgsqlDataSource.Create(ConnectionString);
    var reads = new ConcurrentQueue<long>();
    var services = _services(options, connection: StatementWorkProbe.MeteredSessions(sessions, RETURN_PAGE_STATEMENT, reads));
    var step = new MisattributedOriginCorrectionStep(NullLogger.Instance);

    for (var cycle = 0; cycle < 4; cycle++) {
      NpgsqlConnection.ClearAllPools();
      await _churnTheCatalogAsync(elsewhere);
      _ = await step.CorrectAsync(services, CancellationToken.None);
    }

    await Assert.That(reads.Count).IsEqualTo(4).Because("precondition: every call of the walk was metered");
    Console.WriteLine($"return walk: at most {reads.Max()} buffers a call over {reads.Count} calls, bound {pages}");
    await Assert.That(reads.Max()).IsLessThan(pages)
      .Because($"each call reads one page of the lane and its first hops together, never a pass over the event table ({pages} pages)");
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
    var (atStart, inTheMiddle, atTheEnd) = await _laneWithThreeMisattributedRowsAsync(conn);

    var walk = await _walkTheLaneAsync(conn);

    await Assert.That(walk.Reads.Count).IsEqualTo(walk.Calls).Because("precondition: every call of the walk was metered");
    Console.WriteLine($"return walk: at most {walk.Reads.Max()} buffers a call over {walk.Calls} calls, bound {walk.Pages}");
    await Assert.That(walk.Reads.Max()).IsLessThan(walk.Pages)
      .Because($"every call of the walk reads one page, never a pass over the event table ({walk.Pages} pages)");
    await Assert.That(await _returnCursorAsync(conn))
      .IsEqualTo(await _scalarAsync<long>(conn, "SELECT max(commit_sequence) FROM wh_event_store"))
      .Because($"{walk.Calls} pages of {WALK_BATCH}, one per cycle, read the lane through");
    await Assert.That(walk.Returned).IsEqualTo(3L).Because($"the lane is walked in {walk.Calls} pages of {WALK_BATCH}");
    foreach (var id in new[] { atStart, inTheMiddle, atTheEnd }) {
      await Assert.That((await _originOfAsync(conn, id)).Origin).IsEqualTo(_orders)
        .Because("its first hop names orders, which wrote it, wherever it stands in the lane");
    }
  }

  /// <summary>
  /// The meter sees a walk that reads a pass over the table: with the resume key no longer a condition the commit
  /// sequence index can start from (its page still in commit order, its key a filter), a call reads the lane from its
  /// start up to its page, and the last calls read about the whole table. Proves the bound above fails a walk that really
  /// regresses, and not only on the meter's own terms.
  /// </summary>
  [Test]
  public async Task ReturnWalk_AWalkWhoseKeyIsNotAnIndexCondition_IsMeteredReadingAPassOverTheTableAsync() {
    await using var conn = await _openAsync();
    _ = await _laneWithThreeMisattributedRowsAsync(conn);
    var definition = await _scalarAsync<string>(conn,
      "SELECT pg_get_functiondef('wh_integrity_return_to_writers_page(text[], integer, integer, text)'::regprocedure)");
    const string KEYSET = "WHERE es.commit_sequence > v_after";
    await Assert.That(definition).Contains(KEYSET).Because("precondition: the walk reads its page after the kept key");
    await _executeAsync(conn, definition.Replace(KEYSET, "WHERE es.commit_sequence + 0 > v_after", StringComparison.Ordinal));

    var walk = await _walkTheLaneAsync(conn);

    await Assert.That(walk.Reads.Count).IsEqualTo(walk.Calls).Because("precondition: every call of the walk was metered");
    await Assert.That(walk.Reads.Max()).IsGreaterThanOrEqualTo(walk.Pages)
      .Because("a walk that reads the lane from its start each call reads a pass over the table by its last pages");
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

  /// <summary>
  /// A lane of 20,000 local rows of a type another service owns, three of which orders wrote (at its start, in its
  /// middle and at its end), each with a first hop naming orders.
  /// </summary>
  private static async Task<(Guid AtStart, Guid InTheMiddle, Guid AtTheEnd)> _laneWithThreeMisattributedRowsAsync(NpgsqlConnection conn) {
    await _claimAsync(conn, "app.contracts.orders", _orders, "orders-svc");
    var stream = TrackedGuid.New().Value;
    var atStart = await _storeWrittenByAsync(conn, stream, 1, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 10_000);
    var inTheMiddle = await _storeWrittenByAsync(conn, stream, 2, "orders-svc");
    await _seedLaneAsync(conn, ORDERS_TYPE, origin: null, 10_000);
    var atTheEnd = await _storeWrittenByAsync(conn, stream, 3, "orders-svc");
    return (atStart, inTheMiddle, atTheEnd);
  }

  /// <summary>What a walk of the lane read: the bound, its calls, the rows it returned, and each call's metered reads.</summary>
  private sealed record LaneWalk(long Pages, int Calls, long Returned, IReadOnlyList<long> Reads);

  /// <summary>
  /// Walks the lane through, one page per cycle, as the maintenance cycle drives the step, and meters each call of the
  /// walk by its own plan: the shared buffers each of its statements' nodes over a relation touched itself (its children's
  /// subtracted). Planning, the catalog reads a session makes to reload what an invalidation dropped, and the work of other
  /// sessions are in no plan node, so the meter counts the walk's reads and nothing a shared server adds around them.
  /// Before each cycle the process's pools are cleared and another session churns the catalog, as a suite's schema
  /// initializations and per-test databases do, so the meter is shown to hold under both.
  /// </summary>
  private async Task<LaneWalk> _walkTheLaneAsync(NpgsqlConnection conn) {
    await using var elsewhere = await _openAsync();
    var lane = await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_event_store");
    var pages = await StatementWorkProbe.EventTablePagesAsync(conn);
    var options = new StreamIntegrityOptions { ReattributionBatchSize = WALK_BATCH, MaxReattributionBatchesPerPass = 1 };
    await using var sessions = NpgsqlDataSource.Create(ConnectionString);
    var reads = new ConcurrentQueue<long>();
    var services = _services(options, connection: StatementWorkProbe.MeteredSessions(sessions, RETURN_PAGE_STATEMENT, reads));
    var step = new MisattributedOriginCorrectionStep(NullLogger.Instance);
    var calls = (int)((lane + WALK_BATCH - 1) / WALK_BATCH);
    long returned = 0;
    for (var cycle = 0; cycle < calls; cycle++) {
      NpgsqlConnection.ClearAllPools();
      await _churnTheCatalogAsync(elsewhere);
      returned += (await step.CorrectAsync(services, CancellationToken.None)).ReturnedToWriters;
    }
    return new LaneWalk(pages, calls, returned, [.. reads]);
  }

  /// <summary>The commit sequence the return walk's persisted key stands at (0 before its first call).</summary>
  private static Task<long> _returnCursorAsync(NpgsqlConnection conn) =>
    _scalarAsync<long>(conn,
      "SELECT COALESCE((SELECT split_part(setting_value, '|', 2)::bigint FROM wh_settings WHERE setting_key = $1), 0)",
      RETURN_CURSOR_KEY);

  /// <summary>The commit sequence of the store's <paramref name="position"/>th row in commit order.</summary>
  private static Task<long> _sequenceAtAsync(NpgsqlConnection conn, int position) =>
    _scalarAsync<long>(conn, "SELECT commit_sequence FROM wh_event_store ORDER BY commit_sequence OFFSET $1 LIMIT 1", (long)(position - 1));
}
