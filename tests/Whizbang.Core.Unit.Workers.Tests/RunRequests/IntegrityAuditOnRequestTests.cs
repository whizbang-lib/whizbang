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
/// #3290: an audit an operator asks for runs now. It takes no fleet cycle claim (the claim would refuse it whenever the
/// scheduled cycle ran in the last half interval, which is exactly when a fix is checked), it asks an origin whose window
/// has not moved rather than skipping it, it can be limited to one origin, and it leaves the every-Nth counter alone.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#running-integrity-checks-now</docs>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
public partial class IntegrityAuditWorkerBranchCoverageTests {
  private static readonly Guid _originA = Guid.Parse("0a000000-0000-0000-0000-0000000000a0");
  private static readonly Guid _originB = Guid.Parse("0b000000-0000-0000-0000-0000000000b0");

  private static IntegrityAuditWorker _workerAskingTwoOrigins(AuditCoordinator coordinator, CaptureTransport transport,
      StreamIntegrityOptions options) {
    var tracker = new IntegrityGapTracker();
    tracker.RecordCheckpoint(_originA, "origin-a", _auditNow, "origin-a.requests");
    tracker.RecordCheckpoint(_originB, "origin-b", _auditNow, "origin-b.requests");
    return _buildWorker(coordinator, new CaptureDispatcher(), transport, options, tracker);
  }

  [Test]
  public async Task AnAuditOnRequest_TakesNoCycleClaim_AndAsksAnUnchangedOriginAsync() {
    var coordinator = new AuditCoordinator { ClaimGranted = false, AskDecision = IntegrityAskDecision.Skip };
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions());

    await worker.RunOnRequestAsync(fullHistoryCompare: false, originServiceId: null, CancellationToken.None);

    await Assert.That(transport.Published).Count().IsEqualTo(1)
      .Because("the request is the operator's check: an unchanged window is asked anyway, and the cycle claim is not taken");
    await Assert.That(coordinator.AskDecisions).IsEmpty();
  }

  [Test]
  public async Task TheScheduledAudit_StillTakesTheCycleClaimAsync() {
    var coordinator = new AuditCoordinator { ClaimGranted = false };
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions());

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published).IsEmpty().Because("only the on-demand audit passes over the claim");
  }

  [Test]
  public async Task AnAuditOnRequest_ForOneOrigin_AsksOnlyThatOriginAsync() {
    var transport = new CaptureTransport();
    var worker = _workerAskingTwoOrigins(new AuditCoordinator(), transport, new StreamIntegrityOptions());

    await worker.RunOnRequestAsync(fullHistoryCompare: false, originServiceId: _originB, CancellationToken.None);

    await Assert.That(transport.Published.Select(p => p.Destination.Address)).IsEquivalentTo(["origin-b.requests"]);
  }

  [Test]
  public async Task AnAuditOnRequest_ForEveryOrigin_AsksEachAsync() {
    var transport = new CaptureTransport();
    var worker = _workerAskingTwoOrigins(new AuditCoordinator(), transport, new StreamIntegrityOptions());

    await worker.RunOnRequestAsync(fullHistoryCompare: false, originServiceId: null, CancellationToken.None);

    await Assert.That(transport.Published.Select(p => p.Destination.Address)).IsEquivalentTo(["origin-a.requests", "origin-b.requests"]);
  }

  [Test]
  public async Task AnAuditOnRequest_LeavesTheEveryNthCounterAlone_AndRunsTheCompareOnlyWhenAskedAsync() {
    var coordinator = new AuditCoordinator();
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions {
      FullSweepEveryNthAudit = 1,
      FullHistoryCompare = { Enabled = true },
    });

    await worker.RunOnRequestAsync(fullHistoryCompare: false, originServiceId: null, CancellationToken.None);
    await Assert.That(coordinator.VerifyCalls).IsEqualTo(0)
      .Because("an on-demand deep audit is not one of the counted cycles, so it does not run the every-Nth compare");

    await worker.RunOnRequestAsync(fullHistoryCompare: true, originServiceId: null, CancellationToken.None);
    await Assert.That(coordinator.VerifyCalls).IsEqualTo(1);
    await Assert.That(_deserializeRequest(transport.Published[^1].Envelope).UseRecompute).IsTrue();
  }
}
