// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3496: the audit over a store that keeps what it verified: it reports the gaps of the open list under the caps and
/// back-offs it always had, and says in the log, the metrics and the health facts what is verified.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.CoverageVerification.cs</code-under-test>
public partial class IntegrityAuditWorkerBranchCoverageTests {
  private const string COVERAGE_STATE = "perspective coverage is";

  private static CoverageVerificationStatus _verified() => new() { JudgedThrough = 90, LastPassCompletedAt = _auditNow };

  private static CoverageVerificationState _passUnderWay(DateTimeOffset began) =>
    new(90, new CoveragePass(1, began, false, new CoverageWalkPosition(Guid.Empty, null, string.Empty, []), 0, 0));

  [Test]
  public async Task AnAuditOfAStoreThatKeepsItsCoverage_ReportsTheOpenListsGaps_AndStatesWhatIsVerifiedAsync() {
    var gap = _uncovered();
    var kept = new FakeCoverageVerification { Status = _verified() with { GapStreams = 1, GapPairs = 1 } };
    kept.Listed[gap.StreamId] = gap.PerspectiveName;
    var coordinator = new AuditCoordinator { CoverageVerification = kept };
    coordinator.WalkPages.Enqueue(new CoverageWalkPage([gap], null));
    var (dispatcher, logger) = (new CaptureDispatcher(), new MessageLogger());
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(), _reportOnly(), logger: logger, clock: new FakeTimeProvider(_auditNow));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Single().GapStreamId).IsEqualTo(gap.StreamId);
    await Assert.That(coordinator.HealthFacts).IsEquivalentTo([(IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 1L),
      (IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS, 0L), (IntegrityHealthFacts.COVERAGE_FULL_PASS_OVERDUE_HOURS, 0L)], CollectionOrdering.Matching);
    await Assert.That(logger.Matching(COVERAGE_STATE).Single()).Contains("verified through commit sequence 90").And.Contains("1 open gap(s)");
    await Assert.That(logger.Matching("completed a lap").Count).IsEqualTo(0).Because("a lap is a full pass now, and this audit ran none");
  }

  [Test]
  public async Task AStoreNotReadWhole_IsNeverCalledVerified_AndItsGapCountIsAFloorAsync() {
    var kept = new FakeCoverageVerification { Status = new CoverageVerificationStatus { JudgedThrough = 90, GapStreams = 4, PassStartedAt = _auditNow, PassUrgent = true } };
    var coordinator = new AuditCoordinator { CoverageVerification = kept };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), logger: logger, clock: new FakeTimeProvider(_auditNow));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.HealthFacts).Contains((IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS, 1L));
    await Assert.That(logger.Matching(COVERAGE_STATE).Single()).Contains("NOT verified yet");
  }

  [Test]
  public async Task AFullPassOverItsPeriod_SaysSo_InTheLogAndTheHealthFactAsync() {
    var kept = new FakeCoverageVerification { Status = _verified() with { PassStartedAt = _auditNow.AddHours(-26.5) } };
    kept.States.Enqueue(_passUnderWay(_auditNow.AddHours(-30)));   // the pass before it, which this audit ends, without metrics
    var coordinator = new AuditCoordinator { CoverageVerification = kept };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), logger: logger, clock: new FakeTimeProvider(_auditNow));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.HealthFacts).Contains((IntegrityHealthFacts.COVERAGE_FULL_PASS_OVERDUE_HOURS, 3L));
    await Assert.That(logger.Matching("has run 02:30:00 over its period of 1.00:00:00").Count).IsEqualTo(1);
  }

  [Test]
  public async Task ACompletedFullPass_IsMeasuredAsALap_AndLoggedAsync() {
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    var seen = new Dictionary<string, double>(StringComparer.Ordinal);
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CoverageWalkQueries.Meter)) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => seen[instrument.Name[(instrument.Name.LastIndexOf('.') + 1)..]] = value);
    listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => seen[instrument.Name[(instrument.Name.LastIndexOf('.') + 1)..]] = value);
    listener.Start();
    var kept = new FakeCoverageVerification { Status = _verified() };
    kept.States.Enqueue(_passUnderWay(_auditNow.AddHours(-2)));
    var coordinator = new AuditCoordinator { CoverageVerification = kept };
    coordinator.WalkPages.Enqueue(new CoverageWalkPage([_uncovered()], null));
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), metrics: metrics, logger: logger,
      clock: new FakeTimeProvider(_auditNow));

    await worker.RunAuditOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That((seen.GetValueOrDefault("coverage_laps_completed"), seen.GetValueOrDefault("coverage_lap_duration"))).IsEqualTo((1d, 7200d));
    await Assert.That(seen.GetValueOrDefault("coverage_walk_queries")).IsEqualTo(2d).Because("a page of the pass and one of new events");
    await Assert.That(logger.Matching("completed a full coverage pass").Single()).Contains("02:00:00").And.Contains("1 gap(s)");
  }

  [Test]
  public async Task AnAuditThatDidNotReachTheList_PlansNothing_AndKeepsTheBackOffsAsync() {
    var kept = new FakeCoverageVerification();
    var coordinator = new AuditCoordinator { CoverageVerification = kept };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), _reportOnly(), logger: logger,
      clock: new FakeTimeProvider(_auditNow), admission: new ScriptedAdmission(false));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(logger.Matching("too busy for heavy work").Count).IsEqualTo(1);
    await Assert.That(coordinator.HealthFacts).IsEmpty().Because("before the first audit there is nothing to state");
  }

  [Test]
  [Arguments(false, true)]
  [Arguments(true, false)]
  public async Task AnAuditAskedForNow_RunsAFullPassNow_UnlessItIsAboutOneOriginAsync(bool oneOrigin, bool fullPassNow) {
    var kept = new FakeCoverageVerification { Status = _verified() };
    var worker = _buildWorker(new AuditCoordinator { CoverageVerification = kept }, new CaptureDispatcher(), new CaptureTransport(), _reportOnly());

    await worker.RunOnRequestAsync(fullHistoryCompare: false, oneOrigin ? _ownerSvc : null, CancellationToken.None);

    await Assert.That(kept.Opened.Single().FullPassNow).IsEqualTo(fullPassNow);
  }
}
