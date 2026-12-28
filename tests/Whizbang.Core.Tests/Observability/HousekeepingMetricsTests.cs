// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// Locks the arbitration observability: every verdict is countable by activity, the running slot is
/// a live gauge, and the idle tracker surfaces as seconds-since-activity with its source. Before
/// this meter, "is recovery running, deferred, or idle — and why?" was a log grep.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Observability/HousekeepingMetrics.cs</code-under-test>
// These cover what the metrics record about admission decisions, not the settled dwell in
// front of them (HousekeepingCooldownTests), so the dwell is pinned off.
public class HousekeepingMetricsTests {

  private sealed class FakeTracker : IIdleActivityTracker {
    public TimeSpan TimeSinceLastActivity => TimeSpan.FromSeconds(42);
    public string LastActivitySource => "test-source";

    public DateTimeOffset LastActivityAt => throw new NotImplementedException();

    public void Touch(string source) { }
  }

  private static (HousekeepingMetrics Metrics, List<(string Name, long Value, string? Activity, string? Verdict)> Seen, MeterListener Listener)
      _listen(IIdleActivityTracker? tracker = null) {
    var metrics = new HousekeepingMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()), tracker);
    var seen = new List<(string, long, string?, string?)>();
    var listener = new MeterListener {
      InstrumentPublished = (inst, l) => {
        if (inst.Meter == metrics.Decisions.Meter) { l.EnableMeasurementEvents(inst); }
      }
    };
    listener.SetMeasurementEventCallback<long>((inst, value, tags, _) => {
      string? act = null, verd = null;
      foreach (var t in tags) {
        if (t.Key == "activity") { act = t.Value?.ToString(); }
        if (t.Key == "verdict") { verd = t.Value?.ToString(); }
      }
      lock (seen) { seen.Add((inst.Name, value, act, verd)); }
    });
    listener.Start();
    return (metrics, seen, listener);
  }

  [Test]
  public async Task EveryVerdict_IsCounted_WithActivityAndVerdictTagsAsync() {
    var (metrics, seen, listener) = _listen();
    using var l_ = listener;

    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics);
    c.TryBegin(HousekeepingCoordinator.Activity.DeadLetterRecovery,
      new ServiceBacklog { UnprocessedInboxRows = 500, ActiveLeasedRows = 1 });
    listener.RecordObservableInstruments();

    bool counted;
    lock (seen) {
      counted = seen.Any(m =>
        m.Name == "whizbang.housekeeping.decisions" && m.Value == 1
        && m.Activity == "DeadLetterRecovery" && m.Verdict == "ServiceBusy");
    }
    await Assert.That(counted).IsTrue()
      .Because("a deferred recovery must be visible as a fact on a dashboard, not a log grep");
  }

  [Test]
  public async Task RunningGauge_TracksTheSlot_UpOnGrantDownOnEndAsync() {
    var (metrics, seen, listener) = _listen();
    using var l_ = listener;
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics);
    var settled = new ServiceBacklog { UnprocessedInboxRows = 0, ActiveLeasedRows = 0 };

    c.TryBegin(HousekeepingCoordinator.Activity.DeadLetterRecovery, settled);
    listener.RecordObservableInstruments();
    c.End(HousekeepingCoordinator.Activity.DeadLetterRecovery);
    listener.RecordObservableInstruments();

    List<long> running;
    lock (seen) {
      running = [.. seen.Where(m => m.Name == "whizbang.housekeeping.running" && m.Activity == "DeadLetterRecovery").Select(m => m.Value)];
    }
    await Assert.That(running).IsEquivalentTo(new long[] { 1, 0 })
      .Because("the running gauge answers WHAT is holding the slot right now; it must read one while "
             + "the slot is held and zero when nothing is");
  }

  [Test]
  public async Task RefusedVerdicts_DoNotTouchTheRunningGaugeAsync() {
    var (metrics, seen, listener) = _listen();
    using var l_ = listener;
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics);

    c.TryBegin(HousekeepingCoordinator.Activity.DeadLetterRecovery,
      new ServiceBacklog { UnprocessedInboxRows = 9, ActiveLeasedRows = 0 });
    listener.RecordObservableInstruments();

    bool anyRunning;
    lock (seen) {
      anyRunning = seen.Any(m => m.Name == "whizbang.housekeeping.running" && m.Value != 0);
    }
    await Assert.That(anyRunning).IsFalse()
      .Because("a refused slot was never held; counting it would make the gauge drift negative");
  }

  private static readonly ServiceBacklog _settled = new() { UnprocessedInboxRows = 0, ActiveLeasedRows = 0 };

  private static (List<(double Seconds, string? Activity, string? Requester, string? Unit)> Runs, MeterListener Listener) _listenRuns(HousekeepingMetrics metrics) {
    var runs = new List<(double, string?, string?, string?)>();
    var listener = new MeterListener {
      InstrumentPublished = (inst, l) => {
        if (inst.Meter == metrics.Decisions.Meter && inst.Name == "whizbang.housekeeping.run_duration") { l.EnableMeasurementEvents(inst); }
      }
    };
    listener.SetMeasurementEventCallback<double>((inst, value, tags, _) => {
      string? activity = null, requester = null;
      foreach (var t in tags) {
        if (t.Key == "activity") { activity = t.Value?.ToString(); }
        if (t.Key == "requester") { requester = t.Value?.ToString(); }
      }
      runs.Add((value, activity, requester, inst.Unit));
    });
    listener.Start();
    return (runs, listener);
  }

  [Test]
  [Arguments(HousekeepingCoordinator.Activity.DeadLetterRecovery)]
  [Arguments(HousekeepingCoordinator.Activity.Integrity)]
  [Arguments(HousekeepingCoordinator.Activity.Maintenance)]
  public async Task ARunThatEnds_RecordsHowLongItHeldTheSlot_ByActivityAsync(HousekeepingCoordinator.Activity activity) {
    var (metrics, _, listener) = _listen();
    using var l_ = listener;
    var (runs, runListener) = _listenRuns(metrics);
    using var r_ = runListener;
    var clock = new FakeTimeProvider();
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics, clock);

    c.TryBegin(activity, _settled);
    clock.Advance(TimeSpan.FromSeconds(90));
    c.End(activity);
    c.TryBegin(activity, _settled);
    clock.Advance(TimeSpan.FromSeconds(5));
    c.End(activity);

    await Assert.That(runs).IsEquivalentTo(new List<(double, string?, string?, string?)> {
      (90, activity.ToString(), null, "s"), (5, activity.ToString(), null, "s"),
    }).Because("each run is one measurement, so a run shorter than the export interval is still seen");
  }

  [Test]
  public async Task AnIntegrityRun_NamesWhichIntegrityWorkRanAsync() {
    var (metrics, _, listener) = _listen();
    using var l_ = listener;
    var (runs, runListener) = _listenRuns(metrics);
    using var r_ = runListener;
    var clock = new FakeTimeProvider();
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics, clock);

    c.TryBegin(HousekeepingCoordinator.Activity.Integrity, _settled, "IntegrityAudit");
    clock.Advance(TimeSpan.FromSeconds(3));
    c.End(HousekeepingCoordinator.Activity.Integrity);

    await Assert.That(runs).IsEquivalentTo(new List<(double, string?, string?, string?)> { (3, "Integrity", "IntegrityAudit", "s") })
      .Because("the audit, the repair drain and the other integrity work share one slot");
  }

  [Test]
  public async Task ARefusedAsk_RecordsNoRun_AndLeavesTheHoldersRunWholeAsync() {
    var (metrics, _, listener) = _listen();
    using var l_ = listener;
    var (runs, runListener) = _listenRuns(metrics);
    using var r_ = runListener;
    var clock = new FakeTimeProvider();
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics, clock);

    c.TryBegin(HousekeepingCoordinator.Activity.Integrity, _settled, "IntegrityAudit");
    clock.Advance(TimeSpan.FromSeconds(10));
    c.TryBegin(HousekeepingCoordinator.Activity.Integrity, _settled, "RepairDrain");
    clock.Advance(TimeSpan.FromSeconds(10));
    c.End(HousekeepingCoordinator.Activity.Integrity);

    await Assert.That(runs).IsEquivalentTo(new List<(double, string?, string?, string?)> { (20, "Integrity", "IntegrityAudit", "s") })
      .Because("the refused ask held nothing, so it neither restarts the clock nor takes the run's name");
  }

  [Test]
  [Arguments(HousekeepingCoordinator.Activity.DeadLetterRecovery)]
  [Arguments(HousekeepingCoordinator.Activity.Integrity)]
  [Arguments(HousekeepingCoordinator.Activity.Maintenance)]
  public async Task AStrayRelease_RecordsNoRun_AndDoesNotLowerTheRunningGaugeAsync(HousekeepingCoordinator.Activity activity) {
    var (metrics, seen, listener) = _listen();
    using var l_ = listener;
    var (runs, runListener) = _listenRuns(metrics);
    using var r_ = runListener;
    var c = new HousekeepingCoordinator(new HousekeepingCoordinator.Settings { SettledCooldown = TimeSpan.Zero }, metrics);

    c.End(activity);
    listener.RecordObservableInstruments();

    await Assert.That(runs).IsEmpty();
    await Assert.That(seen.Where(m => m.Name == "whizbang.housekeeping.running" && m.Activity == activity.ToString()).Select(m => m.Value))
      .IsEquivalentTo(new long[] { 0 })
      .Because("nothing held the slot, so releasing it changes nothing; below zero would hide the next real run");
  }

  [Test]
  public async Task IdleTracker_SurfacesAsAGauge_WithItsSourceAsync() {
    var metrics = new HousekeepingMetrics(new WhizbangMetrics(meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()), new FakeTracker());
    var got = new List<(double Value, string? Source)>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (inst, l) => {
      if (inst.Name == "whizbang.idle.seconds_since_activity" && inst.Meter == metrics.Decisions.Meter) {
        l.EnableMeasurementEvents(inst);
      }
    };
    listener.SetMeasurementEventCallback<double>((_, value, tags, _) => {
      string? src = null;
      foreach (var t in tags) { if (t.Key == "last_source") { src = t.Value?.ToString(); } }
      lock (got) { got.Add((value, src)); }
    });
    listener.Start();
    listener.RecordObservableInstruments();

    lock (got) {
      _ = got.Count;
    }
    await Assert.That(got.Any(g => Math.Abs(g.Value - 42) < 0.001 && g.Source == "test-source")).IsTrue()
      .Because("active-versus-idle, with WHY it was last active, is the facet question this exists for");
  }
}
