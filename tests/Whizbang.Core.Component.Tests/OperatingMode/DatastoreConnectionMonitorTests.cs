// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2988: the instance watches its own datastore. The first probe that proves it gone stops it pulling messages, a whole fault window
/// of failed probes disconnects it, and the first answered one returns it by itself. Everything runs on a clock the test
/// moves, and each step waits for the probe it asserts: the next wait is armed before <c>Probed</c> is raised, so an
/// advance after it always reaches the next probe.
/// </summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreConnectionMonitor.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected</docs>
[Category("OperatingMode")]
[NotInParallel(nameof(DatastoreConnectionMonitorTests))]
public class DatastoreConnectionMonitorTests {
  private static readonly TimeSpan _interval = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan _spacing = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan _window = TimeSpan.FromSeconds(30);

  private static FakeDbException _refused(string message = "connect to db.example failed") =>
    FakeDbException.WithSqlState(null, message: message, inner: new SocketException((int)SocketError.ConnectionRefused));

  [Test]
  public async Task TheFirstFailedProbe_StopsPulling_AndChangesNoModeAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    await Assert.That(host.Connection.IsReachable).IsTrue();

    host.Probe.Fail(_refused());
    var found = await host.AdvanceToNextProbeAsync(_interval, ct);

    await Assert.That(host.Connection.IsReachable).IsFalse().Because("nothing is pulled from the moment the probe failed");
    await Assert.That(found.Reachable).IsFalse();
    await Assert.That(found.Disconnected).IsFalse();
    await host.AppliedAsync(found, ct);
    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(host.Engine.Outcome(OperatingCapabilities.MESSAGING_CONSUME)).IsEqualTo(CapabilityOutcome.Hold);
    await Assert.That(host.Engine.Can(OperatingCapabilities.COMMANDS_ACCEPT)).IsTrue();
    var warning = host.Logger.Collector.GetSnapshot().Single(l => l.Id.Id == 2);
    await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(warning.Message).Contains("connection_refused");
  }

  [Test]
  public async Task AWholeFaultWindowOfFailedProbes_Disconnects_WithTheReason_InTheMetricsTheLogAndASpanAsync(CancellationToken ct) {
    using var spans = new SpanRecorder();
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Probe.Fail(_refused("the whole error text"));
    await host.AdvanceToNextProbeAsync(_interval, ct);

    // 25 seconds of the 30: five more failed probes, and still only pulling is stopped.
    for (var i = 0; i < 5; i++) {
      await Assert.That((await host.AdvanceToNextProbeAsync(_interval, ct)).Disconnected).IsFalse();
    }
    host.Disconnected.RecordObservableInstruments();
    await Assert.That(host.Disconnected.LastMeasurement!.Value).IsEqualTo(0);
    await Assert.That(host.Disconnected.LastMeasurement.Tags["reason"]).IsEqualTo("none");
    var found = await host.AdvanceToNextProbeAsync(_interval, ct);

    await Assert.That(found.Disconnected).IsTrue();
    await host.AppliedAsync(found, ct);
    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.DISCONNECTED);
    await Assert.That(host.Engine.Reason).Contains("WHIZ714").And.Contains("connection_refused")
      .And.DoesNotContain("the whole error text").Because("the error's own text is only logged");
    host.Disconnected.RecordObservableInstruments();
    await Assert.That(host.Disconnected.LastMeasurement!.Value).IsEqualTo(1);
    await Assert.That(host.Disconnected.LastMeasurement.Tags["reason"]).IsEqualTo("connection_refused");
    var entered = host.Transitions.GetMeasurementSnapshot().Single();
    await Assert.That(entered.Value).IsEqualTo(1);
    await Assert.That(entered.Tags["direction"]).IsEqualTo("entered");
    await Assert.That(entered.Tags["reason"]).IsEqualTo("connection_refused");
    var error = host.Logger.Collector.GetSnapshot().Single(l => l.Level == LogLevel.Error);
    await Assert.That(error.Exception!.Message).IsEqualTo("the whole error text");
    var span = spans.Events.Single();
    await Assert.That(span.Name).IsEqualTo("entered");
    await Assert.That(span.Tags.Single(t => t.Key == "reason").Value).IsEqualTo("connection_refused");
    await Assert.That(span.Tags.Single(t => t.Key == "exception.message").Value).IsEqualTo("the whole error text");

    // It stays so, said once, and keeps probing.
    await host.AdvanceToNextProbeAsync(_interval, ct);
    await Assert.That(host.Transitions.GetMeasurementSnapshot()).Count().IsEqualTo(1);
    await Assert.That(host.Logger.Collector.GetSnapshot().Count(l => l.Level == LogLevel.Error)).IsEqualTo(1);
  }

  [Test]
  public async Task TheFirstAnsweredProbe_ReturnsTheInstanceByItself_AndRecordsHowLongItLastedAsync(CancellationToken ct) {
    using var spans = new SpanRecorder();
    await using var host = new Host();
    await host.StartAsync(ct);
    await host.DisconnectAsync(_refused(), ct);

    host.Probe.Answer();
    var found = await host.AdvanceToNextProbeAsync(_interval, ct);
    await host.AppliedAsync(found, ct);

    await Assert.That(found).IsEqualTo(DatastoreCondition.Connected);
    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(host.Engine.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsTrue();
    await Assert.That(host.Connection.IsReachable).IsTrue();
    var left = host.Transitions.GetMeasurementSnapshot()[^1];
    await Assert.That(left.Tags["direction"]).IsEqualTo("left");
    await Assert.That(left.Tags["reason"]).IsEqualTo("connection_refused");
    var lasted = host.Duration.GetMeasurementSnapshot().Single();
    await Assert.That(lasted.Value).IsEqualTo(35d).Because("from the first failed probe to the one answered");
    await Assert.That(lasted.Tags["reason"]).IsEqualTo("connection_refused");
    await Assert.That(spans.Events.Select(e => e.Name)).IsEquivalentTo(["entered", "left"]);
    await Assert.That(host.Logger.Collector.GetSnapshot().Single(l => l.Id.Id == 4).Level).IsEqualTo(LogLevel.Information);
  }

  [Test]
  public async Task AShortLoss_ResumesPulling_AndIsNoDisconnectionAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    host.Probe.Answer();
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Connection.IsReachable).IsTrue();
    await Assert.That(host.Transitions.GetMeasurementSnapshot()).IsEmpty();
    await Assert.That(host.Duration.GetMeasurementSnapshot()).IsEmpty();
  }

  [Test]
  public async Task AFlappingDatastore_StopsPullingEachTime_AndNeverDisconnects_EachAnswerStartsTheWindowAgainAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);

    for (var i = 0; i < 10; i++) {
      host.Probe.Fail(_refused());
      var lost = await host.AdvanceToNextProbeAsync(_interval, ct);
      await Assert.That(lost.Disconnected).IsFalse();
      await Assert.That(host.Connection.IsReachable).IsFalse();
      host.Probe.Answer();
      await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);
      await Assert.That(host.Connection.IsReachable).IsTrue();
    }

    await Assert.That(host.Transitions.GetMeasurementSnapshot()).IsEmpty();
  }

  [Test]
  public async Task TheEndOfTheWindow_IsJudgedByAProbeMadeThenAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { FaultWindow = TimeSpan.FromSeconds(7) });
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());
    await host.AdvanceToNextProbeAsync(_interval, ct);

    var inside = await host.AdvanceToNextProbeAsync(_interval, ct);
    var atTheEnd = await host.AdvanceToNextProbeAsync(TimeSpan.FromSeconds(2), ct);

    await Assert.That(inside.Disconnected).IsFalse();
    await Assert.That(atTheEnd.Disconnected).IsTrue();
  }

  [Test]
  public async Task AZeroWindow_DisconnectsOnTheFirstFailedProbeAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { FaultWindow = TimeSpan.Zero });
    host.Probe.Fail(_refused());

    await Assert.That((await host.StartAsync(ct)).Disconnected).IsTrue();
  }

  [Test]
  public async Task AReasonThatChangesDuringTheOutage_IsTheOneReported_AndTheOutageKeepsTheOneItStartedWithAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    await host.DisconnectAsync(_refused(), ct);

    host.Probe.Fail(FakeDbException.WithSqlState("57P03"));
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);
    await Assert.That(host.Engine.Reason).Contains("server_shutting_down");
    host.Probe.Answer();
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Transitions.GetMeasurementSnapshot().Select(m => (string)m.Tags["reason"]!)).IsEquivalentTo(["connection_refused", "connection_refused"]);
  }

  [Test]
  public async Task AProbeThatDoesNotEnd_FailsAtItsTimeout_AndNoSecondOneIsStartedBesideItAsync(CancellationToken ct) {
    var timeout = TimeSpan.FromSeconds(4);
    var clock = new ArmingClock();
    await using var host = new Host(new DatastoreConnectionOptions { ProbeTimeout = timeout, UnansweredProbes = 1 }, clock: clock);
    await host.StartAsync(ct);
    _ = clock.DrainArmed();
    var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Probe.Script(_ => quiet.Task);
    clock.Advance(_interval);
    // The probe's own deadline, then the wait for it.
    await clock.WaitForArmedAsync(timeout, ct);
    await clock.WaitForArmedAsync(timeout, ct);

    var first = await host.AdvanceToNextProbeAsync(timeout, ct);
    clock.Advance(_interval);
    await clock.WaitForArmedAsync(timeout, ct);
    quiet.SetException(new InvalidOperationException("ended at last"));
    var second = await host.NextProbeAsync(ct);

    await Assert.That(first.Reason).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
    await Assert.That(second.Reason).IsEqualTo(DatastoreFailureReasons.OTHER);
    await Assert.That(host.Probe.Started).IsEqualTo(2).Because("the probe still running is waited for, not joined by another connection");
    host.Probe.Answer();
    await Assert.That((await host.AdvanceToNextProbeAsync(_interval, ct)).Reachable).IsTrue();
  }

  [Test]
  public async Task AProbeThatObservesItsToken_IsCanceledAtItsTimeoutAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { UnansweredProbes = 1 });
    await host.StartAsync(ct);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Probe.Script(async token => {
      await using var _ = token.Register(() => canceled.TrySetResult());
      await Task.Delay(Timeout.InfiniteTimeSpan, token); // review-checks:allow waits on cancellation only, never on time
    });
    host.Clock.Advance(_interval);
    await host.Probe.StartedAsync(2, ct);

    var found = await host.AdvanceToNextProbeAsync(_interval, ct);
    await canceled.Task.WaitAsync(ct);

    await Assert.That(found.Reason).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
  }

  [Test]
  public async Task AProbeThatProvesNothing_IsAskedAgain_AndOnlyARunOfThemStopsPullingAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { FaultWindow = TimeSpan.FromSeconds(2) });
    await host.StartAsync(ct);
    host.Probe.Fail(new TimeoutException("no answer in time"));

    var first = await host.AdvanceToNextProbeAsync(_interval, ct);
    var second = await host.AdvanceToNextProbeAsync(_spacing, ct);
    await Assert.That(host.Connection.IsReachable).IsTrue();
    var third = await host.AdvanceToNextProbeAsync(_spacing, ct);

    await Assert.That(first).IsEqualTo(DatastoreCondition.Connected);
    await Assert.That(second).IsEqualTo(DatastoreCondition.Connected);
    await Assert.That(third.Reachable).IsFalse();
    await Assert.That(third.Reason).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);
    await Assert.That(third.Disconnected).IsTrue().Because("the window is measured from the first probe of the run");
    await Assert.That(host.Logger.Collector.GetSnapshot().Count(l => l.Id.Id == 7)).IsEqualTo(2);
  }

  [Test]
  public async Task AnAnsweredProbe_StartsTheRunAgainAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    for (var i = 0; i < 4; i++) {
      host.Probe.Fail(new TimeoutException());
      await host.AdvanceToNextProbeAsync(_interval, ct);
      await host.AdvanceToNextProbeAsync(_spacing, ct);
      host.Probe.Answer();
      await host.AdvanceToNextProbeAsync(_spacing, ct);
    }

    await Assert.That(host.Connection.IsReachable).IsTrue();
    await Assert.That(host.Logger.Collector.GetSnapshot().Count(l => l.Id.Id == 2)).IsEqualTo(0);
  }

  [Test]
  public async Task AProbeThatGoesUnanswered_WhileOtherWorkIsAnswered_CountsForNothing_HoweverLongAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { UnansweredProbes = 1, FaultWindow = TimeSpan.Zero });
    await host.StartAsync(ct);
    host.Probe.Script(_ => {
      host.Probe.AnswerOtherWork();
      return Task.FromException(new TimeoutException());
    });

    for (var i = 0; i < 20; i++) {
      await Assert.That(await host.AdvanceToNextProbeAsync(_interval, ct)).IsEqualTo(DatastoreCondition.Connected);
    }

    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(host.Logger.Collector.GetSnapshot().Count(l => l.Id.Id == 6)).IsEqualTo(20);
  }

  [Test]
  public async Task WorkAnsweredBetweenTwoQuickFailures_EndsTheRun_ButWorkAnsweredBeforeTheFirstDoesNotAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { UnansweredProbes = 2 });
    await host.StartAsync(ct);
    host.Probe.Fail(FakeDbException.WithSqlState("08006"));
    await host.AdvanceToNextProbeAsync(_interval, ct);
    host.Probe.AnswerOtherWork();
    await Assert.That((await host.AdvanceToNextProbeAsync(_spacing, ct)).Reachable).IsTrue();

    host.Probe.AnswerOtherWork();
    await host.AdvanceToNextProbeAsync(_interval, ct);
    var second = await host.AdvanceToNextProbeAsync(_spacing, ct);

    await Assert.That(second.Reachable).IsFalse().Because("what was answered before the run began says nothing about it");
  }

  [Test]
  public async Task ARefusedConnection_IsActedOnAtOnce_WhateverElseWasAnsweredAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Probe.Script(_ => {
      host.Probe.AnswerOtherWork();
      return Task.FromException(_refused());
    });

    await Assert.That((await host.AdvanceToNextProbeAsync(_interval, ct)).Reachable).IsFalse();
  }

  [Test]
  public async Task OnceUnreachable_ATimeoutChangesNothing_AndOtherWorkAnsweredBringsItBackAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());
    await host.AdvanceToNextProbeAsync(_interval, ct);
    host.Probe.Fail(new TimeoutException());
    await Assert.That((await host.AdvanceToNextProbeAsync(_interval, ct)).Reason).IsEqualTo(DatastoreFailureReasons.CONNECT_TIMEOUT);

    host.Probe.AnswerOtherWork();
    var found = await host.AdvanceToNextProbeAsync(_interval, ct);
    await host.AppliedAsync(found, ct);

    await Assert.That(found).IsEqualTo(DatastoreCondition.Connected);
    await Assert.That(host.Connection.IsReachable).IsTrue();
  }

  [Test]
  public async Task IsWatching_IsTrueFromTheFirstProbeToTheStopAsync(CancellationToken ct) {
    await using var host = new Host();
    await Assert.That(host.Monitor.IsWatching).IsFalse();
    await host.StartAsync(ct);
    await Assert.That(host.Monitor.IsWatching).IsTrue();
    await host.Monitor.StopAsync(ct);
    await Assert.That(host.Monitor.IsWatching).IsFalse();
  }

  [Test]
  public async Task AStopWhileDisconnected_EndsTheMonitor_AndPullingStaysStoppedAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    await host.DisconnectAsync(_refused(), ct);

    await host.Monitor.StopAsync(ct);

    await Assert.That(host.Monitor.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(host.Connection.IsReachable).IsFalse();
    await Assert.That(host.Duration.GetMeasurementSnapshot()).IsEmpty().Because("the outage did not end");
  }

  [Test]
  public async Task AStopDuringAProbe_IsNotAnOutageAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Probe.Script(static token => Task.Delay(Timeout.InfiniteTimeSpan, token)); // review-checks:allow waits on cancellation only, never on time
    host.Clock.Advance(_interval);
    await host.Probe.StartedAsync(2, ct);

    await host.Monitor.StopAsync(ct);

    await Assert.That(host.Monitor.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(host.Monitor.Condition).IsEqualTo(DatastoreCondition.Connected);
  }

  [Test]
  public async Task WorkThatMeetsADatabaseFailure_BringsTheNextProbeForward_ButNotCloserThanTheSpacingAsync(CancellationToken ct) {
    var clock = new ArmingClock();
    await using var host = new Host(clock: clock);
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());

    host.Connection.Suspect(_refused());
    await clock.WaitForArmedAsync(TimeSpan.FromSeconds(1), ct);
    var found = await host.AdvanceToNextProbeAsync(TimeSpan.FromSeconds(1), ct);

    await Assert.That(found.Reachable).IsFalse();
    await Assert.That(clock.GetUtcNow()).IsEqualTo(host.StartedAt + TimeSpan.FromSeconds(1));
  }

  [Test]
  public async Task AStopWhileAnEarlyProbeIsSpaced_EndsTheMonitorAsync(CancellationToken ct) {
    var clock = new ArmingClock();
    await using var host = new Host(clock: clock);
    await host.StartAsync(ct);
    host.Connection.Suspect(_refused());
    await clock.WaitForArmedAsync(TimeSpan.FromSeconds(1), ct);

    await host.Monitor.StopAsync(ct);

    await Assert.That(host.Monitor.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    await Assert.That(host.Probe.Started).IsEqualTo(1);
  }

  [Test]
  public async Task AComponentThatFindsTheDatabaseGone_BringsTheNextProbeForwardAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { MinProbeSpacing = TimeSpan.Zero });
    await host.StartAsync(ct);

    // Back again is no reason to probe; gone is. Only the second one brings a probe.
    _ = host.Availability.ReportFailure(FakeDbException.WithSqlState("08006"));
    await host.NextProbeAsync(ct);
    host.Availability.ReportSuccess();
    _ = host.Availability.ReportFailure(FakeDbException.WithSqlState("08006"));
    await host.NextProbeAsync(ct);

    await Assert.That(host.Probe.Started).IsEqualTo(3);
    await Assert.That(host.Clock.GetUtcNow()).IsEqualTo(host.StartedAt).Because("the clock never moved");
  }

  [Test]
  public async Task AModeAnOperatorRequestedDuringTheOutage_HoldsFromTheMomentTheDatastoreIsBackAsync(CancellationToken ct) {
    var store = new FailingReadStore();
    store.Write(Engines.Row(OperatingModes.NORMAL, 1, null));
    await using var host = new Host(store: store);
    await host.StartAsync(ct);
    await host.DisconnectAsync(_refused(), ct);
    var modes = new List<string>();
    host.Engine.Changed += state => modes.Add(state.Mode);

    // Another instance, which still reached the database, recorded an operator's request; this one never heard of it.
    store.Write(Engines.Row(OperatingModes.READ_ONLY, 2, null));
    host.Probe.Answer();
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.READ_ONLY);
    await Assert.That(modes).DoesNotContain(OperatingModes.NORMAL).Because("it was never in a mode the operator had ruled out");
  }

  [Test]
  public async Task ARuntimeStateThatCannotBeReadYet_KeepsTheRestrictionUntilTheNextProbeAsync(CancellationToken ct) {
    var store = new FailingReadStore();
    await using var host = new Host(store: store);
    await host.StartAsync(ct);
    await host.DisconnectAsync(_refused(), ct);
    store.FailReads = true;
    host.Probe.Answer();

    await host.AdvanceToNextProbeAsync(_interval, ct);
    await host.Logger.WaitForAsync(5, ct);
    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.DISCONNECTED);
    await Assert.That(host.Connection.IsReachable).IsFalse();
    store.FailReads = false;
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.NORMAL);
    await Assert.That(host.Connection.IsReachable).IsTrue();
  }

  /// <summary>
  /// The operating state could never be told of the loss (here its engine is gone), so it has nothing to take back when the
  /// datastore answers; pulling, which was stopped without it, still resumes.
  /// </summary>
  [Test]
  public async Task ALossTheOperatingStateNeverHeardOf_StillResumesPullingAsync(CancellationToken ct) {
    await using var host = new Host();
    await host.StartAsync(ct);
    host.Engine.Dispose();
    host.Probe.Fail(_refused());
    await host.AdvanceToNextProbeAsync(_interval, ct);
    await host.Logger.WaitForAsync(5, ct);
    await Assert.That(host.Connection.IsReachable).IsFalse();

    host.Probe.Answer();
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Connection.IsReachable).IsTrue();
  }

  [Test]
  public async Task AParticipantStuckOnTheLostDatastore_HoldsUpNeitherTheProbesNorTheRecoveryAsync(CancellationToken ct) {
    var participant = new StuckParticipant();
    await using var host = new Host(participant: participant);
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());
    await host.AdvanceToNextProbeAsync(_interval, ct);
    await participant.Entered.Task.WaitAsync(ct);

    // Lost and back again while the first transition is still being told: probing went on, and pulling waits for it.
    await host.AdvanceToNextProbeAsync(_interval, ct);
    host.Probe.Answer();
    var back = await host.AdvanceToNextProbeAsync(_interval, ct);
    await Assert.That(back.Reachable).IsTrue();
    await Assert.That(host.Connection.IsReachable).IsFalse();
    participant.Release.SetResult();
    await host.AppliedAsync(back, ct);

    await Assert.That(host.Connection.IsReachable).IsTrue();
    await Assert.That(host.Engine.Current.DatastoreReachable).IsTrue();
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task WithNoProbe_OrSwitchedOff_NothingIsWatchedAsync(bool hasProbe, CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { Enabled = !hasProbe }, hasProbe: hasProbe);

    await host.Monitor.StartAsync(ct);
    await host.Monitor.ExecuteTask!.WaitAsync(ct);

    await Assert.That(host.Probe.Started).IsEqualTo(0);
    await Assert.That(host.Connection.IsReachable).IsTrue();
  }

  [Test]
  public async Task TheWindow_IsTheHealthChecksOwn_UnlessItIsSetAsync() {
    await using var unset = new Host();
    await using var set = new Host(new DatastoreConnectionOptions { FaultWindow = TimeSpan.FromSeconds(3) });

    await Assert.That(unset.Monitor.FaultWindow).IsEqualTo(_window);
    await Assert.That(set.Monitor.FaultWindow).IsEqualTo(TimeSpan.FromSeconds(3));
    await Assert.That(unset.Monitor.DbMechanism).IsSameReferenceAs(Whizbang.Core.Observability.DbMechanism.Lifecycle);
  }

  [Test]
  public async Task WithNoMeterFactory_ItStillDisconnectsAndReturnsAsync(CancellationToken ct) {
    await using var host = new Host(new DatastoreConnectionOptions { FaultWindow = TimeSpan.Zero }, withMetrics: false);
    await host.StartAsync(ct);
    host.Probe.Fail(_refused());
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);
    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.DISCONNECTED);

    host.Probe.Answer();
    await host.AppliedAsync(await host.AdvanceToNextProbeAsync(_interval, ct), ct);

    await Assert.That(host.Engine.Mode).IsEqualTo(OperatingModes.NORMAL);
  }

  /// <summary>A probe the test answers for.</summary>
  private sealed class ScriptedProbe : IDatastoreProbe {
    private readonly Lock _lock = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waits = [];
    private volatile Func<CancellationToken, Task> _script = static _ => Task.CompletedTask;
    private int _started;
    private long _answers;

    public int Started => Volatile.Read(ref _started);
    public long AnswersSeen => Volatile.Read(ref _answers);

    /// <summary>A statement of the instance's own work is answered.</summary>
    public void AnswerOtherWork() => Interlocked.Increment(ref _answers);
    public void Answer() => _script = static _ => Task.CompletedTask;
    public void Fail(Exception failure) => _script = _ => Task.FromException(failure);
    public void Script(Func<CancellationToken, Task> script) => _script = script;

    public Task StartedAsync(int count, CancellationToken cancellationToken) {
      lock (_lock) {
        if (_started >= count) {
          return Task.CompletedTask;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waits.Add((count, signal));
        return signal.Task.WaitAsync(cancellationToken);
      }
    }

    public Task ProbeAsync(CancellationToken cancellationToken) {
      lock (_lock) {
        _started++;
        foreach (var (_, signal) in _waits.Where(w => w.Count <= _started)) {
          signal.TrySetResult();
        }
      }
      return _script(cancellationToken);
    }
  }

  /// <summary>Blocks the first transition it is told of until the test releases it.</summary>
  private sealed class StuckParticipant : IOperatingModeParticipant {
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask<OperatingModeVote> OnTransitioningAsync(OperatingStateTransition transition, CancellationToken cancellationToken) {
      Entered.TrySetResult();
      await Release.Task;
      return OperatingModeVote.Go;
    }

    public ValueTask OnTransitionedAsync(OperatingStateTransition transition, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }

  /// <summary>The runtime row, read by this instance and written by another.</summary>
  private sealed class FailingReadStore : IOperatingStateStore {
    private readonly FakeOperatingStateStore _inner = new();
    private volatile bool _failReads;

    public bool FailReads { get => _failReads; set => _failReads = value; }
    public void Write(PersistedOperatingState row) => _inner.Row = row;

    public Task<PersistedOperatingState?> ReadAsync(CancellationToken cancellationToken) =>
      FailReads ? Task.FromException<PersistedOperatingState?>(_refused()) : _inner.ReadAsync(cancellationToken);
    public Task<PersistedOperatingState> WriteAsync(string mode, Guid requestId, string reason, string actor, Guid? bindingId, CancellationToken cancellationToken) =>
      _inner.WriteAsync(mode, requestId, reason, actor, bindingId, cancellationToken);
    public Task RecordAsync(OperatingStateSource source, string fromMode, string toMode, string reason, string actor, CancellationToken cancellationToken) =>
      _inner.RecordAsync(source, fromMode, toMode, reason, actor, cancellationToken);
    public Task<PersistedOperatingState?> WriteFleetAsync(
        Whizbang.Core.OperatingMode.Fleet.RequestOperatingModeChange request, string mode, Guid? bindingId, CancellationToken cancellationToken) =>
      _inner.WriteFleetAsync(request, mode, bindingId, cancellationToken);
  }

  /// <summary>The events of every span the monitor emits while the test runs.</summary>
  private sealed class SpanRecorder : IDisposable {
    private readonly ActivityListener _listener;
    private readonly List<ActivityEvent> _events = [];

    public SpanRecorder() {
      _listener = new ActivityListener {
        ShouldListenTo = static source => source.Name == "Whizbang.Hosting",
        Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = activity => {
          if (activity.OperationName == "OperatingMode.Disconnected") {
            lock (_events) {
              _events.AddRange(activity.Events);
            }
          }
        },
      };
      ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<ActivityEvent> Events { get { lock (_events) { return [.. _events]; } } }
    public void Dispose() => _listener.Dispose();
  }

  /// <summary>A logger that signals when a given event id is logged.</summary>
  private sealed class SignalingLogger : ILogger<DatastoreConnectionMonitor> {
    private readonly FakeLogger<DatastoreConnectionMonitor> _inner = new();
    private readonly Channel<int> _ids = Channel.CreateUnbounded<int>();

    public FakeLogCollector Collector => _inner.Collector;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      _inner.Log(logLevel, eventId, state, exception, formatter);
      _ids.Writer.TryWrite(eventId.Id);
    }

    public async Task WaitForAsync(int eventId, CancellationToken cancellationToken) {
      while (await _ids.Reader.ReadAsync(cancellationToken) != eventId) {
        // an earlier entry
      }
    }
  }

  private sealed class Host : IAsyncDisposable {
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly Channel<DatastoreCondition> _probed = Channel.CreateUnbounded<DatastoreCondition>();
    private readonly Channel<DatastoreCondition> _applied = Channel.CreateUnbounded<DatastoreCondition>();

    public Host(DatastoreConnectionOptions? options = null, bool hasProbe = true, IOperatingStateStore? store = null,
        IOperatingModeParticipant? participant = null, FakeTimeProvider? clock = null, bool withMetrics = true) {
      Clock = clock ?? new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
      StartedAt = Clock.GetUtcNow();
      var meters = _services.GetRequiredService<IMeterFactory>();
      Disconnected = new MetricCollector<int>(meters, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.disconnected");
      Transitions = new MetricCollector<long>(meters, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.disconnections");
      Duration = new MetricCollector<double>(meters, OperatingStateEngine.METER_NAME, "whizbang.operating_mode.disconnection.duration");
      Engine = Engines.Build(store: store, participants: participant is null ? [] : [participant], time: Clock);
      Availability = new DatabaseAvailability(new DatabaseAvailabilityOptions(), Clock);
      Monitor = new DatastoreConnectionMonitor(hasProbe ? Probe : null, Engine, Connection, Availability,
        options ?? new DatastoreConnectionOptions(), _window, Clock, Logger, withMetrics ? meters : null);
      Monitor.Probed += condition => _probed.Writer.TryWrite(condition);
      Monitor.Applied += condition => _applied.Writer.TryWrite(condition);
    }

    public FakeTimeProvider Clock { get; }
    public DateTimeOffset StartedAt { get; }
    public ScriptedProbe Probe { get; } = new();
    public OperatingStateEngine Engine { get; }
    public DatastoreConnection Connection { get; } = new();
    public DatabaseAvailability Availability { get; }
    public SignalingLogger Logger { get; } = new();
    public DatastoreConnectionMonitor Monitor { get; }
    public MetricCollector<int> Disconnected { get; }
    public MetricCollector<long> Transitions { get; }
    public MetricCollector<double> Duration { get; }

    public async Task<DatastoreCondition> StartAsync(CancellationToken cancellationToken) {
      _ = await Engine.EnsureResolvedAsync(cancellationToken);
      await Monitor.StartAsync(cancellationToken);
      return await NextProbeAsync(cancellationToken);
    }

    public async Task<DatastoreCondition> NextProbeAsync(CancellationToken cancellationToken) =>
      await _probed.Reader.ReadAsync(cancellationToken);

    public async Task<DatastoreCondition> AdvanceToNextProbeAsync(TimeSpan by, CancellationToken cancellationToken) {
      Clock.Advance(by);
      return await NextProbeAsync(cancellationToken);
    }

    /// <summary>Completes once the operating state and the transport reflect <paramref name="condition"/>.</summary>
    public async Task AppliedAsync(DatastoreCondition condition, CancellationToken cancellationToken) {
      while (await _applied.Reader.ReadAsync(cancellationToken) != condition) {
        // an earlier finding
      }
    }

    public async Task DisconnectAsync(Exception failure, CancellationToken cancellationToken) {
      Probe.Fail(failure);
      DatastoreCondition found;
      do {
        found = await AdvanceToNextProbeAsync(_interval, cancellationToken);
      } while (!found.Disconnected);
      await AppliedAsync(found, cancellationToken);
    }

    public async ValueTask DisposeAsync() {
      await Monitor.StopAsync(CancellationToken.None);
      Monitor.Dispose();
      Engine.Dispose();
      Disconnected.Dispose();
      Transitions.Dispose();
      Duration.Dispose();
      await _services.DisposeAsync();
    }
  }
}
