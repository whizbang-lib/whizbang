// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Lifecycle;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Shutdown;

/// <summary>
/// #2683: the detached stages lifecycle tracking starts (PostLifecycle and PostAllPerspectives among them, on every path
/// that uses the coordinator) were not waited for when the host stopped, and once #2661 put them on the host's stopping
/// token, the stop cut each one short as it began. A stopping host now waits for them for a grace period
/// (<c>Whizbang:DetachedStages:ShutdownGracePeriod</c>), then cancels what is still running and logs it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lifecycle/LifecycleTrackingState.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/DetachedStageShutdown.cs</code-under-test>
/// <docs>fundamentals/lifecycle/lifecycle-stages#detached-stages-at-host-stop</docs>
[NotInParallel("WhizbangBackgroundServiceTests")]
public class TrackedDetachedStageHostStopTests {
  private sealed record StopEvent(Guid Id) : IEvent;

  private static readonly TimeSpan _grace = TimeSpan.FromSeconds(5);

  private static IHost _host(FakeTimeProvider time, FakeLogCollector logs, Func<IServiceProvider, IReceptorInvoker> invoker,
      TimeSpan? grace = null) {
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    if (grace is { } configured) {
      builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
        ["Whizbang:DetachedStages:ShutdownGracePeriod"] = configured.ToString("c", System.Globalization.CultureInfo.InvariantCulture),
      });
    }
    builder.Services.TryAddWhizbangDefaults();
    builder.Services.AddLogging(b => b.AddProvider(new FakeLoggerProvider(logs)));
    builder.Services.AddSingleton<TimeProvider>(time);
    builder.Services.AddSingleton<ProviderLiveness>();
    builder.Services.AddSingleton<ILifecycleCoordinator>(sp => new LifecycleCoordinator(sp.GetRequiredService<ILogger<LifecycleCoordinator>>()));
    builder.Services.AddScoped(invoker);
    return builder.Build();
  }

  private static MessageEnvelope<StopEvent> _envelope(Guid id) => new() {
    MessageId = MessageId.From(id),
    Payload = new StopEvent(id),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  private static async Task _startPostLifecycleDetachedAsync(IHost host, Guid eventId) {
    var coordinator = host.Services.GetRequiredService<ILifecycleCoordinator>();
    await using var scope = host.Services.CreateAsyncScope();
    var tracking = coordinator.BeginTracking(LifecycleTrackingPath.LocalDispatch, eventId, _envelope(eventId),
      LifecycleStage.PostLifecycleDetached, MessageSource.Local);
    await tracking.AdvanceToAsync(LifecycleStage.PostLifecycleDetached, scope.ServiceProvider, CancellationToken.None);
  }

  [Test]
  [Timeout(30000)]
  public async Task AStageInFlightAtStop_ThatEndsInsideTheGrace_IsWaitedForAndFinishesAsync(CancellationToken cancellationToken) {
    var held = new HeldWork();
    using var host = _host(new FakeTimeProvider(), new FakeLogCollector(), sp => new HeldStageInvoker(held, LifecycleStage.PostLifecycleDetached, sp));
    await host.StartAsync(cancellationToken);
    await _startPostLifecycleDetachedAsync(host, TrackedGuid.New());
    await held.Entered.Task.WaitAsync(cancellationToken);

    var waited = await HostShutdown.StopWaitsForAsync(() => host.StopAsync(CancellationToken.None),
      host.Services.GetRequiredService<DetachedLifecycleWork>(), held);

    await Assert.That(waited).IsTrue()
      .Because("the host's stop waits for a detached stage lifecycle tracking started");
    await Assert.That(await held.Finished.Task).IsTrue()
      .Because("the stage finished against a live service provider, inside the grace period");
  }

  [Test]
  [Timeout(30000)]
  public async Task AStageThatOutlastsTheGrace_IsCanceledAndLoggedAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider();
    var logs = new FakeLogCollector();
    var probe = new GraceProbe(LifecycleStage.PostLifecycleDetached);
    using var host = _host(time, logs, _ => probe, _grace);
    await host.StartAsync(cancellationToken);
    Guid eventId = TrackedGuid.New();
    await _startPostLifecycleDetachedAsync(host, eventId);
    var handed = await probe.Started.Task.WaitAsync(cancellationToken);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Services.GetRequiredService<DetachedLifecycleWork>().Waiting += _ => waiting.TrySetResult();

    var stop = Task.Run(() => host.StopAsync(CancellationToken.None), cancellationToken);
    await Task.WhenAny(stop, waiting.Task).WaitAsync(cancellationToken);
    await Assert.That(stop.IsCompleted).IsFalse()
      .Because("the stop waits for the stage for the grace period");
    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("the host's stop starts the grace period; it does not end the stage at once");
    time.Advance(_grace);
    await stop.WaitAsync(cancellationToken);

    await Assert.That(handed.IsCancellationRequested).IsTrue();
    await Assert.That(logs.GetSnapshot().Any(r => r.Level == LogLevel.Information
        && r.Message.Contains(nameof(LifecycleStage.PostLifecycleDetached), StringComparison.Ordinal)
        && r.Message.Contains(eventId.ToString(), StringComparison.Ordinal)
        && r.Message.Contains("host is stopping", StringComparison.Ordinal))).IsTrue()
      .Because("a stage the end of the grace period cut short is logged with its stage and message");
  }

  [Test]
  [Timeout(30000)]
  public async Task NothingInFlight_TheStopReturnsWithoutWaitingOnTheGraceAsync(CancellationToken cancellationToken) {
    var waitingRaised = false;
    using var host = _host(new FakeTimeProvider(), new FakeLogCollector(), _ => DetachedStageTokenProbe.Released(LifecycleStage.PostLifecycleDetached), _grace);
    await host.StartAsync(cancellationToken);
    host.Services.GetRequiredService<DetachedLifecycleWork>().Waiting += _ => waitingRaised = true;

    // The fake clock never moves: a stop that waited on the grace period would never return
    await host.StopAsync(CancellationToken.None).WaitAsync(cancellationToken);

    await Assert.That(waitingRaised).IsFalse();
  }

  [Test]
  [Timeout(30000)]
  public async Task WithNoGraceConfigured_TheDefaultIsTenSecondsAsync(CancellationToken cancellationToken) {
    var time = new FakeTimeProvider();
    var probe = new GraceProbe(LifecycleStage.PostLifecycleDetached);
    using var host = _host(time, new FakeLogCollector(), _ => probe);
    await host.StartAsync(cancellationToken);
    await _startPostLifecycleDetachedAsync(host, TrackedGuid.New());
    var handed = await probe.Started.Task.WaitAsync(cancellationToken);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    host.Services.GetRequiredService<DetachedLifecycleWork>().Waiting += _ => waiting.TrySetResult();

    var stop = Task.Run(() => host.StopAsync(CancellationToken.None), cancellationToken);
    await Task.WhenAny(stop, waiting.Task).WaitAsync(cancellationToken);
    time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("the default grace period is ten seconds");
    time.Advance(TimeSpan.FromTicks(1));
    await stop.WaitAsync(cancellationToken);

    await Assert.That(handed.IsCancellationRequested).IsTrue();
  }
}
