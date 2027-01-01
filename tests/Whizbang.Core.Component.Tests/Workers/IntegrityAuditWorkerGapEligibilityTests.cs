// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
/// #2719 and #2720: the local coverage audit spends its auto-rebuild budget only on gaps a rebuild can repair. A gap on a
/// state-based stream, which the rebuilder refuses, and a gap an earlier rebuild left unchanged are reported for an
/// operator and spend nothing, the gap query resumes where the last page ended, and a few gaps no rebuild can fix cannot
/// hold the budget away from the rest. The query walks the store in pages of the configured streams (#3087).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveGapRepairLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRebuildRefusals.cs</code-under-test>
public class IntegrityAuditWorkerGapEligibilityTests {
  private const string ORDERS = "OrdersPerspective";
  private const string ITEMS = "ItemsPerspective";

  [Test]
  public async Task AGapOnAStateBasedStream_IsReportedForAnOperator_AndTheBudgetGoesToTheNextGapAsync() {
    var stateBased = _gap(ORDERS);
    var next = _gap(ORDERS);
    var other = _gap(ITEMS);
    var coordinator = new GapCoordinator([stateBased, next, other]) { StateBased = [stateBased.StreamId] };
    using var harness = new Harness(coordinator, budget: 1);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests.ConvertAll(r => r.IncludeStreamIds!.Single())).IsEquivalentTo([next.StreamId])
      .Because("the rebuilder refuses a state-based stream, so asking for its rebuild did nothing and still spent the " +
               "budget; the budget goes to the next gap instead (#2720).");
    var report = harness.Dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Single(r => r.GapStreamId == stateBased.StreamId);
    await Assert.That(report.AutoRebuildRequested).IsFalse();
    await Assert.That(harness.Measured(StreamIntegrityMetrics.COVERAGE_GAP_STATE_BASED, ORDERS)).IsEqualTo(1L);
    await Assert.That(harness.Logger.Saw("state-based")).IsTrue()
      .Because("the operator is told which perspective, how many gaps and why");
    await Assert.That(coordinator.StateBasedAsked.Order().ToList()).IsEquivalentTo(new[] { ITEMS, ORDERS }.Order().ToList())
      .Because("the rebuilder's own rule is asked once per perspective on the page");
  }

  [Test]
  public async Task MoreUnfixableGapsThanBudget_OtherGapsAreStillRepairedOverSuccessiveAuditsAsync() {
    // #2719: five gaps a rebuild leaves as they are come first in the walk, two a rebuild repairs come last. Ordered by
    // the walk alone, the unfixable five took the whole budget every audit and the other two were never repaired.
    var unfixable = Enumerable.Range(0, 5).Select(_ => _gap(ORDERS)).ToList();
    var fixable = new[] { _gap(ITEMS), _gap(ITEMS) };
    var coordinator = new GapCoordinator([.. unfixable, .. fixable]) { Repairable = [.. fixable.Select(f => f.StreamId)] };
    using var harness = new Harness(coordinator, budget: 2);

    for (var audit = 0; audit < 4; audit++) {
      await harness.Worker.RunAuditOnceAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.Remaining.Select(g => g.StreamId).ToList()).IsEquivalentTo(unfixable.ConvertAll(g => g.StreamId))
      .Because("a gap a rebuild left unchanged backs off and an untried gap goes first, so both repairable gaps get a rebuild");
    await Assert.That(harness.Measured(StreamIntegrityMetrics.COVERAGE_GAP_UNCHANGED_AFTER_REBUILD, ORDERS)).IsGreaterThan(0L);
    await Assert.That(harness.Logger.Saw("backing off")).IsTrue();
  }

  [Test]
  public async Task AnUnchangedGap_IsRetriedAfterItsBackOff_AndAChangedOneAtOnceAsync() {
    var stuck = _gap(ORDERS);
    var coordinator = new GapCoordinator([stuck]);
    using var harness = new Harness(coordinator, budget: 5);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // rebuilt
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // unchanged: backing off
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // back-off over: rebuilt again
    var afterRetry = harness.Rebuilds.Requests.Count;
    coordinator.Replace(stuck, stuck with { EventCount = stuck.EventCount + 1 });
    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);   // changed: a new gap, rebuilt at once

    await Assert.That(afterRetry).IsEqualTo(2);
    await Assert.That(harness.Rebuilds.Requests.Count).IsEqualTo(3)
      .Because("a gap whose events moved since its rebuild is a different gap, and is not held by the old back-off");
    var reports = harness.Dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Select(r => r.AutoRebuildRequested).ToList();
    await Assert.That(reports).IsEquivalentTo([true, false, true, true], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task TheGapQuery_ResumesAfterTheLastPage_AndStartsOverAtTheEndOfTheStoreAsync() {
    var gaps = Enumerable.Range(0, 5).Select(_ => _gap(ORDERS)).ToList();
    var coordinator = new GapCoordinator(gaps);
    using var harness = new Harness(coordinator, budget: 0, cap: 2);

    for (var audit = 0; audit < 4; audit++) {
      await harness.Worker.RunAuditOnceAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.AskedAfter).IsEquivalentTo(
      new Guid?[] { null, gaps[1].StreamId, gaps[3].StreamId, null }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a full page resumes after its last gap, so every gap is reached; a short page ended the walk (#2719)");
  }

  [Test]
  public async Task TheGapQuery_AsksPagesOfTheConfiguredStreamsAsync() {
    // #3087: the walk's page size reaches the query. A walk asked with no bound read every stream of the store in one
    // statement when it held no gap.
    var coordinator = new GapCoordinator([_gap(ORDERS)]);
    using var harness = new Harness(coordinator, budget: 0, streamsPerQuery: 7);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.AskedStreamsPerQuery).IsEquivalentTo([7])
      .Because("the configured streams per query is what the walk is asked to visit per statement");
  }

  [Test]
  public async Task ReportOnly_AsksNoRefusals_AndRebuildsNothingAsync() {
    var coordinator = new GapCoordinator([_gap(ORDERS)]);
    using var harness = new Harness(coordinator, budget: 5, mode: IntegrityRepairMode.ReportOnly);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests).IsEmpty();
    await Assert.That(coordinator.StateBasedAsked).IsEmpty()
      .Because("with nothing to rebuild there is no budget to protect, so the rebuilder's rule is not asked");
  }

  [Test]
  public async Task WithoutMetrics_AWithheldGapIsStillReportedAsync() {
    var stateBased = _gap(ORDERS);
    var coordinator = new GapCoordinator([stateBased]) { StateBased = [stateBased.StreamId] };
    using var harness = new Harness(coordinator, budget: 5, withMetrics: false);

    await harness.Worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(harness.Rebuilds.Requests).IsEmpty();
    await Assert.That(harness.Logger.Saw("for an operator")).IsTrue();
  }

  private static PerspectiveCoverageGap _gap(string perspective) =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = perspective, EventCount = 3 };

  /// <summary>A store of coverage gaps that pages like the real query and answers which streams are state-based.</summary>
  private sealed class GapCoordinator(IReadOnlyList<PerspectiveCoverageGap> gaps) : NoOpWorkCoordinator, IWorkCoordinator {
    private readonly List<PerspectiveCoverageGap> _gaps = [.. gaps];
    public HashSet<Guid> StateBased { get; init; } = [];
    public HashSet<Guid> Repairable { get; init; } = [];
    public List<string> StateBasedAsked { get; } = [];
    public List<Guid?> AskedAfter { get; } = [];
    public IReadOnlyList<PerspectiveCoverageGap> Remaining => _gaps;

    public void Replace(PerspectiveCoverageGap old, PerspectiveCoverageGap replacement) => _gaps[_gaps.IndexOf(old)] = replacement;

    /// <summary>A rebuild of a repairable stream gives it its cursor, so the gap is gone.</summary>
    public void Rebuilt(Guid streamId) {
      if (Repairable.Contains(streamId)) {
        _gaps.RemoveAll(g => g.StreamId == streamId);
      }
    }

    public List<int> AskedStreamsPerQuery { get; } = [];

    public Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
        TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after, int maxStreamsPerQuery,
        CancellationToken cancellationToken = default) {
      AskedStreamsPerQuery.Add(maxStreamsPerQuery);
      return GetPerspectiveCoverageGapsAsync(settleWindow, maxGaps, after, cancellationToken);
    }

    public Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
        TimeSpan settleWindow, int maxGaps, PerspectiveCoverageGap? after, CancellationToken cancellationToken = default) {
      AskedAfter.Add(after?.StreamId);
      var start = after is null ? 0 : _gaps.FindIndex(g => g.StreamId == after.StreamId) + 1;
      return Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>([.. _gaps.Skip(start).Take(maxGaps)]);
    }

    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(
        IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) {
      // Which perspective asked is read from the page: the worker asks once per perspective with that perspective's streams.
      StateBasedAsked.Add(_gaps.First(g => g.StreamId == streamIds[0]).PerspectiveName);
      return Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(StateBased.Contains)]);
    }
  }

  private sealed class CaptureRebuildHandler(GapCoordinator coordinator) : Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler {
    public List<RebuildPerspectiveCommand> Requests { get; } = [];
    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      Requests.Add(message);
      coordinator.Rebuilt(message.IncludeStreamIds!.Single());
      return ValueTask.CompletedTask;
    }
  }

  private sealed class CaptureDispatcher : FakeDispatcher, IDispatcher {
    public List<object> Published { get; } = [];
    public new Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) {
      Published.Add(eventData!);
      return Task.FromResult<IDeliveryReceipt>(new FakeDeliveryReceipt());
    }
  }

  private sealed class MessageLogger : ILogger<IntegrityAuditWorker> {
    private readonly List<string> _messages = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_messages) { _messages.Add(formatter(state, exception)); }
    }
    public bool Saw(string fragment) {
      lock (_messages) { return _messages.Any(m => m.Contains(fragment, StringComparison.OrdinalIgnoreCase)); }
    }
  }

  private sealed class Harness : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly Dictionary<(string Reason, string Perspective), long> _operatorGaps = [];

    public Harness(GapCoordinator coordinator, int budget, int cap = 100,
        IntegrityRepairMode mode = IntegrityRepairMode.AutoRepairCapped, bool withMetrics = true, int streamsPerQuery = 50) {
      Rebuilds = new CaptureRebuildHandler(coordinator);
      var services = new ServiceCollection();
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
      services.AddSingleton<IDispatcher>(Dispatcher);
      services.AddSingleton<Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler>(Rebuilds);
      if (withMetrics) {
        var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(
          meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
        services.AddSingleton(metrics);
        _listen(metrics);
      }
      Worker = new IntegrityAuditWorker(
        services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new StreamIntegrityOptions {
          RepairMode = mode,
          MaxAutoRebuildsPerAudit = budget,
          MaxCoverageGapReportsPerAudit = cap,
          MaxCoverageWalkStreamsPerQuery = streamsPerQuery,
        }),
        Logger);
    }

    public IntegrityAuditWorker Worker { get; }
    public CaptureDispatcher Dispatcher { get; } = new();
    public CaptureRebuildHandler Rebuilds { get; }
    public MessageLogger Logger { get; } = new();

    /// <summary>The operator-needed gaps counted for a reason and perspective (passive counters report cumulatively).</summary>
    public long Measured(string reason, string perspective) {
      lock (_operatorGaps) {
        _operatorGaps.Clear();
      }
      _listener.RecordObservableInstruments();
      lock (_operatorGaps) {
        return _operatorGaps.GetValueOrDefault((reason, perspective));
      }
    }

    private void _listen(StreamIntegrityMetrics metrics) {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CoverageGapsNeedingOperator.Meter)
            && instrument.Name == "whizbang.stream_integrity.coverage_gaps_needing_operator") {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        string? reason = null;
        string? perspective = null;
        foreach (var tag in tags) {
          if (tag.Key == StreamIntegrityMetrics.COVERAGE_GAP_REASON_TAG) {
            reason = tag.Value as string;
          } else if (tag.Key == "perspective") {
            perspective = tag.Value as string;
          }
        }
        lock (_operatorGaps) {
          _operatorGaps[(reason ?? "", perspective ?? "")] = value;
        }
      });
      _listener.Start();
    }

    public void Dispose() => _listener.Dispose();
  }
}
