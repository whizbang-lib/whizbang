// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// Regression locks for the stream-integrity out-of-the-box posture. Detection is ON by default and
/// repair is <see cref="IntegrityRepairMode.ReportOnly"/> BY DEFAULT: report and let an operator decide;
/// <see cref="IntegrityRepairMode.AutoRepairCapped"/> (storm caps bound every rung) is the explicit opt-IN. Changing any default silently changes what
/// every consumer's production system does — lock them.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityCheckpoint.cs</code-under-test>
public class StreamIntegrityOptionsDefaultsTests {

  [Test]
  public async Task SafeDefault_RepairModeIsReportOnlyAsync() {
    var options = new StreamIntegrityOptions();

    await Assert.That(options.RepairMode).IsEqualTo(IntegrityRepairMode.ReportOnly)
      .Because("the out-of-the-box posture is REPORT-ONLY: detection on, repair only when an operator opts in; a default that mutates data unasked is not a trustworthy default.");
    await Assert.That(options.CheckpointsEnabled).IsTrue();
    await Assert.That(options.GapDetectionEnabled).IsTrue();
    await Assert.That(options.AuditEnabled).IsTrue();
    await Assert.That(options.BackfillOnSubscriptionGrowth).IsTrue();
    await Assert.That(options.AuditOnStartup).IsTrue()
      .Because("historical divergence must heal shortly after deploy, not a full interval later — A1c made startup audits cheap (O(types) wire).");
    await Assert.That(options.StartupAuditMaxJitterSeconds).IsEqualTo(300)
      .Because("the jitter splay de-synchronizes a fleet deploy so startup audits never storm.");
  }

  [Test]
  public async Task Defaults_TheDerivedCompletionGaugesAreOn_OverAnHourAsync() {
    var options = new StreamIntegrityOptions();

    await Assert.That(options.VerifiedPercentGaugeEnabled).IsTrue()
      .Because("#2261: a dashboard answers \"are we done?\" without configuration; a team that prunes its feed switches them off");
    await Assert.That(options.RepairCloseRatioGaugeEnabled).IsTrue();
    await Assert.That(options.BacklogEtaGaugeEnabled).IsTrue();
    await Assert.That(options.CompletionWindowMinutes).IsEqualTo(60);
  }

  [Test]
  public async Task Defaults_StormCapsBoundEveryRepairRungAsync() {
    var options = new StreamIntegrityOptions();

    await Assert.That(options.MaxAutoRepairRequestsPerCheckpoint).IsEqualTo(10)
      .Because("auto-repair by default is only safe because every rung is hard-capped.");
    await Assert.That(options.MaxAutoRepairRequestsPerAudit).IsEqualTo(25);
    await Assert.That(options.MaxRepairDrainBacklog).IsEqualTo(10_000)
      .Because("#1792: the paced drain's ledger needs a total bound, or it grows with every divergent stream across audits.");
    await Assert.That(options.MaxAutoRebuildsPerAudit).IsEqualTo(5);
    await Assert.That(options.MaxCoverageGapReportsPerAudit).IsEqualTo(100);
    await Assert.That(options.MaxCoverageWalkStreamsPerQuery).IsEqualTo(500)
      .Because("#3382: at four events a stream or more a query fills its event bound; at 50 streams it read 450 of the 2000 events it may");
    // #3349: a walk's statement is bounded by events, one runs at a time per service, and a turn is short.
    await Assert.That(options.MaxCoverageWalkEventsPerQuery).IsEqualTo(2000);
    await Assert.That(options.MaxConcurrentCoverageWalks).IsEqualTo(1);
    await Assert.That(options.CoverageWalkQueriesPerTurn).IsEqualTo(50)
      .Because("#3382: a turn of 20 short queries was a tenth of a second of work for a quarter second of rest and a new admission");
    await Assert.That(options.CoverageWalkTurnWait).IsEqualTo(TimeSpan.FromMilliseconds(250));
    await Assert.That(options.CoverageWalkBudgetPerAudit).IsEqualTo(TimeSpan.FromMinutes(5))
      .Because("#3382: half of the 10 minutes another heavy borrower waits for the slot the audit holds");
    await Assert.That(options.CoverageFullPassPeriod).IsEqualTo(TimeSpan.FromHours(24))
      .Because("#3496: the whole store is read once a day, spread over the day's audits");
    await Assert.That(options.MaxDrillDownTypesPerAudit).IsEqualTo(10);
    await Assert.That(options.FullSweepEveryNthAudit).IsEqualTo(7);
  }
  /// <summary>
  /// #2001: integrity deliveries wait in a queue for the maintainer's drain. These defaults decide how quickly a
  /// received checkpoint or redelivery request is acted on, how long one pass may hold the integrity slot, and when a
  /// delivery that keeps failing is given up.
  /// </summary>
  /// <docs>resilience/stream-integrity#integrity-delivery-options</docs>
  [Test]
  public async Task Defaults_TheIntegrityDeliveryDrainIsPromptBoundedAndGivesUpAsync() {
    var options = new StreamIntegrityOptions();

    await Assert.That(options.IntegrityDeliveryIntervalSeconds).IsEqualTo(15)
      .Because("a queued checkpoint must be read well inside the checkpoint interval, or liveness reads late");
    await Assert.That(options.IntegrityDeliveryBatchSize).IsEqualTo(50);
    await Assert.That(options.MaxIntegrityDeliveriesPerPass).IsEqualTo(500)
      .Because("one pass holds the integrity slot, which cleanup waits behind; the bound keeps a backlog from holding it indefinitely");
    await Assert.That(options.IntegrityDeliveryLeaseSeconds).IsEqualTo(300)
      .Because("a leased delivery is hidden from a second holder during a duty failover for at most this long");
    await Assert.That(options.MaxIntegrityDeliveryAttempts).IsEqualTo(5);
    await Assert.That(options.IntegrityDeliveryRetryBackoffSeconds).IsEqualTo(30);
  }

  /// <summary>#3497: one bound decides when a consumer calls an origin stale and how long a checkpoint waits for it.</summary>
  /// <docs>resilience/stream-integrity#a-checkpoint-outlives-a-consumers-absence</docs>
  [Test]
  public async Task OriginSilenceBound_IsTheHeartbeatPlusTwoIntervals_AndAHeartbeatOfZeroAddsNothingAsync() {
    await Assert.That(new StreamIntegrityOptions().GetOriginSilenceBound()).IsEqualTo(TimeSpan.FromMinutes(17));
    await Assert.That(new StreamIntegrityOptions { CheckpointIntervalSeconds = 30, CheckpointHeartbeatMinutes = 5 }.GetOriginSilenceBound())
      .IsEqualTo(TimeSpan.FromMinutes(6));
    await Assert.That(new StreamIntegrityOptions { CheckpointHeartbeatMinutes = -1 }.GetOriginSilenceBound()).IsEqualTo(TimeSpan.FromMinutes(2))
      .Because("0 or less sends every interval, so there is no heartbeat to wait for");
  }
}
