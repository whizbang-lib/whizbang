// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The repair of indexes a table rewrite damaged (#3442): which are rebuilt, when a stream is rebuilt from its events so
/// that a second row under its key can go, what is only reported, and how what is left shows.
/// </summary>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <code-under-test>src/Whizbang.Core/Workers/DamagedIndexRepairStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Observability/MaintenanceMetrics.cs</code-under-test>
public class DamagedIndexRepairStepTests {
  private const string TABLE = "wh_per_order__store";
  private const string PERSPECTIVE = "Orders";
  private static readonly Guid _one = new("00000000-0000-0000-0000-000000000001");
  private static readonly Guid _two = new("00000000-0000-0000-0000-000000000002");
  private static readonly Guid _three = new("00000000-0000-0000-0000-000000000003");

  private static DamagedIndex _damaged(string index = "pk", long? blank = 9, long duplicates = 0, bool keyed = true) =>
    new(TABLE, index) { BlankEntries = blank, DuplicateKeys = duplicates, KeyedByStream = keyed };

  private sealed class Coordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public List<DamagedIndex> Found { get; init; } = [];
    public Dictionary<string, QueueIndexRebuild> Outcomes { get; } = [];
    public HashSet<string> Throws { get; } = [];
    public List<Guid> Duplicated { get; init; } = [];
    public List<string> Calls { get; init; } = [];
    public TimeSpan? LockTimeout { get; private set; }

    public Task<IReadOnlyList<DamagedIndex>> GetDamagedIndexesAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyList<DamagedIndex>>([.. Found]);

    public Task<QueueIndexRebuild> RebuildDamagedIndexAsync(DamagedIndex index, TimeSpan lockTimeout, CancellationToken cancellationToken = default) {
      Calls.Add($"reindex {index.IndexName}");
      LockTimeout = lockTimeout;
      return Throws.Contains(index.IndexName)
        ? throw new InvalidOperationException("the server went away")
        : Task.FromResult(Outcomes.GetValueOrDefault(index.IndexName) ?? new QueueIndexRebuild(8192));
    }

    public Task<IReadOnlyList<Guid>> GetDuplicatedStreamsAsync(DamagedIndex index, Guid after, int limit, CancellationToken cancellationToken = default) {
      Calls.Add($"list {limit}");
      return Task.FromResult<IReadOnlyList<Guid>>([.. Duplicated.Where(d => d.CompareTo(after) > 0).Take(limit)]);
    }

    public Task<int> RemoveDuplicateRowsAsync(DamagedIndex index, Guid streamId, CancellationToken cancellationToken = default) {
      Calls.Add($"remove {streamId.ToString()[^1]}");
      return Task.FromResult(1);
    }
  }

  private sealed class Rebuilder(List<string> calls) : IPerspectiveRebuilder {
    public Queue<RebuildResult> Results { get; } = [];
    public HashSet<Guid> Throws { get; } = [];
    public List<RebuildTrigger> Triggers { get; } = [];
    public static RebuildResult Rebuilt => new(PERSPECTIVE, 1, 3, TimeSpan.Zero, true, null) { StreamsRequested = 1 };

    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) =>
      throw new NotSupportedException("the repair says who asked");

    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin, CancellationToken ct = default) {
      calls.Add($"rebuild {perspectiveName} {streamIds.Single().ToString()[^1]}");
      Triggers.Add(origin.Trigger);
      if (Throws.Contains(streamIds.Single())) {
        throw new InvalidOperationException("the replay stopped partway");
      }
      return Task.FromResult(Results.TryDequeue(out var result) ? result : Rebuilt);
    }

    public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) => Task.FromResult<RebuildStatus?>(null);
  }

  /// <summary>Knows the perspective by the name the registry keeps, and nothing else about tables.</summary>
  private sealed class Tables(string? registered) : IPerspectiveTableSwapper {
    public Task<string?> FindPerspectiveAsync(string table, CancellationToken cancellationToken) =>
      Task.FromResult(table == registered ? PERSPECTIVE : null);
    public Task<string?> FindTableAsync(string modelTypeName, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<string> CreateShadowAsync(string liveTable, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task DeleteRowsAsync(string table, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<string?> SwapAsync(PerspectiveTableSwap swap, Func<CancellationToken, Task> underWriteLock, CancellationToken cancellationToken) =>
      throw new NotSupportedException();
    public Task DropAsync(string table, CancellationToken cancellationToken) => throw new NotSupportedException();
  }

  private static async Task<(FakeLogger<DamagedIndexRepairStep> Logger, MaintenanceMetrics Metrics, DamagedIndexRepairStep Step)> _runAsync(
      Coordinator? coordinator, Rebuilder? rebuilder = null, Tables? tables = null, int streams = 100, bool metered = true,
      DamagedIndexRepairStep? step = null) {
    var logger = new FakeLogger<DamagedIndexRepairStep>();
    var services = new ServiceCollection().AddMetrics();
    services.AddSingleton<WhizbangMetrics>();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(services.BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    if (metered) {
      services.AddSingleton(metrics);
    }
    if (coordinator is not null) {
      services.AddSingleton<IWorkCoordinator>(coordinator);
    }
    if (rebuilder is not null) {
      services.AddSingleton<IPerspectiveRebuilder>(rebuilder);
    }
    if (tables is not null) {
      services.AddSingleton<IPerspectiveTableSwapper>(tables);
    }
    step ??= new DamagedIndexRepairStep(
      Options.Create(new MaintenanceWorkerOptions { DamagedIndexStreamsPerCycle = streams, ReindexLockTimeout = TimeSpan.FromSeconds(7) }), logger);
    await step.RunAsync(services.BuildServiceProvider(), CancellationToken.None);
    return (logger, metrics, step);
  }

  private static async Task<ComponentHealth> _healthAsync(MaintenanceMetrics metrics) =>
    await new DamagedIndexHealthSource(metrics).ReportAsync(CancellationToken.None);

  [Test]
  public async Task WithNoCoordinator_ItDoesNothingAsync() {
    var (logger, metrics, step) = await _runAsync(null);

    await Assert.That(logger.Collector.Count).IsEqualTo(0);
    await Assert.That(metrics.CurrentDamagedIndexes).IsEmpty();
    await Assert.That(step.Name).IsEqualTo("damaged-index-repair");
  }

  [Test]
  public async Task ADamagedIndexWithOneRowPerKey_IsRebuilt_WarnsAndCountsItAsync() {
    var coordinator = new Coordinator { Found = [_damaged(), _damaged("expression", blank: null)] };

    var repaired = new List<string>();
    using var listener = new MeterListener {
      InstrumentPublished = static (instrument, l) => {
        if (instrument.Name == "whizbang.maintenance.damaged_index.repaired") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    // Only this test's step repairs indexes of this name, so another test's measurements are told apart by it.
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      if (value > 0 && tags.ToArray().Any(static t => t.Value is "expression")) {
        repaired.Add(string.Join(',', tags.ToArray().Select(static t => $"{t.Key}:{t.Value}")));
      }
    });
    listener.Start();

    var (logger, metrics, _) = await _runAsync(coordinator);
    listener.RecordObservableInstruments();

    await Assert.That(repaired).IsEquivalentTo([$"index:expression,table:{TABLE}"]);
    await Assert.That(coordinator.Calls).IsEquivalentTo(["reindex pk", "reindex expression"]);
    await Assert.That(coordinator.LockTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
    await Assert.That(logger.Collector.GetSnapshot().Select(static r => r.Level)).IsEquivalentTo([LogLevel.Warning, LogLevel.Information])
      .Because("damage found is a warning; an index rebuilt only because reading it cannot tell is not");
    await Assert.That((await _healthAsync(metrics)).State).IsEqualTo(ComponentState.Operational);
  }

  [Test]
  public async Task RowsUnderOneKeyOfAPerspective_AreResolvedFromTheEvents_ThenTheIndexIsRebuiltAsync() {
    var coordinator = new Coordinator { Found = [_damaged(duplicates: 2)], Duplicated = [_one, _two] };
    var rebuilder = new Rebuilder(coordinator.Calls);

    // The registry names the read model; the index is on the store behind it.
    var (logger, _, _) = await _runAsync(coordinator, rebuilder, new Tables("wh_per_order"));

    await Assert.That(coordinator.Calls).IsEquivalentTo([
      "list 100", "rebuild Orders 1", "remove 1", "rebuild Orders 1", "rebuild Orders 2", "remove 2", "rebuild Orders 2", "reindex pk",
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("no row goes before its stream was replayed, and the row left is written again");
    await Assert.That(rebuilder.Triggers.Distinct()).IsEquivalentTo([RebuildTrigger.IndexRepair]);
    await Assert.That(logger.Collector.GetSnapshot().Count(static r => r.Message.Contains("1 older copies"))).IsEqualTo(2);
  }

  /// <summary>Each way a rebuild can end without replaying the stream in full.</summary>
  public static IEnumerable<Func<RebuildResult>> NotRebuilt() {
    yield return static () => Rebuilder.Rebuilt with { Success = false, Error = "refused" };
    yield return static () => Rebuilder.Rebuilt with { StreamsProcessed = 0, StreamsSkipped = 1 };
    yield return static () => Rebuilder.Rebuilt with { StreamsWithoutModel = 1 };
  }

  [Test]
  [MethodDataSource(nameof(NotRebuilt))]
  public async Task AStreamThatCannotBeReplayed_KeepsBothRowsAsync(RebuildResult result) {
    var coordinator = new Coordinator { Found = [_damaged(duplicates: 1)], Duplicated = [_one], Outcomes = { ["pk"] = new QueueIndexRebuild(null) } };
    var rebuilder = new Rebuilder(coordinator.Calls);
    rebuilder.Results.Enqueue(result);

    var (logger, metrics, _) = await _runAsync(coordinator, rebuilder, new Tables(TABLE));

    await Assert.That(coordinator.Calls).IsEquivalentTo(["list 100", "rebuild Orders 1", "reindex pk"]);
    await Assert.That(logger.Collector.GetSnapshot().Where(static r => r.Level == LogLevel.Warning).Select(static r => r.Message))
      .Contains(static m => m.Contains("both rows are kept"));
    var health = await _healthAsync(metrics);
    await Assert.That(health.State).IsEqualTo(ComponentState.Degraded);
    await Assert.That(health.Detail).Contains("pk on wh_per_order__store (9 blank entries, 1 keys held by two or more rows)");
  }

  [Test]
  public async Task ARebuildThatThrowsPartway_RemovesNothing_AndTheOtherStreamsStillRunAsync() {
    var coordinator = new Coordinator { Found = [_damaged(duplicates: 2)], Duplicated = [_one, _two], Outcomes = { ["pk"] = new QueueIndexRebuild(null) } };
    var rebuilder = new Rebuilder(coordinator.Calls) { Throws = { _one } };

    var (logger, metrics, _) = await _runAsync(coordinator, rebuilder, new Tables(TABLE));

    await Assert.That(coordinator.Calls).IsEquivalentTo(
      ["list 100", "rebuild Orders 1", "rebuild Orders 2", "remove 2", "rebuild Orders 2", "reindex pk"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("the row of the stream whose replay failed is never removed");
    await Assert.That(logger.Collector.GetSnapshot().Single(static r => r.Exception is not null).Message).Contains("rebuilding stream");
    await Assert.That(logger.Collector.GetSnapshot().Select(static r => r.Message)).Contains(static m => m.Contains("both rows are kept"));
    await Assert.That(metrics.CurrentDamagedIndexes.Count).IsEqualTo(1);
  }

  [Test]
  public async Task WhenTheRebuildThatConfirmsTheRowFails_ItWarnsAsync() {
    var coordinator = new Coordinator { Found = [_damaged(duplicates: 1)], Duplicated = [_one] };
    var rebuilder = new Rebuilder(coordinator.Calls);
    rebuilder.Results.Enqueue(Rebuilder.Rebuilt);
    rebuilder.Results.Enqueue(Rebuilder.Rebuilt with { Success = false });

    var (logger, _, _) = await _runAsync(coordinator, rebuilder, new Tables(TABLE));

    await Assert.That(logger.Collector.GetSnapshot().Select(static r => r.Message)).Contains(static m => m.Contains("rebuild the stream"));
  }

  [Test]
  public async Task StreamsBeyondTheCyclesLimit_AreTakenOnLaterCycles_AndThoseThatCannotBeRebuiltDoNotHoldThemBackAsync() {
    var coordinator = new Coordinator {
      Found = [_damaged(duplicates: 3), _damaged("second", duplicates: 1)],
      Duplicated = [_one, _two, _three],
      Outcomes = { ["pk"] = new QueueIndexRebuild(null), ["second"] = new QueueIndexRebuild(null) },
    };
    var rebuilder = new Rebuilder(coordinator.Calls);
    for (var i = 0; i < 3; i++) {
      rebuilder.Results.Enqueue(Rebuilder.Rebuilt with { Success = false });
    }

    var (_, _, step) = await _runAsync(coordinator, rebuilder, new Tables(TABLE), streams: 2);
    await Assert.That(coordinator.Calls).IsEquivalentTo(["list 2", "rebuild Orders 1", "rebuild Orders 2", "reindex pk", "reindex second"])
      .Because("the first index used the cycle's streams up");
    coordinator.Calls.Clear();
    coordinator.Found.RemoveAt(1);

    await _runAsync(coordinator, rebuilder, new Tables(TABLE), step: step);
    await _runAsync(coordinator, rebuilder, new Tables(TABLE), step: step);

    await Assert.That(coordinator.Calls).IsEquivalentTo(
      ["list 2", "rebuild Orders 3", "reindex pk", "list 2", "rebuild Orders 1", "remove 1", "rebuild Orders 1", "rebuild Orders 2", "remove 2", "rebuild Orders 2", "reindex pk"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("the next cycle goes on after the last stream, then starts over");
  }

  /// <summary>What a table's duplicates need to be resolved, each missing in turn.</summary>
  [Test]
  [Arguments("not keyed by the stream")]
  [Arguments("turned off")]
  [Arguments("no rebuilder")]
  [Arguments("no table registry")]
  [Arguments("not one perspective's")]
  public async Task RowsUnderOneKeyThatNoEventsCanResolve_AreReportedAndLeftAsync(string why) {
    var coordinator = new Coordinator {
      Found = [_damaged(duplicates: 1, keyed: why != "not keyed by the stream")],
      Duplicated = [_one],
      Outcomes = { ["pk"] = new QueueIndexRebuild(null) },
    };

    var registered = why == "not one perspective's" ? null : TABLE;

    var (logger, metrics, _) = await _runAsync(coordinator,
      why == "no rebuilder" ? null : new Rebuilder(coordinator.Calls),
      why == "no table registry" ? null : new Tables(registered),
      streams: why == "turned off" ? 0 : 100);

    await Assert.That(coordinator.Calls).IsEquivalentTo(["reindex pk"]);
    await Assert.That(logger.Collector.GetSnapshot().Single().Message).Contains("decide which row is right");
    await Assert.That((await _healthAsync(metrics)).State).IsEqualTo(ComponentState.Degraded);
  }

  [Test]
  public async Task ARebuildThatGaveUpOrFailed_IsReported_AndTheRestStillRunAsync() {
    var coordinator = new Coordinator {
      Found = [_damaged("held"), _damaged("broken"), _damaged("fine")],
      Outcomes = { ["held"] = new QueueIndexRebuild(null) { GaveUp = true } },
      Throws = { "broken" },
    };

    var (logger, metrics, _) = await _runAsync(coordinator);

    await Assert.That(coordinator.Calls).IsEquivalentTo(["reindex held", "reindex broken", "reindex fine"]);
    var warnings = logger.Collector.GetSnapshot();
    await Assert.That(warnings[0].Message).Contains("gave up").And.Contains("Whizbang:Workers:Maintenance:ReindexLockTimeout");
    await Assert.That(warnings[1].Exception).IsTypeOf<InvalidOperationException>();
    await Assert.That(metrics.CurrentDamagedIndexes.Select(static d => d.IndexName)).IsEquivalentTo(["held", "broken"]);
  }

  [Test]
  public async Task WhatIsLeft_IsMeasuredByIndexAndTable_UntilTheReadingIsWithdrawnAsync() {
    var meters = new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();
    var metrics = new MaintenanceMetrics(new WhizbangMetrics(meters));
    var seen = new List<string>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter.Scope, meters) && instrument is ObservableGauge<long>
            && instrument.Name.StartsWith("whizbang.maintenance.damaged_index.", StringComparison.Ordinal)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
      seen.Add($"{instrument.Name["whizbang.maintenance.damaged_index.".Length..]}={value} {string.Join(',', tags.ToArray().Select(static t => $"{t.Key}:{t.Value}"))}"));
    listener.Start();

    metrics.UpdateDamagedIndexes([_damaged(duplicates: 2), _damaged("partial", blank: null, duplicates: 1), _damaged("suspect", blank: null)]);
    listener.RecordObservableInstruments();

    await Assert.That(seen).IsEquivalentTo([
      $"blank_entries=9 index:pk,table:{TABLE}", $"blank_entries=0 index:partial,table:{TABLE}",
      $"duplicate_keys=2 index:pk,table:{TABLE}", $"duplicate_keys=1 index:partial,table:{TABLE}",
    ]).Because("an index only suspected is not reported as damaged");
    await Assert.That((await _healthAsync(metrics)).Detail).Contains("partial on wh_per_order__store (0 blank entries, 1 keys");

    metrics.UpdateDamagedIndexes([_damaged("suspect", blank: null)]);
    await Assert.That((await _healthAsync(metrics)).State).IsEqualTo(ComponentState.Operational)
      .Because("damage that is only not ruled out is no reason to call the service degraded");

    seen.Clear();
    metrics.UpdateDamagedIndexes(null);
    listener.RecordObservableInstruments();
    await Assert.That(seen).IsEmpty().Because("an instance without the maintainer duty reports none");
    var health = new DamagedIndexHealthSource(metrics);
    await Assert.That((await _healthAsync(metrics)).State).IsEqualTo(ComponentState.Operational);
    await Assert.That(health.Component).IsEqualTo("index-integrity");
    await Assert.That(((IWhizbangHealthSource)health).WorstState).IsEqualTo(ComponentState.Degraded);
  }

  [Test]
  public async Task WithoutMetrics_ItStillRepairsAsync() {
    var coordinator = new Coordinator { Found = [_damaged()] };

    await _runAsync(coordinator, metered: false);

    await Assert.That(coordinator.Calls).IsEquivalentTo(["reindex pk"]);
  }

  [Test]
  public async Task TheStreamsPerCycle_DefaultTo100_BindFromConfiguration_AndAreValidatedAsync() {
    const string KEY = "Whizbang:Workers:Maintenance:DamagedIndexStreamsPerCycle";
    await Assert.That(new MaintenanceWorkerOptions().DamagedIndexStreamsPerCycle).IsEqualTo(100);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [KEY] = "5" }).Build());
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<MaintenanceWorkerOptions>>().Value.DamagedIndexStreamsPerCycle).IsEqualTo(5);
    var steps = provider.GetServices<IMaintenanceStep>().Select(static s => s.Name).ToList();
    await Assert.That(steps.IndexOf("damaged-index-repair")).IsGreaterThanOrEqualTo(0).And.IsLessThan(steps.IndexOf("online-table-rewrite"))
      .Because("a damaged table is repaired before it is squeezed again");
    await Assert.That(provider.GetServices<IWhizbangHealthSource>().OfType<DamagedIndexHealthSource>()).Count().IsEqualTo(1);

    await Assert.That(new MaintenanceWorkerOptionsValidator().Validate(null, new MaintenanceWorkerOptions { DamagedIndexStreamsPerCycle = 0 }).Succeeded).IsTrue();
    await Assert.That(new MaintenanceWorkerOptionsValidator().Validate(null, new MaintenanceWorkerOptions { DamagedIndexStreamsPerCycle = -1 }).FailureMessage)
      .Contains(KEY);
  }
}
