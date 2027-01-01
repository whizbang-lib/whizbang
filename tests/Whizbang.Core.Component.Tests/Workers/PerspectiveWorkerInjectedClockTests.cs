// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;
using Whizbang.Core.Tracing;
using Whizbang.Core.Workers;
using Whizbang.Testing.Options;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Every wait and every timestamp <see cref="PerspectiveWorker"/> takes runs on the clock it was given, not on the
/// machine's (#1861). A test that hands the worker a <see cref="FakeTimeProvider"/> decides when its idle poll, its
/// blocking startup barrier's re-read and its lock keepalive come round, and how old its affinity gates and sent completions
/// are, so none of them can move on its own while the test is looking.
/// </summary>
/// <remarks>
/// Each wait is asserted the same way: the worker arms its wait on the injected clock and then does nothing more,
/// however long real time runs, until the test advances that clock by exactly the interval. Every interval below is
/// short in real time on purpose, so a worker still waiting on the machine's clock comes round on its own within the
/// test and the assertion names it, rather than the test running out its timeout.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
[NotInParallel("PerspectiveChannelModeTests")]
public partial class PerspectiveWorkerInjectedClockTests {
  private const string PERSPECTIVE = "Clock.Perspective";

  // ============================================================
  // Idle poll
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task IdlePoll_WaitsOnTheInjectedClock_PollsAgainOnlyWhenThePollIntervalElapsesAsync(CancellationToken cancellationToken) {
    var pollInterval = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var workChannel = new CountingPerspectiveChannel();
    var fx = _build(clock, new PerspectiveWorkerOptions {
      PollingIntervalMilliseconds = (int)pollInterval.TotalMilliseconds,
      MaxConcurrentDrainConsumers = 1,
    }, workChannel: workChannel);

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    await fx.Worker.StartAsync(cts.Token);

    // The first pass is waiting. Either it armed its idle wait on the injected clock, or a wait on the machine's
    // clock elapsed and the loop woke and looked at the channel without the test touching the clock. A pass that
    // wakes always reads the channel; it no longer always asks for a new wait (#2613), so the read is what counts.
    var firstArm = clock.Armed(pollInterval, 1);
    await Task.WhenAny(firstArm, workChannel.ReadAttempts(1)).WaitAsync(cancellationToken);
    await Assert.That(firstArm.IsCompleted).IsTrue()
      .Because("the idle poll must wait on the worker's injected clock; a wait on the machine's clock lets the loop poll again by itself");
    await Assert.That(workChannel.ReadAttemptCount).IsEqualTo(0)
      .Because("nothing but the injected clock may end the idle wait");

    clock.Advance(pollInterval - TimeSpan.FromTicks(1));
    await Assert.That(clock.FiredCount(pollInterval)).IsEqualTo(0)
      .Because("the idle wait lasts the whole poll interval on the injected clock");

    clock.Advance(TimeSpan.FromTicks(1));
    await workChannel.ReadAttempts(1).WaitAsync(cancellationToken);
    await clock.Armed(pollInterval, 2).WaitAsync(cancellationToken);

    await Assert.That(clock.FiredCount(pollInterval)).IsEqualTo(1)
      .Because("advancing the injected clock by the poll interval ends exactly one idle wait");
    await Assert.That(fx.Worker.ConsecutiveEmptyPolls).IsEqualTo(1)
      .Because("one elapsed interval is one empty poll, and the next one waits on the injected clock again");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  // ============================================================
  // Blocking startup rewind scan
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task BlockingRewindScan_RereadsOnTheInjectedClock_AndReportsTheWaitItMeasuredAsync(CancellationToken cancellationToken) {
    // #2214: the Blocking scan reads the whole cursor table once, and the read-model barrier then re-reads only the
    // scan-time cursors' streams, by key, once per polling interval on the worker's clock until they clear.
    var pollInterval = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var stream = Guid.CreateVersion7();
    var coordinator = new ClockCoordinator();
    coordinator.RewindResults.Enqueue([
      new RewindCursorInfo(stream, PERSPECTIVE, null, Guid.CreateVersion7())
    ]);
    var logs = new CapturingLoggerProvider();
    var fx = _build(clock, new PerspectiveWorkerOptions {
      PollingIntervalMilliseconds = (int)pollInterval.TotalMilliseconds,
      MaxConcurrentDrainConsumers = 1,
    }, coordinator: coordinator, rewindOptions: new PerspectiveRewindOptions { StartupRewindMode = RewindStartupMode.Blocking },
      loggerProvider: logs);

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    await fx.Worker.StartAsync(cts.Token);

    // The barrier's wait is armed before the consumer loops start, so it is the first wait of this interval. Either it
    // armed on the injected clock, or a wait on the machine's clock elapsed and the re-read ran without the test.
    var firstArm = clock.Armed(pollInterval, 1);
    await Task.WhenAny(firstArm, coordinator.CursorRereads(1)).WaitAsync(cancellationToken);
    await Assert.That(firstArm.IsCompleted).IsTrue()
      .Because("the barrier's re-read must wait on the worker's injected clock");
    await Assert.That(coordinator.CursorRereadCount).IsEqualTo(0)
      .Because("nothing but the injected clock may end the re-read wait");
    await Assert.That(fx.Worker.StartupScanComplete.IsCompleted).IsFalse()
      .Because("the scan-time cursor has not been found cleared yet");

    clock.Advance(pollInterval);
    await fx.Worker.StartupScanComplete.WaitAsync(cancellationToken);

    await Assert.That(coordinator.CursorRereadCount).IsEqualTo(1)
      .Because("one elapsed interval is one keyed re-read, which found the scan-time cursor cleared");
    await Assert.That(coordinator.RewindQueryCount).IsEqualTo(1)
      .Because("the whole cursor table is read once, at the scan, never by the wait");
    var completed = logs.Entries.Single(e => e.EventId == 55);
    await Assert.That(completed.State["DurationMs"]).IsEqualTo((long)pollInterval.TotalMilliseconds)
      .Because("the scan reports the time it waited as the injected clock measured it");
    await Assert.That(completed.State["ClearedCount"]).IsEqualTo(1)
      .Because("the completion line says how many scan-time cursors cleared");

    await cts.CancelAsync();
    await fx.Worker.StopAsync(CancellationToken.None);
  }

  // ============================================================
  // Lock keepalive
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task LockKeepalive_WaitsOnTheInjectedClock_RenewsOnlyWhenTheIntervalElapsesAsync(CancellationToken cancellationToken) {
    var keepAlive = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var locker = new CountingLocker();
    var fx = _build(clock, streamLocker: locker,
      streamLockOptions: new PerspectiveStreamLockOptions { KeepAliveInterval = keepAlive });

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var keepalive = fx.Worker.StartLockKeepaliveAsync(Guid.CreateVersion7(), PERSPECTIVE, cts.Token);

    var firstArm = clock.Armed(keepAlive, 1);
    await Task.WhenAny(firstArm, locker.Renewals(1)).WaitAsync(cancellationToken);
    await Assert.That(firstArm.IsCompleted).IsTrue()
      .Because("the keepalive must wait on the worker's injected clock");
    await Assert.That(locker.RenewCount).IsEqualTo(0)
      .Because("nothing but the injected clock may end the keepalive wait");

    clock.Advance(keepAlive);
    await locker.Renewals(1).WaitAsync(cancellationToken);
    await clock.Armed(keepAlive, 2).WaitAsync(cancellationToken);

    await Assert.That(locker.RenewCount).IsEqualTo(1)
      .Because("one elapsed interval is one renewal, and the next one waits on the injected clock again");

    await cts.CancelAsync();
    await keepalive.WaitAsync(cancellationToken);
  }

  /// <summary>
  /// #3445: a renewal that ends canceled while the rewind goes on is tried again at the next interval. It ended the
  /// keepalive before, and the lock lapsed under the rewind it protects.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task LockKeepalive_ARenewalCanceledWithoutAStop_RenewsAgainAtTheNextIntervalAsync(CancellationToken cancellationToken) {
    var keepAlive = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var locker = new CountingLocker { CancelNextRenewal = true };
    var fx = _build(clock, streamLocker: locker,
      streamLockOptions: new PerspectiveStreamLockOptions { KeepAliveInterval = keepAlive });

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var keepalive = fx.Worker.StartLockKeepaliveAsync(Guid.CreateVersion7(), PERSPECTIVE, cts.Token);
    await clock.Armed(keepAlive, 1).WaitAsync(cancellationToken);
    clock.Advance(keepAlive);
    await Task.WhenAny(keepalive, clock.Armed(keepAlive, 2)).WaitAsync(cancellationToken);
    await Assert.That(keepalive.IsCompleted).IsFalse().Because("the rewind has not ended, so its lock is still needed");
    clock.Advance(keepAlive);
    await locker.Renewals(2).WaitAsync(cancellationToken);

    await cts.CancelAsync();
    await keepalive.WaitAsync(cancellationToken);
  }

  // ============================================================
  // Affinity gate ages
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task AffinityGateSweep_AgesGatesOnTheInjectedClockAsync(CancellationToken cancellationToken) {
    var window = TimeSpan.FromMinutes(1);
    var clock = new ArmingClock();
    var fx = _build(clock, affinityOptions: new PerspectiveStreamAffinityOptions {
      IdleEvictionWindow = window,
      SweepInterval = window,
    });
    var idle = Guid.CreateVersion7();
    var active = Guid.CreateVersion7();

    await fx.Worker.WithStreamAffinityGateAsync(idle, PERSPECTIVE, static _ => Task.CompletedTask, cancellationToken);
    await fx.Worker.WithStreamAffinityGateAsync(active, PERSPECTIVE, static _ => Task.CompletedTask, cancellationToken);
    await Assert.That(fx.Worker.HasStreamAffinityGate(idle, PERSPECTIVE)).IsTrue()
      .Because("no time has passed on the injected clock, so nothing is idle yet");

    clock.Advance(window);
    await fx.Worker.WithStreamAffinityGateAsync(active, PERSPECTIVE, static _ => Task.CompletedTask, cancellationToken);

    await Assert.That(fx.Worker.HasStreamAffinityGate(idle, PERSPECTIVE)).IsFalse()
      .Because("a gate untouched for the whole idle window on the injected clock is swept by the next release");
    await Assert.That(fx.Worker.HasStreamAffinityGate(active, PERSPECTIVE)).IsTrue()
      .Because("the gate just released was touched at the injected clock's current time, so it is not idle");
  }

  // ============================================================
  // Completion timestamps
  // ============================================================

  [Test]
  [Timeout(30000)]
  public async Task CompletionBookkeeping_StampsSentAndStaleChecksWithTheInjectedClockAsync(CancellationToken cancellationToken) {
    var clock = new ArmingClock();
    clock.Advance(TimeSpan.FromDays(3));
    var strategy = new RecordingCompletionStrategy();
    var fx = _build(clock, completionStrategy: strategy);
    await strategy.ReportCompletionAsync(new PerspectiveCursorCompletion {
      StreamId = Guid.CreateVersion7(),
      PerspectiveName = PERSPECTIVE,
      LastEventId = Guid.CreateVersion7(),
      Status = PerspectiveProcessingStatus.Completed,
      EventsProcessed = 1,
    }, fx.Coordinator, cancellationToken);

    await fx.Worker.ProcessChannelBatchAsync([], cancellationToken);

    await Assert.That(strategy.SentAt).IsEquivalentTo([clock.GetUtcNow()])
      .Because("a completion handed to the channel is stamped sent at the worker's injected time");
    await Assert.That(strategy.StaleCheckedAt).IsEquivalentTo([clock.GetUtcNow()])
      .Because("sent completions are aged against the same injected clock that stamped them");
  }

  // ============================================================
  // Fixture contract
  // ============================================================

  // A test waits for a wait to be armed and then advances the clock past it. That is only sound if the clock reports a
  // wait as armed once an advance would end it; reported any earlier, the test's advance can land between the report
  // and the registration and be lost, and the worker then waits for a time that never comes (#2020). Each test below
  // advances the clock from inside the report itself, the earliest a test could, so the losing order is the one taken.

  [Test]
  public async Task ArmingClock_ReportsATimerCreatedWithADueTimeOnlyOnceAnAdvanceFiresItAsync() {
    var due = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var fired = 0;
    clock.WhenArmed = armed => clock.Advance(armed);

    await using var timer = clock.CreateTimer(_ => Interlocked.Increment(ref fired), null, due, Timeout.InfiniteTimeSpan);

    await Assert.That(Volatile.Read(ref fired)).IsEqualTo(1)
      .Because("an advance made the moment the clock reports the timer armed must fire it, so the report follows the registration");
    await Assert.That(clock.FiredCount(due)).IsEqualTo(1)
      .Because("the clock counts the wait that the advance ended");
  }

  [Test]
  public async Task ArmingClock_ReportsATimerMovedToADueTimeOnlyOnceAnAdvanceFiresItAsync() {
    var due = TimeSpan.FromMilliseconds(150);
    var clock = new ArmingClock();
    var fired = 0;
    await using var timer = clock.CreateTimer(_ => Interlocked.Increment(ref fired), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    clock.WhenArmed = armed => clock.Advance(armed);

    timer.Change(due, Timeout.InfiniteTimeSpan);

    await Assert.That(Volatile.Read(ref fired)).IsEqualTo(1)
      .Because("an advance made the moment the clock reports the moved timer armed must fire it, so the report follows the change");
    await Assert.That(clock.FiredCount(due)).IsEqualTo(1)
      .Because("the clock counts the wait that the advance ended");
  }

  // ============================================================
  // Fixture
  // ============================================================

  private sealed record Fixture(PerspectiveWorker Worker, ClockCoordinator Coordinator);

  private static Fixture _build(
      TimeProvider clock,
      PerspectiveWorkerOptions? options = null,
      ClockCoordinator? coordinator = null,
      PerspectiveRewindOptions? rewindOptions = null,
      ILoggerProvider? loggerProvider = null,
      IPerspectiveChannelWriter? workChannel = null,
      IPerspectiveStreamLocker? streamLocker = null,
      PerspectiveStreamLockOptions? streamLockOptions = null,
      PerspectiveStreamAffinityOptions? affinityOptions = null,
      IPerspectiveCompletionStrategy? completionStrategy = null,
      IPerspectiveDrainChannel? drainChannel = null,
      IWorkNotificationListener? notificationListener = null) {
    var workerOptions = options ?? new PerspectiveWorkerOptions {
      PollingIntervalMilliseconds = 1_000_000,
      MaxConcurrentDrainConsumers = 1,
    };
    var workCoordinator = coordinator ?? new ClockCoordinator();
    var instanceProvider = new InstanceProvider();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IWorkCoordinator>(workCoordinator);
    services.AddSingleton<IPerspectiveRunnerRegistry>(new EmptyRegistry());
    services.AddSingleton<IServiceInstanceProvider>(instanceProvider);
    services.AddLogging(logging => {
      if (loggerProvider is not null) {
        logging.AddProvider(loggerProvider);
      }
    });
    var sp = services.BuildServiceProvider();

    var worker = new PerspectiveWorker(
      instanceProvider: instanceProvider,
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      options: Options.Create(workerOptions),
      tracingOptions: new StaticOptionsMonitor<TracingOptions>(new TracingOptions()),
      completionStrategy: completionStrategy ?? new BatchedCompletionStrategy(),
      eventTypeProvider: sp.GetRequiredService<IEventTypeProvider>(),
      syncSignaler: new LocalSyncSignaler(NullLogger<LocalSyncSignaler>.Instance),
      syncEventTracker: new SyncEventTracker(),
      logger: NullLogger<PerspectiveWorker>.Instance,
      snapshotStore: NullPerspectiveSnapshotStore.Instance,
      streamLocker: streamLocker ?? NullPerspectiveStreamLocker.Instance,
      streamLockOptions: Options.Create(streamLockOptions ?? new PerspectiveStreamLockOptions()),
      streamAffinityOptions: Options.Create(affinityOptions ?? new PerspectiveStreamAffinityOptions()),
      processedEventCacheObserver: NullProcessedEventCacheObserver.Instance,
      workChannelWriter: new WorkChannelWriter(),
      rewindOptions: Options.Create(rewindOptions ?? new PerspectiveRewindOptions()),
      perspectiveChannelWriter: workChannel ?? new PerspectiveChannelWriter(),
      perspectiveCompletionChannel: new CapturingPerspectiveCompletionChannel(),
      failureChannel: new CapturingFailureChannel(),
      leaseRenewalChannel: new CapturingLeaseRenewalChannel(),
      perspectiveDrainChannel: drainChannel ?? new PerspectiveDrainChannel(),
      leaseHandleOptions: Options.Create(new LeaseHandleOptions()),
      leaseRenewalOptions: Options.Create(new LeaseRenewalWorkerOptions()),
      deadLetterStore: NullDeadLetterStore.Instance,
      generationProvider: new DefaultGenerationProvider(),
      perspectiveNotificationListener: notificationListener ?? new NoOpWorkNotificationListener(),
      governor: PerspectiveWorker.CreateDefaultGovernor(workerOptions),
      timeProvider: clock);
    return new Fixture(worker, workCoordinator);
  }

  // ============================================================
  // Test doubles
  // ============================================================

  /// <summary>
  /// A fake clock that reports every wait armed on it, by due time, and counts the ones that elapsed. A wait the
  /// worker takes on any other clock never shows up here. A wait is reported only once the fake clock holds its timer,
  /// so an advance made the moment the report lands always ends it.
  /// </summary>
  private sealed class ArmingClock : FakeTimeProvider {
    private readonly Lock _lock = new();
    private readonly List<TimeSpan> _armed = [];
    private readonly Dictionary<TimeSpan, int> _fired = [];
    private readonly List<(TimeSpan Due, int Count, TaskCompletionSource Signal)> _waiters = [];

    /// <summary>Completes once <paramref name="count"/> waits of <paramref name="due"/> have been armed.</summary>
    public Task Armed(TimeSpan due, int count) {
      lock (_lock) {
        if (_armed.Count(d => d == due) >= count) {
          return Task.CompletedTask;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add((due, count, signal));
        return signal.Task;
      }
    }

    /// <summary>
    /// Runs on the arming thread each time a wait is reported armed, after the report. A fixture-contract test uses it to
    /// advance the clock at the earliest moment a test waiting on <see cref="Armed"/> could.
    /// </summary>
    public Action<TimeSpan>? WhenArmed { get; set; }

    /// <summary>How many waits of <paramref name="due"/> have elapsed.</summary>
    public int FiredCount(TimeSpan due) {
      lock (_lock) {
        return _fired.GetValueOrDefault(due);
      }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var due = new DueBox<TimeSpan>(dueTime);
      var inner = base.CreateTimer(s => {
        _onFired(due.Value);
        callback(s);
      }, state, dueTime, period);
      // Reported only now that the fake clock holds the timer: a test that advances the moment it hears of the wait
      // must find the timer there to fire, or its advance is lost and the wait never ends (#2020).
      if (dueTime != Timeout.InfiniteTimeSpan) {
        _onArmed(dueTime);
      }
      return new ArmingTimer(inner, due, this);
    }

    private void _onArmed(TimeSpan dueTime) {
      lock (_lock) {
        _armed.Add(dueTime);
        var count = _armed.Count(d => d == dueTime);
        foreach (var waiter in _waiters.Where(w => w.Due == dueTime && count >= w.Count).ToList()) {
          _waiters.Remove(waiter);
          waiter.Signal.TrySetResult();
        }
      }
      WhenArmed?.Invoke(dueTime);
    }

    private void _onFired(TimeSpan dueTime) {
      lock (_lock) {
        _fired[dueTime] = _fired.GetValueOrDefault(dueTime) + 1;
      }
    }

    private sealed class ArmingTimer(ITimer inner, DueBox<TimeSpan> due, ArmingClock clock) : ITimer {
      public bool Change(TimeSpan dueTime, TimeSpan period) {
        due.Value = dueTime;
        var changed = inner.Change(dueTime, period);
        // After the change, for the same reason as at creation: the wait is reported once an advance would end it.
        if (changed && dueTime != Timeout.InfiniteTimeSpan) {
          clock._onArmed(dueTime);
        }
        return changed;
      }

      public void Dispose() => inner.Dispose();
      public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
  }

  private sealed class DueBox<T>(T value) {
    public T Value { get; set; } = value;
  }

  /// <summary>A perspective work channel that counts how often the consumer loop looks for work on it.</summary>
  private sealed class CountingPerspectiveChannel : IPerspectiveChannelWriter {
    private readonly Channel<PerspectiveWork> _channel = Channel.CreateUnbounded<PerspectiveWork>();
    private readonly CountingReader _reader;

    public CountingPerspectiveChannel() => _reader = new CountingReader(_channel.Reader);

    public ChannelReader<PerspectiveWork> Reader => _reader;
    public int ReadAttemptCount => _reader.Reads.Count;
    public Task ReadAttempts(int count) => _reader.Reads.Reached(count);
    public ValueTask WriteAsync(PerspectiveWork work, CancellationToken ct = default) => _channel.Writer.WriteAsync(work, ct);
    public bool TryWrite(PerspectiveWork work) => _channel.Writer.TryWrite(work);
    public void Complete() => _channel.Writer.TryComplete();

    private sealed class CountingReader(ChannelReader<PerspectiveWork> inner) : ChannelReader<PerspectiveWork> {
      public Counter Reads { get; } = new();
      public override bool TryRead(out PerspectiveWork item) {
        Reads.Increment();
        return inner.TryRead(out item!);
      }
      public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
        inner.WaitToReadAsync(cancellationToken);
    }
  }

  /// <summary>A count that tests can wait on reaching a value.</summary>
  private sealed class Counter {
    private readonly Lock _lock = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
    private int _count;

    public int Count {
      get {
        lock (_lock) {
          return _count;
        }
      }
    }

    public void Increment() {
      lock (_lock) {
        _count++;
        foreach (var waiter in _waiters.Where(w => _count >= w.Count).ToList()) {
          _waiters.Remove(waiter);
          waiter.Signal.TrySetResult();
        }
      }
    }

    public Task Reached(int count) {
      lock (_lock) {
        if (_count >= count) {
          return Task.CompletedTask;
        }
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add((count, signal));
        return signal.Task;
      }
    }
  }

  private sealed class CountingLocker : IPerspectiveStreamLocker {
    private readonly Counter _renewals = new();
    public int RenewCount => _renewals.Count;
    public bool CancelNextRenewal { get; set; }
    public Task Renewals(int count) => _renewals.Reached(count);

    public Task<bool> TryAcquireLockAsync(Guid streamId, string perspectiveName, Guid instanceId, string reason, CancellationToken ct = default) =>
      Task.FromResult(true);

    public Task RenewLockAsync(Guid streamId, string perspectiveName, Guid instanceId, CancellationToken ct = default) {
      _renewals.Increment();
      if (CancelNextRenewal) {
        CancelNextRenewal = false;
        return Task.FromException(new OperationCanceledException("the command timed out"));
      }
      return Task.CompletedTask;
    }

    public Task ReleaseLockAsync(Guid streamId, string perspectiveName, Guid instanceId, CancellationToken ct = default) => Task.CompletedTask;
  }

  /// <summary>Records the time the worker passes every time it stamps or ages its completions.</summary>
  private sealed class RecordingCompletionStrategy : IPerspectiveCompletionStrategy {
    private readonly BatchedCompletionStrategy _inner = new();
    public List<DateTimeOffset> SentAt { get; } = [];
    public List<DateTimeOffset> StaleCheckedAt { get; } = [];

    public Task ReportCompletionAsync(PerspectiveCursorCompletion completion, IWorkCoordinator coordinator, CancellationToken cancellationToken) =>
      _inner.ReportCompletionAsync(completion, coordinator, cancellationToken);
    public Task ReportFailureAsync(PerspectiveCursorFailure failure, IWorkCoordinator coordinator, CancellationToken cancellationToken) =>
      _inner.ReportFailureAsync(failure, coordinator, cancellationToken);
    public TrackedCompletion<PerspectiveCursorCompletion>[] GetPendingCompletions() => _inner.GetPendingCompletions();
    public TrackedCompletion<PerspectiveCursorFailure>[] GetPendingFailures() => _inner.GetPendingFailures();

    public void MarkAsSent(
        TrackedCompletion<PerspectiveCursorCompletion>[] completions,
        TrackedCompletion<PerspectiveCursorFailure>[] failures,
        DateTimeOffset sentAt) {
      SentAt.Add(sentAt);
      _inner.MarkAsSent(completions, failures, sentAt);
    }

    public void MarkAsAcknowledged(int completionCount, int failureCount) => _inner.MarkAsAcknowledged(completionCount, failureCount);
    public void ClearAcknowledged() => _inner.ClearAcknowledged();

    public void ResetStale(DateTimeOffset now) {
      StaleCheckedAt.Add(now);
      _inner.ResetStale(now);
    }
  }

  private sealed record LogEntry(int EventId, IReadOnlyDictionary<string, object?> State);

  private sealed class CapturingLoggerProvider : ILoggerProvider {
    private readonly Lock _lock = new();
    private readonly List<LogEntry> _entries = [];

    public IReadOnlyList<LogEntry> Entries {
      get {
        lock (_lock) {
          return [.. _entries];
        }
      }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
    public void Dispose() { /* nothing to release */ }

    private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        var values = state is IReadOnlyList<KeyValuePair<string, object?>> pairs
          ? pairs.ToDictionary(p => p.Key, p => p.Value)
          : [];
        lock (provider._lock) {
          provider._entries.Add(new LogEntry(eventId.Id, values));
        }
      }
    }
  }

  private sealed class InstanceProvider : IServiceInstanceProvider {
    public Guid InstanceId { get; } = Guid.CreateVersion7();
    public string ServiceName => "clock-test-svc";
    public string HostName => "clock-test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  private sealed class EmptyRegistry : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() => [];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
  }

  /// <summary>The coordinator surface the worker reaches at startup and per batch, with a scripted rewind scan.</summary>
  private sealed class ClockCoordinator : IWorkCoordinator {
    private readonly Counter _rewindQueries = new();
    public Queue<IReadOnlyList<RewindCursorInfo>> RewindResults { get; } = new();
    public int RewindQueryCount => _rewindQueries.Count;

    public Task<IReadOnlyList<RewindCursorInfo>> GetCursorsRequiringRewindAsync(CancellationToken cancellationToken = default) {
      IReadOnlyList<RewindCursorInfo> result;
      lock (RewindResults) {
        result = RewindResults.Count > 0 ? RewindResults.Dequeue() : [];
      }
      _rewindQueries.Increment();
      return Task.FromResult(result);
    }

    // The keyed re-read the Blocking barrier makes; answers with no cursors, so every scan-time cursor reads as cleared.
    private readonly Counter _cursorRereads = new();
    public int CursorRereadCount => _cursorRereads.Count;
    public Task CursorRereads(int count) => _cursorRereads.Reached(count);

    public Task<List<PerspectiveCursorInfo>> GetPerspectiveCursorsBatchAsync(Guid[] streamIds, CancellationToken cancellationToken = default) {
      _cursorRereads.Increment();
      return Task.FromResult(new List<PerspectiveCursorInfo>());
    }

    public Task<WorkBatch> ClaimWorkAsync(ClaimWorkRequest request, CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkBatch { OutboxWork = [], InboxWork = [], PerspectiveWork = [] });
    public Task StoreInboxMessagesAsync(InboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task StoreOutboxMessagesAsync(OutboxMessage[] messages, int partitionCount, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveCompletionAsync(PerspectiveCursorCompletion completion, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ReportPerspectiveFailureAsync(PerspectiveCursorFailure failure, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task DeregisterInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<PerspectiveCursorInfo?> GetPerspectiveCursorAsync(Guid streamId, string perspectiveName, CancellationToken cancellationToken = default) =>
      Task.FromResult<PerspectiveCursorInfo?>(null);
    public Task<List<StreamEventData>> GetStreamEventsAsync(Guid instanceId, Guid[] streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<StreamEventData>());
    public Task<WorkCoordinatorStatistics> GatherStatisticsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(new WorkCoordinatorStatistics());
    public Task RecordLifecycleCompletionAsync(Guid eventId, CancellationToken cancellationToken = default) => Task.CompletedTask;
  }
}
