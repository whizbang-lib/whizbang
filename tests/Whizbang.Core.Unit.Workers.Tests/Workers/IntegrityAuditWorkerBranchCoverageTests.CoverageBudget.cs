// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3382: the coverage walk of one audit has a time budget, and comes after the comparison with the origins. Without them,
/// an audit of a store of 1.8 million streams walked it for hours before it compared anything, so no seal moved, and held
/// the heavy maintenance slot every other heavy step waited for. A lap now takes as many audits as it needs.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveGapRepairLedger.cs</code-under-test>
public partial class IntegrityAuditWorkerBranchCoverageTests {
  private const string LAP_GOES_ON = "has not reached the end of the store";

  private static CoverageWalkPosition _position() => new(TrackedGuid.New().Value, null, string.Empty, []);

  private static PerspectiveCoverageGap _uncovered() =>
    new() { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 3 };

  // Each page of the walk takes six minutes, which spends the default budget: an audit reads one page.
  private static (AuditCoordinator Coordinator, FakeTimeProvider Clock) _slowStore(params CoverageWalkPage[] pages) {
    var clock = new FakeTimeProvider(_auditNow);
    var coordinator = new AuditCoordinator { OnWalk = () => clock.Advance(TimeSpan.FromMinutes(6)) };
    foreach (var page in pages) {
      coordinator.WalkPages.Enqueue(page);
    }
    return (coordinator, clock);
  }

  private static StreamIntegrityOptions _reportOnly() => new() { RepairMode = IntegrityRepairMode.ReportOnly };

  private static IntegrityGapTracker _oneOrigin() {
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", _auditNow, "origin-a.requests");
    return tracker;
  }

  [Test]
  public async Task AWalkPastItsBudget_ReportsWhatItFound_AndTheNextAuditGoesOnFromThereAsync() {
    var (first, last) = (_uncovered(), _uncovered());
    var (one, two) = (_position(), _position());
    var (coordinator, clock) = _slowStore(new([first], one), new([], two), new([last], null));
    var dispatcher = new CaptureDispatcher();
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, dispatcher, transport, _reportOnly(), _oneOrigin(), clock: clock);

    var (walkedPerAudit, comparedPerAudit) = (new List<int>(), new List<int>());
    for (var audit = 0; audit < 4; audit++) {
      await worker.RunAuditOnceAsync(CancellationToken.None);
      walkedPerAudit.Add(coordinator.WalkedFrom.Count);
      comparedPerAudit.Add(transport.Published.Count);
    }

    await Assert.That(walkedPerAudit).IsEquivalentTo([1, 2, 3, 4], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each audit walks until its budget is spent, not to the end of the store (#3382)");
    await Assert.That(coordinator.WalkedFrom).IsEquivalentTo([null, one, two, null], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each audit goes on where the last one stopped, and the lap that ended starts over");
    await Assert.That(dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Select(g => g.GapStreamId).ToList())
      .IsEquivalentTo([first.StreamId, last.StreamId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a gap found before the budget was spent is reported by that audit");
    await Assert.That(comparedPerAudit).IsEquivalentTo([1, 2, 3, 4], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every audit compares with the origin, however far its walk got");
  }

  [Test]
  public async Task ALapOverSeveralAudits_RecordsItsTotalOnlyWhenItEnds_AndNoFactWhileItHasFoundNothingAsync() {
    var (coordinator, clock) = _slowStore(new([], _position()), new([_uncovered()], _position()), new([_uncovered()], null));
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), clock: clock);
    const string COUNT = IntegrityHealthFacts.COVERAGE_GAP_STREAMS;
    const string FLOOR = IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS;

    await worker.RunAuditOnceAsync(CancellationToken.None);
    var afterOne = coordinator.HealthFacts.ToList();
    await worker.RunAuditOnceAsync(CancellationToken.None);
    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(afterOne).IsEmpty()
      .Because("a lap under way that found no gap says nothing yet; a flag above zero would make a healthy service unhealthy");
    await Assert.That(coordinator.HealthFacts).IsEquivalentTo([(COUNT, 1L), (FLOOR, 1L), (COUNT, 2L), (FLOOR, 0L)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the lap's count is a floor until the lap ends, and then its exact total over all its audits");
  }

  [Test]
  public async Task TheComparison_ComesBeforeTheWalkAsync() {
    var transport = new CaptureTransport();
    var comparedAtWalk = new List<int>();
    var coordinator = new AuditCoordinator { OnWalk = () => comparedAtWalk.Add(transport.Published.Count) };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, _reportOnly(), _oneOrigin());

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(comparedAtWalk).IsEquivalentTo([1])
      .Because("the origins are asked first, so neither a slow walk nor a failed one holds the seals back (#3382)");
  }

  [Test]
  public async Task AComparisonThatFails_StillLeavesTheWalkItsTurn_AndFailsTheCycleAsync() {
    var coordinator = new AuditCoordinator { OnCompare = static () => throw new InvalidOperationException("comparison failed") };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), _oneOrigin());

    var failure = await Assert.That(async () => await worker.RunAuditOnceAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(failure!.Message).IsEqualTo("comparison failed");
    await Assert.That(coordinator.WalkedFrom.Count).IsEqualTo(1)
      .Because("this service's own coverage does not depend on reaching its origins");
  }

  [Test]
  public async Task AnAuditThatEndsMidLap_LogsHowFarTheLapIs_AndWhyItStoppedAsync() {
    var logger = new MessageLogger();
    var (coordinator, clock) = _slowStore(new([_uncovered()], _position()), new([], _position()), new([], null));
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), logger: logger, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(54));
    await worker.RunAuditOnceAsync(CancellationToken.None);
    clock.Advance(TimeSpan.FromMinutes(54));
    await worker.RunAuditOnceAsync(CancellationToken.None);

    var underWay = logger.Matching(LAP_GOES_ON);
    await Assert.That(underWay.Count).IsEqualTo(2).Because("one line an audit while the lap goes on");
    await Assert.That(underWay[0]).Contains("budget of 00:05:00").And.Contains("1 audit(s), 1 query(ies), 00:06:00")
      .And.Contains("1 stream(s)");
    await Assert.That(underWay[1]).Contains("2 audit(s), 2 query(ies), 01:06:00");
    await Assert.That(logger.Matching("completed a lap").Single()).Contains("3 audit(s), 3 query(ies), 02:06:00")
      .Because("the lap's length is the longest a new gap waits to be found");
  }

  [Test]
  public async Task AnAuditThatFillsItsReportCap_OrIsDeferred_SaysSoAsTheReasonAsync() {
    var logger = new MessageLogger();
    var coordinator = new AuditCoordinator();
    coordinator.WalkPages.Enqueue(new CoverageWalkPage([_uncovered()], _position()));
    coordinator.WalkPages.Enqueue(new CoverageWalkPage([], _position()));
    var options = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.ReportOnly,
      MaxCoverageGapReportsPerAudit = 1,
      CoverageWalkQueriesPerTurn = 1,
      CoverageWalkTurnWait = TimeSpan.FromTicks(1),   // rounds to none: the turn ends without the test waiting
    };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), options, logger: logger,
      admission: new ScriptedAdmission(true, true, false));

    await worker.RunAuditOnceAsync(CancellationToken.None);   // the cap fills
    await worker.RunAuditOnceAsync(CancellationToken.None);   // one page, then refused

    var underWay = logger.Matching(LAP_GOES_ON);
    await Assert.That(underWay.Count).IsEqualTo(2);
    await Assert.That(underWay[0]).Contains("report cap");
    await Assert.That(underWay[1]).Contains("too busy");
  }

  [Test]
  public async Task AWalkRefusedForItsWholeBudget_ChangesNothing_AndTheNextAuditStartsWhereItWouldHaveAsync() {
    var logger = new MessageLogger();
    var position = _position();
    var (coordinator, clock) = _slowStore(new([], position), new([], null, Refused: true), new([], null));
    // A wait of one tick rounds to none, so a walk that asks again does so without the test waiting.
    var options = new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, CoverageWalkTurnWait = TimeSpan.FromTicks(1) };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), options, logger: logger, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);
    await worker.RunAuditOnceAsync(CancellationToken.None);   // another walk of the service had the turn all along
    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.WalkedFrom).IsEquivalentTo([null, position, position], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(logger.Matching("got no turn").Count).IsEqualTo(1);
    await Assert.That(logger.Matching("completed a lap").Single()).Contains("2 audit(s), 2 query(ies)")
      .Because("an audit whose walk read nothing is no part of the lap");
  }

  [Test]
  public async Task ALapOverSeveralAudits_IsMeasuredAsItGoes_AndWhenItEndsAsync() {
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    var seen = new Dictionary<string, double>(StringComparer.Ordinal);
    var tagged = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CoverageWalkQueries.Meter)
            && (instrument.Name.Contains(".coverage_walk_", StringComparison.Ordinal) || instrument.Name.Contains(".coverage_lap", StringComparison.Ordinal))) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    void record(string name, double value, int tags) {
      seen[name[(name.LastIndexOf('.') + 1)..]] = value;
      tagged += tags;
    }
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => record(instrument.Name, value, tags.Length));
    listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => record(instrument.Name, value, tags.Length));
    listener.Start();
    var (coordinator, clock) = _slowStore(new([], _position()), new([], null));
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), metrics: metrics, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();
    var (queriesMidLap, lapsMidLap) = (seen.GetValueOrDefault("coverage_walk_queries"), seen.GetValueOrDefault("coverage_laps_completed"));
    clock.Advance(TimeSpan.FromMinutes(54));
    await worker.RunAuditOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That((queriesMidLap, lapsMidLap)).IsEqualTo((1d, 0d)).Because("a lap under way is seen to move before it ends");
    await Assert.That(seen.GetValueOrDefault("coverage_laps_completed")).IsEqualTo(1d);
    await Assert.That(seen.GetValueOrDefault("coverage_lap_duration")).IsEqualTo(TimeSpan.FromMinutes(66).TotalSeconds)
      .Because("from the first audit's walk to the end of the last one's");
    await Assert.That(tagged).IsEqualTo(0).Because("no stream, tenant or perspective is named");
  }
}
