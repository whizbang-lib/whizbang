// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The local rebuild (#3169, <see cref="IntegrityMechanism.LocalRebuild"/>): a perspective registered after its history
/// owes every settled stream of it a row it never folded (a LOCAL coverage gap), and the audit's local half repairs them
/// by rebuilding a few (stream, perspective) pairs per audit, in this service. Liveness: under the per-audit rebuild cap
/// the gaps reach zero within the cycles the cap allows (the gaps over the cap, rounded up), each cycle repairing as many
/// as the cap lets it, one stream's history ending in a soft delete among them: its record lives on as a deleted life.
/// The service hosts two perspectives of the streams (the accounts and the ledgers), so each stream is two gaps. #3294: a
/// backlog far past the cap is caught up in bulk through the rebuild queue instead.
/// </summary>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
[Category("Integration")]
[Category("Shard15")]
public class ConvergenceLocalRebuildTests {
  private const int CAP = 2;

  [Test]
  public async Task APerspectiveAddedAfterItsHistory_UnderThePerAuditRebuildCap_ReachesNoGapWithinTheCyclesTheCapAllowsAsync() {
    await using var h = await CollectiveHarness.CreateAsync(_auditServices);
    var streams = new List<Guid>();
    for (var i = 0; i < 6; i++) {
      streams.Add((await h.OpenCreditedAsync(10m * (i + 1))).Account);
    }
    var (deleted, deletedHistory) = await h.OpenCreditedAsync(5m);
    var closed = await h.AppendAsync(deleted, new StampClosed(deleted));
    streams.Add(deleted);
    // The perspectives are registered now: their associations are written as a host writes them at start, over history
    // they never folded (no cursor, no pending work).
    await h.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT es.event_type, es.event_type, 'perspective', p.name, 'svc-local-rebuild'
      FROM wh_event_store es CROSS JOIN (VALUES (@accounts), (@ledgers)) AS p(name)
      ON CONFLICT DO NOTHING
      """, ("accounts", CollectiveHarness.ACCOUNTS), ("ledgers", CollectiveHarness.LEDGERS));
    var gaps = new List<long> { await _gapsAsync(h) };
    var bound = (int)Math.Ceiling(gaps[0] / (double)CAP);
    var worker = new IntegrityAuditWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new StreamIntegrityOptions {
        RepairMode = IntegrityRepairMode.AutoRepairCapped,
        MaxAutoRebuildsPerAudit = CAP,
        AuditSettleWindowMinutes = 0,
      }),
      NullLogger<IntegrityAuditWorker>.Instance);

    var reports = h.Services.GetRequiredService<PublishedEventLog>();
    var log = new List<string>();
    // Twice the bound, so a run that misses it says how far it got rather than stopping where the assertion looks.
    for (var cycle = 1; cycle <= 2 * bound; cycle++) {
      var reportedBefore = reports.OfKind<PerspectiveCoverageGapDetected>().Count;
      // Each call is one audit cycle: the cycle claim is released first, as the claim window's passing releases it.
      await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
      await worker.RunAuditOnceAsync(CancellationToken.None);
      gaps.Add(await _gapsAsync(h));
      var reported = reports.OfKind<PerspectiveCoverageGapDetected>().Skip(reportedBefore).ToList();
      log.Add($"cycle {cycle}: {reported.Count} gap(s) reported, {reported.Count(r => r.AutoRebuildRequested)} rebuild(s) "
        + $"requested, {gaps[^1]} gap(s) left");
    }
    log.Add("rebuilds recorded: " + await h.ScalarAsync<string>("""
      SELECT COALESCE(string_agg(format('%s %s rebuilt %s already-correct %s refused %s failed %s %s', stream_ids, state,
        outcome_rebuilt, outcome_already_correct, outcome_refused, outcome_failed, COALESCE(last_reason, '')), '; '
        ORDER BY requested_at), 'none')
      FROM wh_operations
      """));

    long[] expected = [.. Enumerable.Range(0, gaps.Count).Select(c => Math.Max(0, gaps[0] - (c * CAP)))];
    await Assert.That(gaps[0]).IsEqualTo(2L * streams.Count).Because("precondition: every stream of the history is a gap of each perspective");
    await Assert.That(string.Join(", ", gaps)).IsEqualTo(string.Join(", ", expected))
      .Because($"each audit repairs {CAP} gaps, so {gaps[0]} gaps reach zero in {bound} cycles and stay there; "
        + $"gaps after each cycle: [{string.Join(", ", gaps)}]\n{string.Join("\n", log)}");
    var lives = await h.LivesAsync(deleted);
    await Assert.That(lives.Select(l => l.DeletedId).ToList()).IsEquivalentTo([closed])
      .Because("the stream's history ends in a soft delete, so its rebuilt record lives on as a deleted life (history "
        + $"{string.Join(", ", deletedHistory)}, closed by {closed})");
    foreach (var stream in streams.Where(s => s != deleted)) {
      await Assert.That(await h.RowAsync(stream)).IsNotNull().Because($"{stream} is rebuilt into a live record");
    }
  }

  /// <summary>
  /// #3294: a coverage backlog far past the per-audit rebuild budget. With the per-audit cap alone, the gaps over the cap
  /// take one cycle per <see cref="CAP"/> gaps (here 40 cycles for 80 gaps); the bulk catch-up repairs them all in the first
  /// cycle: the audit queues one catch-up per perspective past the threshold, and the host's rebuild queue worker runs each
  /// as batches of at most <see cref="CATCH_UP_BATCH"/> gaps. Liveness: no catch-up is left queued or running, every batch
  /// is a recorded rebuild that succeeded, and the next cycles find nothing to do. Without the catch-up (the threshold
  /// bypassed) the same run leaves the backlog after the same cycles. #3349: the same holds when a query of the walk reads
  /// a single event, so every stream is read over several queries and the walk gives way after each.
  /// </summary>
  [Test]
  [Arguments(2000, 20)]
  [Arguments(1, 1)]
  public async Task ABacklogFarOverThePerAuditBudget_IsCaughtUpInBulk_AndReachesNoGapInTheFirstCycleAsync(int eventsPerQuery, int queriesPerTurn) {
    var options = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      MaxAutoRebuildsPerAudit = CAP,
      AuditSettleWindowMinutes = 0,
      CoverageCatchUpThreshold = CATCH_UP_THRESHOLD,
      CoverageCatchUpBatchStreams = CATCH_UP_BATCH,
      MaxCoverageWalkEventsPerQuery = eventsPerQuery,
      CoverageWalkQueriesPerTurn = queriesPerTurn,
      CoverageWalkTurnWait = TimeSpan.FromTicks(1),   // rounds to no wait: the turns are taken, and no time passes
    };
    // The catch-up runs on the rebuild queue, in its own scope, and reads the options there, as a host's does.
    await using var h = await CollectiveHarness.CreateAsync(services => {
      _auditServices(services);
      services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
    });
    var streams = new List<Guid>();
    for (var i = 0; i < 40; i++) {
      streams.Add((await h.OpenCreditedAsync(i + 1m)).Account);
    }
    await h.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT es.event_type, es.event_type, 'perspective', p.name, 'svc-local-rebuild'
      FROM wh_event_store es CROSS JOIN (VALUES (@accounts), (@ledgers)) AS p(name)
      ON CONFLICT DO NOTHING
      """, ("accounts", CollectiveHarness.ACCOUNTS), ("ledgers", CollectiveHarness.LEDGERS));
    var gaps = new List<long> { await _gapsAsync(h) };
    var audit = new IntegrityAuditWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(options), NullLogger<IntegrityAuditWorker>.Instance);
    // The host's rebuild queue worker: what runs a queued catch-up.
    var queue = new RebuildBackgroundWorker(h.Services.GetRequiredService<RebuildBackgroundQueue>(),
      h.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RebuildBackgroundWorker>.Instance,
      Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Operations.OperationLedgerOptions()), null, null);

    const int cycles = 3;
    for (var cycle = 1; cycle <= cycles; cycle++) {
      await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
      await audit.RunAuditOnceAsync(CancellationToken.None);
      _ = await queue.RunOnceAsync(CancellationToken.None);
      gaps.Add(await _gapsAsync(h));
    }
    var operations = await h.ScalarAsync<string>("""
      SELECT COALESCE(string_agg(format('%s mode %s streams %s %s rebuilt %s', perspective_name, rebuild_mode,
        COALESCE(cardinality(stream_ids), 0), state, outcome_rebuilt), '; ' ORDER BY requested_at), 'none')
      FROM wh_operations
      """);

    await Assert.That(gaps[0]).IsEqualTo(2L * streams.Count).Because("precondition: every stream is a gap of each perspective");
    await Assert.That(string.Join(", ", gaps)).IsEqualTo("80, 0, 0, 0")
      .Because($"the bulk catch-up repairs the whole backlog in the first cycle, where the per-audit cap of {CAP} would take "
        + $"{gaps[0] / CAP} cycles; gaps after each cycle: [{string.Join(", ", gaps)}]; operations: {operations}");
    await Assert.That(await h.ScalarAsync<long>("""
      SELECT count(*) FROM wh_operations WHERE rebuild_mode = 3 AND stream_ids IS NULL AND state = 'succeeded'
        AND requested_by = 'integrity-audit'
      """)).IsEqualTo(2L).Because($"one catch-up per perspective past the threshold, each finished: {operations}");
    await Assert.That(await h.ScalarAsync<long>("SELECT count(*) FROM wh_operations WHERE state <> 'succeeded'")).IsEqualTo(0L)
      .Because($"liveness: nothing is left queued, running or failed: {operations}");
    await Assert.That(await h.ScalarAsync<long>(
      "SELECT count(*) FROM wh_operations WHERE stream_ids IS NOT NULL AND cardinality(stream_ids) > @batch", ("batch", CATCH_UP_BATCH)))
      .IsEqualTo(0L).Because($"no batch names more streams than the configured batch: {operations}");
    foreach (var stream in streams) {
      await Assert.That(await h.RowAsync(stream)).IsNotNull().Because($"{stream} is rebuilt into a live record");
    }
  }

  /// <summary>
  /// #3444: accounts whose first version holds the highest commit sequence (it arrived late, and the stream was stored in
  /// its origin's order), folded whole and evicted by retention. Liveness: the evictions are the fixed point, so audits
  /// report no gap, queue no catch-up and rebuild no row, and an eviction repeated changes nothing. Recorded at the last
  /// version's commit sequence, every evicted account was a gap, the catch-up rebuilt them all, and the next eviction
  /// started it over. An event that arrives then is still owed: one cycle brings its account back.
  /// </summary>
  [Test]
  [Arguments(CATCH_UP_THRESHOLD)]   // past the threshold: the bulk catch-up
  [Arguments(1000)]                 // under it: the per-audit rebuilds
  public async Task RowsRetentionEvicted_FromStreamsOutOfCommitOrder_StayEvicted_OverEveryCycleAsync(int threshold) {
    var options = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      MaxAutoRebuildsPerAudit = 100,
      AuditSettleWindowMinutes = 0,
      CoverageCatchUpThreshold = threshold,
      CoverageCatchUpBatchStreams = CATCH_UP_BATCH,
      CoverageWalkTurnWait = TimeSpan.FromTicks(1),
    };
    await using var h = await CollectiveHarness.CreateAsync(services => {
      _auditServices(services);
      services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
    });
    var streams = new List<Guid>();
    for (var i = 0; i < 12; i++) {
      var (account, events) = await h.OpenCreditedAsync(i + 1m, 1m);
      await h.ExecuteAsync("UPDATE wh_event_store SET commit_sequence = nextval('wh_commit_seq') WHERE event_id = @e", ("e", events[0]));
      await h.RebuildAsync(account);
      await h.RebuildAsync(account, CollectiveHarness.LEDGERS);   // the host's other perspective of these events owes nothing
      streams.Add(account);
    }
    await h.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT es.event_type, es.event_type, 'perspective', @accounts, 'svc-local-rebuild' FROM wh_event_store es
      ON CONFLICT DO NOTHING
      """, ("accounts", CollectiveHarness.ACCOUNTS));
    var audit = new IntegrityAuditWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(options), NullLogger<IntegrityAuditWorker>.Instance);
    var queue = new RebuildBackgroundWorker(h.Services.GetRequiredService<RebuildBackgroundQueue>(),
      h.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RebuildBackgroundWorker>.Instance,
      Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Operations.OperationLedgerOptions()), null, null);
    async Task cycleAsync() {
      await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
      await audit.RunAuditOnceAsync(CancellationToken.None);
      _ = await queue.RunOnceAsync(CancellationToken.None);
    }
    Task<long> rowsAsync() => h.ScalarAsync<long>($"SELECT count(*) FROM {h.AccountTable}");
    Task<string?> recordsAsync() => h.ScalarAsync<string>(
      "SELECT string_agg(format('%s %s %s', stream_id, perspective_name, folded_through), '; ' ORDER BY stream_id) FROM wh_perspective_evictions");
    var folded = await rowsAsync();
    var operationsBefore = await h.ScalarAsync<long>("SELECT count(*) FROM wh_operations");

    var rows = new List<long>();
    var records = new List<string?>();
    for (var cycle = 1; cycle <= 3; cycle++) {
      foreach (var stream in streams) {
        await h.EvictAsync(stream);
      }
      records.Add(await recordsAsync());
      await cycleAsync();
      rows.Add(await rowsAsync());
    }
    var reported = h.Services.GetRequiredService<PublishedEventLog>().OfKind<PerspectiveCoverageGapDetected>()
      .Select(r => $"{r.PerspectiveName} {r.GapStreamId}").ToList();
    var operations = await h.ScalarAsync<long>("SELECT count(*) FROM wh_operations") - operationsBefore;
    await h.AppendAsync(streams[0], new StampCredited(streams[0], 5m));
    await cycleAsync();

    await Assert.That(folded).IsEqualTo(streams.Count).Because("precondition: every account was folded before it was evicted");
    await Assert.That(string.Join(", ", rows)).IsEqualTo("0, 0, 0")
      .Because($"the audit leaves every evicted row evicted; {reported.Count} gap report(s), {operations} rebuild operation(s)");
    await Assert.That(reported).IsEmpty();
    await Assert.That(operations).IsEqualTo(0L);
    await Assert.That(records.Distinct().Count()).IsEqualTo(1).Because("evicting again moves no record");
    await Assert.That(await rowsAsync()).IsEqualTo(1L);
    await Assert.That(await h.RowAsync(streams[0])).IsNotNull().Because("the event that arrived after the eviction is owed, and folded");
  }

  /// <summary>
  /// #3524: received accounts with no origin stream versions, which a replay folds out of version order, evicted by
  /// retention. Half of them carry a record an earlier release left below an event the row had folded. Liveness: those are
  /// reported and rebuilt once, and from then on no audit reports a gap, queues a rebuild or brings a row back. Judged by
  /// version, every eviction left the same low record, and the rebuilds never ended.
  /// </summary>
  [Test]
  [Arguments(1)]                    // past the threshold: the bulk catch-up
  [Arguments(1000)]                 // under it: the per-audit rebuilds
  public async Task RowsRetentionEvicted_FromStreamsReplayedOutOfVersionOrder_SettleAndStayEvictedAsync(int threshold) {
    const int STREAMS = 6;
    var options = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.AutoRepairCapped,
      MaxAutoRebuildsPerAudit = 100,
      AuditSettleWindowMinutes = 0,
      CoverageCatchUpThreshold = threshold,
      CoverageCatchUpBatchStreams = CATCH_UP_BATCH,
      CoverageWalkTurnWait = TimeSpan.FromTicks(1),
    };
    await using var h = await CollectiveHarness.CreateAsync(services => {
      _auditServices(services);
      services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
    });
    var origin = Guid.CreateVersion7();
    var streams = new List<Guid>();
    for (var i = 0; i < STREAMS; i++) {
      var (account, events) = await h.OpenCreditedAsync(i + 1m, 1m, 2m);
      // Replay order: the opening, then the credits from last to first, so a rebuild leaves the cursor on version 2.
      long[] originSequences = [10, 40, 30, 20];
      for (var e = 0; e < events.Length; e++) {
        await h.ExecuteAsync("UPDATE wh_event_store SET origin_service_id = @o, origin_commit_sequence = @n, origin_stream_version = NULL WHERE event_id = @e",
          ("o", origin), ("n", originSequences[e]), ("e", events[e]));
      }
      await h.RebuildAsync(account);
      await h.RebuildAsync(account, CollectiveHarness.LEDGERS);   // the host's other perspective of these events owes nothing
      streams.Add(account);
    }
    await h.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT es.event_type, es.event_type, 'perspective', @accounts, 'svc-local-rebuild' FROM wh_event_store es
      ON CONFLICT DO NOTHING
      """, ("accounts", CollectiveHarness.ACCOUNTS));
    var audit = new IntegrityAuditWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(options), NullLogger<IntegrityAuditWorker>.Instance);
    var queue = new RebuildBackgroundWorker(h.Services.GetRequiredService<RebuildBackgroundQueue>(),
      h.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RebuildBackgroundWorker>.Instance,
      Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Operations.OperationLedgerOptions()), null, null);
    async Task cycleAsync() {
      await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
      await audit.RunAuditOnceAsync(CancellationToken.None);
      _ = await queue.RunOnceAsync(CancellationToken.None);
    }
    Task<long> rowsAsync() => h.ScalarAsync<long>($"SELECT count(*) FROM {h.AccountTable}");
    Task<long> cursorsOnVersionTwoAsync() => h.ScalarAsync<long>("""
      SELECT count(*) FROM wh_perspective_cursors c JOIN wh_event_store e ON e.event_id = c.last_event_id
      WHERE c.perspective_name = @p AND e.version = (SELECT min(f.version) + 1 FROM wh_event_store f WHERE f.stream_id = e.stream_id)
      """, ("p", CollectiveHarness.ACCOUNTS));
    async Task evictAsync() {
      foreach (var stream in streams) {
        await h.EvictAsync(stream);
      }
    }
    var folded = await rowsAsync();
    var outOfOrder = await cursorsOnVersionTwoAsync();

    await evictAsync();
    // As 1955 wrote them: just below the lowest event past the cursor by version.
    await h.ExecuteAsync("""
      UPDATE wh_perspective_evictions ev SET position_rule = 1, folded_through =
        (SELECT min(e.commit_sequence) - 1 FROM wh_event_store e WHERE e.stream_id = ev.stream_id
           AND e.version > (SELECT min(f.version) + 1 FROM wh_event_store f WHERE f.stream_id = ev.stream_id))
      WHERE ev.stream_id = ANY(@low)
      """, ("low", streams.Take(STREAMS / 2).ToArray()));
    var rows = new List<long>();
    for (var cycle = 1; cycle <= 4; cycle++) {
      await cycleAsync();
      rows.Add(await rowsAsync());
      await evictAsync();
    }
    var reported = h.Services.GetRequiredService<PublishedEventLog>().OfKind<PerspectiveCoverageGapDetected>().Count;

    await Assert.That(folded).IsEqualTo((long)STREAMS).Because("precondition: every account was folded before it was evicted");
    await Assert.That(outOfOrder).IsEqualTo((long)STREAMS).Because("precondition: each rebuild left the cursor below the highest version");
    await Assert.That(string.Join(", ", rows)).IsEqualTo($"{STREAMS / 2}, 0, 0, 0")
      .Because($"only the records an earlier release wrote too low cost a rebuild, and one each; {reported} gap report(s)");
  }

  /// <summary>
  /// #3496: a store no audit can read whole within its time, and a maintainer that changes at every cycle: each audit reads
  /// one stream, in a new process. Liveness: the gaps reach zero within one audit per stream of the store, and a few. The
  /// position of the walk was held in memory, so each new maintainer started over at the first stream, and the gaps past it
  /// were never found.
  /// </summary>
  [Test]
  public async Task AStoreReadOneStreamAnAudit_ByANewMaintainerEachTime_ReachesNoGapAsync() {
    await using var h = await CollectiveHarness.CreateAsync(_auditServices);
    var streams = new List<Guid>();
    for (var i = 0; i < 6; i++) {
      streams.Add((await h.OpenCreditedAsync(i + 1m)).Account);
    }
    await h.ExecuteAsync("""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      SELECT DISTINCT es.event_type, es.event_type, 'perspective', p.name, 'svc-local-rebuild'
      FROM wh_event_store es CROSS JOIN (VALUES (@accounts), (@ledgers)) AS p(name)
      ON CONFLICT DO NOTHING
      """, ("accounts", CollectiveHarness.ACCOUNTS), ("ledgers", CollectiveHarness.LEDGERS));
    var gaps = new List<long> { await _gapsAsync(h) };
    var bound = 2 * streams.Count;

    for (var cycle = 1; cycle <= bound; cycle++) {
      var maintainer = new IntegrityAuditWorker(h.Services.GetRequiredService<IServiceScopeFactory>(),
        Microsoft.Extensions.Options.Options.Create(new StreamIntegrityOptions {
          RepairMode = IntegrityRepairMode.AutoRepairCapped,
          AuditSettleWindowMinutes = 0,
          MaxCoverageWalkStreamsPerQuery = 1,
          CoverageWalkBudgetPerAudit = TimeSpan.FromTicks(1),   // spent by the first query of each part of the audit
        }),
        NullLogger<IntegrityAuditWorker>.Instance);
      await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'integrity_audit_last_run'");
      await maintainer.RunAuditOnceAsync(CancellationToken.None);
      gaps.Add(await _gapsAsync(h));
    }

    await Assert.That(gaps[0]).IsEqualTo(2L * streams.Count).Because("precondition: neither of the host's perspectives folded a stream");
    await Assert.That(gaps[^1]).IsEqualTo(0L)
      .Because($"each maintainer goes on where the last one stopped; gaps after each cycle: [{string.Join(", ", gaps)}]");
    foreach (var stream in streams) {
      await Assert.That(await h.RowAsync(stream)).IsNotNull().Because($"{stream} is rebuilt into a live record");
    }
  }

  private const int CATCH_UP_THRESHOLD = 10;
  private const int CATCH_UP_BATCH = 16;

  /// <summary>What the audit's local half resolves beside the harness's perspectives: the coordinator its coverage walk
  /// runs on, a dispatcher for its reports, and the rebuild handling with its operations ledger.</summary>
  private static void _auditServices(IServiceCollection services) {
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton(new PublishedEventLog());
    services.AddScoped<Whizbang.Core.IDispatcher>(sp => new RecordingRebuildDispatcher(sp.GetRequiredService<PublishedEventLog>()));
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
      new Whizbang.Core.Observability.ServiceInstanceProvider(Whizbang.Core.ValueObjects.TrackedGuid.New().Value, "svc-local-rebuild", "test-host", 1));
    services.AddRebuildCommandHandling();
  }

  /// <summary>
  /// The gaps, read from the store and not from the engine: (stream, perspective) pairs whose stream holds an event of a
  /// type associated with one of the two perspectives, and that have no cursor.
  /// </summary>
  private static Task<long> _gapsAsync(CollectiveHarness h) => h.ScalarAsync<long>("""
    SELECT count(*) FROM (
      SELECT DISTINCT es.stream_id, ma.target_name FROM wh_event_store es
      JOIN wh_message_associations ma ON ma.normalized_message_type = es.event_type AND ma.association_type = 'perspective'
      WHERE ma.target_name IN (@accounts, @ledgers)
        AND NOT EXISTS (
          SELECT 1 FROM wh_perspective_cursors c WHERE c.stream_id = es.stream_id AND c.perspective_name = ma.target_name)) g
    """, ("accounts", CollectiveHarness.ACCOUNTS), ("ledgers", CollectiveHarness.LEDGERS));
}
