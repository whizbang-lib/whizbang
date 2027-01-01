// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Locks;

namespace Whizbang.Core.Tests.Locks;

/// <summary>A store that passes every call to another, except those a test makes fail.</summary>
internal sealed class FaultingLockStore(INamedLockStore inner) : INamedLockStore {
  public bool FailRenew { get; set; }
  public bool FailReap { get; set; }

  /// <summary>Answers every acquire with a contention that names no blocker, as a store may under a race.</summary>
  public bool ContendWithoutBlockers { get; set; }

  /// <summary>Runs before each enqueue reaches the store: what happens between a refused acquire and its enqueue.</summary>
  public Func<Task>? BeforeEnqueue { get; set; }

  /// <summary>Runs as each acquire is answered: what happens after the engine set its wait's deadline and before it enqueues.</summary>
  public Action? OnAcquire { get; set; }

  /// <summary>The time each enqueue asked the store to wait, in order.</summary>
  public List<TimeSpan> Waits { get; } = [];

  /// <summary>Runs before each pickup reaches the store: what happens between a waiter waking and its poll being answered.</summary>
  public Func<Task>? BeforePickup { get; set; }

  /// <summary>Runs as each renewal reaches the store, before the store answers it.</summary>
  public Action? OnRenew { get; set; }

  /// <summary>The renewals that reached the store.</summary>
  public int Renewals { get; private set; }

  public Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken) {
    OnAcquire?.Invoke();
    return ContendWithoutBlockers
      ? Task.FromResult(new LockAcquireResult(LockAcquireOutcome.Contended, [], [], []))
      : inner.AcquireAsync(acquire, cancellationToken);
  }
  public Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken) =>
    inner.ReleaseTokensAsync(tokens, reason, actor, cancellationToken);
  public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken) =>
    inner.ReleaseOperationAsync(operationId, lockName, reason, actor, cancellationToken);
  public Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken) {
    if (FailRenew) {
      throw new InvalidOperationException("renew failed");
    }
    Renewals++;
    OnRenew?.Invoke();
    return inner.RenewAsync(tokens, cancellationToken);
  }
  public Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken) => inner.RenewOperationAsync(operationId, cancellationToken);
  public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken) => inner.IsHeldAsync(token, cancellationToken);
  public async Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken) {
    Waits.Add(wait.Wait);
    if (BeforeEnqueue is { } before) {
      await before();
    }
    return await inner.EnqueueAsync(wait, cancellationToken);
  }
  public bool CanPark => inner.CanPark;
  public Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken) => inner.ParkAsync(messageId, wait, cancellationToken);
  public async Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken) {
    if (BeforePickup is { } before) {
      await before();
    }
    return await inner.PickupAsync(requestSeq, cancellationToken);
  }
  public Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken) => inner.AbandonWaitAsync(requestSeq, reason, cancellationToken);
  public Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken) => inner.CancelWaitsAsync(operationId, cancellationToken);
  public Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken) =>
    FailReap ? throw new InvalidOperationException("reap failed") : inner.ReapAsync(batch, pickup, cancellationToken);
  public Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken) => inner.FindDeadlocksAsync(limit, cancellationToken);
  public Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken) => inner.HoldingsAsync(filter, cancellationToken);
  public Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken) => inner.WaitersAsync(filter, cancellationToken);
  public Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken) => inner.PurgeAsync(historyRetention, batch, cancellationToken);
  public Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken) =>
    inner.CheckFailoverAsync(epoch, suspectWindow, tokenGap, cancellationToken);
  public Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken) =>
    inner.DefinitionDriftAsync(definitions, cancellationToken);
}
