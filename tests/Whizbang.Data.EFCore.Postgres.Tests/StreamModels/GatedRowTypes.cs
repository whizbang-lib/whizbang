// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

// A command whose receptor reads its stream, then waits at a gate the test opens before it returns its event (#2659):
// two handlings can each read the stream at the same version and be released in an order the test decides, which is
// how two concurrent appends at the same observed version are made deterministic.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>Adds a row, after a gate the test opens.</summary>
public sealed record GatedAddRow : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

/// <summary>
/// One gate per row: the first handling of a row signals that it read and waits until the test releases it; every later
/// handling of the row passes straight through.
/// </summary>
public sealed class RowGates {
  private readonly ConcurrentDictionary<string, (TaskCompletionSource Read, TaskCompletionSource Release)> _gates = new();

  /// <summary>Completes once the first handling of <paramref name="row"/> has read its stream.</summary>
  public Task ReadOf(string row) => _gate(row).Read.Task;

  /// <summary>Lets the first handling of <paramref name="row"/> return.</summary>
  public void Release(string row) => _gate(row).Release.TrySetResult();

  internal Task PassAsync(string row) {
    var gate = _gate(row);
    gate.Read.TrySetResult();
    return gate.Release.Task;
  }

  private (TaskCompletionSource Read, TaskCompletionSource Release) _gate(string row) =>
    _gates.GetOrAdd(row, static _ => (
      new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
      new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
}

/// <summary>Reads the list through the stream model, waits at its row's gate, then returns the row's event.</summary>
public sealed class GatedAddRowReceptor(IStreamModel<RowList> lists, RowGates gates) : IReceptor<GatedAddRow, RowAdded> {
  public async ValueTask<RowAdded> HandleAsync(GatedAddRow message, CancellationToken cancellationToken = default) {
    _ = await lists.GetAsync(message.ListId, cancellationToken);
    await gates.PassAsync(message.Row);
    return new RowAdded { ListId = message.ListId, Row = message.Row };
  }
}

/// <summary>Records each run of <see cref="GatedAddRowReceptor"/> and signals each one that ends without an exception.</summary>
public sealed class GatedRunObserver : IReceptorFiringObserver {
  private readonly ConcurrentQueue<Exception?> _runs = new();
  private readonly TaskCompletionSource _succeeded = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>Completes once a run ends without an exception, after everything it returned was stored.</summary>
  public Task Succeeded => _succeeded.Task;

  /// <summary>What each run ended with, in order: null for a run that succeeded.</summary>
  public IReadOnlyList<Exception?> Runs => [.. _runs];

  public ValueTask OnReceptorFiringAsync(string receptorId, LifecycleStage stage, Guid messageId,
      Whizbang.Core.Observability.IMessageEnvelope envelope, CancellationToken cancellationToken) => ValueTask.CompletedTask;

  public ValueTask OnReceptorFiredAsync(string receptorId, LifecycleStage stage, Guid messageId,
      Whizbang.Core.Observability.IMessageEnvelope envelope, TimeSpan duration, Exception? exception, CancellationToken cancellationToken) {
    if (receptorId.Contains(nameof(GatedAddRowReceptor), StringComparison.Ordinal)) {
      _runs.Enqueue(exception);
      if (exception is null) {
        _succeeded.TrySetResult();
      }
    }
    return ValueTask.CompletedTask;
  }
}
