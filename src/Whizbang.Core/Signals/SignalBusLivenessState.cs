// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Health;

namespace Whizbang.Core.Signals;

/// <summary>
/// Shared, lock-free state behind the <c>signal-bus</c> health component: the wire-route probe
/// verdict (startup + periodic re-probe), the last time any wire signal actually arrived, and the
/// doorbell-liveness edge accounting (work discovered by poll when a doorbell should have rung).
/// Writers are the <see cref="SignalBusHostedService"/> probe loop, the wire transports, and the
/// claim loop; the reader is the health source. Every write path is called from hot loops, so the
/// state is Interlocked/Volatile only — no locks.
/// </summary>
/// <docs>fundamentals/signal-bus/signal-bus</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeTests.cs:Report_ConsecutiveMissedDoorbells_DegradesAtThreshold_DoorbellWakeResetsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeTests.cs:HostedStart_DeadTransport_ProbeMarksWireRouteFailedAsync</tests>
public sealed class SignalBusLivenessState {
  private const int VERDICT_VERIFIED = 1;
  private const int VERDICT_FAILED = 2;

  private readonly TaskCompletionSource<bool> _firstProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private int _verdict;
  private int _consecutiveMissed;
  private long _lastWireSignalTicks;
  private long _lastProbeTicks;
  private volatile string? _failedTransport;

  /// <summary>Completes with the first probe's verdict — the startup self-test's completion signal.</summary>
  public Task<bool> FirstProbe => _firstProbe.Task;

  /// <summary>Wire-route verdict: <c>null</c> until the first probe completes.</summary>
  public bool? WireRouteVerified => Volatile.Read(ref _verdict) switch {
    VERDICT_VERIFIED => true,
    VERDICT_FAILED => false,
    _ => null,
  };

  /// <summary>When any wire signal last arrived (probe or real doorbell). <c>null</c> until one does.</summary>
  public DateTimeOffset? LastWireSignalAt {
    get {
      var ticks = Volatile.Read(ref _lastWireSignalTicks);
      return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }
  }

  /// <summary>When the wire-route probe last ran. <c>null</c> until the first completes.</summary>
  public DateTimeOffset? LastProbeAt {
    get {
      var ticks = Volatile.Read(ref _lastProbeTicks);
      return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
    }
  }

  /// <summary>Consecutive work batches discovered by poll with no preceding doorbell.</summary>
  public int ConsecutiveMissedDoorbells => Volatile.Read(ref _consecutiveMissed);

  /// <summary>Threshold at which missed doorbells degrade the component (from <see cref="SignalBusOptions"/>).</summary>
  public int MissedDoorbellThreshold { get; init; } = 3;

  /// <summary>
  /// Raised after every probe verdict lands (startup and each re-probe), with the verdict.
  /// Lets tests and observers await a specific probe cycle instead of polling the state.
  /// </summary>
  public event Action<bool>? ProbeCompleted;

  /// <summary>
  /// Raised when as many missed doorbells as <see cref="MissedDoorbellThreshold"/> have followed one another: a reason to
  /// test the wire route now rather than at the next re-probe. While something listens, the count alone does not report
  /// the component degraded; the probe's verdict does.
  /// </summary>
  /// <docs>fundamentals/signal-bus/signal-bus#missed-doorbells-are-a-suspicion</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusMissedDoorbellProbeTests.cs</tests>
  public event Action? ProbeRequested;

  /// <summary>Record a probe verdict (startup or periodic re-probe).</summary>
  public void MarkProbeResult(bool success, DateTimeOffset at, string? failedTransport = null) {
    Volatile.Write(ref _lastProbeTicks, at.UtcTicks);
    _failedTransport = success ? null : failedTransport;
    Volatile.Write(ref _verdict, success ? VERDICT_VERIFIED : VERDICT_FAILED);
    if (success) {
      // #3495: the wire just delivered, so whatever was found without a doorbell before says nothing against it.
      Interlocked.Exchange(ref _consecutiveMissed, 0);
    }
    _firstProbe.TrySetResult(success);
    ProbeCompleted?.Invoke(success);
  }

  /// <summary>Record that a wire signal arrived (called by transports on receive).</summary>
  /// <remarks>
  /// A signal arriving strictly after a failed probe (<see cref="LastWireSignalAt"/> past
  /// <see cref="LastProbeAt"/>) proves the route delivers, so it clears the failure at once instead
  /// of leaving the component Degraded until the next probe passes. A signal never sets a verdict
  /// the startup self-test has not reached yet, and never overrides a probe that failed after it.
  /// </remarks>
  /// <docs>fundamentals/signal-bus/signal-bus#probe-backoff-and-recovery</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeBackoffTests.cs:WireSignalAfterAFailedProbe_ClearsTheFailureAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Signals/SignalBusProbeBackoffTests.cs:WireSignalBeforeAnyProbe_DoesNotVouchForTheRouteAsync</tests>
  public void MarkWireSignalReceived(DateTimeOffset at) {
    Volatile.Write(ref _lastWireSignalTicks, at.UtcTicks);
    if (Volatile.Read(ref _verdict) == VERDICT_FAILED && at.UtcTicks > Volatile.Read(ref _lastProbeTicks)
        && Interlocked.CompareExchange(ref _verdict, VERDICT_VERIFIED, VERDICT_FAILED) == VERDICT_FAILED) {
      _failedTransport = null;
    }
  }

  /// <summary>Record a claim woken by a new-work doorbell — resets the missed streak.</summary>
  public void RecordDoorbellWake() {
    Interlocked.Exchange(ref _consecutiveMissed, 0);
    _raiseEvaluated();
  }

  /// <summary>Record work discovered by poll on an edge where a doorbell should have rung.</summary>
  /// <remarks>
  /// A suspicion, not a verdict (#3495). Some work rings nothing (a row that came due, a lease that ran out), and a poll a
  /// second may only be quicker than a doorbell on its way. A run of them requests a probe of the wire route, and the
  /// probe decides.
  /// </remarks>
  /// <docs>fundamentals/signal-bus/signal-bus#missed-doorbells-are-a-suspicion</docs>
  public void RecordMissedDoorbell() {
    if (Interlocked.Increment(ref _consecutiveMissed) == MissedDoorbellThreshold) {
      ProbeRequested?.Invoke();
    }
    _raiseEvaluated();
  }

  /// <summary>
  /// Raised once per empty-to-non-empty edge, after the verdict is recorded.
  /// </summary>
  /// <remarks>
  /// The verdict is only reachable through <see cref="ConsecutiveMissedDoorbells"/>, and zero
  /// there means both "no doorbell was missed" and "no edge has been judged yet" -- so an
  /// observer cannot tell a healthy route from one that has not been exercised. This says when
  /// the judgement happened, which is the difference between the two.
  /// </remarks>
  public event Action? DoorbellEvaluated;

  /// <summary>Count of edges judged, for callers that prefer polling a number to a subscription.</summary>
  public int DoorbellEvaluations => Volatile.Read(ref _doorbellEvaluations);

  private int _doorbellEvaluations;

  private void _raiseEvaluated() {
    Interlocked.Increment(ref _doorbellEvaluations);
    DoorbellEvaluated?.Invoke();
  }

  /// <summary>The signal-bus component's self-reported health.</summary>
  public ComponentHealth Report() {
    if (WireRouteVerified == false) {
      var transport = _failedTransport;
      var via = transport is null ? "" : $" (transport {transport})";
      return new ComponentHealth(ComponentState.Degraded,
        $"wire-route self-test failed{via}: the loopback probe was not delivered within the timeout. " +
        "Degraded until a probe passes or a wire signal arrives; if the route is down, work is discovered by polling");
    }
    var missed = ConsecutiveMissedDoorbells;
    if (missed >= MissedDoorbellThreshold && ProbeRequested is null) {
      return new ComponentHealth(ComponentState.Degraded,
        $"{missed} consecutive work batches were discovered by poll with no preceding doorbell — NOTIFY delivery suspect");
    }
    return new ComponentHealth(ComponentState.Operational,
      WireRouteVerified is null ? "wire route not yet verified" : null);
  }
}
