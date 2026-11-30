// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Lifecycle;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #2661 on the perspectives path: PostAllPerspectivesDetached is started by the batch that applied the event, and runs
/// on past that batch. A batch whose token is canceled after the stage started no longer ends the stage.
/// </summary>
public partial class PerspectiveWorkerDrainModeLifecycleTests {
  [Test]
  [Timeout(30000)]
  public async Task FirePostLifecycle_ABatchTokenCanceledAfterTheDetachedStageStarted_LeavesTheStageRunningAsync(CancellationToken cancellationToken) {
    Guid streamId = TrackedGuid.New();
    var (raw, typed, ids) = _alphaEvents(streamId, 1);
    var probe = new DetachedStageTokenProbe(LifecycleStage.PostAllPerspectivesDetached);
    var (worker, _, _, _, _, lc, _) = _createWorkerWithLifecycle(_twoAlphaPerspectives(), raw, typed, [streamId]);
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddScoped<IReceptorInvoker>(_ => probe);
    await using var provider = services.BuildServiceProvider();
    lc.BeginTracking(LifecycleTrackingPath.Perspective, ids[0], typed[0], LifecycleStage.PrePerspectiveDetached, MessageSource.Local, streamId);
    lc.ExpectPerspectiveCompletions(ids[0], [FIRST_PERSPECTIVE]);
    lc.SignalPerspectiveComplete(ids[0], FIRST_PERSPECTIVE);
    var batch = new ConcurrentDictionary<Guid, (MessageEnvelope<IEvent> Envelope, Guid StreamId)> { [ids[0]] = (typed[0], streamId) };
    using var batchToken = new CancellationTokenSource();

    await worker.FirePostLifecycleDetachedAsync(batch, lc, probe, [], provider, batchToken.Token);
    await probe.Started.Task.WaitAsync(cancellationToken);
    await batchToken.CancelAsync();
    probe.Release.SetResult();
    var handed = await probe.Finished.Task.WaitAsync(cancellationToken);

    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("the batch is over by the time the detached stage goes on; its token is not the stage's");
  }
}
