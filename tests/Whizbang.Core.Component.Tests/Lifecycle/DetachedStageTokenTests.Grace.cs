// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2683 on the inbox dispatch and outbox drain workers: a detached stage they start is given the grace period when the
/// host stops, and is canceled and logged only once it runs out. Each worker's own stop waits for its stages.
/// </summary>
public partial class DetachedStageTokenTests {
  private static ServiceProvider _graceProvider(DetachedStageGraceEnvironment environment, IReceptorInvoker invoker) {
    var services = new ServiceCollection();
    environment.AddTo(services);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration: new ConfigurationBuilder().Build()));
    services.AddScoped(_ => invoker);
    services.AddScoped<IMessageContextAccessor, MessageContextAccessor>();
    return services.BuildServiceProvider();
  }

  [Test]
  [Timeout(30000)]
  public async Task Inbox_ADetachedStageInFlightAtStop_RunsOutTheGraceThenIsCanceledAndLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PostInboxDetached);
    await using var provider = _graceProvider(environment, probe);
    var worker = _inboxWorker(provider, new StageRegistryQuery(LifecycleStage.PostInboxDetached), new RecordingFailureChannel(),
      provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Workers.InboxDispatchWorker>>());
    var work = _inboxWork();

    await worker.InvokeInboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostInboxDetached, LifecycleStage.PostInboxInline, "PostInbox", CancellationToken.None);
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped("PostInboxDetached", work.MessageId)).IsTrue();
  }

  [Test]
  [Timeout(30000)]
  public async Task OutboxDrain_ADetachedStageInFlightAtStop_RunsOutTheGraceThenIsCanceledAndLoggedAsync(CancellationToken cancellationToken) {
    var environment = new DetachedStageGraceEnvironment();
    var probe = new GraceProbe(LifecycleStage.PostOutboxDetached);
    await using var provider = _graceProvider(environment, probe);
    var worker = _outboxDrainWorker(provider, new RecordingFailureChannel(),
      provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.Workers.OutboxDrainWorker>>());
    var work = _outboxWork();

    await worker.InvokeOutboxLifecycleStageAsync(work, work.Envelope, probe,
      LifecycleStage.PostOutboxDetached, LifecycleStage.PostOutboxInline, "PostOutbox", CancellationToken.None);
    await environment.StopAndRunOutTheGraceAsync(await probe.Started.Task.WaitAsync(cancellationToken));
    await worker.DetachedWork.DrainAsync(cancellationToken);

    await Assert.That(environment.LoggedStopped("PostOutboxDetached", work.MessageId)).IsTrue();
  }
}
