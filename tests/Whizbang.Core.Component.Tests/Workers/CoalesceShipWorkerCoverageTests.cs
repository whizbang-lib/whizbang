// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Tags;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Coverage for <see cref="CoalesceShipWorker"/> paths the primary suite
/// (<see cref="CoalesceShipWorkerTests"/>) doesn't reach: the schema-gate wait and the startup
/// recovery step being canceled before the loop ever ticks, the release-backstop's own logging
/// (both on startup recovery and on the per-tick backstop), and a cancellation arriving mid-fold
/// propagating instead of being treated as one group's isolated failure.
/// </summary>
public class CoalesceShipWorkerCoverageTests {
  private static readonly DateTimeOffset _testNow = new(2026, 8, 18, 12, 0, 0, TimeSpan.Zero);

  /// <summary>Records rendered log messages so the branch actually taken can be asserted.</summary>
  private sealed class MessageLogger : ILogger<CoalesceShipWorker> {
    private readonly List<string> _messages = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) {
      lock (_messages) { _messages.Add(formatter(state, exception)); }
    }
    public bool Saw(string fragment) {
      lock (_messages) { return _messages.Any(m => m.Contains(fragment, StringComparison.Ordinal)); }
    }
  }

  /// <summary>A coordinator whose recovery succeeds and whose first tick is canceled mid-call.</summary>
  private sealed class CanceledOnTickCoordinator(Action? onFirstTick = null) : NoOpWorkCoordinator, IWorkCoordinator {
    private int _statsCalls;
    public int StatsCalls => Volatile.Read(ref _statsCalls);
    public TaskCompletionSource SecondTick { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) =>
      Task.FromResult(0);

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) {
      if (Interlocked.Increment(ref _statsCalls) == 1) {
        onFirstTick?.Invoke();
      } else {
        SecondTick.TrySetResult();
      }
      throw new OperationCanceledException("canceled during a tick");
    }
  }

  /// <summary>A coordinator whose <c>ReleaseMaturedCoalesceAsync</c> throws instead of releasing.</summary>
  private sealed class CanceledOnReleaseCoordinator(Action? onRelease = null) : NoOpWorkCoordinator, IWorkCoordinator {
    public int ReleaseCalls { get; private set; }
    public TaskCompletionSource FirstTick { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) {
      FirstTick.TrySetResult();
      return Task.FromResult<IReadOnlyList<CoalesceGroupStats>>([]);
    }

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) {
      ReleaseCalls++;
      onRelease?.Invoke();
      throw new OperationCanceledException("canceled during startup recovery");
    }
  }

  /// <summary>A coordinator whose release always reports rows released — for the LogReleasedMatured branch.</summary>
  private sealed class ReleasingCoordinator(int releasedCount) : NoOpWorkCoordinator, IWorkCoordinator {
    public IReadOnlyList<CoalesceGroupStats> Stats { get; init; } = [];

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(Stats);

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) =>
      Task.FromResult(releasedCount);
  }

  /// <summary>A coordinator whose fetch (the first call inside a fold) always cancels.</summary>
  private sealed class CancelingFoldCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    public List<string> ReleasedGroups { get; } = [];
    public IReadOnlyList<CoalesceGroupStats> Stats { get; init; } = [];

    public Task<IReadOnlyList<CoalesceGroupStats>> GetPendingCoalesceGroupStatsAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult(Stats);

    public Task<IReadOnlyList<OutboxMessage>> FetchPendingCoalesceAsync(string group, int limit, CancellationToken cancellationToken = default) =>
      throw new OperationCanceledException("shutdown mid-fold");

    public Task<int> ReleaseMaturedCoalesceAsync(string group, CancellationToken cancellationToken = default) {
      ReleasedGroups.Add(group);
      return Task.FromResult(0);
    }
  }

  // ── ExecuteAsync lifecycle: both quiet exits must return, never fault ───

  /// <summary>
  /// If this regressed to letting a mid-recovery cancellation escape uncaught (or retry instead
  /// of stopping), a shutdown in progress would either crash-log on every deploy or keep hammering
  /// a coordinator that is already being torn down.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_StartupRecoveryCanceled_ReturnsWithoutFaultingAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    using var cts = new CancellationTokenSource();
    var coordinator = new CanceledOnReleaseCoordinator(cts.Cancel);
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);

    await worker.StartAsync(cts.Token);
    var executeTask = worker.ExecuteTask;
    await executeTask!.WaitAsync(TimeSpan.FromSeconds(5), testToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(executeTask.IsCompleted).IsTrue()
      .Because("a cancellation during startup recovery must let the loop exit promptly rather than hang");
    await Assert.That(executeTask.IsFaulted).IsFalse()
      .Because("a canceled recovery ending ExecuteAsync as a fault would read as a crash on an ordinary shutdown");
    await Assert.That(coordinator.ReleaseCalls).IsEqualTo(1)
      .Because("the cancellation must stop recovery immediately rather than retrying past it");
  }

  /// <summary>
  /// If this regressed to treating a cancellation inside a tick like an ordinary tick failure (log and keep
  /// looping), a shutdown that lands mid-tick would leave the shipper running another tick against a coordinator
  /// that is being torn down. A stop usually lands in the wait between ticks instead, so only this test reaches the
  /// loop's exit on a canceled tick deterministically.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_TickCanceled_ExitsTheLoopWithoutAnotherTickAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    using var cts = new CancellationTokenSource();
    var coordinator = new CanceledOnTickCoordinator(cts.Cancel);
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);

    await worker.StartAsync(cts.Token);
    var executeTask = worker.ExecuteTask;
    await executeTask!.WaitAsync(testToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(executeTask.IsCompletedSuccessfully).IsTrue()
      .Because("a canceled tick must end the loop quietly, never as a fault that reads as a crash on shutdown");
    await Assert.That(coordinator.StatsCalls).IsEqualTo(1)
      .Because("the loop must stop at the canceled tick rather than run another one");
  }

  /// <summary>
  /// #3445: a cancellation that is not the stop's (a command that timed out) costs the recovery or the tick it ended, not
  /// the shipper: coalesced messages would otherwise wait for a restart.
  /// </summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_ACancellationThatIsNotTheStop_CostsTheRecoveryOrTheTick_NotTheLoopAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    var recovery = new CanceledOnReleaseCoordinator();
    var tick = new CanceledOnTickCoordinator();
    using var recovering = _buildWorker(recovery, _oneGroupResolver(time), time);
    using var ticking = _buildWorker(tick, _oneGroupResolver(time), time);

    await recovering.StartAsync(testToken);
    await Task.WhenAny(recovery.FirstTick.Task, recovering.ExecuteTask!);
    await ticking.StartAsync(testToken);
    await FakeClockPump.StepUntilAsync(time, Task.WhenAny(tick.SecondTick.Task, ticking.ExecuteTask!), TimeSpan.FromSeconds(1));
    var ended = recovering.ExecuteTask!.IsCompleted || ticking.ExecuteTask!.IsCompleted;
    await recovering.StopAsync(CancellationToken.None);
    await ticking.StopAsync(CancellationToken.None);

    await Assert.That(ended).IsFalse();
    await Assert.That(recovery.FirstTick.Task.IsCompleted).IsTrue();
    await Assert.That(tick.SecondTick.Task.IsCompleted).IsTrue();
  }

  /// <summary>The run permit's own stop still ends the loop, although the host's stopping token is not canceled (#2045).</summary>
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_AStoppedRunPermit_EndsTheLoopAsync(CancellationToken testToken) {
    var time = new FakeTimeProvider(_testNow);
    var permit = new Whizbang.Core.RunControl.WhizbangRunPermit();
    await permit.ChangeAsync(Whizbang.Core.RunControl.RunState.Stopped, testToken);
    using var worker = _buildWorker(new NoOpWorkCoordinator(), _oneGroupResolver(time), time, permit: permit);

    await worker.StartAsync(testToken);
    await worker.ExecuteTask!.WaitAsync(testToken);

    await Assert.That(worker.ExecuteTask.IsCompletedSuccessfully).IsTrue();
  }

  // ── Release-backstop logging: both call sites ───────────────────────────

  /// <summary>
  /// If this regressed to staying silent on a non-zero release, an operator would have no
  /// visibility into rows quietly degrading to individual shipping on every restart.
  /// </summary>
  [Test]
  public async Task RunStartupRecoveryAsync_ReleasedRows_LogsHowManyAndForWhichGroupAsync() {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new ReleasingCoordinator(releasedCount: 4);
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time, logger: logger);

    await worker.RunStartupRecoveryAsync(CancellationToken.None);

    await Assert.That(logger.Saw("Released 4")).IsTrue()
      .Because("a silent release would leave an operator with no evidence that backlog just "
             + "degraded to individual shipping on this restart");
    await Assert.That(logger.Saw("record-digest")).IsTrue()
      .Because("the log line must name WHICH group degraded, not just that something did");
  }

  /// <summary>
  /// The per-tick backstop is the LAST exit for rows a fold could not claim. If this regressed
  /// to staying silent, an operator would have no signal that rows are steadily degrading to
  /// individual shipping tick after tick.
  /// </summary>
  [Test]
  public async Task RunOnceAsync_ReleaseBackstopReleasesRows_LogsHowManyAndForWhichGroupAsync() {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new ReleasingCoordinator(releasedCount: 2) {
      // PendingCount 0 keeps the fold pass a no-op (binding lookup short-circuits on
      // `PendingCount <= 0`) so only the backstop pass below is under test.
      Stats = [_stats("record-digest", count: 0, oldestAge: 500, newestAge: 500)],
    };
    var logger = new MessageLogger();
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time, logger: logger);

    await worker.RunOnceAsync(CancellationToken.None);

    await Assert.That(logger.Saw("Released 2")).IsTrue()
      .Because("the per-tick release backstop is the last exit for rows a fold could not claim — "
             + "silence here removes the only signal that rows are degrading to individual shipping");
  }

  // ── Cancellation mid-fold must propagate, not isolate-and-continue ─────

  /// <summary>
  /// If this regressed to treating a mid-fold cancellation like an ordinary per-group failure
  /// (log and move on), a shutdown in progress would keep working through the rest of the tick
  /// — including running the release backstop — instead of winding down immediately.
  /// </summary>
  [Test]
  public async Task RunOnceAsync_FoldCanceledMidGroup_PropagatesRatherThanTreatingItAsAGroupFailureAsync() {
    var time = new FakeTimeProvider(_testNow);
    var coordinator = new CancelingFoldCoordinator {
      Stats = [_stats("record-digest", count: 3, oldestAge: 40, newestAge: 20)],
    };
    var worker = _buildWorker(coordinator, _oneGroupResolver(time), time);

    await Assert.ThrowsAsync<OperationCanceledException>(async () => await worker.RunOnceAsync(CancellationToken.None));

    await Assert.That(coordinator.ReleasedGroups).IsEmpty()
      .Because("a cancellation mid-fold must abort the whole tick immediately — unlike an ordinary "
             + "fold failure (isolated per group, release backstop still runs), a shutdown in "
             + "progress must not keep doing more work on its way out");
  }

  // ── helpers ──────────────────────────────────────────────────────────────

  private static CoalesceGroupResolver _oneGroupResolver(FakeTimeProvider time, string group = "record-digest") {
    var tagOptions = new TagOptions();
    tagOptions.Coalesce(group, c => c.SlideSeconds = 15);
    return new CoalesceGroupResolver(tagOptions, time, () => []);
  }

  private static CoalesceGroupStats _stats(string group, long count, int oldestAge, int newestAge) => new() {
    Group = group,
    PendingCount = count,
    OldestCreatedAt = _testNow.AddSeconds(-oldestAge),
    NewestCreatedAt = _testNow.AddSeconds(-newestAge),
  };

  private static CoalesceShipWorker _buildWorker(
      IWorkCoordinator coordinator,
      CoalesceGroupResolver? resolver,
      FakeTimeProvider time,
      ILogger<CoalesceShipWorker>? logger = null,
      Whizbang.Core.RunControl.WhizbangRunPermit? permit = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IWorkCoordinator>(coordinator);
    services.AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer(
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()));
    services.AddSingleton(new WorkCoordinatorOptions());
    var sp = services.BuildServiceProvider();

    return new CoalesceShipWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()),
      logger: logger ?? NullLogger<CoalesceShipWorker>.Instance,
      compositeFactory: new CompositeFactory(),
      coalesceResolver: resolver,
      timeProvider: time,
      runPermit: permit);
  }
}
