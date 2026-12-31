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
/// Locks <see cref="ClaimWorker"/>'s cadence against a RE-EMITTED work set.
///
/// <para>
/// <c>claim_work</c>'s eligible CTEs filter <code>instance_id = me AND lease_expiry &gt; NOW() AND
/// processed_at IS NULL</code>, so every leased-but-uncompleted row is re-emitted on EVERY poll —
/// deliberately, because the alternative (an in-memory in-flight filter) proved unrecoverable in
/// production when a drain died before clearing its flag. Emission must therefore stay unconditional.
/// </para>
///
/// <para>
/// The cost was never bounded, though. The claim loop treats "the batch was non-empty" as "there
/// was work", which is true but not useful: a re-offered row makes it non-empty forever. The
/// empty-poll streak never increments, the adaptive backoff never engages, and the loop re-claims
/// as fast as the database can answer — a rate set by query latency rather than by workload. A
/// nearly-empty store sustains it just as well as a large one, which is the signature that the
/// spin is structural rather than driven by real work.
/// </para>
///
/// <para>
/// The contract: re-offering the SAME work must back off like an idle poll. Emission is untouched
/// (every stream_id is still distributed every cycle, so nothing can wedge) — only the WAIT adapts.
/// </para>
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-cadence</docs>
[NotInParallel(Order = 103)]
public class ClaimWorkerReemissionBackoffTests {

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

  /// <summary>
  /// Returns the IDENTICAL non-empty stream set on every claim — the shape a leased,
  /// not-yet-completed row produces cycle after cycle.
  /// </summary>
  private sealed class ReemittingCoordinator : IWorkCoordinator {
    private readonly Lock _lock = new();
    private readonly Guid _stuckStream = TrackedGuid.New();
    public List<DateTimeOffset> ClaimCallTimes { get; } = [];
    public TaskCompletionSource FirstCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SecondCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ThirdCallSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Fires after each claim. The test uses it to pull the worker's wake lever, standing in for
    /// the real feedback path: the drains this claim triggers publish, their completions signal,
    /// and the signal releases the wake permit.
    /// </summary>
    public Action? AfterClaim { get; set; }

    /// <summary>Runs inside a claim, with the claim's number, before it returns: something that happens mid-claim.</summary>
    public Action<int>? DuringClaim { get; set; }

    /// <summary>When true, every claim returns an EMPTY batch — the true-idle shape.</summary>
    public bool ReturnEmpty { get; set; }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) {
      int call;
      lock (_lock) {
        ClaimCallTimes.Add(DateTimeOffset.UtcNow);
        call = ClaimCallTimes.Count;
        if (ClaimCallTimes.Count == 1) {
          FirstCallSignal.TrySetResult();
        } else if (ClaimCallTimes.Count == 2) {
          SecondCallSignal.TrySetResult();
        } else if (ClaimCallTimes.Count == 3) {
          ThirdCallSignal.TrySetResult();
        }
      }
      DuringClaim?.Invoke(call);
      AfterClaim?.Invoke();
      // Same stream, every time. Nothing new ever appears.
      return Task.FromResult(ReturnEmpty
          ? new WorkBatch { InboxWork = [], PerspectiveWork = [] }
          : new WorkBatch {
            InboxWork = [],
            PerspectiveWork = [],
            OutboxStreamIds = [_stuckStream],
          });
    }

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) => throw new NotImplementedException();
  }

  private sealed class AvailableGate : INotifySignalingGate {
    public bool IsAvailable => true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged { add { /* the fake never raises this event */ } remove { /* the fake never raises this event */ } }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
  }

  [Test]
  public async Task RepeatedIdenticalWorkSet_BacksOffLikeAnIdlePollAsync() {
    var coord = new ReemittingCoordinator();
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
        NotifyHealthyPollingIntervalMilliseconds = null,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Mirrors GateAvailable_AdaptiveBackoffMayStretchToMaxAsync, which asserts this same growth
    // for EMPTY polls. Re-offering an identical set is idle in every sense that matters to
    // cadence, so it must behave the same. Without the fix the streak never increments and the
    // gap pins to the 50ms base — the hot loop.
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromMilliseconds(70))
      .Because(
        "re-offering the SAME work set must back off like an idle poll; treating a re-emitted "
        + "row as 'there was work' pins the claim loop at its tightest cadence forever");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// <para>
  /// The production half. The wake permit short-circuits the loop's wait, and the system's own
  /// completion traffic keeps setting it — publishes complete, completions signal, the permit is
  /// released. So an empty-poll streak alone cannot slow the loop down when signals keep
  /// arriving: the streak stretches the timeout, but a pending permit means the wait returns
  /// immediately anyway.
  /// </para>
  /// <para>
  /// Here every claim pulls the wake lever, standing in for that feedback path. With the same
  /// work re-offered each time, the loop must STILL space its claims out. Without the pre-wait
  /// spacing this pins to back-to-back claims regardless of the streak, which is why the streak
  /// increment needed to be verified separately from the spacing that acts on it.
  /// </para>
  /// </summary>
  [Test]
  public async Task RepeatedWorkSet_UnderConstantWakeSignals_StillSpacesClaimsAsync() {
    var coord = new ReemittingCoordinator();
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
        NotifyHealthyPollingIntervalMilliseconds = null,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    // Every claim immediately re-arms the wake, as our own completion signals do in production.
    coord.AfterClaim = worker.RequestImmediatePoll;

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromMilliseconds(40))
      .Because(
        "a permanently-armed wake permit must not let the loop re-claim the same work set "
        + "back-to-back; the spacing has to apply before the permit is consumed");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// The other side of the spacing coin (live forensic: v7-timestamp deltas of 8.4s/5.3s on an
  /// interactive workload, interleaved with sub-second samples). The spacing nap runs as an
  /// uninterruptible delay BEFORE the wake-permit wait, so a NEW-WORK doorbell (store-level
  /// NOTIFY → bus → SignalNewWork) that lands mid-nap is swallowed: the permit is released but
  /// the nap keeps sleeping, and the fresh row waits out the remainder — up to the full
  /// notify-healthy floor (5s in production) per hop. New work must interrupt the nap; ONLY
  /// completion-feedback wakes (RequestImmediatePoll) may not.
  /// </summary>
  [Test]
  public async Task RepeatedWorkSet_NewWorkDoorbellDuringSpacing_ClaimsPromptlyAsync() {
    var coord = new ReemittingCoordinator();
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
        PollingMaxIntervalMilliseconds = 10_000,
        // The gate reports available, so this IS the spacing nap length — production's 5s
        // floor scaled to 3s so the RED failure (claim 3 waits out the nap) is unmistakable
        // against the 1s promptness bound without slowing the suite unduly.
        NotifyHealthyPollingIntervalMilliseconds = 3_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    // Drive the first two claims promptly (completion-feedback shape), so claim 2 is the
    // re-offer that engages the spacing. Stop pulling the lever after that: the nap that
    // follows claim 2 must be interrupted by the DOORBELL below, not by feedback wakes.
    var fed = 0;
    coord.AfterClaim = () => {
      if (Interlocked.Increment(ref fed) <= 1) {
        worker.RequestImmediatePoll();
      }
    };

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // Give the loop a moment to enter the spacing nap that follows the re-offer claim, then
    // ring the new-work doorbell mid-nap.
    await Task.Delay(300);
    var doorbellAt = DateTimeOffset.UtcNow;
    worker.SignalNewWork();

    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(8));
    var wakeLatency = coord.ClaimCallTimes[2] - doorbellAt;

    await Assert.That(wakeLatency).IsLessThan(TimeSpan.FromSeconds(1))
      .Because(
        "a NEW-WORK doorbell must interrupt the repeat-claim spacing nap — otherwise a fresh row "
        + "that arrives mid-nap waits out the remainder of the notify-healthy floor (0-5s per hop "
        + "in production; two unlucky hops measured at 8.4s end-to-end on an interactive workload)");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// The guard that keeps the fix honest: completion-feedback wakes must STILL not defeat the
  /// spacing at nap scale. Same shape as the doorbell test, but the mid-nap wake is
  /// RequestImmediatePoll — claim 3 must wait out the nap.
  /// </summary>
  [Test]
  public async Task RepeatedWorkSet_CompletionFeedbackDuringSpacing_StillWaitsOutTheNapAsync() {
    var coord = new ReemittingCoordinator();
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
        PollingMaxIntervalMilliseconds = 10_000,
        NotifyHealthyPollingIntervalMilliseconds = 3_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    var fed = 0;
    coord.AfterClaim = () => {
      if (Interlocked.Increment(ref fed) <= 1) {
        worker.RequestImmediatePoll();
      }
    };

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await Task.Delay(300);
    worker.RequestImmediatePoll();

    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(8));
    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];

    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromSeconds(2))
      .Because(
        "completion-feedback wakes exist precisely so the loop's own traffic re-arms the permit; "
        + "letting them interrupt the spacing nap would reintroduce the re-offer spin loop the "
        + "spacing was built to damp. Only NEW-WORK doorbells may cut the nap short.");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// The TRUE-IDLE twin of the re-offer spacing (#635). An empty store under constant
  /// completion-feedback wakes ran the claim cycle at permit-arrival rate: the empty streak
  /// stretched the WAIT timeout, but a pending permit returns immediately, and the spacing nap
  /// engaged only on re-offers. Measured fleet-wide as a ~27/s claim metronome on a deployment
  /// with zero application traffic. Idle must space like idle regardless of what keeps ringing
  /// the completion bell.
  /// </summary>
  [Test]
  public async Task EmptyStore_UnderConstantCompletionFeedback_StillSpacesClaimsAsync() {
    var coord = new ReemittingCoordinator { ReturnEmpty = true };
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
        PollingMaxIntervalMilliseconds = 10_000,
        NotifyHealthyPollingIntervalMilliseconds = 3_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    // Constant feedback: every claim pulls the wake lever, the shape a chatty fleet produces.
    coord.AfterClaim = worker.RequestImmediatePoll;

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(8));
    await coord.ThirdCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(8));

    var gap2to3 = coord.ClaimCallTimes[2] - coord.ClaimCallTimes[1];
    await Assert.That(gap2to3).IsGreaterThan(TimeSpan.FromSeconds(2))
      .Because(
        "an EMPTY claim under healthy notify must space out even while completion-feedback "
        + "permits keep arriving; otherwise idle cadence is set by whoever rings the bell, and "
        + "a whole fleet of quiet services claims at tens of cycles per second forever");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// The responsiveness guard on the idle nap: a NEW-WORK doorbell must cut it short exactly as
  /// it cuts the re-offer nap, so the spacing never taxes a genuinely fresh row.
  /// </summary>
  [Test]
  public async Task EmptyStore_NewWorkDoorbellInterruptsTheIdleSpacingAsync() {
    var coord = new ReemittingCoordinator { ReturnEmpty = true };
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
        PollingMaxIntervalMilliseconds = 10_000,
        NotifyHealthyPollingIntervalMilliseconds = 3_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    await coord.FirstCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // The loop is inside the idle spacing nap that follows the empty claim. Ring the doorbell.
    await Task.Delay(300);
    var doorbellAt = DateTimeOffset.UtcNow;
    worker.SignalNewWork();

    await coord.SecondCallSignal.Task.WaitAsync(TimeSpan.FromSeconds(8));
    var wakeLatency = coord.ClaimCallTimes[1] - doorbellAt;

    await Assert.That(wakeLatency).IsLessThan(TimeSpan.FromSeconds(1))
      .Because("idle spacing must never tax a genuinely fresh row: the doorbell cancels the nap");

    await cts.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  /// <summary>
  /// A new-work doorbell that rings while a repeat claim is running is not spent on it. The claim was already in flight,
  /// and a repeat claim re-offers only what this instance holds, so it cannot have served the new work any more than an
  /// empty claim can. The doorbell is kept for the next claim, which therefore skips the spacing nap and follows at
  /// once. Before, the claim consumed the doorbell and the loop napped for the whole spacing (up to
  /// PollingMaxIntervalMilliseconds in production, here ten minutes), so the new work waited it out.
  /// </summary>
  /// <remarks>
  /// Deterministic: the doorbell rings from inside the second claim, both poll intervals are ten minutes, and the test
  /// waits for exactly the third claim. Without the fix that claim does not come until the nap ends.
  /// </remarks>
  [Test]
  public async Task RepeatedWorkSet_DoorbellDuringTheRepeatClaim_IsKeptForTheNextClaim_WhichSkipsTheNapAsync() {
    var coord = new ReemittingCoordinator();
    var napsStarted = 0;
    var napsBeforeTheThirdClaim = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var (worker, cts) = await _startTenMinuteLoopAsync(coord, w => {
      w.SpacingNapStarted += _ => Interlocked.Increment(ref napsStarted);
      // Mid-claim, deterministically: the ring lands while the second claim, a repeat, is still running.
      coord.DuringClaim = call => {
        if (call == 2) {
          w.SignalNewWork();
        } else if (call == 3) {
          // Read inside the third claim: the naps between the second claim and this one. Read after the third claim's
          // signal instead, it raced the nap that correctly follows the third claim (a repeat that no doorbell reached,
          // #2958), so the test failed whenever the loop got there first.
          napsBeforeTheThirdClaim.TrySetResult(Volatile.Read(ref napsStarted));
        }
      };
    });
    using (cts) {
      var naps = await napsBeforeTheThirdClaim.Task.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(naps).IsEqualTo(0)
        .Because("the doorbell that rang during the repeat claim was kept, so no spacing nap held the next claim back");
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>
  /// A doorbell kept for the next claim is spent by it (#2958): once that claim has run, a repeat that no new doorbell
  /// reached is spaced out again. The doorbell that rang during claim 2 brings claim 3 at once; claim 3 re-offers the
  /// same set and nothing rings during it, so the loop naps before claim 4.
  /// </summary>
  /// <remarks>
  /// The kept doorbell was put back after every repeat claim, not only after the one it rang during, so one ring kept
  /// the loop from spacing an entire streak of repeats. Woken many times a second by its own drains and flushes, a
  /// service re-claimed nine to twenty times a second, each a full claim, and eight repeats (the #724 release) passed in
  /// under a second.
  /// </remarks>
  [Test]
  public async Task AKeptDoorbell_IsSpentByTheClaimItBrings_SoTheNextRepeatIsSpacedOutAsync() {
    var coord = new ReemittingCoordinator();
    var afterThirdClaim = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var (worker, cts) = await _startTenMinuteLoopAsync(coord, w => {
      coord.DuringClaim = call => {
        if (call == 2) {
          w.SignalNewWork();
        }
      };
      // Whichever comes first once claim 3 has run: the spacing nap, or the wait that follows a skipped nap.
      w.SpacingNapStarted += _ => {
        if (coord.ClaimCallTimes.Count >= 3) {
          afterThirdClaim.TrySetResult("nap");
        }
      };
      w.WakeWaitStarted += _ => {
        if (coord.ClaimCallTimes.Count >= 3) {
          afterThirdClaim.TrySetResult("wait without a nap");
        }
      };
    });
    using (cts) {
      var first = await afterThirdClaim.Task.WaitAsync(TimeSpan.FromSeconds(10));

      await Assert.That(first).IsEqualTo("nap")
        .Because("claim 3 spent the doorbell that brought it; a repeat no new doorbell reached is spaced out (#635)");
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>
  /// The control: the same repeat claim with no doorbell ringing still spaces the next claim out. The loop starts its
  /// spacing nap (the signal is the nap itself, not a sleep), and the third claim has not happened.
  /// </summary>
  [Test]
  public async Task RepeatedWorkSet_WithNoDoorbell_StillSpacesTheNextClaimOutAsync() {
    var coord = new ReemittingCoordinator();
    var napStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var (worker, cts) = await _startTenMinuteLoopAsync(coord, w => w.SpacingNapStarted += ms => napStarted.TrySetResult(ms));
    using (cts) {
      var nap = await napStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

      await Assert.That(nap).IsEqualTo(600_000).Because("a repeat claim with nothing new spaces the next claim out");
      await Assert.That(coord.ClaimCallTimes).Count().IsEqualTo(2);
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }
  }

  /// <summary>
  /// A loop whose poll intervals are both ten minutes, so it claims only when woken: the first claim runs at start, and
  /// one completion-feedback wake after it brings the second claim, which re-offers the first claim's work.
  /// </summary>
  private static async Task<(ClaimWorker Worker, CancellationTokenSource Cts)> _startTenMinuteLoopAsync(
      ReemittingCoordinator coord, Action<ClaimWorker>? beforeStart = null) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(coord);
    var sp = services.BuildServiceProvider();
    var worker = new ClaimWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new StubInstanceProvider(),
      notificationListener: new NoOpWorkNotificationListener(),
      options: Options.Create(new ClaimWorkerOptions {
        PollingIntervalMilliseconds = 600_000,
        PollingMaxIntervalMilliseconds = 600_000,
      }),
      logger: NullLogger<ClaimWorker>.Instance,
      outboxChannel: new WorkChannelWriter(),
      inboxChannel: new InboxChannelWriter(),
      perspectiveChannel: new PerspectiveChannelWriter(),
      perspectiveDrainChannel: new PerspectiveDrainChannel(),
      outboxDrainChannel: new OutboxDrainChannel(),
      inboxDrainChannel: new InboxDrainChannel(),
      signalingGate: new AvailableGate(),
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      signalBus: NullSignalBus.Instance,
      publishStrategy: TransportPresentPublishStrategy.Instance);
    beforeStart?.Invoke(worker);
    var woke = 0;
    coord.AfterClaim = () => {
      if (Interlocked.Increment(ref woke) == 1) {
        worker.RequestImmediatePoll();
      }
    };
    var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    return (worker, cts);
  }
}
