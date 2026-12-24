// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3294: a coverage-gap backlog many times the audit's budget. The per-stream path repaired
/// <c>MaxAutoRebuildsPerAudit</c> streams an audit, about 120 a day against hundreds of thousands of gaps, and its health
/// fact read one capped page of the walk, never the size of the backlog. A perspective past the catch-up threshold is now
/// repaired by one bulk catch-up, the fact states the total of a whole lap of the walk ("at least" while the lap is in
/// progress), and the log says one line per perspective per page instead of one per gap. A small gap count still takes
/// the per-stream path.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveGapRepairLedger.cs</code-under-test>
public class IntegrityAuditWorkerCoverageBacklogTests {
  private const string ORDERS = "OrdersPerspective";
  private const string ITEMS = "ItemsPerspective";
  private const string LAP_IN_PROGRESS = "coverage_gap_streams_lap_in_progress";

  // The per-gap warning the audit logged for every gap of every page, and the line that replaces it.
  private const int PER_GAP_LINE = 82;
  private const int PER_PERSPECTIVE_LINE = 103;
  private const int LAP_LINE = 104;
  private const int QUEUED_LINE = 105;
  private const int FINISHED_LINE = 106;

  [Test]
  public async Task AStoreWithFarMoreGapsThanTheBudget_IsFullyRepaired_WithinABoundedNumberOfAuditsAsync() {
    // 1,000 gaps of one perspective against the default budget of 5 rebuilds an audit: 200 audits on the per-stream path.
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 1000).Select(_ => _gap(ORDERS))]);
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    for (var audit = 0; audit < 3; audit++) {
      await harness.Worker.RunAuditOnceAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.Remaining.Count).IsEqualTo(0)
      .Because("a perspective whose gaps pass the catch-up threshold is repaired by one bulk catch-up of its gap streams, " +
               "not 5 streams an audit, so the backlog is gone within a bounded number of audits (#3294)");
    var catchUps = harness.Rebuilds.Requests.Where(r => r.IncludeStreamIds is null).ToList();
    await Assert.That(catchUps.Count).IsEqualTo(1).Because("one catch-up per perspective, never one per audit while it runs");
    await Assert.That(catchUps[0].PerspectiveNames).IsEquivalentTo([ORDERS]);
    await Assert.That(catchUps[0].RequestedBy).IsEqualTo(Whizbang.Core.Operations.OperationRequesters.INTEGRITY_AUDIT);
    await Assert.That(harness.Rebuilds.Requests.Count(r => r.IncludeStreamIds is not null)).IsEqualTo(0)
      .Because("the gaps the catch-up covers spend none of the per-stream budget");
  }

  [Test]
  public async Task ASmallGapCount_StillTakesThePerStreamPathAsync() {
    var gaps = new[] { _gap(ORDERS), _gap(ORDERS), _gap(ITEMS) };
    var coordinator = new BacklogCoordinator(gaps);
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests.ConvertAll(r => r.IncludeStreamIds?.Single()))
      .IsEquivalentTo(gaps.Select(g => (Guid?)g.StreamId).ToList())
      .Because("below the threshold each gap is rebuilt alone, with the back-off and refusals of the per-stream path");
    await Assert.That(coordinator.Remaining.Count).IsEqualTo(0);
  }

  [Test]
  public async Task TheFact_StatesTheLapTotal_AndAtLeastWhileTheLapIsInProgressAsync() {
    // 250 gaps on 250 streams, walked 100 an audit: a lap is three audits.
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 250).Select(_ => _gap(ORDERS))]);
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, clock);

    var readings = new List<(long Streams, long LapInProgress, DateTimeOffset At)>();
    for (var audit = 0; audit < 4; audit++) {
      await harness.Worker.RunAuditOnceAsync(CancellationToken.None);
      readings.Add(coordinator.Fact());
      clock.Advance(TimeSpan.FromHours(1));
    }

    var lapCompletedAt = new DateTimeOffset(2026, 12, 23, 11, 0, 0, TimeSpan.Zero);
    await Assert.That(readings.ConvertAll(r => r.Streams)).IsEquivalentTo([100L, 200L, 250L, 250L],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the fact is the lap's count, not the capped page's: 100, then 200 and the lap's 250, which stands while the " +
               "next lap has found fewer");
    await Assert.That(readings[0]).IsEqualTo((100L, 1L, new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero)))
      .Because("mid-lap the fact counts what the lap has found so far, and says it is at least that many");
    await Assert.That(readings[1]).IsEqualTo((200L, 1L, new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero)))
      .Because("the count is the lap's, not the page's: the second page adds to the first");
    await Assert.That(readings[2]).IsEqualTo((250L, 0L, lapCompletedAt))
      .Because("a completed lap states its exact total, recorded at the lap's completion");
    await Assert.That(readings[3]).IsEqualTo((250L, 0L, lapCompletedAt))
      .Because("the next lap has found fewer than the last one's total so far, so the completed total stands");
  }

  [Test]
  public async Task EachPage_LogsOneLinePerPerspective_WithASampleOfItsStreams_NotOneLinePerGapAsync() {
    // In the walk's order: the sample is the first streams of the perspective on the page.
    var orders = Enumerable.Range(0, 40).Select(_ => _gap(ORDERS)).OrderBy(g => g.StreamId).ToList();
    var items = Enumerable.Range(0, 10).Select(_ => _gap(ITEMS)).ToList();
    var coordinator = new BacklogCoordinator([.. orders, .. items]);
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly });

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Logger.Count(PER_GAP_LINE)).IsEqualTo(0)
      .Because("one warning per gap flooded the log with 100 lines an audit, all for streams the next page moved past");
    var lines = harness.Logger.Messages(PER_PERSPECTIVE_LINE);
    await Assert.That(lines.Count).IsEqualTo(2).Because("one line per perspective found on the page");
    var ordersLine = lines.Single(l => l.Contains(ORDERS, StringComparison.Ordinal));
    await Assert.That(ordersLine).Contains("40");
    await Assert.That(ordersLine).Contains(orders[0].StreamId.ToString());
    await Assert.That(ordersLine).DoesNotContain(orders[^1].StreamId.ToString())
      .Because("the line carries a sample of the streams, not all of them");
  }

  [Test]
  public async Task AQueuedCatchUp_IsNotQueuedAgainWhileTheLedgerShowsItQueuedOrRunning_AndIsForgottenOnceFinishedAsync() {
    // The rebuild queue runs the catch-up later, so the gaps stay until it does; the audit reads the ledger for its state.
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 300).Select(_ => _gap(ORDERS))]);
    var ledger = new StateLedger();
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      ledger: ledger, repairsCatchUps: false);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // page 1 of 3: queued
    var catchUp = harness.Rebuilds.Requests.Single();
    ledger.States[Whizbang.Core.Operations.OperationIds.ForRebuild(catchUp.RequestId!.Value, ORDERS)] =
      Whizbang.Core.Operations.OperationState.Requested;
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // page 2: still queued
    ledger.States[Whizbang.Core.Operations.OperationIds.ForRebuild(catchUp.RequestId!.Value, ORDERS)] =
      Whizbang.Core.Operations.OperationState.Running;
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // page 3: still running
    var whileRunning = harness.Rebuilds.Requests.Count;
    ledger.States[Whizbang.Core.Operations.OperationIds.ForRebuild(catchUp.RequestId!.Value, ORDERS)] =
      Whizbang.Core.Operations.OperationState.Succeeded;
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // finished; the empty page ends the lap it waits
    var afterFinish = harness.Rebuilds.Requests.Count;
    var perStreamBeforeTheWait = harness.Rebuilds.Requests.Count(r => r.IncludeStreamIds is not null);
    for (var audit = 0; audit < 3; audit++) {
      await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // the wait is over: the gaps it left get another
    }

    await Assert.That(catchUp.Mode).IsEqualTo(Whizbang.Core.Perspectives.RebuildMode.CoverageCatchUp);
    await Assert.That(whileRunning).IsEqualTo(1).Because("a catch-up the ledger shows queued or running is never queued again");
    await Assert.That(afterFinish).IsEqualTo(1).Because("a finished catch-up waits a lap, so the next lap measures what it left");
    await Assert.That(harness.Rebuilds.Requests.Count(r => r.Mode == Whizbang.Core.Perspectives.RebuildMode.CoverageCatchUp)).IsEqualTo(2);
    await Assert.That(perStreamBeforeTheWait).IsEqualTo(0).Because("while a catch-up is queued or running its gaps spend no budget");
    await Assert.That(harness.Rebuilds.Requests.Count(r => r.IncludeStreamIds is not null)).IsEqualTo(10)
      .Because("while the perspective waits out the lap after a catch-up that left it past the threshold, its gaps take " +
               "the per-stream path, 5 an audit for the two audits of the wait");
    await Assert.That(harness.Logger.Count(QUEUED_LINE)).IsEqualTo(2);
    await Assert.That(harness.Logger.Messages(FINISHED_LINE)[0]).Contains("Succeeded");
    await Assert.That(harness.Logger.Messages(FINISHED_LINE)[1]).Contains("not recorded")
      .Because("a catch-up the ledger does not hold is not running");
    await Assert.That(harness.Logger.Messages(LAP_LINE).Single()).Contains($"{ORDERS}=300");
  }

  [Test]
  public async Task AReportOnlyAudit_QueuesNoCatchUp_HoweverLargeTheBacklogAsync() {
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 300).Select(_ => _gap(ORDERS))]);
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly });

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests).IsEmpty().Because("report-only repairs nothing, in bulk or per stream");
  }

  [Test]
  public async Task WithTheThresholdOff_EveryGapTakesThePerStreamPathAsync() {
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 300).Select(_ => _gap(ORDERS))]);
    using var harness = new Harness(coordinator,
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, CoverageCatchUpThreshold = 0 });

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests.Count).IsEqualTo(5);
    await Assert.That(harness.Rebuilds.Requests.All(r => r.IncludeStreamIds is not null)).IsTrue();
  }

  [Test]
  public async Task WithMetrics_EachQueuedCatchUpIsCountedPerPerspectiveAsync() {
    var coordinator = new BacklogCoordinator([.. Enumerable.Range(0, 120).Select(_ => _gap(ORDERS))]);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var counted = new List<(long Value, string? Perspective)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CoverageCatchUpsRequested.Meter)
            && instrument.Name == "whizbang.stream_integrity.coverage_catch_ups_requested") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      string? perspective = null;
      foreach (var tag in tags) {
        if (tag.Key == "perspective") {
          perspective = tag.Value as string;
        }
      }
      counted.Add((value, perspective));
    });
    listener.Start();
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped },
      metrics: metrics);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(counted.Sum(c => c.Value)).IsEqualTo(1L);
    await Assert.That(counted.Where(c => c.Value > 0).Select(c => c.Perspective).Distinct().Single()).IsEqualTo(ORDERS);
  }

  [Test]
  public async Task AGapOnAStateBasedStream_StaysOnTheOperatorsLine_AndCountsTowardNoCatchUpAsync() {
    var gaps = Enumerable.Range(0, 60).Select(_ => _gap(ORDERS)).ToList();
    var coordinator = new BacklogCoordinator(gaps) { StateBased = [.. gaps.Select(g => g.StreamId)] };
    using var harness = new Harness(coordinator, new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped });

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests).IsEmpty()
      .Because("a rebuild refuses a state-based stream, so neither path asks for one");
    await Assert.That(harness.Logger.Messages(PER_PERSPECTIVE_LINE).Single()).Contains("60 for an operator");
  }

  private static PerspectiveCoverageGap _gap(string perspective) =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = perspective, EventCount = 3 };

  /// <summary>
  /// A store of coverage gaps that pages like the real walk (ordered by stream, then perspective), repairs each stream a
  /// rebuild names, and keeps the health facts the audit records.
  /// </summary>
  private sealed class BacklogCoordinator(IReadOnlyList<PerspectiveCoverageGap> gaps) : NoOpWorkCoordinator, IWorkCoordinator {
    public List<PerspectiveCoverageGap> Remaining { get; } =
      [.. gaps.OrderBy(g => g.StreamId).ThenBy(g => g.PerspectiveName, StringComparer.Ordinal)];
    public HashSet<Guid> StateBased { get; init; } = [];

    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(
        IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(StateBased.Contains)]);
    private readonly Dictionary<string, (long Value, DateTimeOffset At)> _facts = [];


    public void Rebuilt(string perspective, IReadOnlyList<Guid>? streams) =>
      Remaining.RemoveAll(g => g.PerspectiveName == perspective && streams?.Contains(g.StreamId) != false);

    public (long Streams, long LapInProgress, DateTimeOffset At) Fact() {
      var streams = _facts[IntegrityHealthFacts.COVERAGE_GAP_STREAMS];
      var lap = _facts.GetValueOrDefault(LAP_IN_PROGRESS);
      return (streams.Value, lap.Value, streams.At);
    }

    public Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
        TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after, int maxStreamsPerQuery,
        CancellationToken cancellationToken = default) {
      var start = after is null
        ? 0
        : Remaining.FindIndex(g => g.StreamId.CompareTo(after.StreamId) > 0
                               || (g.StreamId == after.StreamId && string.CompareOrdinal(g.PerspectiveName, after.PerspectiveName) > 0));
      return Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>(start < 0 ? [] : [.. Remaining.Skip(start).Take(maxGaps)]);
    }

    public Task IntegrityRecordHealthFactAsync(
        Guid originServiceId, string fact, long value, DateTimeOffset at, CancellationToken cancellationToken = default) {
      _facts[fact] = (value, at);
      return Task.CompletedTask;
    }
  }

  private sealed class CaptureRebuildHandler(BacklogCoordinator coordinator, bool repairsCatchUps)
      : Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler {
    public List<RebuildPerspectiveCommand> Requests { get; } = [];

    /// <summary>A rebuild of named streams repairs them; one that names no stream (a catch-up run by the rebuild
    /// queue) repairs every gap of its perspective.</summary>
    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      Requests.Add(message);
      if (message.IncludeStreamIds is null && !repairsCatchUps) {
        return ValueTask.CompletedTask;   // queued: the rebuild queue runs it later
      }
      foreach (var perspective in message.PerspectiveNames!) {
        coordinator.Rebuilt(perspective, message.IncludeStreamIds);
      }
      return ValueTask.CompletedTask;
    }
  }

  private sealed class CaptureDispatcher : FakeDispatcher, IDispatcher {
    public new Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) =>
      Task.FromResult<IDeliveryReceipt>(new FakeDeliveryReceipt());
  }

  private sealed class EventLogger : ILogger<IntegrityAuditWorker> {
    private readonly List<(int EventId, string Message)> _entries = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_entries) { _entries.Add((eventId.Id, formatter(state, exception))); }
    }
    public int Count(int eventId) {
      lock (_entries) { return _entries.Count(e => e.EventId == eventId); }
    }
    public List<string> Messages(int eventId) {
      lock (_entries) { return [.. _entries.Where(e => e.EventId == eventId).Select(e => e.Message)]; }
    }
  }

  /// <summary>An operations ledger that answers the state a test set for an operation, and nothing for the rest.</summary>
  private sealed class StateLedger : Whizbang.Core.Operations.IOperationLedger {
    public Dictionary<Guid, Whizbang.Core.Operations.OperationState> States { get; } = [];

    public Task<Whizbang.Core.Operations.OperationRecord?> ReadOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
      Task.FromResult(States.TryGetValue(operationId, out var state)
        ? new Whizbang.Core.Operations.OperationRecord(operationId, Whizbang.Core.Operations.OperationKinds.PERSPECTIVE_REBUILD,
            ORDERS, Whizbang.Core.Perspectives.RebuildMode.CoverageCatchUp, null, "integrity-audit", state, 1, null, null,
            DateTimeOffset.UnixEpoch, null, null, null)
        : null);

    public Task<Whizbang.Core.Operations.StreamRebuildRecord?> ReadLastStreamRebuildAsync(
        string perspectiveName, Guid streamId, CancellationToken cancellationToken) =>
      Task.FromResult<Whizbang.Core.Operations.StreamRebuildRecord?>(null);
  }

  private sealed class Harness : IDisposable {
    private readonly ServiceProvider _services;

    public Harness(BacklogCoordinator coordinator, StreamIntegrityOptions options, TimeProvider? clock = null,
        Whizbang.Core.Operations.IOperationLedger? ledger = null, bool repairsCatchUps = true, StreamIntegrityMetrics? metrics = null) {
      Rebuilds = new CaptureRebuildHandler(coordinator, repairsCatchUps);
      var services = new ServiceCollection();
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
      services.AddSingleton<IDispatcher>(new CaptureDispatcher());
      services.AddSingleton<Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler>(Rebuilds);
      if (clock is not null) {
        services.AddSingleton(clock);
      }
      if (ledger is not null) {
        services.AddSingleton(ledger);
      }
      if (metrics is not null) {
        services.AddSingleton(metrics);
      }
      _services = services.BuildServiceProvider();
      Worker = new IntegrityAuditWorker(_services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options), Logger);
    }

    public IntegrityAuditWorker Worker { get; }
    public CaptureRebuildHandler Rebuilds { get; }
    public EventLogger Logger { get; } = new();

    public void Dispose() => _services.Dispose();
  }
}
