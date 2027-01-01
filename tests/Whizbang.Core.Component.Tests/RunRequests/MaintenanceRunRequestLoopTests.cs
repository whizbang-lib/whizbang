// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: the running maintenance worker's loop takes a run request on a request tick. A requested tick wakes the wait
/// without restarting the interval, the signal bus's doorbell wakes it too, and a request tick that fails is logged and
/// the loop goes on. These start a real worker, so they are component tests; the cycle's request handling itself is
/// unit-tested in <c>MaintenanceRunRequestTests</c>.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#running-maintenance-now</docs>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.RunRequests.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/MaintenanceWorker.cs</code-under-test>
[Category("Workers")]
[NotInParallel("WhizbangBackgroundServiceTests")]
public sealed class MaintenanceRunRequestLoopTests {
  private static readonly Guid _request = Guid.Parse("03000000-0000-0000-0000-000000000001");
  private static readonly Guid _other = Guid.Parse("03000000-0000-0000-0000-000000000002");

  private static void _steps(IServiceCollection services) {
    services.AddMaintenanceStep<AlphaStep>();
    services.AddMaintenanceStep<BetaStep>();
  }

  [Test]
  [Timeout(60_000)]
  public async Task ARequestedTick_WakesTheWait_AndTheIntervalsTickStillComesOnTimeAsync(CancellationToken cancellationToken) {
    var interval = new TaskCompletionSource();
    var reachedWait = new TaskCompletionSource();
    var secondWait = new TaskCompletionSource();
    var delays = 0;
    await using var host = new RunRequestHost(_steps);
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        delays++;
        if (delays == 1) {
          reachedWait.TrySetResult();
          return interval.Task.WaitAsync(ct);
        }
        secondWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    var requestTick = new TaskCompletionSource();
    worker.RequestTickCompleted += () => requestTick.TrySetResult();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    // The first tick runs at start; the request is recorded once the loop waits on the interval.
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.SubmitAsync(RunRequestHost.Maintenance(_request, AlphaStep.NAME) with { SkipIdleGate = true });

    worker.RequestImmediateTick();
    await requestTick.Task.WaitAsync(cancellationToken);

    await Assert.That(host.Store.Row(_request).Status).IsEqualTo(RunRequestStatus.Done)
      .Because("the request ran on the request tick, without waiting for the interval");
    await Assert.That(delays).IsEqualTo(1).Because("the request tick did not restart the interval's wait");
    interval.SetResult();
    await secondWait.Task.WaitAsync(cancellationToken);
    await Assert.That(delays).IsEqualTo(2).Because("the interval's tick still came, and the loop waited again after it");
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(60_000)]
  public async Task TheRunRequestDoorbell_OnTheSignalBus_WakesTheWorkerAsync(CancellationToken cancellationToken) {
    var bus = new SignalBus([], []);
    var reachedWait = new TaskCompletionSource();
    await using var host = new RunRequestHost(s => {
      _steps(s);
      s.AddSingleton<ISignalBus>(bus);
    });
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        reachedWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    var requestTick = new TaskCompletionSource();
    worker.RequestTickCompleted += () => requestTick.TrySetResult();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.Store.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.CHECKPOINT) with { RequestId = _request },
      RunRequestHost.Start, CancellationToken.None);

    await ((ISignalSink)bus).ReceiveAsync(new RunRequestSubmittedSignal(), CancellationToken.None);
    await requestTick.Task.WaitAsync(cancellationToken);

    await Assert.That(host.Store.Row(_request).Status).IsNotEqualTo(RunRequestStatus.Pending)
      .Because("the doorbell woke the worker, which claimed the request on its request tick");
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }

  [Test]
  [Timeout(60_000)]
  public async Task ARequestTickThatFails_IsLogged_AndTheLoopGoesOnAsync(CancellationToken cancellationToken) {
    var reachedWait = new TaskCompletionSource();
    await using var host = new RunRequestHost(s => s.AddScoped<IWorkCoordinator>(_ => throw new InvalidOperationException("no coordinator")));
    var worker = new MaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(),
      Microsoft.Extensions.Options.Options.Create(new MaintenanceWorkerOptions { IntervalMinutes = 10, FirstPassJitter = 0 }),
      host.WorkerLogger) {
      DelayAsync = (_, ct) => {
        reachedWait.TrySetResult();
        return new TaskCompletionSource().Task.WaitAsync(ct);
      },
    };
    using var ticked = new SemaphoreSlim(0);
    worker.RequestTickCompleted += () => ticked.Release();
    using var stop = new CancellationTokenSource();
    await worker.StartAsync(stop.Token);
    await reachedWait.Task.WaitAsync(cancellationToken);
    await host.Store.SubmitAsync(RunRequestHost.Maintenance(_request) with { SkipIdleGate = true }, RunRequestHost.Start, CancellationToken.None);
    await host.Store.SubmitAsync(RunRequestHost.Maintenance(_other) with { WaitsForIdleGate = true }, RunRequestHost.Start, CancellationToken.None);

    worker.RequestImmediateTick();
    await ticked.WaitAsync(cancellationToken);
    worker.RequestImmediateTick();
    await ticked.WaitAsync(cancellationToken);

    await Assert.That(host.WorkerLogger.Saw("A run-request tick failed")).IsTrue()
      .Because("the waiting request's pass could not be built; the tick fails, is logged, and the loop takes the next one");
    var failed = host.Store.Row(_request);
    await Assert.That(failed.Status).IsEqualTo(RunRequestStatus.Failed)
      .Because("a request whose pass cannot start fails as a whole instead of being reclaimed forever");
    await Assert.That(failed.Results.Single().Name).IsEqualTo(RunRequestKinds.MAINTENANCE);
    await stop.CancelAsync();
    await worker.StopAsync(CancellationToken.None);
  }
}
