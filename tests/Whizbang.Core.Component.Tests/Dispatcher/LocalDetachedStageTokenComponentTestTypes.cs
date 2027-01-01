// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Whizbang.Core.Messaging;

// Types for LocalDetachedStageTokenComponentTests (#2661): a command with a business receptor and a receptor at
// PostLifecycleDetached that holds until the test releases it, then records whether its token was canceled. The source
// generator discovers both, so the test runs the real generated dispatcher and receptor registry.

namespace Whizbang.Core.Component.Tests.DetachedTokens;

/// <summary>Per message id: when the held stage started, its release, and whether its token was canceled.</summary>
public static class LocalDetachedTokenProbe {
  private static readonly ConcurrentDictionary<Guid, Entry> _entries = new();

  public sealed class Entry {
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> FinishedCanceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  public static Entry For(Guid id) => _entries.GetOrAdd(id, static _ => new Entry());

  public static async ValueTask HoldAsync(Guid id, CancellationToken cancellationToken) {
    var entry = For(id);
    entry.Started.TrySetResult();
    await entry.Release.Task.ConfigureAwait(false);
    entry.FinishedCanceled.TrySetResult(cancellationToken.IsCancellationRequested);
  }
}

public record DtCommand(Guid Id) : ICommand;

public sealed class DtCommandReceptor : IReceptor<DtCommand> {
  public ValueTask HandleAsync(DtCommand message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

[FireAt(LifecycleStage.PostLifecycleDetached)]
[ReceptorIdempotent]
public sealed class DtCommandDetachedReceptor : IReceptor<DtCommand> {
  public ValueTask HandleAsync(DtCommand message, CancellationToken cancellationToken = default) =>
    LocalDetachedTokenProbe.HoldAsync(message.Id, cancellationToken);
}
