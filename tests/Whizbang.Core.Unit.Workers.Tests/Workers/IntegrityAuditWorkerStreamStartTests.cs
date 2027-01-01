// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3044: the type-level audit ask carries the origin's streams whose start this service cannot settle alone, claimed from
/// the store under the ask's own id, and an origin due such questions is asked even when nothing else about it moved.
/// </summary>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityAuditWorker.cs</code-under-test>
public partial class IntegrityAuditWorkerBranchCoverageTests {
  [Test]
  public async Task AnOriginWithOpenStarts_IsAskedAboutThem_UnderTheAsksOwnIdAsync() {
    var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var coordinator = new AuditCoordinator { StartQuestions = [a, b] };
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions(), clock: new FakeTimeProvider(_auditNow));

    await worker.RunAuditOnceAsync(CancellationToken.None);

    var request = _onlyRequest(transport);
    await Assert.That(request.StreamStartQuestions).IsEquivalentTo([a, b]);
    var (_, asked, now, reaskAfter, limit) = coordinator.StartClaims.Single();
    await Assert.That(asked).IsEqualTo(request.RequestId!.Value).Because("the answer echoes the ask's id; the store reads it against the claim");
    await Assert.That((now, reaskAfter, limit)).IsEqualTo((_auditNow, TimeSpan.FromDays(7), RequestIntegrityManifest.MAX_STREAM_START_QUESTIONS));
  }

  [Test]
  public async Task AnOriginWithNoOpenStart_AsksNoQuestionAsync() {
    var coordinator = new AuditCoordinator();
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions());

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(_onlyRequest(transport).StreamStartQuestions).IsNull();
  }

  [Test]
  [NotInParallel("Metrics")]
  public async Task AnUnchangedOrigin_WithStartsDueAnAsk_IsAskedAnyway_UnderItsOwnReasonAsync() {
    using var factory = new TestMeterFactory();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(factory));
    using var helper = new MetricAssertionHelper(factory.CreatedMeters[0]);
    var coordinator = new AuditCoordinator { AskDecision = IntegrityAskDecision.Skip, StartQuestions = [Guid.CreateVersion7()] };
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions(), metrics);

    await worker.RunAuditOnceAsync(CancellationToken.None);

    await Assert.That(transport.Published.Count).IsEqualTo(1).Because("only an ask can carry the questions");
    await Assert.That(coordinator.AskDecisions).IsEmpty();
    await Assert.That(_sumTagged(helper, "whizbang.stream_integrity.manifests_requested", StreamIntegrityMetrics.ASK_REASON_TAG, "stream_starts"))
      .IsEqualTo(1d);
  }

  [Test]
  public async Task TheFullHistoryCompare_CarriesTheQuestions_AndKeepsItsReasonAsync() {
    var coordinator = new AuditCoordinator { StartQuestions = [Guid.CreateVersion7()] };
    var transport = new CaptureTransport();
    var worker = _workerAskingOneOrigin(coordinator, transport, new StreamIntegrityOptions { FullHistoryCompare = { Enabled = true } });

    await worker.RunCheckOnceAsync(IntegrityCheck.FullHistoryCompare, CancellationToken.None);

    await Assert.That(_onlyRequest(transport).StreamStartQuestions!.Count).IsEqualTo(1);
  }
}
