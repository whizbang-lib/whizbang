// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Component.Tests;

/// <summary>
/// A service's erasure cascade, as its storage driver's would run it, recorded rather than run: a durable cursor (the
/// service's own database, which outlives the service's instances) and every erasure cascaded, each with a signal.
/// </summary>
internal sealed class ServiceErasures : ISubjectErasureLedger, ISubjectErasureCascade, ISubjectErasureRows, ISubjectStreamLocator {
  private readonly Lock _gate = new();
  private readonly List<(long Sequence, TaskCompletionSource<SubjectErasure> Signal)> _waiters = [];

  internal long Cursor { get; private set; }

  internal List<SubjectErasure> Cascaded { get; } = [];

  /// <summary>Registers this as the service's ledger and cascade, as a storage driver's registration does.</summary>
  internal void Register(IServiceCollection services) {
    services.AddSingleton<ISubjectErasureLedger>(this);
    services.AddSingleton<ISubjectErasureCascade>(this);
    services.AddSingleton<ISubjectErasureRows>(this);
    services.AddSingleton<ISubjectStreamLocator>(this);
  }

  /// <summary>Completes when the erasure with <paramref name="sequence"/> has been cascaded.</summary>
  internal Task<SubjectErasure> CascadedAsync(long sequence) {
    lock (_gate) {
      if (Cascaded.FirstOrDefault(e => e.Sequence == sequence) is { } done) {
        return Task.FromResult(done);
      }
      var signal = new TaskCompletionSource<SubjectErasure>(TaskCreationOptions.RunContinuationsAsynchronously);
      _waiters.Add((sequence, signal));
      return signal.Task;
    }
  }

  public ValueTask<long> GetCursorAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Cursor);

  public ValueTask<ISubjectErasureClaim?> TryClaimAsync(CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<ISubjectErasureClaim?>(new Claim(this));

  public ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(SubjectErasureOutcome.None);

  public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException();

  public ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid>? subjects,
      CancellationToken cancellationToken = default) => throw new NotSupportedException();

  public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) =>
    throw new NotSupportedException();

  public ValueTask<int> ClearIndexHashesAsync(string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> rows,
      CancellationToken cancellationToken = default) => throw new NotSupportedException();

  public ValueTask<int> RedactRowsAsync(string table, IReadOnlyCollection<Guid> rows, IReadOnlyList<ProtectedMemberRedaction> redactions,
      CancellationToken cancellationToken = default) => throw new NotSupportedException();

  public ValueTask<int> RedactSnapshotsAsync(string perspectiveName, IReadOnlyCollection<Guid> streams,
      IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) => throw new NotSupportedException();

  private void _complete(SubjectErasure erasure) {
    lock (_gate) {
      Cursor = erasure.Sequence;
      Cascaded.Add(erasure);
      foreach (var (_, signal) in _waiters.Where(w => w.Sequence == erasure.Sequence)) {
        signal.TrySetResult(erasure);
      }
    }
  }

  private sealed class Claim(ServiceErasures erasures) : ISubjectErasureClaim {
    public long Cursor => erasures.Cursor;

    public ValueTask CompleteAsync(SubjectErasure erasure, SubjectErasureOutcome outcome, CancellationToken cancellationToken = default) {
      erasures._complete(erasure);
      return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
