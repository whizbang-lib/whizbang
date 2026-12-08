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
  private sealed class ScriptedAdmission(bool admits) : IHeavyWorkAdmission {
    public List<string> Asked { get; } = [];
    public int Released { get; private set; }

    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) {
      Asked.Add(kind);
      return Task.FromResult<IAsyncDisposable?>(admits ? new Lease(this) : null);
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
    var admission = new ScriptedAdmission(admits: false);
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
    var admission = new ScriptedAdmission(admits: true);
    var worker = _buildWorker(coordinator, new CaptureDispatcher(), new CaptureTransport(),
      new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly }, admission: admission);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(coordinator.GapWalks).IsEqualTo(1);
    await Assert.That(admission.Released).IsEqualTo(1);
  }
}
