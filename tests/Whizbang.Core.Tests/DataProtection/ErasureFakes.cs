// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;
using Whizbang.Core.Signals;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>A stream locator that answers from a fixed map of subject to streams, and records each question.</summary>
internal sealed class FakeStreamLocator(Dictionary<Guid, Guid[]> streamsBySubject) : ISubjectStreamLocator {
  public List<IReadOnlyCollection<Guid>> Asked { get; } = [];

  public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) {
    Asked.Add(subjects);
    return ValueTask.FromResult<IReadOnlyList<Guid>>(
      [.. subjects.SelectMany(s => streamsBySubject.GetValueOrDefault(s) ?? []).Distinct().Order()]);
  }
}

/// <summary>
/// A service ledger in memory: one cursor, a claim another instance can be made to hold, and the tombstones written.
/// </summary>
internal sealed class FakeErasureLedger : ISubjectErasureLedger {
  public long Cursor { get; set; }
  public bool HeldElsewhere { get; set; }
  public List<(SubjectErasure Erasure, SubjectErasureOutcome Outcome)> Tombstones { get; } = [];
  public int ClaimsReleased { get; private set; }

  public ValueTask<long> GetCursorAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Cursor);

  public ValueTask<ISubjectErasureClaim?> TryClaimAsync(CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<ISubjectErasureClaim?>(HeldElsewhere ? null : new Claim(this));

  private sealed class Claim(FakeErasureLedger ledger) : ISubjectErasureClaim {
    public long Cursor { get; } = ledger.Cursor;

    public ValueTask CompleteAsync(SubjectErasure erasure, SubjectErasureOutcome outcome, CancellationToken cancellationToken = default) {
      ledger.Tombstones.Add((erasure, outcome));
      ledger.Cursor = erasure.Sequence;
      return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() {
      ledger.ClaimsReleased++;
      return ValueTask.CompletedTask;
    }
  }
}

/// <summary>A cascade that records each erasure it is given, and fails when told to.</summary>
internal sealed class FakeErasureCascade : ISubjectErasureCascade {
  public List<SubjectErasure> Cascaded { get; } = [];
  public Exception? Failure { get; set; }

  /// <summary>Called as each cascade starts: what the instance's cache holds then.</summary>
  public Action<SubjectErasure>? OnCascade { get; set; }

  public ValueTask<SubjectErasureOutcome> CascadeAsync(SubjectErasure erasure, CancellationToken cancellationToken = default) {
    OnCascade?.Invoke(erasure);
    if (Failure is { } failure) {
      return ValueTask.FromException<SubjectErasureOutcome>(failure);
    }
    Cascaded.Add(erasure);
    return ValueTask.FromResult(new SubjectErasureOutcome(erasure.Removed.Count, 0, 0, 0, 0, 0));
  }
}

/// <summary>A signal bus that records what is published and keeps the subscribed handler of each signal type.</summary>
internal sealed class RecordingSignalBus(bool configured = true) : ISignalBus {
  public List<object> Published { get; } = [];
  public Func<SubjectErasedSignal, ValueTask>? ErasedHandler { get; private set; }
  public int Unsubscribed { get; private set; }

  public bool IsConfigured => configured;

  public ValueTask PublishAsync<TSignal>(TSignal signal, SignalTarget target = default, CancellationToken cancellationToken = default)
      where TSignal : ISignal {
    Published.Add(signal);
    return ValueTask.CompletedTask;
  }

  public ISignalSubscription Subscribe<TSignal>(Func<TSignal, ValueTask> handler) where TSignal : ISignal {
    ErasedHandler = (Func<SubjectErasedSignal, ValueTask>)(object)handler;
    return new Subscription(this);
  }

  private sealed class Subscription(RecordingSignalBus bus) : ISignalSubscription {
    public void Dispose() => bus.Unsubscribed++;
  }
}
