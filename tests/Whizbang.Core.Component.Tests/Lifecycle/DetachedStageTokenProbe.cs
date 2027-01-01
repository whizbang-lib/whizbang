// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Hosting;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2661: a receptor invoker that holds one detached stage until the test releases it, then records the cancellation
/// token the stage was handed. Holding the stage lets a test end the dispatch that started it first, so what the stage
/// sees is what a stage that starts after its dispatch returned sees. Every other stage completes at once.
/// </summary>
internal sealed class DetachedStageTokenProbe(LifecycleStage held, bool throwWhenCanceled = false) : IReceptorInvoker {
  /// <summary>Completes when the held stage has started.</summary>
  public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completed by the test to let the held stage go on.</summary>
  public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes with the token the held stage was handed, once it was released.</summary>
  public TaskCompletionSource<CancellationToken> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>A probe whose held stage runs as soon as it starts.</summary>
  public static DetachedStageTokenProbe Released(LifecycleStage held, bool throwWhenCanceled = false) {
    var probe = new DetachedStageTokenProbe(held, throwWhenCanceled);
    probe.Release.SetResult();
    return probe;
  }

  public async ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
      CancellationToken cancellationToken = default) {
    if (stage != held) {
      return;
    }
    Started.TrySetResult();
    await Release.Task.ConfigureAwait(false);
    Finished.TrySetResult(cancellationToken);
    if (throwWhenCanceled) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }
}

/// <summary>A host whose stopping token the test controls.</summary>
internal sealed class StoppingHostLifetime(CancellationToken stopping) : IHostApplicationLifetime {
  public CancellationToken ApplicationStarted => CancellationToken.None;
  public CancellationToken ApplicationStopping => stopping;
  public CancellationToken ApplicationStopped => CancellationToken.None;
  public void StopApplication() { }
}
