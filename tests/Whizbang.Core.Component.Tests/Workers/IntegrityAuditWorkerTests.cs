// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

using AuditProbeEvent = Whizbang.Core.Tests.Workers.IntegrityAuditTestEvents.AuditProbeEvent;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Stream-integrity Phases A + L: one audit cycle reports local perspective coverage gaps (with a
/// capped LOCAL rebuild at AutoRepairCapped) and sends a DIRECTED manifest request to every origin
/// the checkpoint tracker knows.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
public partial class IntegrityAuditWorkerTests {

  private static readonly DateTimeOffset _fixedNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task LocalGaps_ReportAndRepairCappedInThisServiceAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [
        new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 7 },
        new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "ItemsPerspective", EventCount = 3 },
      ]
    };
    var dispatcher = new CaptureDispatcher();
    var rebuilds = new CaptureRebuildHandler();
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, MaxAutoRebuildsPerAudit = 1 },
      rebuilds: rebuilds);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var reports = dispatcher.Published.Cast<PerspectiveCoverageGapDetected>().ToList();
    await Assert.That(reports.Count).IsEqualTo(2);
    await Assert.That(reports.Count(r => r.AutoRebuildRequested)).IsEqualTo(1)
      .Because("the rebuild cap is a hard per-cycle budget — the second gap reports without rebuilding.");
    var rebuild = rebuilds.Requests.Single();
    await Assert.That(rebuild.PerspectiveNames).IsEquivalentTo(["OrdersPerspective"]);
    await Assert.That(rebuild.IncludeStreamIds).IsEquivalentTo([coordinator.Gaps[0].StreamId])
      .Because("the rebuild is scoped to exactly the uncovered stream — local repair, minimal blast radius.");
    await Assert.That(dispatcher.Sent).IsEmpty()
      .Because("the gap is in this service's own perspective: the repair runs here, and a command sent through the " +
               "dispatcher is broadcast to every service (#2344).");
  }

  [Test]
  public async Task AutoRepair_WithNoRebuildHandling_ReportsTheGapAsNotRepairedAndSendsNothingAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 7 }]
    };
    var dispatcher = new CaptureDispatcher();
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, MaxAutoRebuildsPerAudit = 1 },
      logger: logger);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var report = (PerspectiveCoverageGapDetected)dispatcher.Published.Single();
    await Assert.That(report.AutoRebuildRequested).IsFalse()
      .Because("a host with no rebuild handling repairs nothing, so the report must not claim a rebuild was asked for");
    await Assert.That(dispatcher.Sent).IsEmpty()
      .Because("the repair is never handed to the transport for another service to run (#2344)");
    await Assert.That(logger.Saw("no rebuild handling")).IsTrue();
  }

  [Test]
  public async Task ReportOnly_ReportsGapsWithoutRebuildingAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 7 }]
    };
    var dispatcher = new CaptureDispatcher();
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly });

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var report = (PerspectiveCoverageGapDetected)dispatcher.Published.Single();
    await Assert.That(report.AutoRebuildRequested).IsFalse()
      .Because("the ReportOnly rung reports without rebuilding — the operator's explicit opt-down.");
    await Assert.That(dispatcher.Sent).IsEmpty();
  }

  [Test]
  public async Task KnownOrigins_GetDirectedManifestRequestsAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    var originA = TrackedGuid.New().Value;
    var originB = TrackedGuid.New().Value;
    tracker.RecordCheckpoint(originA, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    tracker.RecordCheckpoint(originB, "origin-b", DateTimeOffset.UtcNow);
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1)
      .Because("directed or not at all — an origin that never announced a request address is " +
               "SKIPPED, not broadcast to: the legacy own-topic fallback fanned requests out to " +
               "every service on the shared topic (and back to the requester itself).");
    var (_, Destination, _) = transport.Published.Single(p => p.Envelope.Target == "origin-a");
    await Assert.That(Destination.Address).IsEqualTo("origin-a.requests")
      .Because("a DIRECTED request must publish to the ORIGIN-carried address — a topic the " +
               "origin actually consumes; publishing to the requester's own destination sent " +
               "requests where no origin listens (observed live: six requests, zero receipts).");
    var options = JsonContextRegistry.CreateCombinedOptions();
    var request = (RequestIntegrityManifest)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)transport.Published[0].Envelope).Payload.GetRawText(),
      options.GetTypeInfo(typeof(RequestIntegrityManifest)))!;
    await Assert.That(request.RequesterService).IsEqualTo("auditor-svc");
    await Assert.That(request.EventTypes).IsEquivalentTo([TypeNameFormatter.Format(typeof(AuditProbeEvent))])
      .Because("the request restricts the manifest to the types this consumer actually subscribes to — " +
               "in the assembly-qualified wire form the origin's event_type/digest columns store, " +
               "or the origin's exact-match lookup silently returns nothing.");
    await Assert.That(Guid.TryParse(transport.Published[0].Destination.Metadata?["StreamId"].GetString(), out _)).IsTrue()
      .Because("session-enabled subscriptions dead-letter sessionless deliveries — the manifest " +
               "request must carry a session key in its destination metadata.");
  }

  [Test]
  public async Task AfterARestart_KnownOriginsAreAskedBeforeAnyNewCheckpointArrivesAsync() {
    // #2104: a fresh process's tracker knows nothing until it loads what the store kept; the first audit asks the
    // origins the previous process knew instead of skipping a checkpoint interval.
    var origin = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      KeptState = new IntegrityGapTrackerState(
        [new IntegrityKnownOrigin(origin, "origin-a", "origin-a.requests", _fixedNow)], []),
    };
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), new IntegrityGapTracker());

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var (_, destination, _) = transport.Published.Single(p => p.Envelope.Target == "origin-a");
    await Assert.That(destination.Address).IsEqualTo("origin-a.requests");
  }

  [Test]
  public async Task ClaimDenied_SkipsTheWholeCycleAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 7 }],
      AuditClaimResult = false,
    };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var dispatcher = new CaptureDispatcher();
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, dispatcher, transport, new StreamIntegrityOptions(), tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.AuditClaimCalls).IsEqualTo(1);
    await Assert.That(dispatcher.Published).IsEmpty()
      .Because("a sibling instance already ran this cycle — the audit is per-SERVICE work, and " +
               "every replica re-running the full-store digest recompute is exactly the fleet-wide " +
               "load multiplier that saturated a shared database server.");
    await Assert.That(transport.Published).IsEmpty()
      .Because("no manifests are requested by a losing replica — the winner's cycle covers the service.");
  }

  [Test]
  public async Task ClaimGranted_RunsAndPassesHalfTheIntervalAsWindowAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { AuditIntervalMinutes = 60 }, tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.AuditClaimCalls).IsEqualTo(1);
    await Assert.That(coordinator.AuditClaimWindow).IsEqualTo(TimeSpan.FromMinutes(30))
      .Because("the claim window is half the audit interval — long enough that replicas starting " +
               "together dedupe, short enough that the next legitimate cycle is never blocked by " +
               "its own previous claim.");
    await Assert.That(transport.Published.Count).IsEqualTo(1)
      .Because("the winning replica runs the cycle normally.");
  }

  // ── A1c: hierarchical requests + the full-sweep cadence ─────────────────

  [Test]
  public async Task DefaultCycle_RequestsTypeLevelTableManifests_NoVerifyAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.Level).IsEqualTo(ManifestLevel.Types)
      .Because("the scheduled audit starts at type granularity — O(types) wire cost; mismatches drill down.");
    await Assert.That(request.UseRecompute).IsFalse()
      .Because("steady-state cycles run on the maintained digest table, not a store-wide recompute.");
    await Assert.That(coordinator.VerifyCalls).IsEqualTo(0)
      .Because("the trust-but-verify heal is the sweep cycle's job (default every 7th).");
  }

  [Test]
  public async Task SweepCycle_ForcesRecomputeAndVerifiesDigestTableAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 1, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.UseRecompute).IsTrue()
      .Because("the sweep cycle exchanges recomputed digests end to end — busy buckets get their coverage here.");
    await Assert.That(request.Level).IsEqualTo(ManifestLevel.Types)
      .Because("even the sweep starts at type level; only mismatched types pay stream-level wire cost.");
    await Assert.That(coordinator.VerifyCalls).IsEqualTo(1)
      .Because("each sweep also verifies + heals this service's OWN digest table against the recompute.");
  }

  [Test]
  public async Task SweepDisabled_NeverVerifiesAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 0 }, tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);
    await worker.RunAuditOnceAsync(CancellationToken.None);
    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.VerifyCalls).IsEqualTo(0);
    await Assert.That(transport.Published.All(p => !_deserializeRequest(p.Envelope).UseRecompute)).IsTrue()
      .Because("0 disables sweeps — every cycle stays table-driven.");
  }

  // ── #80-D: the sweep moves to a scheduled idle-time cron ────────────────

  [Test]
  public async Task SweepCycle_AlsoVerifiesTheSealedEpochsAsync() {
    // Manifest answers trust seals without re-verifying (the whole point of the epochs); the
    // sweep is therefore the ONE place a bad seal gets caught. A sweep that verified only the
    // digest table would leave every epoch-served answer trusting rows nothing ever re-checks.
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 1, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.EpochVerifyCalls).IsEqualTo(1)
      .Because("sealed epochs are authoritative for answers — only the sweep ever re-checks them");
  }

  [Test]
  public async Task SteadyCycle_NeverVerifiesEpochsAsync() {
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 0 }, tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.EpochVerifyCalls).IsEqualTo(0)
      .Because("re-verifying seals on every cycle would re-buy the full-scan cost the epochs exist to end");
  }

  [Test]
  public async Task CronScheduledSweep_DisablesTheCounterSweepAsync() {
    // With the sweep on the temporal engine's clock, the every-Nth-cycle counter must stand down
    // — otherwise the full-store recompute runs on BOTH cadences, and the counter lands it at
    // arbitrary load times, which is exactly what the idle-time cron exists to end. The counter
    // remains only as the fallback for hosts without the temporal engine.
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var sweepState = new IntegritySweepScheduleState { CronActive = true };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 1, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker, sweepState: sweepState);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.VerifyCalls).IsEqualTo(0)
      .Because("the cron owns the sweep now — the counter running too would double the heaviest work");
    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.UseRecompute).IsFalse()
      .Because("every periodic cycle is a steady-state cycle once the cron owns the sweep");
  }

  [Test]
  public async Task RunSweepOnceAsync_ForcesTheFullSweep_RegardlessOfTheCounterAsync() {
    // The entry point the scheduled occurrence's receptor calls at the configured idle hour.
    var coordinator = new AuditCoordinator();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = 0, FullHistoryCompare = { Enabled = true } }, tracker,
      sweepState: new IntegritySweepScheduleState { CronActive = true });

    await ((IIntegritySweepRunner)worker).RunSweepOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.VerifyCalls).IsEqualTo(1)
      .Because("the scheduled sweep IS the trust-but-verify pass — it must verify even with the counter disabled");
    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.UseRecompute).IsTrue();
    await Assert.That(request.Windowed).IsTrue()
      .Because("the compare asks from the oldest epoch sealed within its lookback, below the seal (#2361)");
  }

  // ── #80-B/C: steady cycles ask WINDOWED, from the stored seal ───────────

  [Test]
  public async Task DefaultCycle_AsksWindowed_FromTheStoredSealAsync() {
    // The seal is the consumer's "verified through here" watermark per origin. Asking from it is
    // what stops every audit from re-shipping and re-verifying history that already proved clean.
    var coordinator = new AuditCoordinator { SealedThrough = 123 };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.Windowed).IsTrue()
      .Because("steady-state audits are incremental — the negotiated window is the whole point of the seal");
    await Assert.That(request.SinceSequence).IsEqualTo(123L)
      .Because("the window starts at the seal — anything below it already proved clean");
  }

  /// <summary>
  /// #2262: the ask names the origin generation recorded beside the seal, so the origin can answer how far its history
  /// was rewritten since, and a new generation lowers the seal only that far instead of resetting it.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task EveryCycle_NamesTheRecordedOriginGenerationAsync(bool sweep) {
    var coordinator = new AuditCoordinator { SealedThrough = 123, SealGeneration = 41 };
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", clock.GetUtcNow(), "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = sweep ? 1 : 0, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.KnownOriginGeneration).IsEqualTo(41L)
      .Because("a sweep's answer passes the same generation guard as a windowed one");
  }

  /// <summary>
  /// #2816: every ask reports the seal this service holds on the origin, so the origin records how far this service has
  /// verified, never where an ask happens to start (a sweep reaches below the seal; a walk goes on above it).
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task EveryCycle_ReportsTheSealThisServiceHoldsOnTheOriginAsync(bool sweep) {
    var coordinator = new AuditCoordinator { SealedThrough = 123 };
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", clock.GetUtcNow(), "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { FullSweepEveryNthAudit = sweep ? 1 : 0, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(_deserializeRequest(transport.Published.Single().Envelope).ConsumerSealedThrough).IsEqualTo(123L)
      .Because("the origin records the seal this service holds, whatever window the ask starts at");
    await Assert.That(_deserializeRequest(transport.Published.Single().Envelope).AuditPositionsWalked).IsEqualTo(0L)
      .Because("#2813: the walk counts the positions it covers from its first window, so the origin echoes them back");
  }

  [Test]
  public async Task FirstContact_NamesNoOriginGenerationAsync() {
    var coordinator = new AuditCoordinator();
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", clock.GetUtcNow(), "origin-a.requests");
    var transport = new CaptureTransport();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, new StreamIntegrityOptions(), tracker, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(_deserializeRequest(transport.Published.Single().Envelope).KnownOriginGeneration).IsNull();
  }

  /// <summary>
  /// #2361: the compare is bounded. Its ask starts at the oldest epoch sealed within the lookback, windowed, and its heal
  /// takes one slice of the configured size; the whole-store heal is never called. If either limit were ignored, the
  /// ask would go back to the start of history or the heal would cover the whole store again.
  /// </summary>
  [Test]
  public async Task SweepCycle_AsksFromTheLookback_AndHealsOneSliceAsync() {
    var coordinator = new AuditCoordinator { SealedThrough = 9_000, CompareStart = 400 };
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 13, 12, 0, 0, TimeSpan.Zero));
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", clock.GetUtcNow(), "origin-a.requests");
    var transport = new CaptureTransport();
    var options = new StreamIntegrityOptions {
      FullSweepEveryNthAudit = 1,
      FullHistoryCompare = { Enabled = true, Lookback = TimeSpan.FromDays(12), MaxPerRun = 33 },
      SealRecheck = { Enabled = true },
      Sealing = { EpochWidth = 250 },
    };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport, options, tracker, clock: clock);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _deserializeRequest(transport.Published.Single().Envelope);
    await Assert.That(request.Windowed).IsTrue()
      .Because("the compare asks from the lookback, not from the start of history (#2361)");
    await Assert.That(request.SinceSequence).IsEqualTo(400L);
    await Assert.That(request.UseRecompute).IsTrue();
    await Assert.That(coordinator.CompareStartAsked).IsEqualTo((TimeSpan.FromDays(12), 250L, 9_000L));
    await Assert.That(coordinator.LastSlice).IsEqualTo(
      new FullHistoryCompareRequest(TimeSpan.FromMinutes(options.AuditSettleWindowMinutes), TimeSpan.FromDays(12), 33));
    await Assert.That(coordinator.WholeStoreHeals).IsEqualTo(0)
      .Because("the heal works in slices; one statement over the whole store is what the slices replace");
  }

  [Test]
  public async Task SweepCycle_RecordsTheSlice_AndThePassItCompletesAsync() {
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var coordinator = new AuditCoordinator {
      DigestResult = new DigestVerificationResult {
        BucketsChecked = 5,
        DriftUpdated = 0,
        DriftRemoved = 0,
        DriftAdded = 0,
        StreamsChecked = 17,
        PassCompleted = true,
        PassRuns = 4,
      },
    };
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { FullHistoryCompare = { Enabled = true } }, metrics: metrics);
    var seen = new Dictionary<string, long>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (instrument.Meter == metrics.CompareSlices.Meter
          && instrument.Name.StartsWith("whizbang.stream_integrity.compare_", StringComparison.Ordinal)) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => {
      lock (seen) {
        seen[instrument.Name] = seen.GetValueOrDefault(instrument.Name) + value;
      }
    });
    listener.Start();

    await worker.RunSweepOnceAsync(CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(seen["whizbang.stream_integrity.compare_streams_covered"]).IsEqualTo(17L)
      .Because("history covered: the streams the slice took");
    await Assert.That(seen["whizbang.stream_integrity.compare_slices"]).IsEqualTo(1L);
    await Assert.That(seen["whizbang.stream_integrity.compare_passes_completed"]).IsEqualTo(1L);
    await Assert.That(seen["whizbang.stream_integrity.compare_pass_runs"]).IsEqualTo(4L)
      .Because("the runs the completed pass took");
  }

  private static RequestIntegrityManifest _deserializeRequest(IMessageEnvelope envelope) {
    var options = JsonContextRegistry.CreateCombinedOptions();
    return (RequestIntegrityManifest)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(),
      options.GetTypeInfo(typeof(RequestIntegrityManifest)))!;
  }

  // ── OTel: the self-healing loop must be observable ──────────────────────

  [Test]
  public async Task AuditCycle_EmitsGapRebuildAndManifestCountersAsync() {
    // Filter on THIS test's meter INSTANCE (not the name) — parallel tests share the meter name.
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var meter = metrics.CoverageGapsDetected.Meter;
    var measurements = new Dictionary<string, long>();
    using var listener = new System.Diagnostics.Metrics.MeterListener();
    listener.InstrumentPublished = (instrument, l) => {
      if (ReferenceEquals(instrument.Meter, meter)) {
        l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => {
      lock (measurements) {
        measurements[instrument.Name] = measurements.GetValueOrDefault(instrument.Name) + value;
      }
    });
    listener.Start();

    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 7 }]
    };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", DateTimeOffset.UtcNow, "origin-a.requests");
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, FullSweepEveryNthAudit = 1, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, tracker, metrics,
      rebuilds: new CaptureRebuildHandler());

    await worker.RunAuditOnceAsync(CancellationToken.None);
    // Passive counters: one collection reports every series' cumulative value (the declared ones
    // at zero), summed per instrument above.
    listener.RecordObservableInstruments();

    await Assert.That(measurements.GetValueOrDefault("whizbang.stream_integrity.coverage_gaps_detected")).IsEqualTo(1L)
      .Because("self-healing by default only works when operators can SEE what the healer detects.");
    await Assert.That(measurements.GetValueOrDefault("whizbang.stream_integrity.rebuilds_requested")).IsEqualTo(1L)
      .Because("the default AutoRepairCapped rung dispatched a rebuild — the counter proves it.");
    await Assert.That(measurements.GetValueOrDefault("whizbang.stream_integrity.manifests_requested")).IsEqualTo(1L);
  }

  // ── coverage-gap report cap ─────────────────────────────────────────────

  [Test]
  public async Task MassCoverageGaps_ReportsAreCapped_WithOneSummaryAsync() {
    // A systematically-uncovered perspective can surface THOUSANDS of gaps in one cycle. Reports
    // must be bounded — an unbounded report loop flooded a live consumer's dispatcher at startup
    // and crashlooped the pod (probe timeout). Detection is still complete: the summary names the
    // total; the remainder re-audits next cycle after repairs shrink it.
    var coordinator = new AuditCoordinator {
      Gaps = [.. Enumerable.Range(0, 500).Select(_ => new PerspectiveCoverageGap {
        StreamId = TrackedGuid.New().Value,
        PerspectiveName = "FloodedPerspective",
        EventCount = 2,
      })]
    };
    var dispatcher = new CaptureDispatcher();
    var rebuilds = new CaptureRebuildHandler();
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(),
      // the bulk catch-up off, so the per-stream cap is what is measured (#3294 replaces it past the threshold)
      new StreamIntegrityOptions {
        RepairMode = IntegrityRepairMode.AutoRepairCapped,
        MaxCoverageGapReportsPerAudit = 100,
        CoverageCatchUpThreshold = 0,
      },
      rebuilds: rebuilds);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Count()).IsEqualTo(100)
      .Because("the report loop is hard-capped — a mass gap must never flood the dispatcher/outbox.");
    await Assert.That(rebuilds.Requests.Count).IsEqualTo(5)
      .Because("rebuilds keep their own cap (MaxAutoRebuildsPerAudit default 5) within the capped set.");
  }

  [Test]
  public async Task CoverageGapQuery_IsBoundedByTheReportCapAsync() {
    var coordinator = new AuditCoordinator();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, MaxCoverageGapReportsPerAudit = 42 });

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.LastMaxGaps).IsEqualTo(42)
      .Because("the bound belongs in the QUERY too — fetching thousands of rows to report 100 is the same flood one layer down.");
  }

  // ── the health report's coverage-gap count (#3164) ──────────────────────

  [Test]
  public async Task CoverageGaps_TheStreamsTheWalkFound_AreRecordedForTheHealthReportAsync() {
    var stream = TrackedGuid.New().Value;
    var coordinator = new AuditCoordinator {
      Gaps = [
        new PerspectiveCoverageGap { StreamId = stream, PerspectiveName = "First", EventCount = 2 },
        new PerspectiveCoverageGap { StreamId = stream, PerspectiveName = "Second", EventCount = 2 },
        new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "First", EventCount = 1 },
      ],
    };
    var at = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, clock: new FakeTimeProvider(at));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.HealthFacts).IsEquivalentTo([
        (Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS, 2L, at),
        (Guid.Empty, IntegrityHealthFacts.COVERAGE_GAP_STREAMS_LAP_IN_PROGRESS, 0L, at)])
      .Because("the report states the streams the audit's walk found, counted once each, as the service's own fact; the " +
               "page was short, so the lap is complete and the count exact (#3294)");
  }

  [Test]
  public async Task CoverageGaps_AWalkThatFoundNone_RecordsZero_EvidenceOfHealthAsync() {
    var coordinator = new AuditCoordinator();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(), new StreamIntegrityOptions());

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.HealthFacts.Single(f => f.Fact == IntegrityHealthFacts.COVERAGE_GAP_STREAMS).Value).IsEqualTo(0L);
  }

  [Test]
  public async Task CoverageGaps_ACountThatCannotBeRecorded_IsLogged_AndTheAuditGoesOnAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "First", EventCount = 1 }],
      HealthFactFailure = new InvalidOperationException("store unavailable"),
    };
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(TrackedGuid.New().Value, "origin-a", new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero), "origin-a.requests");
    var transport = new CaptureTransport();
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), transport,
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, tracker, logger: logger);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(logger.Saw("could not record the count for the integrity health report")).IsTrue()
      .Because("a failed write says what failed; it is never swallowed");
    await Assert.That(transport.Published.Count).IsEqualTo(1).Because("the cross-service half of the audit still runs");
  }

  [Test]
  public async Task CoverageGaps_ACancelledWriteOfTheCount_StopsTheAudit_RatherThanBeingLoggedAsAFailureAsync() {
    var coordinator = new AuditCoordinator {
      Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "First", EventCount = 1 }],
      HealthFactFailure = new OperationCanceledException("the host is stopping"),
    };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, logger: logger);

    await Assert.That(async () => await worker.RunAuditOnceAsync(CancellationToken.None)).Throws<OperationCanceledException>()
      .Because("a cancellation is the host stopping the audit, never a failed write to log and step past");
    await Assert.That(logger.Saw("could not record the count for the integrity health report")).IsFalse();
  }

  // ── startup audit timing ────────────────────────────────────────────────

  [Test]
  public async Task FirstAuditDelay_OnStartupDefault_IsJitteredStartupWindowAsync() {
    var options = new StreamIntegrityOptions();   // AuditOnStartup default true

    var atFloor = IntegrityAuditWorker.ComputeFirstAuditDelay(options, () => 0.0);
    var atCeiling = IntegrityAuditWorker.ComputeFirstAuditDelay(options, () => 1.0);

    await Assert.That(atFloor).IsEqualTo(TimeSpan.FromSeconds(30))
      .Because("the floor gives the schema gate + baseline registration a moment to settle before auditing.");
    await Assert.That(atCeiling).IsEqualTo(TimeSpan.FromSeconds(30 + 300))
      .Because("jitter spreads a fleet deploy's startup audits across the splay window — no audit storm.");
  }

  [Test]
  public async Task FirstAuditDelay_StartupDisabled_IsFullIntervalAsync() {
    var options = new StreamIntegrityOptions { AuditOnStartup = false };

    var delay = IntegrityAuditWorker.ComputeFirstAuditDelay(options, () => 0.5);

    await Assert.That(delay).IsEqualTo(TimeSpan.FromMinutes(options.AuditIntervalMinutes))
      .Because("opting out restores the original interval-first behavior.");
  }

  // ── re-arming after a cycle that asked nobody ───────────────────────────

  // The cross-service half draws its origin set from an in-memory tracker that is empty at boot
  // and filled only by inbound checkpoints. On a cold fleet start the first audit can fire before
  // any peer has checkpointed, iterate an empty collection, ask nothing, and report success — then
  // fall through to the full interval, which defaults to a day. A cycle that had nobody to ask has
  // not audited anything, and must retry on the startup window instead.

  [Test]
  public async Task NextAuditDelay_AfterACycleThatAskedNobody_ReArmsTheStartupWindowAsync() {
    var options = new StreamIntegrityOptions();   // AuditOnStartup default true

    var atFloor = IntegrityAuditWorker.ComputeNextAuditDelay(options, () => 0.0, askedNobody: true);
    var atCeiling = IntegrityAuditWorker.ComputeNextAuditDelay(options, () => 1.0, askedNobody: true);

    await Assert.That(atFloor).IsEqualTo(TimeSpan.FromSeconds(30))
      .Because("a cycle with no origins to ask has audited nothing — waiting a full day to try again "
               + "is indistinguishable from never noticing the fleet exists.");
    await Assert.That(atCeiling).IsEqualTo(TimeSpan.FromSeconds(30 + 300))
      .Because("the retry keeps the same jitter, so a fleet that all asked nobody does not then all "
               + "retry in unison.");
  }

  [Test]
  public async Task NextAuditDelay_AfterACycleThatAskedSomeone_UsesTheFullIntervalAsync() {
    var options = new StreamIntegrityOptions();

    var delay = IntegrityAuditWorker.ComputeNextAuditDelay(options, () => 0.5, askedNobody: false);

    await Assert.That(delay).IsEqualTo(TimeSpan.FromMinutes(options.AuditIntervalMinutes))
      .Because("a cycle that actually reached its origins is a real audit, and the steady cadence applies.");
  }

  // Opting out of the startup window must not be quietly re-enabled by the re-arm path — a host
  // that asked for interval-first scheduling gets it in every case.
  [Test]
  public async Task NextAuditDelay_WhenStartupAuditDisabled_UsesIntervalEvenAfterAskingNobodyAsync() {
    var options = new StreamIntegrityOptions { AuditOnStartup = false };

    var delay = IntegrityAuditWorker.ComputeNextAuditDelay(options, () => 0.5, askedNobody: true);

    await Assert.That(delay).IsEqualTo(TimeSpan.FromMinutes(options.AuditIntervalMinutes))
      .Because("AuditOnStartup=false is a scheduling preference, not a thing the retry path may override.");
  }

  // ── helpers / fakes ─────────────────────────────────────────────────────

  // ---- Digest and epoch drift reporting ----
  //
  // The audit's whole purpose is to notice that the digest has drifted from the events it
  // summarizes and to heal it. Every branch below was unreached: the suite only ever ran the
  // worker against a coordinator reporting nothing checked and nothing drifted, so the reporting
  // that happens when drift IS found — the metrics an operator alerts on, and the log line that
  // says how much was healed — had never executed.

  [Test]
  public async Task DigestDrift_IsCountedByKindSoHealingIsAttributableAsync() {
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var coordinator = new AuditCoordinator {
      DigestResult = new DigestVerificationResult {
        BucketsChecked = 7,
        DriftUpdated = 2,
        DriftRemoved = 1,
        DriftAdded = 3,
      },
    };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, metrics: metrics,
      logger: logger);

    await worker.RunSweepOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.VerifyCalls).IsEqualTo(1)
      .Because("the digest sweep must actually have run, or this asserts nothing about drift");
    await Assert.That(logger.Saw("drift")).IsTrue()
      .Because("healing six buckets and healing none must not look the same to an operator");
  }

  [Test]
  public async Task NoDigestDrift_TakesTheVerifiedPathInsteadOfTheHealedOneAsync() {
    // The companion. A clean sweep and a healed sweep are different operational events: one is
    // silence, the other is "something was wrong and I fixed it". Reporting a clean sweep through
    // the drift counters would show permanent healing activity against a healthy system.
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var coordinator = new AuditCoordinator {
      DigestResult = new DigestVerificationResult {
        BucketsChecked = 5,
        DriftUpdated = 0,
        DriftRemoved = 0,
        DriftAdded = 0,
      },
    };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, metrics: metrics,
      logger: logger);

    await worker.RunSweepOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.VerifyCalls).IsEqualTo(1);
    await Assert.That(logger.Saw("drift")).IsFalse()
      .Because("a clean sweep reported through the drift path shows permanent healing activity "
             + "against a healthy system");
  }

  [Test]
  public async Task EpochDrift_IsReportedSeparatelyFromBucketDriftAsync() {
    // Epoch refolding is its own repair: buckets drift within an epoch, epochs drift against the
    // fold above them. Collapsing the two would tell an operator the wrong thing about which
    // level of the digest is disagreeing.
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var coordinator = new AuditCoordinator { EpochResult = new EpochVerificationResult(4, 2) };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, metrics: metrics,
      logger: logger);

    await worker.RunSweepOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.EpochVerifyCalls).IsEqualTo(1)
      .Because("the epoch pass must have run for the drift branch to mean anything");
    await Assert.That(logger.Saw("epoch")).IsTrue()
      .Because("epoch drift is a different repair from bucket drift and must be told apart");
  }

  [Test]
  public async Task EpochsCheckedWithNoDrift_LogsVerifiedRatherThanStayingSilentAsync() {
    // Checked-and-clean and not-checked-at-all are different: the first is evidence the audit is
    // working, the second is evidence it is not running. Only a non-zero checked count separates
    // them, which is why this branch is guarded on EpochsChecked rather than on drift alone.
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    var coordinator = new AuditCoordinator { EpochResult = new EpochVerificationResult(6, 0) };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, FullHistoryCompare = { Enabled = true }, SealRecheck = { Enabled = true } }, metrics: metrics,
      logger: logger);

    await worker.RunSweepOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.EpochVerifyCalls).IsEqualTo(1);
    await Assert.That(logger.Saw("epoch")).IsTrue()
      .Because("checked-and-clean is evidence the audit ran; silence is evidence it did not");
  }

  /// <summary>Records rendered log messages so the branch actually taken can be asserted.</summary>
  /// <summary>The rebuild handling this service would run a repair through: records each request.</summary>
  private sealed class CaptureRebuildHandler : Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler {
    public List<RebuildPerspectiveCommand> Requests { get; } = [];
    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      Requests.Add(message);
      return ValueTask.CompletedTask;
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

  private static IntegrityAuditWorker _buildWorker(
      AuditCoordinator coordinator, CaptureDispatcher dispatcher, CaptureTransport transport,
      StreamIntegrityOptions options, IntegrityGapTracker? tracker = null,
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics = null,
      IntegritySweepScheduleState? sweepState = null,
      ILogger<IntegrityAuditWorker>? logger = null,
      TimeProvider? clock = null,
      Whizbang.Core.Perspectives.IPerspectiveRebuildRequestHandler? rebuilds = null,
      IConsumerRegistry? consumers = null, IntegrityWireHealth? wireHealth = null) {
    var services = new ServiceCollection();
    if (wireHealth is not null) {
      services.AddSingleton(wireHealth);
    }
    if (rebuilds is not null) {
      services.AddSingleton(rebuilds);
    }
    if (clock is not null) {
      services.AddSingleton(clock);
    }
    if (sweepState is not null) {
      services.AddSingleton(sweepState);
    }
    services.AddScoped<IWorkCoordinator>(_ => coordinator);
    services.AddSingleton<IDispatcher>(dispatcher);
    services.AddSingleton<ITransport>(transport);
    services.AddSingleton(tracker ?? new IntegrityGapTracker());
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("auditor-svc"));
    services.AddSingleton<IConsumerRegistry>(consumers ?? new TypeProvider());
    services.AddSingleton(metrics
      ?? new Whizbang.Core.Observability.StreamIntegrityMetrics(new Whizbang.Core.Observability.WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>())));
    var consumerOptions = new TransportConsumerOptions();
    consumerOptions.Destinations.Add(new TransportDestination("inbox"));
    services.AddSingleton(consumerOptions);
    var sp = services.BuildServiceProvider();
    return new IntegrityAuditWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(options),
      logger ?? NullLogger<IntegrityAuditWorker>.Instance);
  }

  /// <summary>The consumer registry: this service consumes these events.</summary>
  private sealed class TypeProvider : IConsumerRegistry {
    private static readonly Type[] _events = [typeof(AuditProbeEvent)];
    public bool HasAnyConsumer(string messageType) => _events.Any(e => TypeNameFormatter.Format(e) == messageType);
    public IReadOnlyList<ConsumedMessageInfo> GetConsumedMessages() =>
      [.. _events.Select(e => new ConsumedMessageInfo(TypeNameFormatter.Format(e), IsEvent: true))];
  }

  private sealed class InstanceProvider(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class AuditCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    /// <summary>#3215: the stream starts still open for an ask, oldest first; each claim takes up to its limit of them.</summary>
    public List<Guid> OpenStreamStarts { get; init; } = [];

    /// <summary>#3215: every claim of stream start questions: the request it stamps and the most it may take.</summary>
    public List<(Guid Request, int Limit, IReadOnlyList<Guid> Claimed)> StreamStartClaims { get; } = [];

    public Task<IReadOnlyList<Guid>> IntegrityClaimStreamStartQuestionsAsync(
        Guid originServiceId, Guid requestId, DateTimeOffset now, TimeSpan reaskAfter, int limit,
        CancellationToken cancellationToken = default) {
      List<Guid> claimed = [.. OpenStreamStarts.Take(limit)];
      OpenStreamStarts.RemoveRange(0, claimed.Count);
      StreamStartClaims.Add((requestId, limit, claimed));
      return Task.FromResult<IReadOnlyList<Guid>>(claimed);
    }

    /// <summary>#2104: what the store kept of the gap tracker before a restart.</summary>
    public IntegrityGapTrackerState? KeptState { get; init; }

    public Task<IntegrityGapTrackerState?> IntegrityLoadGapTrackerStateAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(KeptState);

    public List<PerspectiveCoverageGap> Gaps { get; init; } = [];
    public int VerifyCalls { get; private set; }
    public int? LastMaxGaps { get; private set; }
    public bool AuditClaimResult { get; init; } = true;
    public int AuditClaimCalls { get; private set; }
    public TimeSpan? AuditClaimWindow { get; private set; }

    public Task<bool> TryClaimIntegrityAuditCycleAsync(TimeSpan claimWindow, CancellationToken cancellationToken = default) {
      AuditClaimCalls++;
      AuditClaimWindow = claimWindow;
      return Task.FromResult(AuditClaimResult);
    }

    public long SealedThrough { get; init; }

    public Task<long> GetIntegritySealAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
      Task.FromResult(SealedThrough);

    /// <summary>#2262: the origin generation recorded beside the seal; null = never seen.</summary>
    public long? SealGeneration { get; init; }

    public Task<long?> GetIntegritySealGenerationAsync(Guid originServiceId, CancellationToken cancellationToken = default) =>
      Task.FromResult(SealGeneration);

    public int EpochVerifyCalls { get; private set; }

    /// <summary>Epoch result to return; defaults to "nothing checked, nothing drifted".</summary>
    public EpochVerificationResult EpochResult { get; init; } = new(0, 0);

    public Task<EpochVerificationResult> RecheckDigestEpochsAsync(
      SealRecheckRequest request, CancellationToken cancellationToken = default) {
      EpochVerifyCalls++;
      return Task.FromResult(EpochResult);
    }

    /// <summary>#3164: the health facts the audit recorded; a set failure makes each record throw.</summary>
    public List<(Guid Origin, string Fact, long Value, DateTimeOffset At)> HealthFacts { get; } = [];
    public Exception? HealthFactFailure { get; init; }

    public Task IntegrityRecordHealthFactAsync(
        Guid originServiceId, string fact, long value, DateTimeOffset at, CancellationToken cancellationToken = default) {
      if (HealthFactFailure is not null) {
        return Task.FromException(HealthFactFailure);
      }
      HealthFacts.Add((originServiceId, fact, value, at));
      return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PerspectiveCoverageGap>> GetPerspectiveCoverageGapsAsync(
      TimeSpan settleWindow, int maxGaps, CancellationToken cancellationToken = default) {
      LastMaxGaps = maxGaps;
      return Task.FromResult<IReadOnlyList<PerspectiveCoverageGap>>([.. Gaps.Take(maxGaps)]);
    }

    /// <summary>Digest result to return; defaults to "nothing checked, nothing drifted".</summary>
    public DigestVerificationResult DigestResult { get; init; } = new() {
      BucketsChecked = 0,
      DriftUpdated = 0,
      DriftRemoved = 0,
      DriftAdded = 0,
    };

    public Task<DigestVerificationResult> VerifyDigestTableAsync(
      TimeSpan settleWindow, CancellationToken cancellationToken = default) {
      WholeStoreHeals++;
      return Task.FromResult(DigestResult);
    }

    /// <summary>Heals the whole store in one statement: the compare must never call it (#2361).</summary>
    public int WholeStoreHeals { get; private set; }

    public FullHistoryCompareRequest? LastSlice { get; private set; }

    public Task<DigestVerificationResult> VerifyDigestTableSliceAsync(
      FullHistoryCompareRequest request, CancellationToken cancellationToken = default) {
      VerifyCalls++;
      LastSlice = request;
      return Task.FromResult(DigestResult);
    }

    /// <summary>Where the compare's ask starts; the arguments it was asked with.</summary>
    public long CompareStart { get; init; }
    public (TimeSpan Lookback, long EpochWidth, long Seal)? CompareStartAsked { get; private set; }

    public Task<long> GetFullHistoryCompareStartAsync(
      Guid originServiceId, TimeSpan lookback, long epochWidth, long seal, CancellationToken cancellationToken = default) {
      CompareStartAsked = (lookback, epochWidth, seal);
      return Task.FromResult(CompareStart);
    }
  }

  private sealed class CaptureDispatcher : FakeDispatcher, IDispatcher {
    public List<object> Published { get; } = [];
    public List<object> Sent { get; } = [];

    public new Task<IDeliveryReceipt> PublishAsync<TEvent>(TEvent eventData) {
      Published.Add(eventData!);
      return Task.FromResult<IDeliveryReceipt>(new FakeDeliveryReceipt());
    }

    public new Task<IDeliveryReceipt> SendAsync<TMessage>(TMessage message) where TMessage : notnull {
      Sent.Add(message);
      return Task.FromResult<IDeliveryReceipt>(new FakeDeliveryReceipt());
    }
  }

  private sealed class CaptureTransport : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType)> Published { get; } = [];
    /// <summary>
    /// #3215: the broker's message size limit. A publish whose serialized envelope is larger throws, as Azure Service Bus
    /// refuses it (MessageSizeExceeded); null (the default) enforces nothing.
    /// </summary>
    public long? MaxMessageSizeBytes { get; init; }
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      if (MaxMessageSizeBytes is long max && WireSize(envelope) is var size && size > max) {
        return Task.FromException(new InvalidOperationException(
          $"The message (id:{envelope.MessageId.Value}, size:{size} bytes) is larger than is currently allowed ({max} bytes). (MessageSizeExceeded)"));
      }
      lock (Published) {
        Published.Add((envelope, destination, envelopeType));
      }
      return Task.CompletedTask;
    }
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();

    /// <summary>#3215: the envelope's body as a broker receives it: the serialized JSON, in bytes.</summary>
    public static long WireSize(IMessageEnvelope envelope) =>
      JsonSerializer.SerializeToUtf8Bytes(envelope, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(envelope.GetType())).Length;
  }

  // ── ExecuteAsync lifecycle ──────────────────────────────────────────────
  //
  // The audit is a background reconciliation, not a request path, so both of its exits are quiet
  // ones: opting out, and shutting down before the schema exists. Neither may fault — a hosted
  // service whose ExecuteAsync throws turns an ordinary shutdown into a reported crash, and on
  // startup it takes the whole host down with it.
  //
  // Both cases wait on a signal the body itself emits before stopping the worker. Since .NET 10
  // `BackgroundService.StartAsync` dispatches ExecuteAsync with `Task.Run(action, stoppingToken)`,
  // so StartAsync returning proves only that the body was scheduled — and a token canceled before
  // the work item is dequeued settles the task Canceled without ever invoking the delegate. Both
  // assertions below are "the coordinator was never touched", which a body that never ran also
  // satisfies; without the wait these tests pass on a worker that did nothing at all.

  /// <summary>
  /// Completes when a chosen <c>EventId</c> is logged — the deterministic "ExecuteAsync reached
  /// this branch" signal for a worker whose branch has no other observable effect.
  /// </summary>
  private sealed class EventIdSignalLogger(int expectedEventId) : ILogger<IntegrityAuditWorker> {
    private readonly TaskCompletionSource _seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Seen => _seen.Task;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(
        LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      if (eventId.Id == expectedEventId) { _seen.TrySetResult(); }
    }
  }

  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_AuditDisabled_ParksWithoutAuditingAsync(CancellationToken testToken) {
    // Disabled means disabled: the worker still runs as a hosted service (so the host's service
    // list is the same either way) but must never reach the coordinator.
    var coordinator = new AuditCoordinator();
    var logger = new EventIdSignalLogger(81);  // LogDisabled — the disabled branch's first act
    var worker = _buildWorker(
      coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { AuditEnabled = false },
      logger: logger);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    var executeTask = worker.ExecuteTask;
    await logger.Seen.WaitAsync(TimeSpan.FromSeconds(10), testToken);

    await Assert.That(executeTask!.IsCompleted).IsFalse()
      .Because("the disabled audit parks rather than returning — a completed ExecuteAsync tells "
             + "the host this service finished, which is how a crashed worker looks too");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
    await executeTask.WaitAsync(TimeSpan.FromSeconds(10), testToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    await Assert.That(executeTask.IsCompleted).IsTrue();
    await Assert.That(executeTask.IsFaulted).IsFalse()
      .Because("parking is not an error — a faulted ExecuteAsync reads as a crash on shutdown");
    await Assert.That(coordinator.AuditClaimCalls).IsEqualTo(0)
      .Because("a disabled audit must not touch the coordinator at all");
  }

}
