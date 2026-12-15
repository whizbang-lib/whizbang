// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Digest-epoch closure runs on the maintenance cadence.
///
/// <para>
/// The epoch substrate (migration 092) is inert without a caller: nothing else advances the
/// closure frontier, so manifests would keep re-aggregating live history forever — the exact
/// unbounded-work failure the epochs exist to end. Riding the maintenance cycle follows the
/// ledger-gauge precedent: no new periodic connection, one extra call on a scope that already
/// exists.
/// </para>
///
/// <para>
/// The settle window passed to closure MUST be the audit's settle window — the two predicates
/// have to agree, or an epoch could seal an event the audit still considers in flight (or hold
/// forever what the audit already trusts).
/// </para>
/// </summary>
/// <docs>resilience/stream-integrity</docs>
public class MaintenanceWorkerEpochClosureTests {

  private sealed class ClosureCoordinator : IWorkCoordinator {
    public bool Throw { get; init; }
    /// <summary>Thrown in place of the generic failure, for the cancellation contract.</summary>
    public Exception? ThrowSpecific { get; init; }
    public int SettleSecondsSeen { get; private set; } = -1;
    public int Calls => Budgets.Count;
    public long WidthSeen { get; private set; } = -1;
    /// <summary>#3087: the epochs due across the store's lanes; each call closes up to its budget of them.</summary>
    public int Due { get; set; } = 1;
    /// <summary>#3087: every closure statement's epoch budget, in order: one entry per statement.</summary>
    public List<int> Budgets { get; } = [];
    /// <summary>#3087: every call, in order: a width write, a closure, the heal.</summary>
    public List<string> Statements { get; } = [];
    /// <summary>#2363: every cut-gate write, in order.</summary>
    public List<(bool Seal, bool Consumers)> Gates { get; } = [];

    public Task SetCutGatesAsync(bool waitForSeal, bool waitForConsumers, CancellationToken cancellationToken = default) {
      Gates.Add((waitForSeal, waitForConsumers));
      return Task.CompletedTask;
    }

    public Task<int> CloseDigestEpochsAsync(
        int settleSeconds, int maxEpochs, long epochWidth, CancellationToken cancellationToken = default) {
      WidthSeen = epochWidth;
      Statements.Add("width");
      return CloseDigestEpochsAsync(settleSeconds, maxEpochs, cancellationToken);
    }

    public Task<int> CloseDigestEpochsAsync(
        int settleSeconds, int maxEpochs, CancellationToken cancellationToken = default) {
      Budgets.Add(maxEpochs);
      Statements.Add("close");
      SettleSecondsSeen = settleSeconds;
      if (ThrowSpecific is not null) {
        return Task.FromException<int>(ThrowSpecific);
      }
      if (Throw) {
        return Task.FromException<int>(new InvalidOperationException("closure unavailable"));
      }
      var closed = Math.Min(maxEpochs, Due);
      Due -= closed;
      return Task.FromResult(closed);
    }

    public Task<int> HealQueuedDigestEpochsAsync(CancellationToken cancellationToken = default) {
      Statements.Add("heal");
      return Task.FromResult(0);
    }

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  /// <summary>
  /// #3087: a store with one lane blocked by an unsettled event, which every statement that visits it reads, and
  /// <see cref="Due"/> epochs due on other lanes. A statement reads one epoch: the blocked lane's, when it is not skipped
  /// (it sorts first, having waited longest), else the next due epoch.
  /// </summary>
  private sealed class BlockedLaneCoordinator(Guid blocked) : IWorkCoordinator {
    public int Due { get; set; }
    /// <summary>Each statement's skip list, as it was passed.</summary>
    public List<Guid[]> Skips { get; } = [];
    public int BlockedReads { get; private set; }
    public int Heals { get; private set; }

    public Task<DigestEpochClosure> CloseDigestEpochsAsync(
        int settleSeconds, int maxEpochs, long? epochWidth, IReadOnlyCollection<Guid> skipLanes,
        CancellationToken cancellationToken = default) {
      Skips.Add([.. skipLanes]);
      if (!skipLanes.Contains(blocked)) {
        BlockedReads++;
        return Task.FromResult(new DigestEpochClosure(0, [blocked]));
      }
      var closed = Math.Min(maxEpochs, Due);
      Due -= closed;
      return Task.FromResult(new DigestEpochClosure(closed, []));
    }

    public Task<int> HealQueuedDigestEpochsAsync(CancellationToken cancellationToken = default) {
      Heals++;
      return Task.FromResult(0);
    }

    public Task<IReadOnlyList<MaintenanceResult>> PerformMaintenanceAsync(CancellationToken cancellationToken = default)
      => Task.FromResult<IReadOnlyList<MaintenanceResult>>([]);

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new WorkCoordinatorStatistics());
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCursorInfo?>(null);
  }

  private static MaintenanceWorker _build(IWorkCoordinator coord, StreamIntegrityOptions? integrity,
      Whizbang.Core.Observability.StreamIntegrityMetrics? metrics = null) {
    var services = new ServiceCollection();
    if (metrics is not null) {
      services.AddSingleton(metrics);
    }
    services.AddSingleton<IWorkCoordinator>(coord);
    if (integrity is not null) {
      services.AddSingleton(Options.Create(integrity));
    }
    var sp = services.BuildServiceProvider();
    return new MaintenanceWorker(
      sp.GetRequiredService<IServiceScopeFactory>(),
      Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 1, StuckRowSentinelEnabled = false }),
      NullLogger<MaintenanceWorker>.Instance);
  }

  [Test]
  public async Task MaintenanceCycle_ClosesEpochs_WithTheAuditSettleWindowAndConfiguredCapAsync() {
    var coord = new ClosureCoordinator { Due = 100 };
    var worker = _build(coord, new StreamIntegrityOptions {
      AuditSettleWindowMinutes = 45,
      MaxEpochClosuresPerMaintenanceCycle = 12,
    });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsGreaterThan(0)
      .Because("the substrate is inert without a caller — nothing else advances the frontier");
    await Assert.That(coord.SettleSecondsSeen).IsEqualTo(45 * 60)
      .Because("closure and the audit must settle on the SAME window, or a seal can disagree with a manifest");
    await Assert.That(coord.Budgets.Sum()).IsEqualTo(12)
      .Because("closure work per cycle is bounded by the operator's cap, not by backlog size");
  }

  [Test]
  public async Task MaintenanceCycle_ClosesWithTheSealingSection_WidthIncludedAsync() {
    var coord = new ClosureCoordinator { Due = 100 };
    var worker = _build(coord, new StreamIntegrityOptions { Sealing = { MaxClosuresPerCycle = 5, EpochWidth = 2500 } });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Budgets.Sum()).IsEqualTo(5);
    await Assert.That(coord.WidthSeen).IsEqualTo(2500L)
      .Because("#2353: the configured width reaches the closure pass, which pins it on lanes met from now on");
  }

  /// <summary>
  /// #3087: a cycle with more epochs due than its cap closes exactly its cap, one epoch per statement, so each statement's
  /// work is one epoch's fold however far behind the store is. The width is written once, before the first closure.
  /// </summary>
  [Test]
  public async Task MaintenanceCycle_ClosesOneEpochPerCall_UpToItsCapAsync() {
    var coord = new ClosureCoordinator { Due = 20 };
    var worker = _build(coord, new StreamIntegrityOptions { Sealing = { MaxClosuresPerCycle = 12, EpochWidth = 2500 } });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Budgets).IsEquivalentTo(Enumerable.Repeat(1, 12))
      .Because("each closure statement folds one epoch, and the cycle makes as many as its cap allows");
    await Assert.That(coord.Due).IsEqualTo(8).Because("the rest wait for the next cycle");
    await Assert.That(coord.Statements.Count(s => s == "width")).IsEqualTo(1)
      .Because("the width setting is written once per cycle, before its first closure");
    await Assert.That(coord.Statements[0]).IsEqualTo("width");
  }

  /// <summary>
  /// #3087: a cycle with fewer epochs due than its cap stops at the first statement that closes nothing, instead of asking
  /// its whole cap of statements of a store with nothing left to close.
  /// </summary>
  [Test]
  public async Task MaintenanceCycle_StopsAtTheFirstCallThatClosesNothingAsync() {
    var coord = new ClosureCoordinator { Due = 5 };
    var idle = new ClosureCoordinator { Due = 0 };
    var options = new StreamIntegrityOptions { Sealing = { MaxClosuresPerCycle = 12 } };

    await _build(coord, options).RunMaintenanceOnceAsync(CancellationToken.None);
    await _build(idle, options).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Budgets).IsEquivalentTo(Enumerable.Repeat(1, 6))
      .Because("five statements close the five due epochs, and the sixth, closing nothing, ends the cycle's closures");
    await Assert.That(coord.Due).IsEqualTo(0);
    await Assert.That(idle.Budgets).IsEquivalentTo([1]).Because("a store with nothing due costs one statement");
  }

  /// <summary>
  /// #3087: the drifted-epoch heal queue is drained once per cycle, after its closures, never inside each closure
  /// statement: a cycle of many closures would otherwise drain the queue's budget once per statement.
  /// </summary>
  [Test]
  public async Task MaintenanceCycle_HealsOnce_BesideItsClosuresAsync() {
    var coord = new ClosureCoordinator { Due = 20 };
    var idle = new ClosureCoordinator { Due = 0 };

    await _build(coord, new StreamIntegrityOptions()).RunMaintenanceOnceAsync(CancellationToken.None);
    await _build(idle, new StreamIntegrityOptions()).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Statements.Count(s => s == "heal")).IsEqualTo(1);
    await Assert.That(coord.Statements[^1]).IsEqualTo("heal").Because("the heal runs after the cycle's closures");
    await Assert.That(idle.Statements.Count(s => s == "heal")).IsEqualTo(1)
      .Because("the heal has its own budget: a cycle with nothing to close still drains it");
  }

  /// <summary>
  /// #3087: a lane blocked by an unsettled event is read once per cycle. The statement that finds it blocked reports it,
  /// that read being its one epoch; the cycle's later statements skip it and close the other lanes' epochs; the next
  /// cycle starts with no skip list, so it reads the lane once again.
  /// </summary>
  [Test]
  public async Task MaintenanceCycle_ReadsABlockedLaneOnce_ClosesTheOthers_AndTheNextCycleReadsItAgainAsync() {
    var blocked = TrackedGuid.New().Value;
    var coord = new BlockedLaneCoordinator(blocked) { Due = 3 };
    var worker = _build(coord, new StreamIntegrityOptions { Sealing = { MaxClosuresPerCycle = 12 } });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.BlockedReads).IsEqualTo(1).Because("the blocked lane is read once, by the first statement");
    await Assert.That(coord.Due).IsEqualTo(0).Because("the other lanes' epochs still close");
    await Assert.That(coord.Skips.Select(s => s.Length)).IsEquivalentTo([0, 1, 1, 1, 1],
        TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each later statement skips the lane, and the cycle ends at the first statement that neither closed nor found");
    await Assert.That(coord.Skips[1]).IsEquivalentTo([blocked]);
    await Assert.That(coord.Heals).IsEqualTo(1);

    coord.Due = 1;
    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.BlockedReads).IsEqualTo(2).Because("the next cycle tries the blocked lane again, once");
    await Assert.That(coord.Skips[5]).IsEmpty().Because("the skip list lives for one cycle, in memory, and nothing persists it");
    await Assert.That(coord.Due).IsEqualTo(0);
  }

  [Test]
  [NotInParallel("Metrics")]
  public async Task MaintenanceCycle_CountsTheEpochsItSealedAsync() {
    using var factory = new Whizbang.Core.Tests.Observability.TestMeterFactory();
    var metrics = new Whizbang.Core.Observability.StreamIntegrityMetrics(new Whizbang.Core.Observability.WhizbangMetrics(factory));
    using var helper = new Whizbang.Core.Tests.Observability.MetricAssertionHelper(factory.CreatedMeters[0]);
    var worker = _build(new ClosureCoordinator { Due = 3 }, new StreamIntegrityOptions(), metrics);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(helper.GetByName("whizbang.stream_integrity.epochs_sealed").Sum(m => m.Value)).IsEqualTo(3d);
  }

  [Test]
  public async Task EpochClosureDisabled_DoesNotCallTheCoordinatorAsync() {
    var coord = new ClosureCoordinator();
    var worker = _build(coord, new StreamIntegrityOptions { EpochClosureEnabled = false });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsEqualTo(0)
      .Because("the opt-out must actually opt out — a disabled feature that still runs is a lie in the config");
  }

  [Test]
  public async Task NoIntegrityOptionsRegistered_SkipsClosureQuietlyAsync() {
    // A host without the stream-integrity subsystem has no epochs to close; the cycle must not
    // manufacture defaults and start closure work the host never asked for.
    var coord = new ClosureCoordinator();
    var worker = _build(coord, integrity: null);

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task ClosureFailure_DoesNotFailTheMaintenanceCycleAsync() {
    // Closure is convergence bookkeeping; the reaper and destruction hooks are correctness work.
    // A closure error must never stop them — the frontier just advances on a later cycle.
    var coord = new ClosureCoordinator { Throw = true };
    var worker = _build(coord, new StreamIntegrityOptions());

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Calls).IsEqualTo(1)
      .Because("the cycle attempted closure and completed despite the failure");
  }

  [Test]
  public async Task ClosureCanceled_StopsTheCycleRatherThanAdvancingToTheReaperAsync() {
    // The companion to ClosureFailure_DoesNotFailTheMaintenanceCycle, and the opposite answer.
    // Convergence bookkeeping must never stop the reaper when it FAILS — but a canceled closure
    // is a stopping host, and what follows it in the cycle is the reap and the sweep, which take
    // the locks the completion path needs.
    var coord = new ClosureCoordinator { ThrowSpecific = new OperationCanceledException() };
    var worker = _build(coord, new StreamIntegrityOptions());

    await Assert.That(async () => await worker.RunMaintenanceOnceAsync(CancellationToken.None))
      .Throws<OperationCanceledException>()
      .Because("the frontier advancing on a later cycle is fine; reaping rows on a host that "
             + "asked to stop is not");
  }

  [Test]
  public async Task SealingOn_ACutWaitsForTheSeal_AndForConsumersOnlyWhenAskedAsync() {
    var coord = new ClosureCoordinator();
    await _build(coord, new StreamIntegrityOptions()).RunMaintenanceOnceAsync(CancellationToken.None);
    var asked = new ClosureCoordinator();
    await _build(asked, new StreamIntegrityOptions { Sealing = { CutWaitsForConsumers = true } })
      .RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Gates).IsEquivalentTo([(true, false)])
      .Because("#2363: with sealing on, a cut removes only history sealed here, and waits for consumers only when asked");
    await Assert.That(asked.Gates).IsEquivalentTo([(true, true)]);
  }

  [Test]
  public async Task SealingOff_ACutNeverWaits_AndNothingIsClosedAsync() {
    var coord = new ClosureCoordinator();
    var worker = _build(coord, new StreamIntegrityOptions { Sealing = { Enabled = false, CutWaitsForConsumers = true } });

    await worker.RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Gates).IsEquivalentTo([(false, true)])
      .Because("#2363: nothing seals while sealing is off, so a cut that waited for a seal would wait forever");
    await Assert.That(coord.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task NoIntegrityOptionsRegistered_WritesNoCutGateAsync() {
    var coord = new ClosureCoordinator();

    await _build(coord, integrity: null).RunMaintenanceOnceAsync(CancellationToken.None);

    await Assert.That(coord.Gates).IsEmpty()
      .Because("a host without stream integrity has nothing to seal and leaves the store's cut gate as it is (off)");
  }
}
