// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// What the stream lifecycle ledger (#1732) adds to the outbox emit chain, the hottest write path: the same batches run
/// through the chain with the ledger upsert (migration 260) and through the chain as migration 216 defined it, on the
/// same database, alternating round by round so neither side runs on a warmer cache or a larger store.
/// </summary>
/// <remarks>
/// <para>
/// Two batch shapes, both 500 events: 50 streams that already have ledger rows taking 10 events each (the upsert
/// updates), and 500 new streams taking one event each (the upsert inserts). A perspective subscribes to the event, so
/// the chain does its whole job. Blocks are counted per table over the call (the ledger's are attributable to it alone);
/// the server's execution time from <c>EXPLAIN ANALYZE</c> is reported beside them and gates nothing.
/// </para>
/// <para>
/// The ceilings are design properties: the ledger writes one row per stream per batch, every update of a stream that
/// already has a row is heap-only even when the batch rewrites every row on the row's page, and the ledger's own blocks
/// are a few per stream, whatever the events carry. "A few" is measured: a descent of the ledger's key (one block per
/// level of <c>wh_stream_lifecycle_pkey</c>) and four more for the row, per stream, plus at most one block per batch. The key gains a
/// level as the ledger grows, so the ceiling is derived from the depth the key has when the batch runs, read with
/// <c>pageinspect</c>; a ceiling fixed at 6 per stream was measured on a one-level key and left no room at all once the
/// scenario's own inserts gave it a second (#2037 follow-up, a round at 301 against 300).
/// </para>
/// <para>
/// Autovacuum is kept off every measured table, and a run in which any vacuum or analyze touched one fails. A vacuum
/// changes the count in two ways (its own reads, charged to whichever window its counters are flushed in, and the
/// visibility-map read an update of an all-visible page adds); <see cref="LedgerBlocks_FollowTheKeysDepth_AndMoveWithVacuumAsync"/>
/// shows both. Measured (three alternating rounds, medians): existing streams
/// 31,921 blocks and 58.2 ms before, 32,186 blocks (250 of them the ledger's) and 61.0 ms after; new streams 33,298 blocks
/// and 56.8 ms before, 36,278 blocks (3,040 the ledger's) and 66.0 ms after.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/stream-end-of-life#what-it-costs</docs>
[Category("Benchmark")]
[NotInParallel] // A measurement: runs alone so it measures the code, not its neighbors.
[Category("Performance")]
public class StreamLifecycleEmitCostScenarioTests : EFCoreTestBase {
  /// <summary>
  /// Waits for no older snapshot to see the rows before each vacuum, which is a wait on the server's cleanup horizon, so
  /// it needs a horizon no other test holds (#3257).
  /// </summary>
  protected internal override bool UsesTheCleanupHorizonServer => true;

  private const int EVENTS = 500;
  private const int WARM_STREAMS = 50;
  private const int ROUNDS = 3;
  private const string EVENT_TYPE = "Perf.Ledger.SomethingHappened, Perf.Ledger";
  private const string FUNCTION_START = "CREATE OR REPLACE FUNCTION public._emit_event_store_chain(";
  private const string FUNCTION_END = "$$ LANGUAGE plpgsql;";

  private static readonly string[] _tables = [
    "wh_outbox", "wh_event_store", "wh_event_body", "wh_stream_digests", "wh_perspective_events", "wh_stream_lifecycle",
  ];

  private static readonly DateTimeOffset _now = new(2026, 10, 29, 14, 5, 0, TimeSpan.Zero);

  [Test]
  [Timeout(1800000)]
  public async Task EmitChain_WithAndWithoutTheLedger_ReportAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    var recorder = new WorkCostRecorder(ConnectionString);
    var report = new PerformanceBaseline.Report(PerformanceBaseline.Load(PerformanceBaseline.DefaultPath),
      "Outbox emit chain, with and without the stream lifecycle ledger");
    var withLedger = _chainAsMigrationDefinedIt("260_");
    var withoutLedger = _chainAsMigrationDefinedIt("216_");

    await _disableAutovacuumAsync(conn);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pageinspect");
    // A perspective subscribes to the event, so the chain does its whole job: store, body, digest and projection work.
    await _executeAsync(conn, $"""
      INSERT INTO wh_message_associations
        (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at)
      VALUES (gen_random_uuid(), '{EVENT_TYPE}', 'perspective', 'Perf.Ledger.Perspective', 'perf', '{EVENT_TYPE}', NOW(), NOW())
      """);
    // Warm streams for every round of both sides, stored with the ledger on, so each has history and a ledger row.
    var warm = new List<Guid[]>();
    for (var i = 0; i < 2 * ROUNDS; i++) {
      warm.Add(await _seedWarmStreamsAsync(conn));
    }
    await _executeAsync(conn, "ANALYZE");

    var after = new List<Shapes>();
    var before = new List<Shapes>();
    for (var round = 0; round < ROUNDS; round++) {
      await _executeAsync(conn, withLedger);
      after.Add(await _measureBothShapesAsync(conn, recorder, warm[2 * round]));
      await _executeAsync(conn, withoutLedger);
      before.Add(await _measureBothShapesAsync(conn, recorder, warm[(2 * round) + 1]));
    }
    await _executeAsync(conn, withLedger);

    foreach (var (shape, pick) in new (string, Func<Shapes, Shape>)[] { ("existing", s => s.Existing), ("new", s => s.New) }) {
      var a = after.ConvertAll(s => pick(s));
      var b = before.ConvertAll(s => pick(s));
      report.Measure($"emit_chain.{shape}_streams.blocks_before", _median(b, x => x.Blocks), "blocks/batch");
      report.Measure($"emit_chain.{shape}_streams.blocks_after", _median(a, x => x.Blocks), "blocks/batch");
      report.Measure($"emit_chain.{shape}_streams.ledger_blocks", _median(a, x => x.LedgerBlocks), "blocks/batch");
      report.Measure($"emit_chain.{shape}_streams.ledger_rows_written", _median(a, x => x.LedgerRows), "rows/batch");
      report.Measure($"emit_chain.{shape}_streams.ms_before", _median(b, x => x.ExecutionMs), "ms/batch");
      report.Measure($"emit_chain.{shape}_streams.ms_after", _median(a, x => x.ExecutionMs), "ms/batch");
    }
    Console.WriteLine(report.Render());
    foreach (var (side, runs) in new[] { ("after", after), ("before", before) }) {
      foreach (var run in runs) {
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
          $"{side}: existing {run.Existing.Blocks} blocks ({run.Existing.LedgerBlocks} ledger, {run.Existing.LedgerHotUpdates} heap-only) {run.Existing.ExecutionMs:F1} ms; " +
          $"new {run.New.Blocks} blocks ({run.New.LedgerBlocks} ledger) {run.New.ExecutionMs:F1} ms"));
      }
    }

    foreach (var run in after) {
      await Assert.That(run.Existing.LedgerRows).IsEqualTo((long)WARM_STREAMS)
        .Because("one row per stream per batch: ten events on a stream are one update, not ten");
      await Assert.That(run.Existing.LedgerHotUpdates).IsEqualTo((long)WARM_STREAMS)
        .Because("an append inside the hour changes no indexed column, and every page has room for its rows' new versions");
      await Assert.That(run.New.LedgerRows).IsEqualTo((long)EVENTS);
      // Measured at one block per key level plus four per stream (the row's page and its heap-only rewrite) for 10 events
      // a stream, plus at most one per batch; 6 per new stream (the insert and its key entry). Per stream, never per event: a cost
      // per event would add hundreds of blocks to this batch of 500, not one.
      await Assert.That(run.Existing.LedgerBlocks).IsLessThanOrEqualTo(_existingStreamsCeiling(run.Existing.KeyLevels))
        .Because("the ledger costs one key descent and its row's pages per stream, not anything per event");
      await Assert.That(run.New.LedgerBlocks).IsLessThanOrEqualTo(8L * EVENTS)
        .Because("a new stream costs one row insert and one key entry");
    }
    foreach (var run in before) {
      await Assert.That(run.Existing.LedgerRows).IsEqualTo(0L).Because("the control runs really are the chain without the ledger");
    }
    await Assert.That(await _vacuumsAndAnalyzesAsync(conn)).IsEqualTo(0L)
      .Because("a vacuum or analyze during the run moves the block counts; every measured table keeps autovacuum off");
  }

  /// <summary>Per stream: one block per level of the ledger's key, and four for the row's page and its rewrite.</summary>
  private const long LEDGER_BLOCKS_PER_STREAM_BEYOND_THE_KEY = 4;

  /// <summary>
  /// Per batch, at every key depth measured: at most one block (0 in some rounds, 1 in others), not per stream and not
  /// per event.
  /// </summary>
  private const long LEDGER_BLOCKS_PER_BATCH = 1;

  private static long _existingStreamsCeiling(long keyLevels) =>
    (WARM_STREAMS * (keyLevels + LEDGER_BLOCKS_PER_STREAM_BEYOND_THE_KEY)) + LEDGER_BLOCKS_PER_BATCH;

  /// <summary>
  /// What moves the ledger's block count (#2037 follow-up), each effect made deterministic. The key's depth: on a ledger
  /// the size of the scenario's last round, the key has two levels and the clean batch costs one block per stream more
  /// than it did on a one-level key, which is what took a round to 301 against a fixed ceiling of 300. And vacuum:
  /// <c>pg_statio_user_tables</c> counts a table's blocks across every backend and every fork, so a vacuum in the window
  /// adds every page it scans (an autovacuum worker's reads land in whichever window is open when it flushes its
  /// counters), and one that ran before marks pages all-visible, so the next update of a row there also reads the
  /// visibility map. Here the vacuum is run on purpose and its counters flushed, and the all-visible state it leaves is
  /// checked rather than assumed (#2158): see <see cref="_flushCommitsAsync"/>.
  /// </summary>
  [Test]
  [Timeout(600000)]
  public async Task LedgerBlocks_FollowTheKeysDepth_AndMoveWithVacuumAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    var recorder = new WorkCostRecorder(ConnectionString);
    await _executeAsync(conn, _chainAsMigrationDefinedIt("260_"));
    await _disableAutovacuumAsync(conn);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pageinspect");
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pg_visibility");
    var oneLevel = await _seedWarmStreamsAsync(conn);
    var shallow = await _measureAsync(conn, recorder, _batchOver(oneLevel));
    var untouched = await _seedWarmStreamsAsync(conn);
    var vacuumedBefore = await _seedWarmStreamsAsync(conn);
    var vacuumedDuring = await _seedWarmStreamsAsync(conn);
    // The ledger as large as the scenario's is by its last round: each earlier round inserted a batch of new streams.
    for (var round = 0; round < ROUNDS; round++) {
      var (ids, instance) = await _queueAsync(conn, [.. Enumerable.Range(0, EVENTS).Select(_ => (Guid)TrackedGuid.New())]);
      _ = await _emitAsync(conn, ids, instance);
    }

    var clean = await _measureAsync(conn, recorder, _batchOver(untouched));
    await Assert.That(await _flushCommitsAsync(conn)).IsTrue()
      .Because("precondition: the WAL is flushed through every earlier commit, so the vacuum can hint their rows");
    // A vacuum marks a page all-visible only if no snapshot open in this database could still see an older version of a
    // row on it. Autovacuum is off on every table of the test's schema (see _disableAutovacuumAsync), but a worker can
    // still analyze a catalog of this database, and a snapshot taken here can reach back to a transaction open in
    // another database on the shared server; either left a page unmarked (#2473). The vacuum waits until nothing can.
    await _vacuumOnceNoOlderSnapshotSeesTheRowsAsync(conn, cancellationToken);
    var (vacuumedPages, vacuumedPagesNotAllVisible) = await _pagesHoldingAsync(conn, vacuumedBefore);
    await Assert.That(vacuumedPages).IsGreaterThanOrEqualTo(1L).Because("precondition: the streams' rows are on some page");
    await Assert.That(vacuumedPagesNotAllVisible).IsEqualTo(0L)
      .Because($"precondition: the vacuum marked every page holding the streams' rows all-visible ({vacuumedPages} pages), "
        + "or the update below has no visibility-map read to show. Backends of this database holding a snapshot: "
        + await _snapshotHoldersAsync(conn));
    var afterVacuum = await _measureAsync(conn, recorder, _batchOver(vacuumedBefore));
    var ledgerPages = await _scalarAsync(conn, "SELECT pg_relation_size('wh_stream_lifecycle') / current_setting('block_size')::bigint");
    var duringVacuum = await _measureAsync(conn, recorder, _batchOver(vacuumedDuring), duringTheWindow: async () => {
      // Another backend, as an autovacuum worker is.
      await using var other = new NpgsqlConnection(ConnectionString);
      await other.OpenAsync(cancellationToken);
      await _executeAsync(other, "VACUUM (DISABLE_PAGE_SKIPPING) wh_stream_lifecycle");
      // A backend's counters reach pg_statio when it flushes them, on its own schedule; forced here, so they land in this
      // window: the flush completes before the reply.
      await _executeAsync(other, "SELECT pg_stat_force_next_flush()");
    });
    Console.WriteLine("autovacuum workers' passes over this database's tables: " + await _autovacuumPassesAsync(conn));
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
      $"ledger blocks: {shallow.KeyLevels}-level key {shallow.LedgerBlocks}; {clean.KeyLevels}-level key {clean.LedgerBlocks}, " +
      $"vacuumed before {afterVacuum.LedgerBlocks}, vacuum in the window {duringVacuum.LedgerBlocks} ({ledgerPages} heap pages)"));

    await Assert.That(clean.KeyLevels).IsEqualTo(shallow.KeyLevels + 1).Because("precondition: the ledger's growth gave its key a level");
    foreach (var run in new[] { shallow, clean }) {
      await Assert.That(run.LedgerBlocks).IsBetween(_existingStreamsCeiling(run.KeyLevels) - LEDGER_BLOCKS_PER_BATCH, _existingStreamsCeiling(run.KeyLevels))
        .Because("with no vacuum the cost is one key descent and four blocks per stream, plus at most one per batch");
    }
    await Assert.That(clean.LedgerBlocks - shallow.LedgerBlocks).IsGreaterThanOrEqualTo(WARM_STREAMS - LEDGER_BLOCKS_PER_BATCH)
      .Because("a key with one more level costs one more block per stream: the fixed ceiling of 6 per stream was measured on the shallower key");
    await Assert.That(afterVacuum.LedgerBlocks).IsGreaterThan(clean.LedgerBlocks)
      .Because("an update on an all-visible page also reads the visibility map, which pg_statio counts as the table's");
    await Assert.That(duringVacuum.LedgerBlocks).IsGreaterThanOrEqualTo(clean.LedgerBlocks + ledgerPages)
      .Because("a vacuum in the window reads every heap page of the ledger, and pg_statio charges those reads to the window");
  }

  /// <summary>
  /// An older snapshot held in this database while the vacuum runs (#2473): the vacuum still marks every page holding the
  /// streams' rows all-visible, because it runs only once no snapshot that could see an older version of them remains.
  /// The holder takes its snapshot before the rows are written and lets it go only when told that the vacuum is waiting
  /// for it, so without the wait the vacuum runs while it is held, every time.
  /// </summary>
  [Test]
  [Timeout(600000)]
  public async Task TheVacuum_WaitsOutAnOlderSnapshot_AndMarksEveryPageAllVisibleAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _disableAutovacuumAsync(conn);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pg_visibility");
    await using var holder = new NpgsqlConnection(ConnectionString);
    await holder.OpenAsync(cancellationToken);
    await using var snapshot = await holder.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
    // A repeatable-read transaction takes its snapshot at its first statement and keeps it to the end.
    _ = await _scalarAsync(holder, "SELECT count(*) FROM wh_stream_lifecycle");
    var streams = await _seedWarmStreamsAsync(conn);
    await Assert.That(await _flushCommitsAsync(conn)).IsTrue()
      .Because("precondition: the WAL is flushed through every earlier commit, so the vacuum can hint their rows");

    var waited = false;
    await _vacuumOnceNoOlderSnapshotSeesTheRowsAsync(conn, cancellationToken, onWaiting: async () => {
      waited = true;
      await snapshot.CommitAsync(cancellationToken);
    });

    var (pages, notAllVisible) = await _pagesHoldingAsync(conn, streams);
    await Assert.That(pages).IsGreaterThanOrEqualTo(1L).Because("precondition: the streams' rows are on some page");
    await Assert.That(waited).IsTrue().Because("the vacuum waits for the snapshot that could still see an older version of the rows");
    await Assert.That(notAllVisible).IsEqualTo(0L)
      .Because($"the vacuum ran once no older snapshot remained, so it marked all {pages} pages all-visible");
  }

  /// <summary>
  /// A page pinned while the vacuum runs (#2521): the vacuum still marks every page holding the streams' rows
  /// all-visible. Any backend can hold a pin on a page for a moment (the checkpointer or the background writer writing it
  /// out, a reader whose snapshot is newer than the rows, which the wait above rightly ignores), and on a busy server one
  /// is held while the vacuum reaches the page often enough to fail the scenario. The pinner here opens after the wait,
  /// so its snapshot is newer than every row, and lets the page go only when the vacuum is seen waiting for it; a vacuum
  /// that does not wait for the pin passes the page by, every time.
  /// </summary>
  [Test]
  [Timeout(600000)]
  public async Task TheVacuum_WaitsOutAPinOnAPage_AndMarksEveryPageAllVisibleAsync(CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _disableAutovacuumAsync(conn);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pg_visibility");
    var vacuumPid = await _scalarAsync(conn, "SELECT pg_backend_pid()");
    var streams = await _seedWarmStreamsAsync(conn);
    await Assert.That(await _flushCommitsAsync(conn)).IsTrue()
      .Because("precondition: the WAL is flushed through every earlier commit, so the vacuum can hint their rows");
    await using var pinner = new NpgsqlConnection(ConnectionString);
    await pinner.OpenAsync(cancellationToken);
    await using var watcher = new NpgsqlConnection(ConnectionString);
    await watcher.OpenAsync(cancellationToken);
    using var vacuumDone = new CancellationTokenSource();
    Task<bool>? released = null;

    await _vacuumOnceNoOlderSnapshotSeesTheRowsAsync(conn, cancellationToken, beforeVacuum: async () => {
      // A cursor keeps the page of the row it last returned pinned until it moves on or its transaction ends.
      await _executeAsync(pinner, "BEGIN; DECLARE pin CURSOR FOR SELECT * FROM wh_stream_lifecycle; FETCH 1 FROM pin;");
      released = _releaseWhenTheVacuumWaitsForThePinAsync(watcher, pinner, vacuumPid, vacuumDone.Token);
    });
    await vacuumDone.CancelAsync();
    var vacuumWaitedForThePin = await released!;

    var (pages, notAllVisible) = await _pagesHoldingAsync(conn, streams);
    await Assert.That(pages).IsGreaterThanOrEqualTo(1L).Because("precondition: the streams' rows are on some page");
    await Assert.That(notAllVisible).IsEqualTo(0L)
      .Because($"the vacuum waited for the pinned page instead of passing it by, so it marked all {pages} pages all-visible");
    await Assert.That(vacuumWaitedForThePin).IsTrue().Because("the vacuum reached the pinned page and waited for it");
  }

  /// <summary>
  /// A transaction of another session commits late into the commit-log group of the rows (#2521): the vacuum still marks
  /// every page holding the streams' rows all-visible. A row's commit is hinted on its page only once the WAL is flushed
  /// through the commit LSN the commit log records for it, and the log records one LSN per group of 32 transaction ids:
  /// the latest commit in the group. On a shared server the neighbors of the rows' transaction ids belong to other
  /// databases, commit asynchronously, and often do so after the rows' WAL was flushed; the vacuum then cannot hint the
  /// rows and leaves their pages unmarked. Here the late transaction takes its id before the rows are written, so it
  /// shares their group, and commits asynchronously when the vacuum's wait finds it.
  /// </summary>
  [Test]
  [Timeout(600000)]
  public async Task TheVacuum_HintsRowsWhoseCommitGroupATransactionCommittedIntoLate_AndMarksEveryPageAllVisibleAsync(
      CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await _disableAutovacuumAsync(conn);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pg_visibility");
    await _executeAsync(conn, "CREATE TABLE IF NOT EXISTS late_commit_probe (id int)");
    await using var late = new NpgsqlConnection(ConnectionString);
    await late.OpenAsync(cancellationToken);
    // The late transaction takes the first id of a group, so the rows' transactions, a few ids later, share it. Other
    // databases' transactions can take ids in between; the vacuum must hint the rows whichever group they land in.
    while ((await _scalarAsync(conn, "SELECT pg_current_xact_id()::text::bigint") + 1) % CLOG_LSN_GROUP != 0) {
      // Each call is a transaction of its own and takes one id.
    }
    var lateXid = await _scalarAsync(late, "BEGIN; SELECT pg_current_xact_id()::text::bigint");
    var streams = await _seedWarmStreamsAsync(conn);
    var rowXids = await _rowXidsAsync(conn, streams);
    Console.WriteLine($"late transaction {lateXid}; the rows' transactions {string.Join(", ", rowXids)} (groups of {CLOG_LSN_GROUP})");
    await Assert.That(await _flushCommitsAsync(conn)).IsTrue()
      .Because("precondition: the WAL is flushed through every earlier commit");

    var waited = false;
    await _vacuumOnceNoOlderSnapshotSeesTheRowsAsync(conn, cancellationToken, onWaiting: async () => {
      waited = true;
      await _executeAsync(late, "SET LOCAL synchronous_commit = off; INSERT INTO late_commit_probe VALUES (1); COMMIT;");
    });

    var (pages, notAllVisible) = await _pagesHoldingAsync(conn, streams);
    await Assert.That(waited).IsTrue().Because("the vacuum waits for the late transaction, which runs below its horizon");
    await Assert.That(pages).IsGreaterThanOrEqualTo(1L).Because("precondition: the streams' rows are on some page");
    await Assert.That(notAllVisible).IsEqualTo(0L)
      .Because($"the WAL was flushed through the late commit before the vacuum, so it hinted the rows and marked all {pages} pages all-visible");
  }

  /// <summary>Transaction ids per commit-log LSN group (CLOG_XACTS_PER_LSN_GROUP).</summary>
  private const long CLOG_LSN_GROUP = 32;

  /// <summary>The transaction ids that wrote the streams' current rows.</summary>
  private static async Task<long[]> _rowXidsAsync(NpgsqlConnection conn, Guid[] streams) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT DISTINCT xmin::text::bigint FROM wh_stream_lifecycle WHERE stream_id = ANY(@streams)";
    cmd.Parameters.AddWithValue(nameof(streams), streams);
    var xids = new List<long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      xids.Add(reader.GetInt64(0));
    }
    return [.. xids];
  }

  /// <summary>
  /// Ends <paramref name="pinner"/>'s transaction, releasing its pin, once the backend <paramref name="vacuumPid"/> is
  /// seen waiting for a buffer pin; or, when <paramref name="vacuumDone"/> fires first, ends it then. Returns whether the
  /// vacuum waited for the pin.
  /// </summary>
  private static async Task<bool> _releaseWhenTheVacuumWaitsForThePinAsync(
      NpgsqlConnection watcher, NpgsqlConnection pinner, long vacuumPid, CancellationToken vacuumDone) {
    var waited = false;
    while (!vacuumDone.IsCancellationRequested) {
      if (await _scalarAsync(watcher, $"SELECT count(*) FROM pg_stat_activity WHERE pid = {vacuumPid} AND wait_event = 'BufferPin'") > 0) {
        waited = true;
        break;
      }
      await _executeAsync(watcher, "SELECT pg_sleep(0.05)");
    }
    await _executeAsync(pinner, "COMMIT");
    return waited;
  }

  /// <summary>
  /// Vacuums the ledger once no snapshot that could see an older version of a row on it remains (#2473). A vacuum marks a
  /// page all-visible only when every row on it is older than the oldest snapshot of this database, and one other
  /// session holding a snapshot during the vacuum leaves pages unmarked: an autovacuum worker analyzing a catalog of this
  /// database (autovacuum is off on its tables only), or any of its backends whose snapshot reaches back to a transaction
  /// still open in another database on the shared server. Nothing here can stop those, so the vacuum waits for them.
  /// </summary>
  /// <remarks>
  /// The wait ends on a condition that, once true, stays true, so the vacuum after it marks the pages whatever starts
  /// meanwhile. Take <c>horizon</c> as the next transaction id once every row is written. When no transaction below it is
  /// still running anywhere on the server (a fresh snapshot's lowest running id is at or past it; prepared transactions
  /// count), no snapshot taken from then on can reach below it; when, besides, no other backend of this database holds a
  /// snapshot reaching below it, none ever will again, and every row older than <c>horizon</c> is visible to all.
  /// Bounded by the test's timeout only: the wait ends on the condition, never on a clock.
  /// </remarks>
  /// <param name="conn">The test's connection, outside any transaction.</param>
  /// <param name="cancellationToken">The test's cancellation.</param>
  /// <param name="onWaiting">Called once, the first time the wait finds a snapshot it must wait for.</param>
  /// <param name="beforeVacuum">Called once the wait is over, just before the vacuum.</param>
  private static async Task _vacuumOnceNoOlderSnapshotSeesTheRowsAsync(
      NpgsqlConnection conn, CancellationToken cancellationToken, Func<Task>? onWaiting = null, Func<Task>? beforeVacuum = null) {
    await CleanupHorizonServer.RefuseAnyOtherServerAsync(conn, cancellationToken);
    string horizon;
    await using (var next = conn.CreateCommand()) {
      next.CommandText = "SELECT pg_snapshot_xmax(pg_current_snapshot())::text";
      horizon = (string)(await next.ExecuteScalarAsync(cancellationToken))!;
    }
    var notified = false;
    while (await _olderSnapshotsAsync(conn, horizon, cancellationToken) is { } holders) {
      if (!notified) {
        notified = true;
        Console.WriteLine($"[#2473] waiting before the vacuum for: {holders}");
        if (onWaiting is not null) {
          await onWaiting();
        }
      }
      await _executeAsync(conn, "SELECT pg_sleep(0.05)");
    }
    if (beforeVacuum is not null) {
      await beforeVacuum();
    }
    await _flushThroughTheRowsCommitGroupsAsync(conn, long.Parse(horizon, CultureInfo.InvariantCulture), cancellationToken);
    // FREEZE (#2521): a plain vacuum that cannot take a page's cleanup lock, because another backend holds a pin on it for
    // the moment, prunes the page without marking it all-visible and moves on. An aggressive vacuum with every row due for
    // freezing needs that lock for each page, so it waits for the pin to go (wait_event BufferPin) and marks every page.
    // The pages end all-frozen as well, which an update reads in the visibility map exactly as it reads all-visible.
    await _executeAsync(conn, "VACUUM (FREEZE) wh_stream_lifecycle");
  }

  /// <summary>
  /// Makes every row older than <paramref name="horizon"/> hintable (#2521). A commit is hinted on a row only once the WAL
  /// is flushed through the commit LSN the commit log records for it, which is one LSN per group of
  /// <see cref="CLOG_LSN_GROUP"/> transaction ids: the latest commit in the group. The rows' groups can hold ids at or
  /// above the horizon, which other sessions (other databases, on a shared server) commit asynchronously, any time. So:
  /// every id of those groups is taken (by this session, one transaction each, when nobody else has), none of them is
  /// still running, and then one synchronous commit flushes the WAL through every commit made so far. From there each
  /// group's LSN is flushed and stays so, whatever commits afterwards: the groups are full and finished.
  /// </summary>
  private static async Task _flushThroughTheRowsCommitGroupsAsync(NpgsqlConnection conn, long horizon, CancellationToken cancellationToken) {
    var groupsEnd = (horizon + CLOG_LSN_GROUP - 1) / CLOG_LSN_GROUP * CLOG_LSN_GROUP;
    while (await _scalarAsync(conn, "SELECT pg_current_xact_id()::text::bigint") + 1 < groupsEnd) {
      // Each call is a transaction of its own and takes one id.
    }
    while (await _scalarAsync(conn, "SELECT pg_snapshot_xmin(pg_current_snapshot())::text::bigint") < groupsEnd) {
      await _executeAsync(conn, "SELECT pg_sleep(0.05)");
      cancellationToken.ThrowIfCancellationRequested();
    }
    if (!await _flushCommitsAsync(conn)) {
      throw new InvalidOperationException("The synchronous commit did not flush the WAL through the point written before it.");
    }
  }

  /// <summary>
  /// What could still see a row older than <paramref name="horizon"/>, or null when nothing can: a transaction below it
  /// still running anywhere on the server, or another backend of this database whose snapshot reaches below it.
  /// </summary>
  private static async Task<string?> _olderSnapshotsAsync(NpgsqlConnection conn, string horizon, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT NULLIF(concat_ws('; ',
        CASE WHEN pg_snapshot_xmin(pg_current_snapshot()) < @horizon::xid8
             THEN 'a transaction below ' || @horizon || ' still running on the server' END,
        (SELECT string_agg(backend_type || ' ' || pid || ' (xmin ' || backend_xmin || '): ' || left(query, 80), '; ')
         FROM pg_stat_activity
         WHERE datname = current_database() AND pid <> pg_backend_pid()
           AND backend_xmin IS NOT NULL AND age(backend_xmin) > age(@horizon::xid8::xid))), '')
      """;
    cmd.Parameters.AddWithValue(nameof(horizon), horizon);
    return await cmd.ExecuteScalarAsync(cancellationToken) as string;
  }

  /// <summary>Makes every earlier commit's WAL durable, so a vacuum after it can mark their rows all-visible (#2158).</summary>
  /// <remarks>
  /// The shared container runs with <c>synchronous_commit</c> off, so a commit returns before its WAL is flushed and the
  /// WAL writer flushes it on its own schedule. A row's commit hint bit may be set only once the WAL holding its commit is
  /// flushed, and a vacuum marks a page all-visible only when every row on it carries that bit. A vacuum that ran within
  /// the WAL writer's delay of the last commits therefore left their pages as they were, no other session holding
  /// anything back, and the update after it read no visibility map: the flaky 300. One synchronous commit flushes the WAL
  /// through its own commit record, every earlier commit included, so the state no longer depends on when the vacuum ran.
  /// The transaction writes a row: one that writes no WAL before its commit record skips the flush even when synchronous.
  /// </remarks>
  /// <returns>Whether the flushed WAL reached the point written before the call.</returns>
  private static async Task<bool> _flushCommitsAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "CREATE TABLE IF NOT EXISTS wal_flush_probe (id int)");
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT pg_current_wal_insert_lsn()::text;
      BEGIN;
      SET LOCAL synchronous_commit = on;
      INSERT INTO wal_flush_probe VALUES (1);
      COMMIT;
      """;
    var written = (string)(await cmd.ExecuteScalarAsync())!;
    await using var check = conn.CreateCommand();
    check.CommandText = "SELECT pg_current_wal_flush_lsn() >= @written::pg_lsn";
    check.Parameters.AddWithValue(nameof(written), written);
    return (bool)(await check.ExecuteScalarAsync())!;
  }

  /// <summary>The ledger pages holding <paramref name="streams"/>' rows, and how many of them are not all-visible.</summary>
  private static async Task<(long Pages, long NotAllVisible)> _pagesHoldingAsync(NpgsqlConnection conn, Guid[] streams) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*), count(*) FILTER (WHERE NOT (pg_visibility_map('wh_stream_lifecycle', p.blk)).all_visible)
      FROM (SELECT DISTINCT (ctid::text::point)[0]::bigint AS blk FROM wh_stream_lifecycle WHERE stream_id = ANY(@streams)) p
      """;
    cmd.Parameters.AddWithValue(nameof(streams), streams);
    await using var reader = await cmd.ExecuteReaderAsync();
    _ = await reader.ReadAsync();
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static Guid[] _batchOver(Guid[] streams) => [.. Enumerable.Range(0, EVENTS).Select(i => streams[i % streams.Length])];

  private sealed record Shape(long Blocks, long LedgerBlocks, long LedgerRows, long LedgerHotUpdates, double ExecutionMs, long KeyLevels);

  private sealed record Shapes(Shape Existing, Shape New);

  private static double _median(List<Shape> runs, Func<Shape, double> value) {
    var sorted = runs.Select(value).Order().ToList();
    return sorted[sorted.Count / 2];
  }

  private async Task<Shapes> _measureBothShapesAsync(NpgsqlConnection conn, WorkCostRecorder recorder, Guid[] warm) {
    var existing = await _measureAsync(conn, recorder, [.. Enumerable.Range(0, EVENTS).Select(i => warm[i % warm.Length])]);
    var fresh = await _measureAsync(conn, recorder, [.. Enumerable.Range(0, EVENTS).Select(_ => (Guid)TrackedGuid.New())]);
    return new Shapes(existing, fresh);
  }

  private async Task<Shape> _measureAsync(
      NpgsqlConnection conn, WorkCostRecorder recorder, Guid[] streamPerEvent, Func<Task>? duringTheWindow = null) {
    var (ids, instance) = await _queueAsync(conn, streamPerEvent);
    var keyLevels = await _keyLevelsAsync(conn);
    var hotBefore = await _hotUpdatesAsync(conn);
    var executionMs = 0.0;
    var window = await recorder.MeasureAsync(conn, _tables, async () => {
      executionMs = await _emitAsync(conn, ids, instance);
      if (duringTheWindow is not null) {
        await duringTheWindow();
      }
    });
    var ledger = window.Tables["wh_stream_lifecycle"];
    return new Shape(
      window.Tables.Values.Sum(t => t.Blocks),
      ledger.Blocks,
      ledger.RowsInserted + ledger.RowsUpdated,
      await _hotUpdatesAsync(conn) - hotBefore,
      executionMs,
      keyLevels);
  }

  /// <summary>Fifty streams with five events each, stored through the chain in one batch, so their rows share pages.</summary>
  private static async Task<Guid[]> _seedWarmStreamsAsync(NpgsqlConnection conn) {
    var streams = Enumerable.Range(0, WARM_STREAMS).Select(_ => (Guid)TrackedGuid.New()).ToArray();
    var (ids, instance) = await _queueAsync(conn, [.. Enumerable.Range(0, WARM_STREAMS * 5).Select(i => streams[i % WARM_STREAMS])]);
    _ = await _emitAsync(conn, ids, instance);
    return streams;
  }

  private static async Task<(Guid[] Ids, Guid Instance)> _queueAsync(NpgsqlConnection conn, Guid[] streamPerEvent) {
    var instance = (Guid)TrackedGuid.New();
    var ids = streamPerEvent.Select(_ => (Guid)TrackedGuid.New()).ToArray();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
         status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
      SELECT u.id, 'perf-topic', @type, 'env',
             jsonb_build_object('p', jsonb_build_object('orderId', u.id, 'note', repeat('n', 400))),
             '{}'::jsonb, '{"t":"tenant-perf"}'::jsonb, 1, 0, @inst, @lease, 0, u.sid, true, 0, @now
      FROM unnest(@ids, @sids) AS u(id, sid)
      """;
    cmd.Parameters.AddWithValue("type", EVENT_TYPE);
    cmd.Parameters.AddWithValue("inst", instance);
    cmd.Parameters.AddWithValue("lease", _now.AddMinutes(5));
    cmd.Parameters.AddWithValue("now", _now);
    cmd.Parameters.AddWithValue(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
    cmd.Parameters.AddWithValue("sids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, streamPerEvent);
    _ = await cmd.ExecuteNonQueryAsync();
    return (ids, instance);
  }

  /// <summary>Runs the chain under EXPLAIN ANALYZE and returns the server's execution time for the call.</summary>
  private static async Task<double> _emitAsync(NpgsqlConnection conn, Guid[] ids, Guid instance) {
    await using var emit = conn.CreateCommand();
    emit.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) SELECT _emit_event_store_chain(@ids, @inst, @lease, @now, 10000)";
    emit.Parameters.AddWithValue(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
    emit.Parameters.AddWithValue("inst", instance);
    emit.Parameters.AddWithValue("lease", _now.AddMinutes(5));
    emit.Parameters.AddWithValue("now", _now);
    var plan = (string)(await emit.ExecuteScalarAsync())!;
    using var json = JsonDocument.Parse(plan);
    return json.RootElement[0].GetProperty("Execution Time").GetDouble();
  }

  /// <summary>Heap-only updates of the ledger so far, read over a connection of its own after the worker flushes.</summary>
  private async Task<long> _hotUpdatesAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "SELECT pg_stat_force_next_flush()");
    // From the test's connection string: an open connection's own string has lost its password.
    await using var other = new NpgsqlConnection(ConnectionString);
    await other.OpenAsync();
    await using var cmd = other.CreateCommand();
    cmd.CommandText = "SELECT COALESCE((SELECT n_tup_hot_upd FROM pg_stat_user_tables WHERE relname = 'wh_stream_lifecycle'), 0)";
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  /// <summary>The outbox emit chain exactly as the named migration wrote it.</summary>
  private static string _chainAsMigrationDefinedIt(string migrationPrefix) {
    var sql = new PostgresMigrationProvider().GetMigrations().Single(m => m.Name.StartsWith(migrationPrefix, StringComparison.Ordinal)).Sql;
    var start = sql.IndexOf(FUNCTION_START, StringComparison.Ordinal);
    var end = sql.IndexOf(FUNCTION_END, start, StringComparison.Ordinal) + FUNCTION_END.Length;
    return sql[start..end];
  }

  /// <summary>
  /// Keeps autovacuum off every table of the test's database, so no vacuum runs inside a window or between rounds, and no
  /// autovacuum worker's ANALYZE of any table holds a snapshot when the scenario's own vacuum runs: the measured tables
  /// alone left the chain's other tables to autovacuum, and one worker's snapshot kept a page from being marked
  /// all-visible.
  /// </summary>
  private static Task _disableAutovacuumAsync(NpgsqlConnection conn) => _executeAsync(conn, """
    DO $$
    DECLARE t regclass;
    BEGIN
      FOR t IN SELECT c.oid::regclass FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
               WHERE c.relkind = 'r' AND n.nspname = current_schema() LOOP
        EXECUTE format('ALTER TABLE %s SET (autovacuum_enabled = false, toast.autovacuum_enabled = false)', t);
      END LOOP;
    END $$
    """);

  /// <summary>Every table of this database an autovacuum worker vacuumed or analyzed, catalogs included.</summary>
  private static async Task<string> _autovacuumPassesAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "SELECT pg_stat_force_next_flush()");
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(schemaname || '.' || relname || ' ' || autovacuum_count || '/' || autoanalyze_count, ', '), 'none')
      FROM pg_stat_all_tables WHERE autovacuum_count + autoanalyze_count > 0
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The other backends of this database holding a snapshot, for a precondition's failure message.</summary>
  private static async Task<string> _snapshotHoldersAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(backend_type || ' (xmin ' || backend_xmin || '): ' || left(query, 80), '; '), 'none')
      FROM pg_stat_activity
      WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_xmin IS NOT NULL
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The levels of the ledger's key: one when its root is its only leaf.</summary>
  private static Task<long> _keyLevelsAsync(NpgsqlConnection conn) =>
    _scalarAsync(conn, "SELECT level + 1 FROM bt_metap('wh_stream_lifecycle_pkey')");

  /// <summary>Vacuums and analyzes of the measured tables, manual or automatic, since the database was created.</summary>
  private async Task<long> _vacuumsAndAnalyzesAsync(NpgsqlConnection conn) {
    await _executeAsync(conn, "SELECT pg_stat_force_next_flush()");
    await using var other = new NpgsqlConnection(ConnectionString);
    await other.OpenAsync();
    await using var cmd = other.CreateCommand();
    // The explicit ANALYZE before the rounds is the scenario's own; it ran before any window, so it is not counted.
    cmd.CommandText = "SELECT COALESCE(SUM(vacuum_count + autovacuum_count + autoanalyze_count), 0) FROM pg_stat_user_tables WHERE relname = ANY(@tables)";
    cmd.Parameters.AddWithValue("tables", _tables);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
