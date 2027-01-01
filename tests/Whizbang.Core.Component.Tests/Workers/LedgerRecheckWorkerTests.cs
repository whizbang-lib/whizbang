// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2115: the idle ledger re-check, one tick at a time. A ledger row clears only when its bucket is compared again, and
/// the routine audit compares a bucket at most once a day, so rows written under an older compare rule lingered for
/// days. Each tick claims the stalest rows (oldest report first, older than the threshold, bounded per tick) and asks
/// the owner for a stream-level answer over each row's window, marked as a re-check: a compare, never a repair request.
/// Nothing runs while the service is busy, and only the maintainer instance runs it.
/// </summary>
/// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityLedgerRecheckWorker.cs</code-under-test>
[NotInParallel(Order = 106)]
public class LedgerRecheckWorkerTests {
  // A fixed instant: the tick takes "now" explicitly, so it never needs the real clock.
  private static readonly DateTimeOffset _fixedNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task RecheckTick_AStaleRow_IsAskedForAgainAsAStreamLevelRecheck_NeverARepairAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    var stream = TrackedGuid.New().Value;
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", stream, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var request = _deserializeManifestRequest(transport.Published.Single().Envelope);
    await Assert.That(request.Recheck).IsTrue()
      .Because("the answer must be compared as a re-check, which never asks for a repair");
    await Assert.That(request.Level).IsEqualTo(ManifestLevel.Streams);
    await Assert.That(request.EventTypes).IsEquivalentTo(["Contracts.TypeA"]);
    await Assert.That(request.Windowed).IsTrue();
    await Assert.That(request.SinceSequence).IsEqualTo(100L)
      .Because("the row's own window: the bucket is compared over exactly the range it diverged in");
    await Assert.That(request.UntilSequence).IsEqualTo(500L);
    await Assert.That(transport.Published.Single().Envelope.Target).IsEqualTo("origin-svc");
    await Assert.That(transport.Published.Any(p => p.EnvelopeType?.Contains(nameof(RequestRedeliveryCommand), StringComparison.Ordinal) == true))
      .IsFalse().Because("a re-check is a compare, never a repair request");
  }

  // #2723: a type lane repair gave up on (one per origin, tenant and type) holds one window, and the heal it needs is a
  // proof over the type's whole history, which nothing asked for while the same rows pinned the seal.
  [Test]
  public async Task RecheckTick_TypeLanesRepairGaveUpOn_AreAskedForTheirTypesRollUpOverTheWholeHistoryAsync() {
    var origin = TrackedGuid.New().Value;
    var options = new StreamIntegrityOptions { LedgerRecheckAfterMinutes = 90, MaxRepairAttemptsPerBucket = 6, LedgerRecheckRowsPerTick = 7 };
    var (worker, coordinator, transport, metrics) = _build(options, origin);
    coordinator.SealGeneration = 12;
    coordinator.TypeLanes.AddRange([
      new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", "Contracts.TypeA", Guid.Empty),
      new IntegrityRepairLedger.DivergenceKey(origin, "tenant-b", "Contracts.TypeA", Guid.Empty),
      new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.TypeB", Guid.Empty),
    ]);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var request = _deserializeManifestRequest(transport.Published.Single().Envelope);
    await Assert.That(request.Level).IsEqualTo(ManifestLevel.Types);
    await Assert.That(request.EventTypes).IsEquivalentTo(["Contracts.TypeA", "Contracts.TypeB"])
      .Because("one ask per origin covers every tenant of each type: a type-level answer rolls each (tenant, type) up");
    await Assert.That(request.Windowed).IsFalse().Because("only the type's whole history proves its gap closed, whatever the seal");
    await Assert.That(request.UseRecompute).IsFalse().Because("the origin answers from its stored roll-up, as the audit's table compare does");
    await Assert.That(request.Recheck).IsTrue().Because("a re-check is a compare, never a drill-down or a repair");
    await Assert.That(request.KnownOriginGeneration).IsEqualTo(12L);
    await Assert.That(transport.Published.Single().Envelope.Target).IsEqualTo("origin-svc");
    var (recheckedBefore, rearm, _, limit) = coordinator.TypeLaneClaims.Single();
    await Assert.That(recheckedBefore).IsEqualTo(_fixedNow.AddMinutes(-90));
    await Assert.That(rearm.MaxRepairAttempts).IsEqualTo(6);
    await Assert.That(limit).IsEqualTo(7);
    await Assert.That(metrics.Rechecked).IsEqualTo(3L).Because("each claimed type lane is a re-checked row");
  }

  // #2742: a row repair gave up on was re-checked and left given up for good; both claims now re-arm it on a back-off,
  // and the back-off and the attempt budget come from the options.
  [Test]
  public async Task RecheckTick_ClaimsReArmRowsRepairGaveUpOn_OnTheConfiguredBackOffAsync() {
    var origin = TrackedGuid.New().Value;
    var options = new StreamIntegrityOptions { MaxRepairAttemptsPerBucket = 5, GivenUpRearmAfterMinutes = 30, GivenUpRearmMaxMinutes = 600 };
    var (worker, coordinator, _, _) = _build(options, origin);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var expected = new IntegrityGivenUpRearm(5, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(600));
    await Assert.That(coordinator.Rearms.Single()).IsEqualTo(expected)
      .Because("the stream-level claim re-arms a given-up row once the configured wait has passed");
    await Assert.That(coordinator.TypeLaneClaims.Single().Rearm).IsEqualTo(expected)
      .Because("and so does the type-lane claim, on the same back-off");
    await Assert.That(IntegrityGivenUpRearm.From(options)).IsEqualTo(expected);
  }

  [Test]
  public async Task GivenUpRearm_FromNoOptions_IsRefusedAsync() =>
    await Assert.That(() => IntegrityGivenUpRearm.From(null!)).Throws<ArgumentNullException>();

  [Test]
  public async Task RecheckTick_StaleRowsAndTypeLanes_AreEachAskedForAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));
    coordinator.TypeLanes.Add(new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", "Contracts.TypeB", Guid.Empty));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var levels = transport.Published.ConvertAll(p => _deserializeManifestRequest(p.Envelope).Level);
    await Assert.That(levels).IsEquivalentTo([ManifestLevel.Streams, ManifestLevel.Types]);
  }

  [Test]
  public async Task RecheckOnce_RunsOneTickAtTheWorkersClockAsync() {
    var origin = TrackedGuid.New().Value;
    var clock = new FakeTimeProvider(_fixedNow.AddDays(3));
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin, clock: clock);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1).Because("one pass claims and asks, with no wait");
    await Assert.That(coordinator.Claims.Single().Now).IsEqualTo(_fixedNow.AddDays(3)).Because("the pass runs at the worker's clock");
  }

  /// <summary>#2657: a re-check names the events it holds under the origin in its surplus buckets, and who it is.</summary>
  [Test]
  public async Task RecheckTick_NamesItsSurplusCandidates_AndItsOwnId_SoTheOriginCanProveThemAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    var stream = TrackedGuid.New().Value;
    var candidate = TrackedGuid.New().Value;
    coordinator.Candidates.Add(candidate);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", stream, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var request = _deserializeManifestRequest(transport.Published.Single().Envelope);
    await Assert.That(request.WrittenHereCandidates).IsEquivalentTo([candidate]);
    await Assert.That(request.RequesterServiceId).IsEqualTo(coordinator.LocalServiceId)
      .Because("the origin records this service's id on what it received from here");
    await Assert.That(request.WrittenHereStreams).IsEquivalentTo([stream])
      .Because("#2943: the surplus rows' streams, so an origin that archived them answers what it holds under this lane");
    var (calledFor, keys, limit) = coordinator.CandidateCalls.Single();
    await Assert.That(calledFor).IsEqualTo(origin);
    await Assert.That(keys.Single()).IsEqualTo(new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", "Contracts.TypeA", stream));
    await Assert.That(limit).IsEqualTo(RequestIntegrityManifest.MAX_WRITTEN_HERE_CANDIDATES);
  }

  [Test]
  public async Task RecheckTick_WithNoSurplusCandidates_AsksForNoProofAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var request = _deserializeManifestRequest(transport.Published.Single().Envelope);
    await Assert.That(request.WrittenHereCandidates).IsNull();
    await Assert.That(request.RequesterServiceId).IsNull();
    await Assert.That(request.WrittenHereStreams).IsNull().Because("#2943: no surplus candidate, no streams to prove");
  }

  /// <summary>#2262: a re-check's answer passes the generation guard too, so its ask names the recorded generation.</summary>
  [Test]
  public async Task RecheckTick_NamesTheRecordedOriginGeneration_ReadOncePerOriginAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    coordinator.SealGeneration = 41;
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeB", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(2);
    foreach (var (envelope, _, _) in transport.Published) {
      await Assert.That(_deserializeManifestRequest(envelope).KnownOriginGeneration).IsEqualTo(41L);
    }
    await Assert.That(coordinator.SealGenerationReads).IsEqualTo(1)
      .Because("the generation belongs to the origin, so one read serves every ask to it in the tick");
  }

  // #2208: a row with no stamped window was compared over the whole history, so it is answered again over the whole
  // history: an unwindowed answer from the origin's recompute, every stream of the type, compared to this service's own
  // whole-history fold. A window would prove only itself, and the origin caps a window opened from the start.
  [Test]
  public async Task RecheckTick_ARowWithNoWindow_IsAskedForAWholeHistoryRecomputeAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, metrics) = _build(new StreamIntegrityOptions(), origin);
    coordinator.Stale.AddRange([
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, null, null),
      new IntegrityRepairDrainItem(origin, "tenant-b", "Contracts.TypeA", TrackedGuid.New().Value, null, null),
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500),
    ]);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var requests = transport.Published.ConvertAll(p => _deserializeManifestRequest(p.Envelope));
    await Assert.That(requests.Count).IsEqualTo(2)
      .Because("the rows with no window share one whole-history ask; the windowed row keeps its own");
    var whole = requests.Single(r => !r.Windowed);
    await Assert.That(whole.UseRecompute).IsTrue()
      .Because("the whole history is answered from the origin's recompute, never its maintained table");
    await Assert.That(whole.Recheck).IsTrue().Because("a re-check is a compare, never a repair request");
    await Assert.That(whole.Level).IsEqualTo(ManifestLevel.Streams);
    await Assert.That(whole.EventTypes).IsEquivalentTo(["Contracts.TypeA"]);
    await Assert.That(whole.MaxDigests).IsNull().Because("an unwindowed answer is not paged");
    await Assert.That(requests.Single(r => r.Windowed).UseRecompute).IsFalse();
    await Assert.That(metrics.Rechecked).IsEqualTo(3L);
  }

  /// <summary>
  /// #2815 follow-up: a windowed re-check names the streams of its rows, so the origin answers those streams alone, in one
  /// page. Asking for the whole type's window reached only the streams on the first pages a walk may follow, so rows on
  /// later pages of a large type were never compared. A whole-history ask is a recompute the origin pages itself.
  /// </summary>
  [Test]
  public async Task RecheckTick_AWindowedAsk_NamesTheStreamsOfItsRows_AWholeHistoryAskNamesNoneAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin);
    var first = TrackedGuid.New().Value;
    var second = TrackedGuid.New().Value;
    coordinator.Stale.AddRange([
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", first, 100, 500),
      new IntegrityRepairDrainItem(origin, "tenant-b", "Contracts.TypeA", second, 100, 500),
      new IntegrityRepairDrainItem(origin, "tenant-c", "Contracts.TypeA", first, 100, 500),
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, null, null),
    ]);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var requests = transport.Published.ConvertAll(p => _deserializeManifestRequest(p.Envelope));
    await Assert.That(requests.Single(r => r.Windowed).StreamIds).IsEquivalentTo([first, second])
      .Because("the origin answers exactly the rows' streams, each once, whatever its tenants");
    await Assert.That(requests.Single(r => !r.Windowed).StreamIds).IsNull();
  }

  [Test]
  public async Task RecheckTick_ClaimsTheStalestRows_BoundedPerTick_OlderThanTheThresholdAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(
      new StreamIntegrityOptions { LedgerRecheckRowsPerTick = 7, LedgerRecheckAfterMinutes = 30 }, origin);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    var (origins, reportedBefore, now, limit) = coordinator.Claims.Single();
    await Assert.That(limit).IsEqualTo(7).Because("one tick never claims more than its bound");
    await Assert.That(reportedBefore).IsEqualTo(_fixedNow.AddMinutes(-30))
      .Because("only rows whose report is older than the threshold are re-checked");
    await Assert.That(now).IsEqualTo(_fixedNow);
    await Assert.That(origins).IsEquivalentTo([origin])
      .Because("only an origin whose request topic is known can be asked");
  }

  [Test]
  public async Task RecheckTick_AnAskWhoseAnswerIsNeverCompared_IsAskedAgainOnceTheAnswerWaitHasPassedAsync() {
    // #2903: the claim re-takes an answered row whose last ask is older than the answer wait, so an answer the compare
    // gate, the pair guard or the generation guard refused, or one that never came, is asked for again.
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions { LedgerRecheckAnswerWaitMinutes = 15 }, origin);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.AnswerWaitsBefore.Single()).IsEqualTo(_fixedNow.AddMinutes(-15))
      .Because("an answered row last asked more than the answer wait ago is claimed again");
  }

  [Test]
  public async Task RecheckTick_ByDefault_AsksAgainAfterTenMinutesAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions(), origin);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.AnswerWaitsBefore.Single()).IsEqualTo(_fixedNow.AddMinutes(-10));
  }

  [Test]
  public async Task RecheckTick_RowsThatShareAWindow_AreAskedInOneRequest_OthersInTheirOwnAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, metrics) = _build(new StreamIntegrityOptions(), origin);
    coordinator.Stale.AddRange([
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500),
      new IntegrityRepairDrainItem(origin, "tenant-b", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500),
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 500, 900),
      new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeB", TrackedGuid.New().Value, 100, 500),
    ]);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(3)
      .Because("one stream-level answer covers every tenant of a type over a window");
    await Assert.That(metrics.Rechecked).IsEqualTo(4L).Because("every claimed row counts as re-checked");
  }

  [Test]
  public async Task RecheckTick_WhileTheServiceIsBusy_ClaimsAndSendsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(
      new StreamIntegrityOptions(), origin,
      housekeeping: new HousekeepingCoordinator());
    coordinator.Backlog = new ServiceBacklog { UnprocessedInboxRows = 500, ActiveLeasedRows = 3 };
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty()
      .Because("a busy service does not spend its database on re-checks; the idle gate defers them");
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  [Arguments(false, true)]
  [Arguments(true, false)]
  public async Task RecheckTick_DisabledOrAuditOff_DoesNothingAsync(bool recheckEnabled, bool auditEnabled) {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(
      new StreamIntegrityOptions { LedgerRecheckEnabled = recheckEnabled, AuditEnabled = auditEnabled }, origin);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty();
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task RecheckTick_WithNoOriginWhoseAddressIsKnown_ClaimsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin, learnTopic: false);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty()
      .Because("a row claimed for an origin that cannot be asked would only be marked looked at for nothing");
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task RecheckTick_NothingStale_SendsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, metrics) = _build(new StreamIntegrityOptions(), origin);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims.Count).IsEqualTo(1);
    await Assert.That(transport.Published).IsEmpty().Because("the re-check stops when no row is older than the threshold");
    await Assert.That(metrics.Rechecked).IsEqualTo(0L);
  }

  [Test]
  public async Task ExecuteAsync_ATickThatFails_IsLogged_AndTheNextTickRunsAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions { LedgerRecheckIntervalSeconds = 1 }, origin,
      clock: new FakeTimeProvider(_fixedNow));
    coordinator.ThrowOnClaim.Enqueue(new InvalidOperationException("the ledger is unreachable this tick"));
    // Every wait returns at once, so the loop runs tick after tick on its own: no clock to race against the loop.
    worker.DelayAsync = static (_, token) => token.IsCancellationRequested ? Task.FromCanceled(token) : Task.CompletedTask;

    await worker.StartAsync(CancellationToken.None);

    await Assert.That(async () => await coordinator.SecondClaim.Task.WaitAsync(TimeSpan.FromSeconds(30))).ThrowsNothing()
      .Because("a failed tick is logged and the next one tries again; one failure never stops the re-check");
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ExecuteAsync_ACancellationInsideATick_EndsTheLoopAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions { LedgerRecheckIntervalSeconds = 1 }, origin,
      clock: new FakeTimeProvider(_fixedNow));
    coordinator.ThrowOnClaim.Enqueue(new OperationCanceledException("shutting down"));
    worker.DelayAsync = static (_, token) => token.IsCancellationRequested ? Task.FromCanceled(token) : Task.CompletedTask;

    await worker.StartAsync(CancellationToken.None);

    await Assert.That(async () => await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30))).ThrowsNothing()
      .Because("a cancellation is how the host stops the worker, so it ends the loop rather than counting as a failure");
    await Assert.That(coordinator.Claims.Count).IsEqualTo(1);
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ExecuteAsync_StoppingWhileWaiting_EndsTheLoopAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions(), origin, clock: new FakeTimeProvider(_fixedNow));
    using var stopping = new CancellationTokenSource();

    // Called directly, the loop runs synchronously into its first wait on the fake clock, which never advances.
    var loop = worker.RunLoopAsync(stopping.Token);
    await Assert.That(loop.IsCompleted).IsFalse().Because("the loop is waiting out its interval");
    await stopping.CancelAsync();

    await Assert.That(async () => await loop.WaitAsync(TimeSpan.FromSeconds(30))).ThrowsNothing()
      .Because("stopping while the loop waits ends it rather than surfacing the cancellation");
    await Assert.That(coordinator.Claims).IsEmpty().Because("the interval never elapsed, so no tick ran");
  }

  [Test]
  public async Task RecheckTick_WithoutAServiceIdentity_ClaimsNothingAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin, withInstanceProvider: false);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty().Because("without a service name there is no return address for the answer");
    await Assert.That(transport.Published).IsEmpty();
  }

  [Test]
  public async Task RecheckTick_WithoutMetrics_StillAsksAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin, withMetrics: false);
    coordinator.Stale.Add(new IntegrityRepairDrainItem(origin, "tenant-a", "Contracts.TypeA", TrackedGuid.New().Value, 100, 500));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1).Because("counting is optional; the re-check is not");
  }

  [Test]
  public async Task RecheckTick_WithoutMetrics_StillAsksForTheTypeLanesAsync() {
    var origin = TrackedGuid.New().Value;
    var (worker, coordinator, transport, _) = _build(new StreamIntegrityOptions(), origin, withMetrics: false);
    coordinator.TypeLanes.Add(new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", "Contracts.TypeA", Guid.Empty));

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(_deserializeManifestRequest(transport.Published.Single().Envelope).Level).IsEqualTo(ManifestLevel.Types)
      .Because("counting is optional; the type-lane re-check is not");
  }

  [Test]
  public async Task Constructor_RejectsMissingOptions_AndDefaultsTheClockAsync() {
    var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    await Assert.That(() => new IntegrityLedgerRecheckWorker(scopeFactory, null!, NullLogger<IntegrityLedgerRecheckWorker>.Instance))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new IntegrityLedgerRecheckWorker(scopeFactory, new NullValueOptions(), NullLogger<IntegrityLedgerRecheckWorker>.Instance))
      .Throws<ArgumentNullException>();
    var worker = new IntegrityLedgerRecheckWorker(
      scopeFactory, Options.Create(new StreamIntegrityOptions { LedgerRecheckEnabled = false }), NullLogger<IntegrityLedgerRecheckWorker>.Instance);
    await Assert.That(async () => await worker.RecheckTickAsync(_fixedNow, CancellationToken.None)).ThrowsNothing()
      .Because("without a clock of its own the worker uses the system clock");
  }

  private sealed class NullValueOptions : IOptions<StreamIntegrityOptions> {
    public StreamIntegrityOptions Value => null!;
  }

  [Test]
  public async Task RecheckTick_WithNoLearnedOriginsOrIdentity_SkipsHeavyLaneAcquisitionAsync() {
    var origin = TrackedGuid.New().Value;
    var lane = new RecordingLane();
    var (worker, coordinator, _, _) = _build(new StreamIntegrityOptions(), origin, learnTopic: false, lane: lane);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty();
    await Assert.That(lane.Acquired).IsEmpty()
      .Because("without learned origin topics the worker returns before any database call");
  }

  [Test]
  [Arguments(false, true, true, true, true, true)]
  [Arguments(true, false, true, true, true, true)]
  [Arguments(true, true, false, true, true, true)]
  [Arguments(true, true, true, false, true, true)]
  [Arguments(true, true, true, true, false, true)]
  [Arguments(true, true, true, true, true, false)]
  public async Task RecheckTick_MissingPrerequisite_SkipsHeavyLaneAcquisitionAsync(
      bool withCoordinator, bool withTransport, bool withSerializer, bool withTracker,
      bool withInstanceProvider, bool withReplyTopic) {
    var origin = TrackedGuid.New().Value;
    var lane = new RecordingLane();
    var options = new StreamIntegrityOptions { RepairTopic = withReplyTopic ? null : "" };
    var (worker, coordinator, _, _) = _build(
      options, origin, learnTopic: true, withInstanceProvider: withInstanceProvider, lane: lane,
      withCoordinator: withCoordinator, withTransport: withTransport, withSerializer: withSerializer,
      withTracker: withTracker, withReplyTopic: withReplyTopic);

    await worker.RecheckTickAsync(_fixedNow, CancellationToken.None);

    await Assert.That(coordinator.Claims).IsEmpty();
    await Assert.That(lane.Acquired).IsEmpty();
  }

  [Test]
  public async Task TheWorker_IsRegisteredWithTheIntegrityWorkersAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangWorkers();

    await Assert.That(services.Any(d => d.ServiceType == typeof(IntegrityLedgerRecheckWorker))).IsTrue()
      .Because("a consumer that registers the workers gets the idle re-check with them, on by default");
  }

  // ── helpers / fakes ─────────────────────────────────────────────────────

  private static (IntegrityLedgerRecheckWorker Worker, RecheckCoordinator Coordinator, CaptureTransport Transport, MetricsProbe Metrics) _build(
      StreamIntegrityOptions options, Guid origin, bool learnTopic = true, HousekeepingCoordinator? housekeeping = null,
      FakeTimeProvider? clock = null, bool withInstanceProvider = true, bool withMetrics = true, IMaintenanceLane? lane = null,
      bool withCoordinator = true, bool withTransport = true, bool withSerializer = true, bool withTracker = true, bool withReplyTopic = true) {
    var coordinator = new RecheckCoordinator();
    var transport = new CaptureTransport();
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(origin, "origin-svc", _fixedNow, learnTopic ? "origin.requests" : null);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    if (lane is not null) {
      services.AddSingleton<IMaintenanceLane>(lane);
    }
    services.AddMetrics();
    services.AddSingleton(sp => new WhizbangMetrics(meterFactory: sp.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
    if (withMetrics) {
      services.AddSingleton<StreamIntegrityMetrics>();
    }
    if (withCoordinator) {
      services.AddScoped<IWorkCoordinator>(_ => coordinator);
    }
    if (withTransport) {
      services.AddSingleton<ITransport>(transport);
    }
    if (withTracker) {
      services.AddSingleton(tracker);
    }
    if (withSerializer) {
      services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(JsonContextRegistry.CreateCombinedOptions()));
    } else {
      services.RemoveAll<IEnvelopeSerializer>();
    }
    if (withInstanceProvider) {
      services.AddSingleton<IServiceInstanceProvider>(new InstanceProvider("rechecker-svc"));
    }
    if (housekeeping is not null) {
      services.AddSingleton(housekeeping);
    }
    var consumerOptions = new TransportConsumerOptions();
    if (withReplyTopic) {
      consumerOptions.Destinations.Add(new TransportDestination("inbox"));
    }
    services.AddSingleton(consumerOptions);
    var sp = services.BuildServiceProvider();
    var probe = new MetricsProbe(sp.GetService<StreamIntegrityMetrics>()
      ?? new StreamIntegrityMetrics(sp.GetRequiredService<WhizbangMetrics>()));
    var worker = new IntegrityLedgerRecheckWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(options),
      NullLogger<IntegrityLedgerRecheckWorker>.Instance,
      clock ?? new FakeTimeProvider(_fixedNow));
    return (worker, coordinator, transport, probe);
  }

  /// <summary>Reads the re-check counter back: it is an observable counter, so each read collects its series' totals.</summary>
  private sealed class MetricsProbe : IDisposable {
    private readonly System.Diagnostics.Metrics.MeterListener _listener = new();
    private long _observed;

    public MetricsProbe(StreamIntegrityMetrics metrics) {
      var instrument = metrics.LedgerRowsRechecked.Instrument;
      _listener.InstrumentPublished = (published, listener) => {
        if (ReferenceEquals(published, instrument)) {
          listener.EnableMeasurementEvents(published);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, _, _) => _observed += value);
      _listener.Start();
    }

    public long Rechecked {
      get {
        _observed = 0;
        _listener.RecordObservableInstruments();
        return _observed;
      }
    }

    public void Dispose() => _listener.Dispose();
  }

  private static RequestIntegrityManifest _deserializeManifestRequest(IMessageEnvelope envelope) {
    var options = JsonContextRegistry.CreateCombinedOptions();
    return (RequestIntegrityManifest)JsonSerializer.Deserialize(
      ((MessageEnvelope<JsonElement>)envelope).Payload.GetRawText(),
      options.GetTypeInfo(typeof(RequestIntegrityManifest)))!;
  }

  private sealed class RecheckCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public List<IntegrityRepairDrainItem> Stale { get; } = [];
    /// <summary>#2657: this service's id, and the surplus candidates the store answers for every group.</summary>
    public Guid LocalServiceId { get; } = TrackedGuid.New().Value;
    public List<Guid> Candidates { get; } = [];
    public List<(Guid Origin, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> Keys, int Limit)> CandidateCalls { get; } = [];

    public Task<Guid> GetLocalServiceIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(LocalServiceId);

    public Task<IReadOnlyList<Guid>> IntegritySurplusCandidatesAsync(
        Guid originServiceId, IReadOnlyList<IntegrityRepairLedger.DivergenceKey> keys, int limit,
        CancellationToken cancellationToken = default) {
      CandidateCalls.Add((originServiceId, keys, limit));
      return Task.FromResult<IReadOnlyList<Guid>>([.. Candidates]);
    }
    public List<(IReadOnlyList<Guid> Origins, DateTimeOffset ReportedBefore, DateTimeOffset Now, int Limit)> Claims { get; } = [];
    public ServiceBacklog? Backlog { get; set; }
    /// <summary>Thrown by the next claims, one each, before any claim is recorded.</summary>
    public Queue<Exception> ThrowOnClaim { get; } = new();
    /// <summary>Completes once this many claims have been recorded, so a loop test waits on the effect, not a clock.</summary>
    public TaskCompletionSource SecondClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>#2742: the re-arm each stream-level claim was given.</summary>
    public List<IntegrityGivenUpRearm> Rearms { get; } = [];

    /// <summary>#2903: the answer wait each stream-level claim was given.</summary>
    public List<DateTimeOffset> AnswerWaitsBefore { get; } = [];

    public Task<IReadOnlyList<IntegrityRepairDrainItem>> IntegrityClaimLedgerRecheckAsync(
        IReadOnlyList<Guid> originIds, DateTimeOffset reportedBefore, DateTimeOffset answerWaitBefore, DateTimeOffset now, int limit,
        IntegrityGivenUpRearm rearm, CancellationToken cancellationToken = default) {
      lock (Claims) {
        AnswerWaitsBefore.Add(answerWaitBefore);
      }
      return IntegrityClaimLedgerRecheckAsync(originIds, reportedBefore, now, limit, rearm, cancellationToken);
    }

    public Task<IReadOnlyList<IntegrityRepairDrainItem>> IntegrityClaimLedgerRecheckAsync(
        IReadOnlyList<Guid> originIds, DateTimeOffset reportedBefore, DateTimeOffset now, int limit, IntegrityGivenUpRearm rearm,
        CancellationToken cancellationToken = default) {
      lock (Claims) {
        Rearms.Add(rearm);
        if (ThrowOnClaim.TryDequeue(out var failure)) {
          Claims.Add((originIds, reportedBefore, now, limit));
          throw failure;
        }
        Claims.Add((originIds, reportedBefore, now, limit));
        if (Claims.Count >= 2) {
          SecondClaim.TrySetResult();
        }
      }
      var take = Stale.Where(e => originIds.Contains(e.OriginServiceId)).Take(limit).ToList();
      return Task.FromResult<IReadOnlyList<IntegrityRepairDrainItem>>(take);
    }

    public ValueTask<ServiceBacklog?> CountServiceBacklogAsync(CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(Backlog);

    /// <summary>#2723: the type lanes repair gave up on, and each claim of them.</summary>
    public List<IntegrityRepairLedger.DivergenceKey> TypeLanes { get; } = [];
    public List<(DateTimeOffset RecheckedBefore, IntegrityGivenUpRearm Rearm, DateTimeOffset Now, int Limit)> TypeLaneClaims { get; } = [];

    public Task<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>> IntegrityClaimTypeLaneRecheckAsync(
        IReadOnlyList<Guid> originIds, DateTimeOffset recheckedBefore, IntegrityGivenUpRearm rearm, DateTimeOffset now, int limit,
        CancellationToken cancellationToken = default) {
      TypeLaneClaims.Add((recheckedBefore, rearm, now, limit));
      return Task.FromResult<IReadOnlyList<IntegrityRepairLedger.DivergenceKey>>(
        [.. TypeLanes.Where(k => originIds.Contains(k.OriginServiceId)).Take(limit)]);
    }

    /// <summary>#2262: the origin generation recorded beside the seal.</summary>
    public long? SealGeneration { get; set; }
    public int SealGenerationReads;

    public Task<long?> GetIntegritySealGenerationAsync(Guid originServiceId, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref SealGenerationReads);
      return Task.FromResult(SealGeneration);
    }
  }

  private sealed class CaptureTransport : ITransport {
    public List<(IMessageEnvelope Envelope, TransportDestination Destination, string? EnvelopeType)> Published { get; } = [];
    public bool IsInitialized => true;
    public TransportCapabilities Capabilities => TransportCapabilities.PublishSubscribe;
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PublishAsync(IMessageEnvelope envelope, TransportDestination destination, string? envelopeType = null, ReadOnlyMemory<byte>? preSerializedBytes = null, CancellationToken cancellationToken = default) {
      lock (Published) {
        Published.Add((envelope, destination, envelopeType));
      }
      return Task.CompletedTask;
    }
    public Task<ISubscription> SubscribeBatchAsync(Func<IReadOnlyList<TransportMessage>, CancellationToken, Task> batchHandler, TransportDestination destination, TransportBatchOptions batchOptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IMessageEnvelope> SendAsync<TRequest, TResponse>(IMessageEnvelope requestEnvelope, TransportDestination destination, CancellationToken cancellationToken = default) where TRequest : notnull where TResponse : notnull => throw new NotSupportedException();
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

  private sealed class RecordingLane : IMaintenanceLane {
    public bool IsAvailable => true;
    public List<MaintenanceLaneSlot> Acquired { get; } = [];
    public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) {
      Acquired.Add(slot);
      return ValueTask.FromResult<IMaintenanceLaneLease>(new StubLease());
    }
    public void ReleaseOnRoleLoss() { }
    private sealed class StubLease : IMaintenanceLaneLease {
      private readonly StubDbConnection _connection = new();
      public ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<DbConnection>(_connection);
      public ValueTask<bool> EndCycleAsync(bool heavyCycleEnded) => ValueTask.FromResult(false);
      public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
    private sealed class StubDbConnection : DbConnection {
      [System.Diagnostics.CodeAnalysis.AllowNull]
      public override string ConnectionString { get; set; } = string.Empty;
      public override string Database => string.Empty;
      public override string DataSource => string.Empty;
      public override string ServerVersion => string.Empty;
      public override ConnectionState State => ConnectionState.Open;
      public override void ChangeDatabase(string databaseName) { }
      public override void Close() { }
      public override void Open() { }
      protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
      protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
  }
}
