// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Slice 33.6 — locks <see cref="ClaimWorker"/>'s polling-cadence response to
/// <see cref="INotifySignalingGate.IsAvailable"/> transitions:
/// <list type="bullet">
/// <item><description>When the gate is unavailable, the adaptive backoff CANNOT stretch past the
/// base interval — NOTIFY isn't going to wake us, so we MUST keep polling tight.</description></item>
/// <item><description>When the gate flips available, an immediate poll fires so any work that
/// accumulated during the unavailable window doesn't wait out the current backoff.</description></item>
/// </list>
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
[NotInParallel(Order = 101)]
public class ClaimWorkerGateCadenceTests {

  private sealed class StubInstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New();
    public string ServiceName => "test";
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  private sealed class TickRecordingCoordinator : IWorkCoordinator {
    private readonly Lock _lock = new();
    public List<DateTimeOffset> ClaimCallTimes { get; } = [];
    public TaskCompletionSource FirstCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ThirdCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _nextCall;

    /// <summary>
    /// Runs inside a claim, with the 1-based call number, before the claim returns. Lets a test
    /// land an event in the window between the claim and the loop's next wait, by construction.
    /// </summary>
    public Action<int>? DuringClaim { get; set; }

    /// <summary>
    /// Arms a one-shot signal for the NEXT claim. Lets a test wait for a poll it is about to
    /// provoke without reading <see cref="ClaimCallTimes"/> from another thread, and without
    /// measuring elapsed wall-clock — the arrival itself is the evidence.
    /// </summary>
    public Task ArmNextCall() {
      lock (_lock) {
        _nextCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _nextCall.Task;
      }
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      int callNumber;
      lock (_lock) {
        callNumber = ClaimCallTimes.Count + 1;
      }
      DuringClaim?.Invoke(callNumber);
      lock (_lock) {
        ClaimCallTimes.Add(DateTimeOffset.UtcNow);
        if (ClaimCallTimes.Count == 1) {
          FirstCallSignal.TrySetResult();
        } else if (ClaimCallTimes.Count == 2) {
          SecondCallSignal.TrySetResult();
        } else if (ClaimCallTimes.Count == 3) {
          ThirdCallSignal.TrySetResult();
        }
        _ = _nextCall?.TrySetResult();
        _nextCall = null;
      }
      return Task.FromResult(new WorkBatch {
        InboxWork = [],
        PerspectiveWork = [],
      });
    }
    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    // Stubs for IWorkCoordinator members without default implementations. ClaimWorker
    // doesn't exercise these in cadence tests; throwing if hit gives a fast-failing signal
    // if the worker's surface area expands unexpectedly.
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  }

  private sealed class FakeGate : INotifySignalingGate {
    public bool IsAvailable { get; private set; }
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged;
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsAvailable);
    public void Set(bool available) {
      if (IsAvailable == available) { return; }
      IsAvailable = available;
      OnAvailabilityChanged?.Invoke(available);
    }
  }

  private static (ClaimWorker Worker, TickRecordingCoordinator Coord, FakeGate Gate) _newWorker(
      int pollingIntervalMilliseconds,
      int pollingMaxIntervalMilliseconds,
      bool gateAvailable) {
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var gate = new FakeGate();
    if (gateAvailable) { gate.Set(true); }
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = pollingIntervalMilliseconds,
        PollingMaxIntervalMilliseconds = pollingMaxIntervalMilliseconds,
        // v0.502 made this default to 30 s, which would block these tests' 5-second
        // TaskCompletionSource waits. The legacy adaptive-backoff tests want the tight
        // baseline; set null explicitly to restore the pre-v0.502 behavior here.
        NotifyHealthyPollingIntervalMilliseconds = null,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: gate,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);
    return (worker, coord, gate);
  }

  [Test]
  public async Task GateAvailable_AdaptiveBackoffMayStretchToMaxAsync() {
    // When the gate is healthy, an empty-poll streak is allowed to push the wait up
    // toward PollingMaxIntervalMilliseconds (10s default in prod). We use a 50ms base
    // / 2 s max here to keep the test fast, then assert the 2nd→3rd interval grew past
    // the base — proves the adaptive path isn't being clamped.
    var (worker, coord, _) = _newWorker(
      pollingIntervalMilliseconds: 50,
      pollingMaxIntervalMilliseconds: 2_000,
      gateAvailable: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // All three calls came in. The gap between call 2 and 3 should exceed base (50ms)
    // because the backoff doubled after empty-poll #1.
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromMilliseconds(70))
      .Because("with gate available the adaptive backoff doubles past the 50ms base");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task GateUnavailable_PollIntervalStaysAtBaseEvenAfterEmptyStreakAsync() {
    // When the gate reports unavailable, NOTIFY isn't going to wake us, so we MUST keep
    // polling at the base interval — the adaptive backoff cannot push the wait out to
    // PollingMaxIntervalMilliseconds (would silently increase work-pickup latency).
    var (worker, coord, _) = _newWorker(
      pollingIntervalMilliseconds: 100,
      pollingMaxIntervalMilliseconds: 5_000,
      gateAvailable: false);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Every gap must stay near the base (100ms), even though 3 consecutive empty polls
    // have happened. Allow up to 2× base for scheduling jitter.
    var gap1to2 = coord.ClaimCallTimes[1] - coord.ClaimCallTimes[0];
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsLessThan(TimeSpan.FromMilliseconds(300))
      .Because("with gate unavailable the cadence MUST stay tight — adaptive backoff is disabled");
    await Assert.That(gap1to2).IsLessThan(TimeSpan.FromMilliseconds(300));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task GateFlipsToAvailable_TriggersImmediatePollAsync() {
    // When the gate transitions false → true (e.g., the network came back), a poll should fire
    // RIGHT AWAY so any work that accumulated during the unavailable window doesn't wait out the
    // next tick.
    //
    // The base interval is effectively INFINITE here, and that is the whole design of the test. An
    // earlier version used a 50 ms base and measured wake latency against a 500 ms budget, which
    // could not fail: an unavailable gate pins the interval at base, so a poll landed within ~50 ms
    // whether or not the flip woke anything. A later version used a 5 s base against a 2 s budget,
    // which was a timing race instead: after an empty poll with the gate available the worker takes
    // a spacing NAP, and a wake that only releases the semaphore does not interrupt a nap — so
    // whether the poll arrived "promptly" depended on which wait the worker happened to be in when
    // the gate flipped, and under a coverage-instrumented parallel run it sat out the nap.
    //
    // With an hour-long base there is no cadence to race against: within the safety-net wait
    // below, a claim can arrive ONLY because the transition woke the loop — nap or wait, either
    // direction. The safety net is a hang guard, not a latency budget.
    var (worker, coord, gate) = _newWorker(
      pollingIntervalMilliseconds: 3_600_000,
      pollingMaxIntervalMilliseconds: 3_600_000,
      gateAvailable: true);
    var safetyNet = TimeSpan.FromSeconds(30);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(safetyNet);

    // Available → unavailable must also wake the loop. After the first (empty) poll with the gate
    // available the worker is in its spacing nap, so this is the transition that proves a nap is
    // interruptible. Arm BEFORE flipping so the signal cannot be missed.
    var afterGoingDown = coord.ArmNextCall();
    gate.Set(false);
    await afterGoingDown.WaitAsync(safetyNet);

    // Unavailable → available: the worker is parked on the unavailable-cadence wait; the flip must
    // end it. Same arming discipline.
    var afterComingBack = coord.ArmNextCall();
    gate.Set(true);

    await afterComingBack.WaitAsync(safetyNet)
      .ConfigureAwait(false);   // hangs to the safety net if the flip did not wake the loop

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    // Three polls, one per wake: the startup poll and one for each transition. The hour-long
    // cadence contributes none, so this also pins the other direction — a flip wakes the loop
    // ONCE, and a flapping gate cannot multiply into a claim storm.
    await Assert.That(coord.ClaimCallTimes.Count).IsEqualTo(3)
      .Because("each gate transition must wake exactly one poll, and the cadence must wake none");
  }

  [Test]
  public async Task GateFlipsToAvailableWhileClaimIsInFlight_StillWakesTheLoopAsync() {
    // #2770 lost wakeup. A gate flip wakes the loop by releasing the permit AND canceling the
    // spacing nap, but the cancel reaches only a nap that has already published its token. A flip
    // that lands after the claim began and before the nap starts (here: inside the claim itself)
    // released a permit the nap never looked at, and with the gate now available the empty poll
    // took the spacing nap for the full interval. The flip is placed in that window by
    // construction: the coordinator performs it while claim 1 is in flight. With an hour-long
    // interval, a second claim inside the safety net can come only from the flip's wake.
    var (worker, coord, gate) = _newWorker(
      pollingIntervalMilliseconds: 3_600_000,
      pollingMaxIntervalMilliseconds: 3_600_000,
      gateAvailable: false);
    coord.DuringClaim = callNumber => {
      if (callNumber == 1) {
        gate.Set(true);
      }
    };
    var safetyNet = TimeSpan.FromSeconds(30);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(safetyNet);

    await coord.SecondCallSignal.Task.WaitAsync(safetyNet)
      .ConfigureAwait(false);   // hangs to the safety net if the in-flight flip's wake was lost

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(coord.ClaimCallTimes.Count).IsEqualTo(2)
      .Because("the flip during claim 1 wakes exactly one more claim, and the cadence wakes none");
  }

  [Test]
  public async Task GateNotInjected_PreservesPreSliceBehaviorAsync() {
    // The signalingGate parameter is optional. When null (pre-slice-33 caller, e.g., an
    // existing test that hasn't been migrated), behavior matches the old adaptive-backoff
    // logic — no clamping based on a gate that isn't there.
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 50,
        PollingMaxIntervalMilliseconds = 2_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: NullNotifySignalingGate.Instance,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);
    // No signalingGate.

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // With no gate, the adaptive path runs as before — gap should grow past base.
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromMilliseconds(70));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task NotifyHealthyOverride_GateAvailable_UsesRelaxedBaselineAsync() {
    // PR #227 — when LISTEN/NOTIFY is verified healthy AND an operator has set
    // NotifyHealthyPollingIntervalMilliseconds to a value larger than the tight base,
    // that becomes the effective base cadence. Gives multi-pod deployments a way to
    // relieve wh_active_streams unique-index pressure without disabling polling entirely.
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var gate = new FakeGate();
    gate.Set(true);
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 50,
        PollingMaxIntervalMilliseconds = 5_000,
        NotifyHealthyPollingIntervalMilliseconds = 400,  // 8× the tight base
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: gate,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Gap between ticks should be at least the relaxed base (400ms), not the tight 50ms.
    var gap1to2 = coord.ClaimCallTimes[1] - coord.ClaimCallTimes[0];
    await Assert.That(gap1to2).IsGreaterThan(TimeSpan.FromMilliseconds(300))
      .Because("relaxed baseline must replace the tight 50ms when NOTIFY is healthy");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task NotifyHealthyOverride_GateUnavailable_FallsBackToTightBaseAsync() {
    // The relaxed baseline MUST NOT apply when the gate reports NOTIFY unavailable.
    // Without NOTIFY waking us, the relaxed cadence would silently slow work pickup to
    // the relaxed value (could be seconds) on every Azure pod whose listener went down.
    // The behavior must mirror the no-override case: tight base, no backoff stretch.
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var gate = new FakeGate();
    gate.Set(false);
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 100,
        PollingMaxIntervalMilliseconds = 5_000,
        NotifyHealthyPollingIntervalMilliseconds = 1_000,  // would be 10× if respected
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: gate,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var gap1to2 = coord.ClaimCallTimes[1] - coord.ClaimCallTimes[0];
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap1to2).IsLessThan(TimeSpan.FromMilliseconds(300))
      .Because("relaxed override MUST be ignored when NOTIFY is unhealthy — tight base only");
    await Assert.That(gap2to3).IsLessThan(TimeSpan.FromMilliseconds(300));

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ReconnectCatchUp_GateUnavailableThenAvailable_IncrementsCounterAndFiresImmediatePollAsync() {
    // v0.502 slice B.1: when the NOTIFY gate transitions unavailable→available, the worker
    // should run a catch-up claim (semaphore-wakeup → next loop iteration → claim_orphaned_*).
    // The catch-up is implicit in the existing wake-up chain; this test locks the observable
    // counter so a future refactor that drops the OnAvailabilityChanged handler is caught.
    var (worker, coord, gate) = _newWorker(
      pollingIntervalMilliseconds: 50,
      pollingMaxIntervalMilliseconds: 2_000,
      gateAvailable: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var initialCount = worker.ReconnectCatchUpCount;
    gate.Set(false);
    await Task.Delay(20);  // Brief unavailable window
    gate.Set(true);

    // Allow the OnAvailabilityChanged → RequestImmediatePoll → wake path a moment to fire.
    await Task.Delay(100);

    await Assert.That(worker.ReconnectCatchUpCount).IsEqualTo(initialCount + 1)
      .Because("unavailable→available transition must increment the catch-up counter exactly once");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task EnableSafetyNetPollFalse_GateHealthy_LoopWaitsForSignalsOnlyAsync() {
    // v0.502 slice B.5: with EnableSafetyNetPoll=false AND gate.IsAvailable=true, the loop
    // should not poll on a timer — it should only wake on actual signals. We verify by
    // measuring time between the first (initial startup) claim and the second; without
    // signals in between, the second should not arrive within the test window.
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var gate = new FakeGate();
    gate.Set(true);  // NOTIFY healthy
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 50,
        PollingMaxIntervalMilliseconds = 500,
        EnableSafetyNetPoll = false,  // pure NOTIFY-only mode
        NotifyHealthyPollingIntervalMilliseconds = null,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: gate,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Wait 1 second — much longer than PollingIntervalMilliseconds (50ms). With safety-net
    // poll off and no signals, no second claim should happen.
    await Task.Delay(1_000);

    await Assert.That(coord.ClaimCallTimes).Count().IsEqualTo(1)
      .Because("with EnableSafetyNetPoll=false and NOTIFY healthy, the loop must not poll on a timer");

    // Sanity check: a manual signal still wakes the loop (the wake path is intact).
    worker.RequestImmediatePoll();
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5))
      .ConfigureAwait(false);
    await Assert.That(coord.ClaimCallTimes).Count().IsEqualTo(2)
      .Because("an explicit RequestImmediatePoll must still wake the loop");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task EnableSafetyNetPollFalse_GateUnavailable_ReengagesTightPollingAsync() {
    // The safety net MUST re-engage at the tight base cadence when NOTIFY drops, regardless
    // of EnableSafetyNetPoll=false — otherwise a listener outage would silently freeze claim
    // pickup. Without this, an Azure pod whose direct-connection listener died would never
    // notice new work until manually restarted.
    var coord = new TickRecordingCoordinator();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var gate = new FakeGate();
    gate.Set(false);  // NOTIFY unhealthy from the start
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 100,
        PollingMaxIntervalMilliseconds = 5_000,
        EnableSafetyNetPoll = false,  // disabled — but gate-unavailable should override
        NotifyHealthyPollingIntervalMilliseconds = null,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: gate,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var gap = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap).IsLessThan(TimeSpan.FromMilliseconds(500))
      .Because("gate-unavailable must override EnableSafetyNetPoll=false — tight base polling resumes");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task StartupCatchUp_FiresExactlyOnceOnFirstClaimAsync() {
    // v0.502 slice B.2: the first iteration of the claim loop IS the startup catch-up.
    // Locks the once-per-pod-lifetime semantic and the counter increment.
    var (worker, coord, _) = _newWorker(
      pollingIntervalMilliseconds: 50,
      pollingMaxIntervalMilliseconds: 2_000,
      gateAvailable: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Assert.That(worker.StartupCatchUpCount).IsEqualTo(1)
      .Because("startup catch-up must fire EXACTLY ONCE — not on every subsequent iteration");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task ReconnectCatchUp_NoTransition_DoesNotIncrementCounterAsync() {
    // If the gate flips false then back to true within the same OnAvailabilityChanged batch
    // OR the gate stays in one state, no catch-up fires. Confirms we count actual reconnects,
    // not phantom transitions.
    var (worker, coord, gate) = _newWorker(
      pollingIntervalMilliseconds: 50,
      pollingMaxIntervalMilliseconds: 2_000,
      gateAvailable: true);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Same state set — FakeGate.Set is a no-op when IsAvailable already matches.
    gate.Set(true);
    await Task.Delay(50);

    await Assert.That(worker.ReconnectCatchUpCount).IsEqualTo(0)
      .Because("re-setting the gate to its current state must NOT register as a reconnect");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }
}
