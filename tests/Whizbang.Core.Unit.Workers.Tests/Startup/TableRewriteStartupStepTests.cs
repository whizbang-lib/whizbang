// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Capabilities;
using Whizbang.Core.Messaging;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Capabilities;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// Increment 8: requested table rewrites are a post-ready step — fleet-exclusive (maintainer
/// duty), non-blocking with respect to Ready, deliberately unbounded — instead of an ACCESS
/// EXCLUSIVE lock taken on the runtime maintenance cadence mid-traffic. Execution stays behind
/// the same operator permission, and a request ends only once the rewrite ran.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/TableRewriteStartupStep.cs</code-under-test>
[Category("Startup")]
public class TableRewriteStartupStepTests {

  private sealed class RewriteCoordinator : IWorkCoordinator {
    public List<TableRewriteCandidate> Candidates { get; init; } = [];
    public double? RatioAfterRewrite { get; init; } = 1.0;
    public List<string> Rewritten { get; } = [];
    public List<string> Cleared { get; } = [];

    public Task<IReadOnlyList<TableRewriteCandidate>> GetTablesNeedingRewriteAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<TableRewriteCandidate>>(Candidates);
    public Task<double?> RewriteTableAsync(string tableName, CancellationToken cancellationToken = default) {
      Rewritten.Add(tableName);
      return Task.FromResult(RatioAfterRewrite);
    }

    /// <summary>The dead rows each rewrite reports it could not remove yet (#3368).</summary>
    public long UnremovableDeadRows { get; init; }

    public async Task<TableRewriteResult> RewriteTableWithResultAsync(string tableName, CancellationToken cancellationToken = default) =>
      new(await RewriteTableAsync(tableName, cancellationToken), UnremovableDeadRows);
    public Task ClearTableRewriteRequestAsync(string tableName, CancellationToken cancellationToken = default) {
      Cleared.Add(tableName);
      return Task.CompletedTask;
    }

    public List<TableRewriteOutcome> Completed { get; } = [];

    public Task CompleteTableRewriteAsync(TableRewriteOutcome outcome, CancellationToken cancellationToken = default) {
      Completed.Add(outcome);
      Cleared.Add(outcome.TableName);
      return Task.CompletedTask;
    }

    /// <summary>The ratio pgstattuple_approx measures after the rewrite, per table.</summary>
    public Dictionary<string, double?> ApproxAfter { get; init; } = new(StringComparer.Ordinal);
    public List<(string Table, Whizbang.Core.Observability.BloatMeasurementMethod Method)> Measured { get; } = [];

    public Task<double?> MeasureTableBloatAsync(
        string tableName, Whizbang.Core.Observability.BloatMeasurementMethod method, CancellationToken cancellationToken = default) {
      Measured.Add((tableName, method));
      return Task.FromResult(ApproxAfter.GetValueOrDefault(tableName));
    }

    /// <summary>Every set of settings the step published (#2319).</summary>
    public List<IReadOnlyList<RetentionSetting>> Synced { get; } = [];

    /// <summary>When set, publishing the settings throws this.</summary>
    public Exception? SyncThrows { get; init; }

    public Task SyncRetentionSettingsAsync(IReadOnlyList<RetentionSetting> settings, CancellationToken cancellationToken = default) {
      Synced.Add(settings);
      return SyncThrows is null ? Task.CompletedTask : Task.FromException(SyncThrows);
    }

    /// <summary>The whole size each read of a table answers, in order: before the rewrite, then after it.</summary>
    public Dictionary<string, Queue<long?>> Sizes { get; init; } = new(StringComparer.Ordinal);

    public Task<long?> GetTableTotalBytesAsync(string tableName, CancellationToken cancellationToken = default) =>
      Task.FromResult(Sizes.TryGetValue(tableName, out var sizes) && sizes.Count > 0 ? sizes.Dequeue() : null);

    // Unused surface for this test.
    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PartitionRecomputeResult> RecomputePartitionNumbersAsync(int partitionCount, CancellationToken cancellationToken = default) => Task.FromResult(new PartitionRecomputeResult());
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);
  }

  private static TableRewriteStartupStep _stepOver(RewriteCoordinator coordinator, bool allow = true) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    var provider = services.BuildServiceProvider();
    var options = Options.Create(new MaintenanceWorkerOptions { AllowTableRewrite = allow });
    return new TableRewriteStartupStep(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      rewriters: [new VacuumFullTableRewriter(options)],
      options: options,
      capabilities: null,
      logger: NullLogger<TableRewriteStartupStep>.Instance);
  }

  /// <summary>A rewriter that records what it was offered, under any strategy name.</summary>
  private sealed class RecordingRewriter(string strategy, double? ratioAfter = 1.0, bool canRun = true) : ITableRewriter {
    public List<string> Rewritten { get; } = [];
    public string Strategy { get; } = strategy;
    public bool CanRun { get; } = canRun;
    public string CannotRunReason => $"{Strategy} is not usable here";
    public Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) {
      Rewritten.Add(tableName);
      return Task.FromResult(ratioAfter);
    }
  }

  private static TableRewriteStartupStep _stepWith(
      RewriteCoordinator? coordinator, TableRewriteStrategy strategy, params ITableRewriter[] rewriters) =>
    _stepWith(coordinator, strategy, capabilities: null, rewriters);

  private static TableRewriteStartupStep _stepWith(
      RewriteCoordinator? coordinator, TableRewriteStrategy strategy, ICapabilityRegistry? capabilities,
      params ITableRewriter[] rewriters) {
    var services = new ServiceCollection();
    if (coordinator is not null) {
      services.AddSingleton<IWorkCoordinator>(coordinator);
    }
    var provider = services.BuildServiceProvider();
    return new TableRewriteStartupStep(
      scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
      rewriters: rewriters,
      options: Options.Create(new MaintenanceWorkerOptions { TableRewriteStrategy = strategy, AllowTableRewrite = true }),
      capabilities: capabilities,
      logger: NullLogger<TableRewriteStartupStep>.Instance);
  }

  /// <summary>A registry whose pg_squeeze reads the given state on each database.</summary>
  private static async Task<CapabilityRegistry> _squeezeAsync(params CapabilityState[] perDatabase) {
    var provider = new FakeCapabilityProvider("postgres", [.. perDatabase.Select((_, i) => $"db-{i}")],
      FakeCapabilityProvider.Describe("postgres", "pg_squeeze"));
    var registry = new CapabilityRegistry([provider], NullLogger<CapabilityRegistry>.Instance);
    await registry.RefreshAsync(CancellationToken.None);
    registry.Record([.. registry.Statuses.Select((status, i) => status with { State = perDatabase[i] })]);
    return registry;
  }

  // ---- #2319: Auto picks an online tool, the settings are published every start, and each rewrite is metered ----

  /// <summary>A rewriter that throws, as a VACUUM FULL that loses its connection does.</summary>
  private sealed class ThrowingRewriter(string strategy) : ITableRewriter {
    public string Strategy { get; } = strategy;
    public bool CanRun => true;
    public string CannotRunReason => string.Empty;
    public Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("the connection was lost");
  }

  /// <summary>A registry with pg_squeeze, the pg_repack extension and the pg_repack client, each in the given state.</summary>
  private static async Task<CapabilityRegistry> _toolsAsync(CapabilityState squeeze, CapabilityState repack, CapabilityState client) {
    var postgres = new FakeCapabilityProvider("postgres", ["db-0"],
      FakeCapabilityProvider.Describe("postgres", "pg_squeeze"), FakeCapabilityProvider.Describe("postgres", "pg_repack"));
    postgres.States["pg_squeeze"] = squeeze;
    postgres.States["pg_repack"] = repack;
    var program = new FakeCapabilityProvider("program", ["pg_repack"], FakeCapabilityProvider.Describe("program", "pg_repack", provisionable: false));
    program.States["pg_repack"] = client;
    var registry = new CapabilityRegistry([postgres, program], NullLogger<CapabilityRegistry>.Instance);
    await registry.RefreshAsync(CancellationToken.None);
    return registry;
  }

  private static TableRewriteStartupStep _stepFor(
      RewriteCoordinator coordinator, MaintenanceWorkerOptions options, ICapabilityRegistry? capabilities,
      Microsoft.Extensions.Logging.ILogger<TableRewriteStartupStep>? logger = null,
      Whizbang.Core.Observability.TableStatisticsMetrics? metrics = null, TimeProvider? clock = null,
      ITableRewriter[]? rewriters = null) {
    var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(coordinator);
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    if (clock is not null) {
      services.AddSingleton(clock);
    }
    var provider = services.BuildServiceProvider();
    return new TableRewriteStartupStep(provider.GetRequiredService<IServiceScopeFactory>(), rewriters ?? [], Options.Create(options),
      capabilities, logger ?? NullLogger<TableRewriteStartupStep>.Instance);
  }

  [Test]
  public async Task Auto_WithPgSqueezeReady_LeavesTheTablesToTheCycle_AndTakesNoneWithVacuumFullAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) } };
    var squeeze = new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE);
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepFor(coordinator, new MaintenanceWorkerOptions { AllowTableRewrite = true },
      await _toolsAsync(CapabilityState.Ready, CapabilityState.NotPermitted, CapabilityState.Missing),
      rewriters: [squeeze, vacuum]).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).Contains("Auto: online rewrite through pg_squeeze");
    await Assert.That(report.Reason).Contains("the maintenance cycle performs it");
    await Assert.That(vacuum.Rewritten).IsEmpty().Because("a table Auto gives to an online tool is never also taken by VACUUM FULL");
    await Assert.That(squeeze.Rewritten).IsEmpty().Because("the online rewrite is the maintenance cycle's, within its budget");
  }

  [Test]
  public async Task Auto_WithOnlyPgRepackReadyInProcess_LeavesTheTablesToTheCycleAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) } };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepFor(coordinator, new MaintenanceWorkerOptions { AllowTableRewrite = true },
      await _toolsAsync(CapabilityState.NotPermitted, CapabilityState.Ready, CapabilityState.Ready),
      rewriters: [new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE), new RecordingRewriter(TableRewriteStrategies.PG_REPACK), vacuum])
      .ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Reason).Contains("Auto: online rewrite through pg_repack in process");
    await Assert.That(vacuum.Rewritten).IsEmpty();
  }

  [Test]
  public async Task Auto_WithNoOnlineTool_KeepsVacuumFull_AndDoesNotThrowAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) } };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepFor(coordinator, new MaintenanceWorkerOptions { AllowTableRewrite = true },
      await _toolsAsync(CapabilityState.NotPermitted, CapabilityState.NotPermitted, CapabilityState.Missing),
      rewriters: [new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE), vacuum]).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(vacuum.Rewritten).IsEquivalentTo(["wh_outbox"]);
  }

  [Test]
  [Arguments(TableRewriteStrategy.Auto, true, "2")]
  [Arguments(TableRewriteStrategy.Auto, false, "3")]
  [Arguments(TableRewriteStrategy.VacuumFull, true, "3")]
  [Arguments(TableRewriteStrategy.PgSqueeze, true, "2")]
  public async Task EveryStart_PublishesTheEffectiveSettings_BeforeReadingTheCandidatesAsync(
      TableRewriteStrategy strategy, bool squeezeReady, string threshold) {
    var coordinator = new RewriteCoordinator();

    await _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = strategy, AllowTableRewrite = true },
      await _toolsAsync(squeezeReady ? CapabilityState.Ready : CapabilityState.NotPermitted, CapabilityState.NotPermitted, CapabilityState.Missing),
      rewriters: [new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE), new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL)])
      .ExecuteAsync(CancellationToken.None);

    var published = coordinator.Synced.Single().ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
    await Assert.That(published["table_rewrite_bloat_threshold"]).IsEqualTo(threshold);
    await Assert.That(published["table_rewrite_min_rows"]).IsEqualTo("1000");
    await Assert.That(published["table_rewrite_regrowth_factor"]).IsEqualTo("1.5");
  }

  [Test]
  public async Task AFailedPublish_IsLoggedWithTheSettings_AndTheStepGoesOnAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
      SyncThrows = new InvalidOperationException("read-only transaction"),
    };
    var logger = new FakeLogger<TableRewriteStartupStep>();
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, logger, rewriters: [vacuum]).ExecuteAsync(CancellationToken.None);

    var warning = logger.Collector.GetSnapshot().Single(r => r.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
    await Assert.That(warning.Message).Contains("table_rewrite_bloat_threshold=3");
    await Assert.That(warning.Exception).IsTypeOf<InvalidOperationException>();
    await Assert.That(vacuum.Rewritten).IsEquivalentTo(["wh_outbox"]).Because("the values already stored stand; the start goes on");
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  public async Task EachVacuumFull_IsMetered_WithItsOutcome_Duration_AndReturnedBytesAsync() {
    using var meters = new MeterReadings();
    var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
    var coordinator = new RewriteCoordinator {
      Candidates = {
        new TableRewriteCandidate("wh_outbox", 6.0, Requested: true),
        new TableRewriteCandidate("wh_inbox", 4.0, Requested: true),
      },
      Sizes = { ["wh_outbox"] = new Queue<long?>([9_000L, 3_000L]) },
    };
    var rewriter = new TimedRewriter(TableRewriteStrategies.VACUUM_FULL, clock, new() { ["wh_outbox"] = 1.0, ["wh_inbox"] = 4.5 });

    await _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, null, meters.Metrics, clock, [rewriter]).ExecuteAsync(CancellationToken.None);

    await Assert.That(meters.Of("whizbang.table.rewrites").Select(r => ((string)r.Tags["table_name"]!, (string)r.Tags["outcome"]!, (string)r.Tags["tool"]!)))
      .IsEquivalentTo([("wh_outbox", "rewritten", "vacuum_full"), ("wh_inbox", "no_gain", "vacuum_full")]);
    await Assert.That(meters.Of("whizbang.table.rewrite.duration").Select(r => r.Value)).IsEquivalentTo([3000d, 3000d]);
    await Assert.That(meters.Of("whizbang.table.rewrite.reclaimed_bytes").Single().Value).IsEqualTo(6000d);
  }

  [Test]
  public async Task ARewriteThatRewroteNothing_IsMeteredAsFailedAsync() {
    using var meters = new MeterReadings();
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 6.0, Requested: true) } };

    await _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, null, meters.Metrics, null, [new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL, ratioAfter: null)]).ExecuteAsync(CancellationToken.None);

    await Assert.That(meters.Of("whizbang.table.rewrites").Single().Tags["outcome"]).IsEqualTo("failed");
  }

  [Test]
  public async Task ARewriteThatThrows_IsMeteredAsFailed_AndStillThrowsAsync() {
    using var meters = new MeterReadings();
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 6.0, Requested: true) } };
    var step = _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, null, meters.Metrics, null, [new ThrowingRewriter(TableRewriteStrategies.VACUUM_FULL)]);

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None)).Throws<InvalidOperationException>();
    await Assert.That(meters.Of("whizbang.table.rewrites").Single().Tags["outcome"]).IsEqualTo("failed");
  }

  [Test]
  public async Task ARewriteThatThrows_WithoutTheMeterRegistered_StillThrowsAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 6.0, Requested: true) } };
    var step = _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, rewriters: [new ThrowingRewriter(TableRewriteStrategies.VACUUM_FULL)]);

    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None)).Throws<InvalidOperationException>()
      .Because("a host without the table statistics meter records nothing and the failure is the start's to report");
  }

  /// <summary>A rewriter whose rewrite takes three seconds on the given clock and answers the ratio set for the table.</summary>
  private sealed class TimedRewriter(string strategy, Microsoft.Extensions.Time.Testing.FakeTimeProvider clock, Dictionary<string, double?> after) : ITableRewriter {
    public string Strategy { get; } = strategy;
    public bool CanRun => true;
    public string CannotRunReason => string.Empty;
    public Task<double?> RewriteAsync(IWorkCoordinator coordinator, string tableName, CancellationToken cancellationToken) {
      clock.Advance(TimeSpan.FromSeconds(3));
      return Task.FromResult(after[tableName]);
    }
  }

  /// <summary>Reads the table statistics meter's instruments for one test.</summary>
  private sealed class MeterReadings : IDisposable {
    private readonly Whizbang.Core.Tests.Observability.TestMeterFactory _factory = new();
    private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
    private readonly List<(string Name, double Value, Dictionary<string, object?> Tags, bool Observable)> _readings = [];

    public MeterReadings() {
      Metrics = new Whizbang.Core.Observability.TableStatisticsMetrics(new Whizbang.Core.Observability.WhizbangMetrics(_factory));
      var meter = _factory.CreatedMeters[0];
      _listener.InstrumentPublished = (instrument, listener) => {
        if (instrument.Meter == meter) {
          listener.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => _add(i, v, tags));
      _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => _add(i, v, tags));
      _listener.Start();
    }

    public Whizbang.Core.Observability.TableStatisticsMetrics Metrics { get; }

    private void _add(System.Diagnostics.Metrics.Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) {
      // A passive counter reports its untagged series at zero from construction; the tests read the tagged ones.
      if (tags.IsEmpty) {
        return;
      }
      var map = new Dictionary<string, object?>(StringComparer.Ordinal);
      foreach (var tag in tags) {
        map[tag.Key] = tag.Value;
      }
      _readings.Add((instrument.Name, value, map, instrument.IsObservable));
    }

    public List<(string Name, double Value, Dictionary<string, object?> Tags, bool Observable)> Of(string name) {
      _readings.RemoveAll(r => r.Observable);
      _listener.RecordObservableInstruments();
      return [.. _readings.Where(r => r.Name == name)];
    }

    public void Dispose() {
      _listener.Dispose();
      _factory.Dispose();
    }
  }

  [Test]
  public async Task Descriptor_DeclaresThePostReadyMaintainerShapeAsync() {
    var descriptor = _stepOver(new RewriteCoordinator()).Descriptor;

    await Assert.That(descriptor.Name).IsEqualTo(FrameworkStartupSteps.REWRITE);
    await Assert.That(descriptor.RequiredCapability).IsEqualTo(StartupDuties.MAINTAINER)
      .Because("one instance rewrites — exclusivity follows the capability the step requires");
    await Assert.That(descriptor.NonHolderBehavior).IsEqualTo(NonHolderBehavior.Skip)
      .Because("nobody blocks on a VACUUM FULL");
    await Assert.That(descriptor.Blocking).IsFalse()
      .Because("deliberately unbounded work must never gate Ready");
    await Assert.That(descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE])
      .Because("without a capability registry there is no Capabilities step to wait for");
  }

  [Test]
  public async Task Descriptor_WithACapabilityRegistry_RunsAfterTheCapabilitiesStepAsync() {
    var descriptor = _stepWith(new RewriteCoordinator(), TableRewriteStrategy.Auto, await _squeezeAsync(CapabilityState.Ready)).Descriptor;

    await Assert.That(descriptor.DependsOn).IsEquivalentTo([FrameworkStartupSteps.MIGRATE, CapabilitiesStartupStep.STEP_NAME])
      .Because("the step reads whether pg_squeeze is usable, which only the Capabilities step has probed");
  }

  [Test]
  public async Task WithoutOperatorPermission_SkipsWithTheStatedReasonAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 4.0, Requested: true) },
    };
    var report = await _stepOver(coordinator, allow: false).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason)
      .IsEqualTo("Auto detects and reports only: VACUUM FULL is not permitted (Whizbang:Workers:Maintenance:AllowTableRewrite = false)")
      .Because("the operator reads this reason to learn which switch holds the rewrite back");
    await Assert.That(coordinator.Rewritten).IsEmpty()
      .Because("the framework cannot know how large a consumer's table is; taking an ACCESS "
             + "EXCLUSIVE lock unattended must be opted into — same permission, new window");
  }

  [Test]
  public async Task WithNothingOwed_SkipsWithNoRewritesOwedAsync() {
    var report = await _stepOver(new RewriteCoordinator()).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsEqualTo("no rewrites owed")
      .Because("'found nothing to do' is a stated fact, distinct from 'not permitted to look'");
  }

  [Test]
  public async Task WithPermission_RewritesAndClearsOnlyConfirmedRequestsAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = {
        new TableRewriteCandidate("wh_event_store", 4.2, Requested: true),
        new TableRewriteCandidate("wh_outbox", 3.5, Requested: false),
      },
      RatioAfterRewrite = 1.0,
    };
    var report = await _stepOver(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(coordinator.Rewritten).Contains("wh_event_store");
    await Assert.That(coordinator.Rewritten).Contains("wh_outbox");
    await Assert.That(coordinator.Cleared).Contains("wh_event_store")
      .Because("a migration-recorded request is satisfied once the rewrite is confirmed to have worked");
    await Assert.That(coordinator.Cleared).DoesNotContain("wh_outbox")
      .Because("a detector-found candidate has no recorded request to clear");
    await Assert.That(report.Reason).IsEqualTo("rewrote 2 table(s)");
  }

  /// <summary>
  /// #3368: a rewrite that ran and brought no gain ends its request and records the ratio it reached, whether or not the
  /// table was queued: that record is the floor that keeps detection from queuing it, and the next boot from taking it
  /// again, before it regrows.
  /// </summary>
  [Test]
  [Arguments(true, 4.2)]
  [Arguments(false, 4.2)]
  [Arguments(true, 4.5)]
  public async Task RewriteWithoutGain_EndsTheRequest_AndRecordsTheRatioItReachedAsync(bool requested, double after) {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_event_store", 4.2, requested) },
      RatioAfterRewrite = after,
    };
    var report = await _stepOver(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Completed).IsEquivalentTo([
      new TableRewriteOutcome("wh_event_store", TableRewriteStrategies.VACUUM_FULL, TableRewriteReason.Bloat, 4.2, after),
    ]);
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).IsEqualTo("rewrote 0 table(s); 1 brought no gain, not rewritten again until regrown");
  }

  /// <summary>
  /// #3368: a blocking rewrite copies the dead rows an older open transaction might still see. When it leaves such rows
  /// and the table still measures at or over the line, it proved nothing about the table: the request stays queued for
  /// the next boot and no ratio is recorded, so no floor holds the table back. That is so whether the ratio fell a
  /// little or not at all.
  /// </summary>
  [Test]
  [Arguments(9.0, 3.0)]
  [Arguments(9.5, 3.0)]
  [Arguments(8.0, 3.0)]
  [Arguments(3.0, 3.0)]
  [Arguments(9.0, 20.0)]
  public async Task ARewriteThatKeptDeadRows_AndLeftTheTableBloated_StaysQueued_AndRecordsNothingAsync(double after, double threshold) {
    using var meters = new MeterReadings();
    var logger = new FakeLogger<TableRewriteStartupStep>();
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_event_store", 9.0, Requested: true) { RewriteThreshold = threshold } },
      RatioAfterRewrite = after,
      UnremovableDeadRows = 18_500,
    };
    var options = new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true };

    var report = await _stepFor(coordinator, options, null, logger, meters.Metrics, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
      [new VacuumFullTableRewriter(Options.Create(options))]).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Rewritten).IsEquivalentTo(["wh_event_store"]).Because("one boot attempts a table once");
    await Assert.That(coordinator.Completed).IsEmpty();
    await Assert.That(coordinator.Cleared).IsEmpty();
    await Assert.That(report.Reason).IsEqualTo("rewrote 0 table(s); 1 left queued for the next boot");
    await Assert.That(meters.Of("whizbang.table.rewrites").Single().Tags["outcome"]).IsEqualTo("dead_rows_kept");
    await Assert.That(logger.Collector.GetSnapshot().Single().Message).IsEqualTo(string.Create(System.Globalization.CultureInfo.InvariantCulture,
      $"Rewrite step: wh_event_store was rewritten, but 18500 dead row(s) could not be removed yet because an older transaction was still open (9x (estimate) -> {after}x (estimate)); it stays owed a rewrite, and the next boot tries again"));
  }

  /// <summary>
  /// #3368's other side: a few dead rows left behind do not matter once the table measures under the line, and a rewrite
  /// that removed every dead row and still measures no better ends its request.
  /// </summary>
  [Test]
  [Arguments(1.2, 5L)]
  [Arguments(9.0, 0L)]
  public async Task ARewriteThatReachedTheLine_OrKeptNoDeadRows_EndsTheRequestAsync(double after, long deadRows) {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_event_store", 9.0, Requested: true) { RewriteThreshold = 3.0 } },
      RatioAfterRewrite = after,
      UnremovableDeadRows = deadRows,
    };

    await _stepOver(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Completed.Select(c => c.BloatAfter)).IsEquivalentTo([after]);
  }

  /// <summary>#3368: the log tells a rewrite that brought no gain, which ends its request, from one that did not run, which keeps it.</summary>
  [Test]
  public async Task TheLog_TellsARewriteWithoutGain_FromOneThatDidNotRunAsync() {
    var logger = new FakeLogger<TableRewriteStartupStep>();
    var coordinator = new RewriteCoordinator {
      Candidates = {
        new TableRewriteCandidate("wh_inbox", 4.0, Requested: true),
        new TableRewriteCandidate("wh_outbox", 6.0, Requested: true),
      },
    };
    var rewriter = new TimedRewriter(TableRewriteStrategies.VACUUM_FULL, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
      new() { ["wh_inbox"] = 4.0, ["wh_outbox"] = null });

    var report = await _stepFor(coordinator, new MaintenanceWorkerOptions { TableRewriteStrategy = TableRewriteStrategy.VacuumFull, AllowTableRewrite = true },
      null, logger, rewriters: [rewriter]).ExecuteAsync(CancellationToken.None);

    await Assert.That(logger.Collector.GetSnapshot().Select(r => r.Message)).IsEquivalentTo([
      "Rewrite step: wh_inbox rewrite did not reduce bloat (4x (estimate) -> 4x (estimate)); the request ends, and the table is offered again once it regrows past its post-rewrite floor",
      "Rewrite step: wh_outbox was not rewritten (the coordinator logged why); the request stays queued",
    ]);
    await Assert.That(coordinator.Cleared).IsEquivalentTo(["wh_inbox"]);
    await Assert.That(report.Reason).IsEqualTo(
      "rewrote 0 table(s); 1 brought no gain, not rewritten again until regrown; 1 left queued for the next boot");
  }

  [Test]
  public async Task RewriteThatReclaimsNothingMeasurable_LeavesTheRequestQueuedAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_event_store", 4.2, Requested: true) },
      RatioAfterRewrite = null,   // not rewritten, for example a table the role does not own
    };
    var report = await _stepOver(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Rewritten).Contains("wh_event_store");
    await Assert.That(coordinator.Cleared).IsEmpty()
      .Because("no measurement after the rewrite is no evidence it worked");
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).IsEqualTo("rewrote 0 table(s); 1 left queued for the next boot");
  }

  [Test]
  public async Task ResolvesTheRewriterByStrategyNameAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };
    var other = new RecordingRewriter("Other");
    var chosen = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepWith(coordinator, TableRewriteStrategy.VacuumFull, other, chosen).ExecuteAsync(CancellationToken.None);

    await Assert.That(chosen.Rewritten).IsEquivalentTo(["wh_outbox"])
      .Because("the step hands each owed table to the rewriter of the selected strategy");
    await Assert.That(other.Rewritten).IsEmpty()
      .Because("a registered rewriter of another strategy is never called, wherever it is registered");
    await Assert.That(coordinator.Rewritten).IsEmpty()
      .Because("the rewrite goes through the rewriter, not straight to the coordinator");
    await Assert.That(coordinator.Cleared).IsEquivalentTo(["wh_outbox"]);
    await Assert.That(report.Reason).IsEqualTo("rewrote 1 table(s)");
  }

  [Test]
  public async Task PgSqueeze_IsLeftToTheMaintenanceCycle_NotRunAtBootAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };
    var squeeze = new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE);
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepWith(coordinator, TableRewriteStrategy.PgSqueeze, await _squeezeAsync(CapabilityState.Ready), squeeze, vacuum)
      .ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsEqualTo(
      "PgSqueeze: online rewrite through pg_squeeze; the maintenance cycle performs it, largest bloat first, up to "
      + "Whizbang:Workers:Maintenance:OnlineRewriteMaxBytesPerCycle bytes per cycle");
    await Assert.That(squeeze.Rewritten).IsEmpty()
      .Because("the online rewrite is budgeted per maintenance cycle, so the boot step never runs it unbounded");
    await Assert.That(vacuum.Rewritten).IsEmpty()
      .Because("an explicit online choice is never replaced by a blocking rewrite, though AllowTableRewrite is true");
    await Assert.That(coordinator.Cleared).IsEmpty();
  }

  [Test]
  public async Task PgRepackInProcess_IsLeftToTheMaintenanceCycle_NotRunAtBootAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };
    var repack = new RecordingRewriter(TableRewriteStrategies.PG_REPACK);
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepWith(coordinator, TableRewriteStrategy.PgRepack, repack, vacuum).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsEqualTo(
      "PgRepack: online rewrite through pg_repack; the maintenance cycle performs it, largest bloat first, up to "
      + "Whizbang:Workers:Maintenance:OnlineRewriteMaxBytesPerCycle bytes per cycle");
    await Assert.That(repack.Rewritten).IsEmpty()
      .Because("pg_repack in process is budgeted per maintenance cycle like pg_squeeze, so the boot step never runs it unbounded");
    await Assert.That(vacuum.Rewritten).IsEmpty()
      .Because("an explicit online choice is never replaced by a blocking rewrite, though AllowTableRewrite is true");
    await Assert.That(coordinator.Cleared).IsEmpty();
  }

  [Test]
  public async Task AStrategyWithNoRegisteredRewriter_SaysSo_AndLeavesTheQueueAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };

    var report = await _stepWith(coordinator, TableRewriteStrategy.VacuumFull).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).EndsWith("; no table rewriter is registered for it, so requested tables stay queued");
    await Assert.That(coordinator.Cleared).IsEmpty();
  }

  [Test]
  public async Task Auto_WithPgSqueezeUsable_NamesTheOptIn_AndStartsNoOnlineRewriteAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };
    var squeeze = new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE);
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepWith(coordinator, TableRewriteStrategy.Auto,
      await _squeezeAsync(CapabilityState.Ready, CapabilityState.Provisionable), squeeze, vacuum).ExecuteAsync(CancellationToken.None);

    await Assert.That(squeeze.Rewritten).IsEmpty()
      .Because("Auto runs an online tool only where it is Ready on every database (#2319); one still provisionable is not");
    await Assert.That(vacuum.Rewritten).IsEquivalentTo(["wh_outbox"]).Because("AllowTableRewrite is true");
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Auto_ReportsPgSqueezeUsable_OnlyWhenItIsUsableOnEveryDatabaseAsync(bool everyDatabase) {
    var registry = everyDatabase
      ? await _squeezeAsync(CapabilityState.Ready, CapabilityState.Ready)
      : await _squeezeAsync(CapabilityState.Ready, CapabilityState.NotPermitted);
    var step = new TableRewriteStartupStep(
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [],
      Options.Create(new MaintenanceWorkerOptions()), registry, NullLogger<TableRewriteStartupStep>.Instance);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason!.Contains("pg_squeeze is usable", StringComparison.Ordinal)).IsEqualTo(everyDatabase);
  }

  [Test]
  public async Task Auto_WithARegistryThatProbesNoPostgres_DoesNotReportPgSqueezeUsableAsync() {
    var registry = new CapabilityRegistry([new FakeCapabilityProvider("broker", ["vhost-a"], FakeCapabilityProvider.Describe("broker", "x"))],
      NullLogger<CapabilityRegistry>.Instance);
    var step = new TableRewriteStartupStep(
      new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [],
      Options.Create(new MaintenanceWorkerOptions()), registry, NullLogger<TableRewriteStartupStep>.Instance);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Reason).DoesNotContain("pg_squeeze");
  }

  [Test]
  public async Task None_RewritesNothing_WhateverIsPermittedAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 3.5, Requested: true) },
    };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);

    var report = await _stepWith(coordinator, TableRewriteStrategy.None, vacuum).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).StartsWith("None: no table is rewritten");
    await Assert.That(vacuum.Rewritten).IsEmpty();
  }

  [Test]
  public async Task SelectedRewriterThatCannotRun_SkipsWithItsReasonBeforeTouchingTheDatabaseAsync() {
    var cannot = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL, canRun: false);

    // No coordinator registered: a skip that resolved one first would report the wrong reason.
    var report = await _stepWith(coordinator: null, TableRewriteStrategy.VacuumFull, cannot).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsEqualTo("VacuumFull is not usable here");
    await Assert.That(cannot.Rewritten).IsEmpty();
  }

  [Test]
  public async Task Constructor_RejectsMissingArgumentsAsync() {
    var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    var options = Options.Create(new MaintenanceWorkerOptions());
    var logger = NullLogger<TableRewriteStartupStep>.Instance;

    await Assert.That(() => new TableRewriteStartupStep(null!, [], options, null, logger)).Throws<ArgumentNullException>();
    await Assert.That(() => new TableRewriteStartupStep(scopeFactory, null!, options, null, logger)).Throws<ArgumentNullException>();
    await Assert.That(() => new TableRewriteStartupStep(scopeFactory, [], null!, null, logger)).Throws<ArgumentNullException>();
    await Assert.That(() => new TableRewriteStartupStep(scopeFactory, [], options, null, null!)).Throws<ArgumentNullException>();
  }

  // ---- the re-measure after a rewrite uses pgstattuple_approx while it is Ready (#1807) ----

  /// <summary>A registry with pgstattuple in <paramref name="state"/> on one database.</summary>
  private static async Task<CapabilityRegistry> _pgstattupleAsync(CapabilityState state) {
    var provider = new FakeCapabilityProvider("postgres", ["db-0"], FakeCapabilityProvider.Describe("postgres", "pgstattuple"));
    provider.States["pgstattuple"] = state;
    var registry = new CapabilityRegistry([provider], NullLogger<CapabilityRegistry>.Instance);
    await registry.RefreshAsync(CancellationToken.None);
    return registry;
  }

  [Test]
  public async Task WhenPgstattupleIsReady_TheReMeasureIsApprox_AndItDecidesTheOutcomeAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = {
        new TableRewriteCandidate("wh_outbox", 4.0, Requested: true) { Method = Whizbang.Core.Observability.BloatMeasurementMethod.Approx },
        new TableRewriteCandidate("wh_inbox", 4.0, Requested: true) { Method = Whizbang.Core.Observability.BloatMeasurementMethod.Approx },
      },
      ApproxAfter = { ["wh_outbox"] = 1.1, ["wh_inbox"] = 4.2 },
    };
    // The rewriter's own (estimate) re-measure says both improved; the measurement says only one did.
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL, ratioAfter: 1.2);
    var step = _stepWith(coordinator, TableRewriteStrategy.VacuumFull, await _pgstattupleAsync(CapabilityState.Ready), vacuum);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Measured).IsEquivalentTo([
      ("wh_outbox", Whizbang.Core.Observability.BloatMeasurementMethod.Approx),
      ("wh_inbox", Whizbang.Core.Observability.BloatMeasurementMethod.Approx),
    ]);
    await Assert.That(coordinator.Completed.Select(c => (c.TableName, c.BloatAfter))).IsEquivalentTo([("wh_outbox", 1.1), ("wh_inbox", 4.2)]);
    await Assert.That(report.Reason).IsEqualTo("rewrote 1 table(s); 1 brought no gain, not rewritten again until regrown");
  }

  [Test]
  public async Task WhilePgstattupleIsNotReady_TheRewritersReMeasureDecidesAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 4.0, Requested: true) },
      ApproxAfter = { ["wh_outbox"] = 4.2 },
    };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL, ratioAfter: 1.2);
    var step = _stepWith(coordinator, TableRewriteStrategy.VacuumFull, await _pgstattupleAsync(CapabilityState.Provisionable), vacuum);

    await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Measured).IsEmpty();
    await Assert.That(coordinator.Cleared).IsEquivalentTo(["wh_outbox"]);
  }

  // ---- #2300: a lowered fillfactor waits for an online strategy ----

  private static TableRewriteCandidate _fillFactorDecrease(string table) =>
    new(table, 1.1, Requested: true) { Reason = TableRewriteReason.FillFactorDecrease };

  private static (TableRewriteStartupStep Step, FakeLogger<TableRewriteStartupStep> Logger) _loggedStep(
      RewriteCoordinator coordinator, TableRewriteStrategy strategy, bool allow, params ITableRewriter[] rewriters) {
    var services = new ServiceCollection().AddSingleton<IWorkCoordinator>(coordinator).BuildServiceProvider();
    var logger = new FakeLogger<TableRewriteStartupStep>();
    var step = new TableRewriteStartupStep(
      scopeFactory: services.GetRequiredService<IServiceScopeFactory>(),
      rewriters: rewriters,
      options: Options.Create(new MaintenanceWorkerOptions { TableRewriteStrategy = strategy, AllowTableRewrite = allow }),
      capabilities: null,
      logger: logger);
    return (step, logger);
  }

  private static string[] _waiting(FakeLogger<TableRewriteStartupStep> logger) =>
    [.. logger.Collector.GetSnapshot().Select(r => r.Message).Where(m => m.Contains("lowered fillfactor", StringComparison.Ordinal))];

  /// <summary>
  /// #2300: VACUUM FULL is permitted for bloat, and still never takes a table offered only because its fillfactor was
  /// lowered: that rewrite is for an online strategy alone. The bloated table beside it is rewritten as before, and the
  /// start says once which tables wait and what would rewrite them.
  /// </summary>
  [Test]
  public async Task VacuumFull_NeverTakesAFillFactorDecrease_AndTheStartSaysItWaitsAsync() {
    var coordinator = new RewriteCoordinator {
      Candidates = { new TableRewriteCandidate("wh_outbox", 4.0, Requested: true), _fillFactorDecrease("wh_per_order"), _fillFactorDecrease("wh_per_item") },
    };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);
    var (step, logger) = _loggedStep(coordinator, TableRewriteStrategy.Auto, allow: true, vacuum);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(vacuum.Rewritten).IsEquivalentTo(["wh_outbox"])
      .Because("a lowered fillfactor on a compact table is never worth an ACCESS EXCLUSIVE lock taken unattended");
    await Assert.That(report.Reason).IsEqualTo("rewrote 1 table(s)");
    var waiting = _waiting(logger);
    await Assert.That(waiting).Count().IsEqualTo(1).Because("one line per start, naming every table that waits");
    await Assert.That(waiting[0]).Contains("wh_per_order, wh_per_item")
      .And.Contains("Whizbang:Workers:Maintenance:TableRewriteStrategy")
      .And.Contains("PgSqueeze").And.Contains("PgRepack")
      .And.Contains("VACUUM FULL is never used");
  }

  /// <summary>#2300: with no rewrite permitted at all, the request still waits and the start still says so.</summary>
  [Test]
  [Arguments(TableRewriteStrategy.Auto, false)]
  [Arguments(TableRewriteStrategy.None, true)]
  public async Task NoRewritePermitted_AFillFactorDecreaseWaits_AndTheStartSaysSoAsync(TableRewriteStrategy strategy, bool allow) {
    var coordinator = new RewriteCoordinator { Candidates = { _fillFactorDecrease("wh_per_order") } };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);
    var (step, logger) = _loggedStep(coordinator, strategy, allow, vacuum);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(vacuum.Rewritten).IsEmpty();
    await Assert.That(coordinator.Cleared).IsEmpty();
    await Assert.That(_waiting(logger)).Count().IsEqualTo(1);
  }

  /// <summary>#2300: only fillfactor decreases owed, VACUUM FULL permitted: nothing is rewritten and the start says why.</summary>
  [Test]
  public async Task OnlyFillFactorDecreasesOwed_VacuumFullRewritesNothingAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { _fillFactorDecrease("wh_per_order") } };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);
    var (step, _) = _loggedStep(coordinator, TableRewriteStrategy.VacuumFull, allow: true, vacuum);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).IsEqualTo("no rewrites owed");
    await Assert.That(vacuum.Rewritten).IsEmpty();
  }

  /// <summary>#2300: under an online strategy the maintenance cycle honors the request, so the start logs no wait.</summary>
  [Test]
  public async Task AnOnlineStrategy_LogsNoWait_ForTheCycleHonorsItAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { _fillFactorDecrease("wh_per_order") } };
    var (step, logger) = _loggedStep(coordinator, TableRewriteStrategy.PgSqueeze, allow: false,
      new RecordingRewriter(TableRewriteStrategies.PG_SQUEEZE));

    await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(_waiting(logger)).IsEmpty();
  }

  /// <summary>#2300: a start with no fillfactor decrease owed logs no wait.</summary>
  [Test]
  public async Task NoFillFactorDecreaseOwed_LogsNoWaitAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 4.0, Requested: true) } };
    var (step, logger) = _loggedStep(coordinator, TableRewriteStrategy.Auto, allow: false);

    await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(_waiting(logger)).IsEmpty();
  }

  /// <summary>#2300: a start that rewrites nothing and has no coordinator registered skips with the plan's reason.</summary>
  [Test]
  public async Task NoRewritePermitted_WithNoCoordinator_SkipsWithThePlansReasonAsync() {
    var report = await _stepWith(coordinator: null, TableRewriteStrategy.None).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).StartsWith("None: no table is rewritten");
  }

  /// <summary>#2301: <c>Online</c> is left to the maintenance cycle, which picks the strategy each cycle; nothing runs at boot.</summary>
  [Test]
  public async Task Online_IsLeftToTheMaintenanceCycle_NotRunAtBootAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_per_order", 4.0, Requested: true), _fillFactorDecrease("wh_per_item") } };
    var vacuum = new RecordingRewriter(TableRewriteStrategies.VACUUM_FULL);
    var (step, logger) = _loggedStep(coordinator, TableRewriteStrategy.Online, allow: true, vacuum);

    var report = await step.ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Skipped);
    await Assert.That(report.Reason).StartsWith("Online: ").And.Contains("the maintenance cycle performs it");
    await Assert.That(vacuum.Rewritten).IsEmpty();
    await Assert.That(_waiting(logger)).IsEmpty().Because("the cycle rewrites it, so nothing waits for a strategy");
  }

  /// <summary>#2301: the boot-time rewrite records the strategy that carried the request out, as the request is cleared.</summary>
  [Test]
  public async Task ARewriteAtBoot_RecordsItsStrategyAsync() {
    var coordinator = new RewriteCoordinator { Candidates = { new TableRewriteCandidate("wh_outbox", 4.0, Requested: true) } };

    await _stepOver(coordinator).ExecuteAsync(CancellationToken.None);

    await Assert.That(coordinator.Completed).IsEquivalentTo([
      new TableRewriteOutcome("wh_outbox", TableRewriteStrategies.VACUUM_FULL, TableRewriteReason.Bloat, 4.0, 1.0)]);
  }
}
