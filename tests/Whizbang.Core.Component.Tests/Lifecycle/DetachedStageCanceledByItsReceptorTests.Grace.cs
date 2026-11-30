// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2683 on the detached helpers that start a stage outside any worker's own dispatch: the perspective, transport and
/// Service Bus fallbacks, the destruction stages and tag handling. Each one's stage is given the grace period when the
/// host stops, then canceled and logged, and is waited for by the worker or the host that recorded it.
/// </summary>
public partial class DetachedStageCanceledByItsReceptorTests {
  /// <summary>A tag handler that runs until its token is canceled, signaling the token it was handed.</summary>
  private sealed class GraceTagProcessor : IMessageTagProcessor {
    public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask ProcessTagsAsync(object message, Type messageType, LifecycleStage stage, IScopeContext? scope = null,
        CancellationToken ct = default) {
      Started.TrySetResult(ct);
      return new(Task.Delay(Timeout.InfiniteTimeSpan, ct));
    }
  }

  private static ServiceProvider _graceProvider(DetachedStageGraceEnvironment environment, Action<IServiceCollection> configure) {
    var services = new ServiceCollection();
    environment.AddTo(services);
    configure(services);
    return services.BuildServiceProvider();
  }

  [Test]
  [Timeout(30000)]
  public async Task PerspectiveWorker_AStaticDetachedStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PostLifecycleDetached);
    await using var provider = _graceProvider(environment, s => s.AddScoped<IReceptorInvoker>(_ => probe));
    var messageId = MessageId.New();

    var stage = PerspectiveWorker.FireDetachedStageStaticAsync(provider.GetRequiredService<IServiceScopeFactory>(),
      _eventEnvelope(messageId), LifecycleStage.PostLifecycleDetached, _context(LifecycleStage.PostLifecycleDetached));
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await stage.WaitAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped(nameof(LifecycleStage.PostLifecycleDetached), messageId.Value)).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task TransportConsumer_AStaticDetachedStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PostAllPerspectivesDetached);
    await using var provider = _graceProvider(environment, s => s.AddScoped<IReceptorInvoker>(_ => probe));
    var messageId = MessageId.New();
    var work = _inboxWork(messageId);
    var started = new ConcurrentQueue<Task>();

    await TransportConsumerWorker.InvokePostLifecycleForEventAsync(work, work.Envelope, new CancelingAtStageInvoker(LifecycleStage.ImmediateDetached),
      _context(LifecycleStage.PostInboxInline), provider, CancellationToken.None, started.Enqueue);
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await Task.WhenAll(started).WaitAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped(nameof(LifecycleStage.PostAllPerspectivesDetached), messageId.Value)).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task ServiceBusConsumer_AStaticDetachedStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PostLifecycleDetached);
    await using var provider = _graceProvider(environment, s => s.AddScoped<IReceptorInvoker>(_ => probe));
    var messageId = MessageId.New();
    var work = _inboxWork(messageId);
    var started = new ConcurrentQueue<Task>();

    await ServiceBusConsumerWorker.InvokePostLifecycleForEventAsync(work, work.Envelope, new CancelingAtStageInvoker(LifecycleStage.ImmediateDetached),
      _context(LifecycleStage.PostInboxInline), provider, started.Enqueue, CancellationToken.None);
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await Task.WhenAll(started).WaitAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped(nameof(LifecycleStage.PostLifecycleDetached), messageId.Value)).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task DestructionStage_ADetachedStageInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PreDestructionDetached);
    await using var provider = _graceProvider(environment, s => s.AddScoped<IReceptorInvoker>(_ => probe));
    var messageId = MessageId.New();

    await DestructionStageReceptors.FirePreAsync(provider, [_eventEnvelope(messageId)], CancellationToken.None);
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await provider.GetRequiredService<DetachedLifecycleWork>().DrainAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped(nameof(LifecycleStage.PreDestructionDetached), messageId.Value)).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task TagHandling_ATagHandlerInFlightAtStop_RunsOutTheGraceThenIsLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var tags = new GraceTagProcessor();
    await using var provider = _graceProvider(environment, s => s.AddSingleton<IMessageTagProcessor>(tags));
    await using var scope = provider.CreateAsyncScope();
    var invoker = new ReceptorInvoker(NullReceptorRegistry.Instance, scope.ServiceProvider);
    using var stageToken = new CancellationTokenSource();

    await invoker.InvokeAsync(_eventEnvelope(MessageId.New()), LifecycleStage.PostLifecycleInline, _context(LifecycleStage.PostLifecycleInline), stageToken.Token);
    // The stage that started the handler is over, and its token with it: the handler goes on
    await stageToken.CancelAsync();
    await environment.StopAndRunOutTheGraceAsync(await tags.Started.Task.WaitAsync(cancellationToken));
    await provider.GetRequiredService<DetachedLifecycleWork>().DrainAsync(cancellationToken);

    await Assert.That(_loggedCanceled(environment.Logs, LogLevel.Information, nameof(LifecycleStage.PostLifecycleInline), nameof(CanceledEvent))).IsTrue();
  }
}
