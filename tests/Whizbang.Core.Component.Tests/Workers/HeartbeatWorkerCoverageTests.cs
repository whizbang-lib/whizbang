// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// Round-23 coverage: <see cref="HeartbeatWorker"/> lines the existing HeartbeatWorker*Tests.cs
/// files do not reach — the schema-gate cancellation return, the OperationCanceledException
/// loop-break distinct from a real shutdown, the generic-exception log-and-continue arm, and the
/// main loop actually iterating a second time after a tick.
/// </summary>
public class HeartbeatWorkerCoverageTests {
  private sealed class InstanceProvider(string serviceName) : IServiceInstanceProvider {
    public Guid InstanceId { get; } = TrackedGuid.New().Value;
    public string ServiceName => serviceName;
    public string HostName => "test-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId
    };
  }

  /// <summary>Counts calls; can throw a chosen exception shape on the first N calls and succeed
  /// afterward, so a test can prove the loop survives a failure and keeps ticking.</summary>
  private sealed class ThrowingCoordinator : NoOpWorkCoordinator, IWorkCoordinator {
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public int ThrowOnCallsUpTo { get; init; }
    public Exception? ThrowWith { get; init; }

    /// <summary>Called before each throw: lets a test stop the host during the beat.</summary>
    public Action? BeforeThrowing { get; init; }
    public TaskCompletionSource<int> FirstAcceptedCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<int> SecondAcceptedCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
      var n = Interlocked.Increment(ref _calls);
      if (ThrowWith is not null && n <= ThrowOnCallsUpTo) {
        BeforeThrowing?.Invoke();
        throw ThrowWith;
      }
      if (n == 1) { FirstAcceptedCall.TrySetResult(n); } else if (n == 2) { SecondAcceptedCall.TrySetResult(n); }
      return Task.FromResult(true);
    }
  }

  /// <summary>Stops the host from inside a beat and still accepts it, without observing the token.</summary>
  private sealed class StopsTheHostDuringTheBeatCoordinator(CancellationTokenSource hostStop) : NoOpWorkCoordinator, IWorkCoordinator {
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);

    public Task<bool> RecordHeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken = default) {
      Interlocked.Increment(ref _calls);
      hostStop.Cancel();
      return Task.FromResult(true);
    }
  }

  private static HeartbeatWorker _buildWorker(
      IWorkCoordinator coordinator, HeartbeatWorkerOptions options,
      Whizbang.Testing.Lifecycle.RecordingInstanceExit? instanceExit = null) {
    var services = new ServiceCollection();
    services.AddSingleton(coordinator);
    var sp = services.BuildServiceProvider();
    return new HeartbeatWorker(
      scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
      instanceProvider: new InstanceProvider("origin-svc"),
      options: Options.Create(options),
      logger: NullLogger<HeartbeatWorker>.Instance,
      lifecycleState: HeartbeatTestDependencies.LifecycleState,
      libraryVersion: HeartbeatTestDependencies.Version,
      applicationVersion: HeartbeatTestDependencies.ApplicationVersion,
      pinnedPool: NoOpPinnedConnectionPool.Instance,
      aliveLockSource: NullInstanceAliveLockSource.Instance,
      signalBus: NullSignalBus.Instance,
        schemaReady: Whizbang.Core.Workers.SchemaReadyGate.AlreadyReady(), instanceExit: instanceExit ?? new Whizbang.Testing.Lifecycle.RecordingInstanceExit());
  }

  // Target: the beat loop's own stop check (`while (!stoppingToken.IsCancellationRequested)` in
  // _beatUntilStoppedOrEvictedAsync), taken with the token already canceled. The loop is normally left through the
  // cancellation the next wait throws, so without this test whether that outcome is taken depends on timing. Here the
  // host stops inside a beat the registry still accepts without observing the token, so no wait and no beat throws, and
  // the stop check is what ends the loop, by construction.
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_HostStopsDuringAnAcceptedBeat_LoopExitsOnItsStopCheckWithoutRequestingExitAsync(
      CancellationToken testToken) {
    using var hostStop = new CancellationTokenSource();
    var coordinator = new StopsTheHostDuringTheBeatCoordinator(hostStop);
    var exit = new Whizbang.Testing.Lifecycle.RecordingInstanceExit();
    var worker = _buildWorker(coordinator, new HeartbeatWorkerOptions { IntervalSeconds = 1 }, exit);

    await worker.StartAsync(hostStop.Token);
    await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(20), testToken);

    await Assert.That(coordinator.Calls).IsEqualTo(1)
      .Because("the worker ran one beat, and the stop it saw afterwards ended the loop before a second");
    await Assert.That(worker.LastAcceptedAt.HasValue).IsTrue()
      .Because("the beat returned normally and was recorded as accepted, so no cancellation was thrown out of it");
    await Assert.That(worker.ExecuteTask.Status).IsEqualTo(TaskStatus.RanToCompletion);
    await Assert.That(exit.GetRequests()).IsEmpty()
      .Because("a host stop is not an eviction: only a refused beat asks the instance to exit");
  }

  // Target: src/Whizbang.Core/Workers/HeartbeatWorker.cs:79: `return;` in the
  // the OperationCanceledException handler around _schemaReadyGate.WaitForReadyAsync. Without
  // this, a pod stopped while still waiting for the schema would fault its BackgroundService
  // instead of exiting quietly, turning a routine fast restart into a logged crash.
  // Target: line 87 — the break in the the OperationCanceledException handler around
  // `_heartbeatOnceAsync` inside the main loop. A beat the worker's stop canceled must end the loop immediately rather
  // than being retried. One that ends canceled with no stop is a failed beat, retried like any other (#3445,
  // HeartbeatWorkerStartupBeatTests).
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_TheStopCancelsATick_BreaksTheLoopWithoutRetryingAsync(
      CancellationToken testToken) {
    using var hostStop = CancellationTokenSource.CreateLinkedTokenSource(testToken);
    var coordinator = new ThrowingCoordinator {
      BeforeThrowing = hostStop.Cancel,
      ThrowOnCallsUpTo = int.MaxValue,
      ThrowWith = new OperationCanceledException("simulated tick-level cancellation"),
    };
    var worker = _buildWorker(coordinator, new HeartbeatWorkerOptions { IntervalSeconds = 1 });

    await worker.StartAsync(hostStop.Token);
    var executeTask = worker.ExecuteTask;
    await executeTask!.WaitAsync(TimeSpan.FromSeconds(20), testToken)
      .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    await worker.StopAsync(CancellationToken.None);

    await Assert.That(executeTask.IsCompleted).IsTrue();
    await Assert.That(executeTask.IsFaulted).IsFalse();
    await Assert.That(coordinator.Calls).IsEqualTo(1)
      .Because("a stop that cancels the tick must end the loop on the spot: looping again would only retry a call "
             + "that is canceled again");
  }

  // Target: lines 88, 91, 92 (the generic-Exception arm logging and continuing) and line 111
  // (the loop's closing brace — reached only when a tick completes and the loop goes around
  // again). A single failed tick must be non-fatal: peers correctly flag a stale instance from a
  // missed heartbeat, but the worker itself must keep trying on every subsequent cadence.
  [Test]
  [Timeout(30000)]
  public async Task ExecuteAsync_FirstTickThrowsGenericException_LogsAndKeepsTickingAsync(
      CancellationToken testToken) {
    var coordinator = new ThrowingCoordinator {
      ThrowOnCallsUpTo = 1,
      ThrowWith = new InvalidOperationException("simulated transient heartbeat failure"),
    };
    var worker = _buildWorker(coordinator, new HeartbeatWorkerOptions { IntervalSeconds = 1 });

    using var cts = new CancellationTokenSource();
    await worker.StartAsync(cts.Token);
    try {
      // Waits on the SECOND accepted call actually happening -- proof the loop looped back
      // (line 111) after surviving the first tick's exception (lines 88/91/92), not merely that
      // time passed.
      await coordinator.SecondAcceptedCall.Task.WaitAsync(TimeSpan.FromSeconds(20), testToken);
    } finally {
      await cts.CancelAsync();
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(coordinator.Calls).IsGreaterThanOrEqualTo(2)
      .Because("a single failed tick is non-fatal — the worker must still be ticking afterward, "
             + "or a transient DB hiccup would permanently silence this instance's heartbeat");
  }
}
