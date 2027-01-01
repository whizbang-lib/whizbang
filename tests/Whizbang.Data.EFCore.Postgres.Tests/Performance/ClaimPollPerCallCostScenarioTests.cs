// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Performance;

/// <summary>
/// What one claim poll costs, and whether that cost follows the batch it was asked for or the depth
/// of the streams it happens to find.
/// </summary>
/// <remarks>
/// <para>
/// This measures cost per CALL, which is a different quantity from the cost per row returned that
/// <c>ClaimWorkPlanShapeTests</c> gates. A poll that returns twelve rows and one that returns a
/// hundred cost nearly the same, so a good ratio can sit on top of a poll that is far too expensive
/// to run several times a second. Per-call cost is what a single-pod service feels, because the poll
/// and the request handlers share one process: a poll that touches tens of thousands of blocks
/// blocks everything else while it runs.
/// </para>
/// <para>
/// Cost is measured in blocks and rows, never in elapsed time. The latency this stands in for is
/// real, but wall clock moves with the machine and the cache while pages touched is a property of
/// the plan and the data, so it is the same number here and on a server. The connection between
/// them is monotone and that is all the scenario needs: a poll that touches far fewer pages cannot
/// take longer.
/// </para>
/// <para>
/// The measure is taken at three stream depths against the same batch and the same stream count, so
/// depth is the only thing that varies. One number alone cannot distinguish a poll that is expensive
/// because it was asked for a lot from a poll that is expensive because of what it found, and that
/// distinction is the whole finding: the same code was reported at 4,575, 12,022 and 29,018 blocks a
/// call on three deployed services, which turns out to be one code path at three data shapes rather
/// than three problems. The ceiling is declared once and has to hold at every depth.
/// </para>
/// </remarks>
[Category("Benchmark")]
[NotInParallel] // A measurement: runs alone so it measures the code, not its neighbors.
[Category("Performance")]
public class ClaimPollPerCallCostScenarioTests : EFCoreTestBase {
  /// <summary>Streams the work spreads over. Held constant across the depths.</summary>
  private const int STREAMS = 100;
  /// <summary>The claim's batch, in streams. Held constant across the depths.</summary>
  private const int BATCH = 10;
  /// <summary>The instance that polls: fixed, as every id of the workload is (#2521).</summary>
  private static readonly Guid _poller = Guid.Parse("01a20000-0000-7000-8000-000000002521");
  /// <summary>Where the two-fill comparison starts every re-offer walk (#2580); production draws it at random.</summary>
  private static readonly Guid _walkSeed = Guid.Parse("01a20000-0000-7000-8000-000000002580");
  /// <summary>Polls measured at each depth.</summary>
  private const int POLLS = 6;
  /// <summary>
  /// The depths measured, from a service with short-lived streams to the shape that made a poll cost
  /// tens of thousands of blocks. The ceiling has to hold at every one of them: the property worth
  /// having is that per-call cost is bounded by a number declared here rather than by a consumer's
  /// data shape, and a ceiling that holds only at the shallow end does not say that.
  /// </summary>
  /// <remarks>
  /// 25 and 100 sit either side of 50 because the mid-depth cost was never a property of 50 alone (#2523): the claim's
  /// per-stream walk was planned as a read of the stream's whole pending tail, sorted, with the ordering probe run on
  /// every row of it, wherever the planner judged a stream too short for an ordered walk to stop early. That made 25,
  /// 50 and 100 cost about 2, 6 and 2.5 times what 12 and 200 cost.
  /// </remarks>
  private static readonly int[] DEPTHS = [12, 25, 50, 100, 200];
  /// <summary>
  /// The id layouts each depth is measured over, as the seed of the stream and event ids. Every layout is fixed, so a run
  /// measures the same workloads every time (#2521), and the ceiling holds against the dearest of them rather than against
  /// one draw a cheaper layout happens to keep (#2523). The empty seed is the workload #2521 fixed, the dearest measured
  /// before #2523; the others are five more, chosen before measuring and kept whatever they cost.
  /// </summary>
  private static readonly string[] LAYOUTS = ["", "a", "b", "c", "d", "e"];

  private static readonly string[] MEASURED_TABLES =
    ["wh_outbox", "wh_inbox", "wh_perspective_events", "wh_event_store"];

  [Test]
  [Timeout(1800000)]
  public async Task ClaimPollPerCallCost_DoesNotFollowStreamDepth_ReportAsync(
      CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync(cancellationToken);
    }
    // #3155: the claim as a running service has it, with the indexes the maintenance step builds after the migrations.
    // The claim without them is measured by ClaimPollPerCallCost_WithoutTheStreamOrderIndexes_FollowsDepthLinearlyAsync.
    await _buildFrameworkIndexesAsync(cancellationToken);
    var recorder = new WorkCostRecorder(ConnectionString);
    var baseline = PerformanceBaseline.Load(PerformanceBaseline.DefaultPath);
    var report = new PerformanceBaseline.Report(baseline, "Claim poll cost per call, by stream depth");

    var measures = new List<DepthMeasure>();
    foreach (var depth in DEPTHS) {
      // The dearest layout is the depth's cost: a ceiling is a bound on every workload of that shape, not on an average.
      var dearest = new DepthMeasure(0, 0, []);
      foreach (var layout in LAYOUTS) {
        var measured = await _measureAtDepthAsync(conn, recorder, depth, layout, cancellationToken);
        Console.WriteLine($"depth {depth}, layout '{layout}': {measured.BlocksPerCall:F1} blocks/call, "
          + $"{measured.RowsLeasedPerCall:F1} rows leased/call");
        dearest = new DepthMeasure(
          Math.Max(dearest.BlocksPerCall, measured.BlocksPerCall),
          Math.Max(dearest.RowsLeasedPerCall, measured.RowsLeasedPerCall),
          []);
      }
      measures.Add(dearest);
      report.Measure($"claim.blocks_per_call.depth_{depth}", dearest.BlocksPerCall, "blocks/call");
      report.Measure($"claim.rows_leased_per_call.depth_{depth}", dearest.RowsLeasedPerCall, "rows/call");
    }
    // Recorded, not gated. It says how much more a poll costs purely because the streams it found
    // are deeper, and it is the number that fell from near-linear to sublinear when the row bound
    // landed. It is deliberately not a ceiling: the deepest fixture holds sixteen times the rows of
    // the shallowest, so some of this ratio is a larger index being deeper to descend rather than a
    // poll doing more work, and gating a ratio between two different table sizes would conflate the
    // two. The absolute ceiling at every depth is the property that matters.
    report.Measure("claim.depth_cost_multiple",
      measures[^1].BlocksPerCall / Math.Max(measures[0].BlocksPerCall, 1), "x");

    var rendered = report.Render();
    Console.WriteLine(rendered);
    Console.WriteLine("Baseline lines for this run:\n" + report.RenderBaselineLines());
    await _writeReportAsync("claim-per-call", rendered, report.RenderBaselineLines());

    await Assert.That(measures[0].BlocksPerCall).IsGreaterThan(0)
      .Because("the poll has to have done something, or the multiple below divides by nothing and a "
        + "scenario that never polls would report a perfect score");
    await Assert.That(report.Breaches).IsEmpty()
      .Because($"a declared ceiling was passed. {rendered}\nA poll is asked for a batch of streams and "
        + "its cost has to follow that batch. When it instead leases every pending event of each stream "
        + "it takes, a service whose streams are deep pays for its own data shape on every poll, several "
        + "times a second, in the same process as its request handlers");
  }

  /// <summary>
  /// The claim between the migrations and the build of its stream-order indexes, or after a build of them failed (#3155):
  /// it still takes each stream's work in the stream's order, and its cost may follow the depth of the streams it examines,
  /// because without the indexes the only way to a stream's order is to read the stream. It must follow it linearly: each
  /// examined stream's pending rows read once, never once per row walked. The ceiling is declared per depth, a fixed part
  /// and a part per row of depth, and holds against the dearest of two fixed layouts.
  /// </summary>
  [Test]
  [Timeout(1800000)]
  public async Task ClaimPollPerCallCost_WithoutTheStreamOrderIndexes_FollowsDepthLinearlyAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync(cancellationToken);
    }
    await using (var drop = conn.CreateCommand()) {
      drop.CommandText = "DROP INDEX IF EXISTS idx_perspective_stream_order; DROP INDEX IF EXISTS idx_perspective_stream_probe";
      _ = await drop.ExecuteNonQueryAsync(cancellationToken);
    }
    var recorder = new WorkCostRecorder(ConnectionString);

    var breaches = new List<string>();
    var lines = new List<string>();
    foreach (var depth in DEPTHS) {
      var dearest = 0.0;
      foreach (var layout in LAYOUTS.Take(2)) {
        dearest = Math.Max(dearest, (await _measureAtDepthAsync(conn, recorder, depth, layout, cancellationToken)).BlocksPerCall);
      }
      var ceiling = UNINDEXED_CEILING_FIXED + (UNINDEXED_CEILING_PER_DEPTH * depth);
      lines.Add($"depth {depth}: {dearest:F1} blocks/call (ceiling {ceiling:F0})");
      if (dearest > ceiling) {
        breaches.Add($"depth {depth}: {dearest:F1} blocks/call, ceiling {ceiling:F0}");
      }
    }
    Console.WriteLine("Claim poll cost per call without the stream-order indexes:\n" + string.Join("\n", lines));

    await Assert.That(breaches).IsEmpty()
      .Because("without its stream-order indexes the claim reads each stream it examines once, so its cost may grow with "
        + "the depth, linearly, never with the depth times the rows it walks: " + string.Join("; ", lines));
  }

  /// <summary>The fixed part of the no-index claim's ceiling (#3155), in blocks a call: a claim with the indexes stays under it.</summary>
  private const double UNINDEXED_CEILING_FIXED = 2_000;

  /// <summary>The part of the no-index claim's ceiling per row of stream depth (#3155), in blocks a call.</summary>
  private const double UNINDEXED_CEILING_PER_DEPTH = 20;

  /// <summary>Builds the framework indexes a running service has, as the maintenance step does after the migrations.</summary>
  private async Task _buildFrameworkIndexesAsync(CancellationToken cancellationToken) {
    await using var scope = new ServiceCollection().AddScoped(_ => CreateDbContext()).BuildServiceProvider().CreateAsyncScope();
    await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, cancellationToken);
  }

  /// <summary>
  /// The scenario measures its code, not a draw (#2521). Two fills of one depth must be the same workload, or the cost the
  /// scenario reports is partly the luck of the ids it drew: the streams' ids decide their partitions, and so which streams
  /// a poll takes and which index pages it reads. Drawn at random, five fills of the 50-deep workload cost 7,624 to 8,125
  /// blocks a call against a ceiling of 8,000, and the scenario failed about one run in two.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The same workload is asserted as the same fill, the same rows leased and the same work, all exact: per measured
  /// table, the index scans, the tuples they fetched, the sequential scans and their tuples, and the rows inserted and
  /// updated. The claim's re-offer walk starts each lane at a stream drawn at random in production (fairness between
  /// streams), and where the draw lands decides how many probes the walk makes before it wraps: two fills of one workload
  /// made 1,060 to 1,081 index scans with nothing different but the draw (#2563). The scenario seeds the walk for its
  /// session (<c>whizbang.claim_walk_seed</c>, #2580), so both fills walk the same streams and do the same work.
  /// </para>
  /// <para>
  /// Blocks are reported, not compared (#2580). On a server other test processes share, the blocks a poll touches are not
  /// a function of the workload alone: a relcache reset of the polling session, which another database's schema changes
  /// cause by overflowing the server-wide invalidation queue, drops what the session had cached about the table and its
  /// indexes, so the next accesses read pages they would otherwise have skipped. One forced invalidation between two polls
  /// moved an otherwise exact comparison; one before every poll was exact alone and still not under load, because resets
  /// also land between the statements of one poll. Nothing a single database can hold controls it. A tolerance would not
  /// replace the comparison either: the load moved blocks by up to 1.1% a call, as much as the random walk did (0.5% to
  /// 1.3%), so a tolerance wide enough to pass under load would pass the regression. The work counters are what the walk
  /// changes and the invalidations do not.
  /// </para>
  /// <para>
  /// The work counters need one variable held: the horizon. A scan walks past a dead version it may treat as removable,
  /// and that decision on a shared server follows the oldest snapshot of every database, so under load the tuples the
  /// polls fetched differed by a few (4,723 and 4,730) with every scan the same. The test holds a snapshot in its own
  /// database from before the first fill, so no version either fill creates is removable in either.
  /// </para>
  /// </remarks>
  [Test]
  [Timeout(1800000)]
  public async Task ClaimPollPerCallCost_TwoFillsOfOneDepth_AreOneWorkloadAtOneCostAsync(CancellationToken cancellationToken) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync(cancellationToken);
    }
    var recorder = new WorkCostRecorder(ConnectionString);
    const int depth = 50;
    // The walk's start, fixed for this session only, so the two fills are polled the same way (#2580).
    await using (var seed = conn.CreateCommand()) {
      seed.CommandText = $"SET whizbang.claim_walk_seed = '{_walkSeed}'";
      _ = await seed.ExecuteNonQueryAsync(cancellationToken);
    }

    // Whether a scan counts a dead version as removable, and so walks past it to the next, is decided against the
    // horizon; on a shared server that check reads the oldest snapshot of every database, so other test processes
    // decided it (#2580). A snapshot this database holds from before the first fill makes every version either fill
    // creates unremovable, the same for both fills, whatever runs beside them.
    await using var horizon = new NpgsqlConnection(ConnectionString);
    await horizon.OpenAsync(cancellationToken);
    await using var held = await horizon.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
    await using (var snapshot = horizon.CreateCommand()) {
      snapshot.Transaction = held;
      snapshot.CommandText = "SELECT 1";
      _ = await snapshot.ExecuteScalarAsync(cancellationToken);
    }

    var first = await _measureAtDepthAsync(conn, recorder, depth, LAYOUTS[0], cancellationToken);
    var firstWorkload = await _workloadAsync(conn);
    var second = await _measureAtDepthAsync(conn, recorder, depth, LAYOUTS[0], cancellationToken);
    var secondWorkload = await _workloadAsync(conn);

    await Assert.That(secondWorkload).IsEqualTo(firstWorkload)
      .Because("each fill of a depth is the same streams and events, so the scenario measures the claim and not the draw");
    await Assert.That(second.RowsLeasedPerCall).IsEqualTo(first.RowsLeasedPerCall)
      .Because("the same workload, polled the same way, leases the same rows");
    await Assert.That(second.Work).IsEquivalentTo(first.Work)
      .Because($"the same workload, walked from the same seed, does the same work ({first.BlocksPerCall:F1} and "
        + $"{second.BlocksPerCall:F1} blocks a call, which a shared server's invalidations move): "
        + $"{string.Join("; ", first.Work)} against {string.Join("; ", second.Work)}");
  }

  /// <summary>The work rows, streams, events and poller of the current fill, as one fingerprint.</summary>
  private static async Task<string> _workloadAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT md5(string_agg(event_work_id::text || ':' || stream_id::text || ':' || event_id::text, ','
                            ORDER BY stream_id, event_id))
        || ' ' || (SELECT string_agg(instance_id::text, ',') FROM wh_service_instances)
      FROM wh_perspective_events
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>One depth's measure: blocks and rows leased a call, and the window's work per measured table.</summary>
  /// <param name="Work">Each measured table's counters for the window with its blocks left out, as text, so two windows
  /// that did the same work compare equal (#2580).</param>
  private readonly record struct DepthMeasure(double BlocksPerCall, double RowsLeasedPerCall, IReadOnlyList<string> Work);

  /// <summary>
  /// Fills to one stream depth in one id layout and measures the polls. Each depth and layout gets its own fill, so the
  /// measurements differ in depth and ids and in nothing else.
  /// </summary>
  private static async Task<DepthMeasure> _measureAtDepthAsync(
      NpgsqlConnection conn, WorkCostRecorder recorder, int depth, string layout, CancellationToken cancellationToken) {
    var poller = await _fillAtDepthAsync(conn, depth, layout);
    // The first poll after a fill does the one-time bookkeeping a steady state does not repeat.
    _ = await _claimAsync(conn, poller, cancellationToken);

    var leasedBefore = await _leasedRowsAsync(conn);
    var window = await recorder.MeasureAsync(conn, MEASURED_TABLES, async () => {
      for (var i = 0; i < POLLS; i++) {
        _ = await _claimAsync(conn, poller, cancellationToken);
      }
    });
    var leasedAfter = await _leasedRowsAsync(conn);

    var blocks = MEASURED_TABLES.Sum(t => window.Tables[t].Blocks);
    return new DepthMeasure(
      (double)blocks / POLLS,
      (double)(leasedAfter - leasedBefore) / POLLS,
      [.. MEASURED_TABLES.Select(t => $"{t}: {window.Tables[t] with { Blocks = 0 }}")]);
  }

  /// <summary>Perspective events this instance holds a live lease on: what a poll leased.</summary>
  private static async Task<long> _leasedRowsAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      SELECT count(*) FROM wh_perspective_events
      WHERE instance_id IS NOT NULL AND lease_expiry > NOW() AND processed_at IS NULL";
    return (long?)await cmd.ExecuteScalarAsync() ?? 0L;
  }

  private static async Task<int> _claimAsync(
      NpgsqlConnection conn, Guid poller, CancellationToken cancellationToken) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
      SELECT count(*) FROM claim_work(
        p_instance_id => @id, p_service_name => 'perf', p_host_name => 'perf-host', p_process_id => 1,
        p_max_streams => @batch, p_partition_count => 10000, p_lease_seconds => 300,
        p_max_rows => @batch)";
    cmd.Parameters.AddWithValue("id", poller);
    cmd.Parameters.AddWithValue("batch", BATCH);
    cmd.CommandTimeout = 600;
    return Convert.ToInt32(
      await cmd.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// A fresh workload at one stream depth: unowned perspective events over many streams, at mixed
  /// priorities, with autovacuum off and nothing vacuumed.
  /// </summary>
  private static async Task<Guid> _fillAtDepthAsync(NpgsqlConnection conn, int depth, string layout) {
    // The poller and every id are fixed (#2521): the ids decide which rows a stream walk meets first and so which pages
    // it reads, and ids drawn at random made the cost a draw. The work id too (#2580): left to its default it was drawn
    // with gen_random_uuid, and a lease written through the primary key read different pages on every fill. The layout
    // seeds the ids, so each layout is one fixed workload and the scenario holds the ceiling against the dearest of
    // several (#2523).
    var poller = _poller;
    await using var fill = conn.CreateCommand();
    fill.CommandText = @"
      ALTER TABLE wh_outbox SET (autovacuum_enabled = false);
      ALTER TABLE wh_inbox SET (autovacuum_enabled = false);
      ALTER TABLE wh_perspective_events SET (autovacuum_enabled = false);
      ALTER TABLE wh_event_store SET (autovacuum_enabled = false);

      TRUNCATE wh_perspective_events, wh_active_streams, wh_notify_state;
      DELETE FROM wh_service_instances;

      INSERT INTO wh_service_instances
        (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@poller, 'perf', 'perf-host', 1, NOW(), NOW(), '{}'::jsonb);

      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at, partition_number, priority)
      SELECT md5(@layout || 'claim-cost-work-' || st.ordinal || '-' || r)::uuid,
             st.stream_id, 'TestPerspective', md5(@layout || 'claim-cost-event-' || st.ordinal || '-' || r)::uuid, 0, 0,
             NOW() - (st.ordinal * INTERVAL '1 millisecond') + (r * INTERVAL '1 microsecond'),
             compute_partition(st.stream_id),
             CASE st.ordinal % 3 WHEN 0 THEN 50 WHEN 1 THEN 150 ELSE 250 END
      FROM (
        SELECT md5(@layout || 'claim-cost-stream-' || s)::uuid AS stream_id, s AS ordinal FROM generate_series(1, @streams) s
      ) st CROSS JOIN generate_series(1, @depth) r;

      ANALYZE wh_perspective_events;";
    fill.Parameters.AddWithValue("poller", poller);
    fill.Parameters.AddWithValue("streams", STREAMS);
    fill.Parameters.AddWithValue(nameof(depth), depth);
    fill.Parameters.AddWithValue(nameof(layout), layout);
    fill.CommandTimeout = 900;
    await fill.ExecuteNonQueryAsync();
    return poller;
  }

  private static async Task _writeReportAsync(string scenario, string rendered, string baselineLines) {
    var dir = Environment.GetEnvironmentVariable("WHIZBANG_PERF_REPORT_DIR")
      ?? Path.Combine(AppContext.BaseDirectory, "perf-reports");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(
      Path.Combine(dir, $"{scenario}.txt"),
      rendered + "\nBaseline lines for this run:\n" + baselineLines);
  }
}
