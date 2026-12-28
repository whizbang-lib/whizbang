// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The coverage audit's walk of every stream is heavy work (#2913): it runs inside a server-wide admission, and a server
/// too busy for it defers the walk to the next audit.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
public partial class IntegrityAuditWorkerBranchCoverageTests {
  private sealed class ScriptedAdmission(params bool[] admits) : IHeavyWorkAdmission {
    public List<string> Asked { get; } = [];
    public int Released { get; private set; }

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      Asked.Add(kind);
      return Task.FromResult<IAsyncDisposable?>(admits[Math.Min(Asked.Count, admits.Length) - 1] ? new Lease(this) : null);
    }

    private sealed class Lease(ScriptedAdmission owner) : IAsyncDisposable {
      public ValueTask DisposeAsync() {
        owner.Released++;
        return ValueTask.CompletedTask;
      }
    }
  }

  private static AuditCoordinator _coordinatorWithAGap() => new() {
    Gaps = [new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 3 }],
  };

  [Test]
  public async Task RunAuditOnce_AServerTooBusyForHeavyWork_DefersTheCoverageWalkAsync() {
    var coordinator = _coordinatorWithAGap();
    var admission = new ScriptedAdmission(false);
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, admission: admission);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(admission.Asked).IsEquivalentTo(["coverage-audit"]);
    await Assert.That(coordinator.GapWalks).IsEqualTo(0)
      .Because("the walk reads every stream, and a busy server defers it to the next audit");
  }

  [Test]
  public async Task RunAuditOnce_AnAdmittedCoverageWalk_RunsInsideItsLeaseAsync() {
    var coordinator = _coordinatorWithAGap();
    var admission = new ScriptedAdmission(true);
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, admission: admission);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.GapWalks).IsEqualTo(1);
    await Assert.That(admission.Released).IsEqualTo(1);
  }

  [Test]
  public async Task RunAuditOnce_AWalkTheServerCutsShort_ReportsItsGaps_AndTheNextAuditGoesOnFromThereAsync() {
    // #3349: the walk is admitted again after each turn. Refused then, the audit has read part of the store: it reports
    // what it found, the lap is not over, and the next audit starts at the position the walk stopped at.
    var gap = new PerspectiveCoverageGap { StreamId = TrackedGuid.New().Value, PerspectiveName = "OrdersPerspective", EventCount = 3 };
    var stoppedAt = new CoverageWalkPosition(TrackedGuid.New().Value, 7, string.Empty, [new CoverageWalkHeldType("T", 7, 70)]);
    var coordinator = new AuditCoordinator();
    coordinator.WalkPages.Enqueue(new CoverageWalkPage([gap], stoppedAt));
    var dispatcher = new CaptureDispatcher();
    var admission = new ScriptedAdmission(true, false, false, true);
    // A wait of one tick rounds to none: the turn ends without the test waiting.
    var options = new StreamIntegrityOptions {
      RepairMode = IntegrityRepairMode.ReportOnly,
      CoverageWalkQueriesPerTurn = 1,
      CoverageWalkTurnWait = TimeSpan.FromTicks(1),
    };
    var worker = _buildWorker(coordinator, dispatcher, new CaptureTransport(), options, admission: admission);

    await worker.RunAuditOnceAsync(CancellationToken.None);   // one page, then refused
    await worker.RunAuditOnceAsync(CancellationToken.None);   // refused at once: reads nothing and forgets nothing
    await worker.RunAuditOnceAsync(CancellationToken.None);   // goes on
    await worker.RunAuditOnceAsync(CancellationToken.None);   // the lap ended: from the start again

    await Assert.That(dispatcher.Published.OfType<PerspectiveCoverageGapDetected>().Select(g => g.GapStreamId).ToList())
      .IsEquivalentTo([gap.StreamId]);
    await Assert.That(coordinator.WalkedFrom).IsEquivalentTo([null, stoppedAt, null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }
}
