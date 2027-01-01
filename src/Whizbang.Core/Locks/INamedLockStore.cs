// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Locks;

/// <summary>
/// The named-lock engine's storage (#1390): one engine for every kind, on the lock tables migration 871 created and 882
/// completed. All time is the store's own clock (the database's <c>now()</c>), never a process clock. The Postgres
/// drivers register <c>PgNamedLockStore</c>; <see cref="InMemoryNamedLockStore"/> implements the same contract for tests
/// and single-process hosts, and <c>LockStoreContractTests</c> holds both to it.
/// </summary>
/// <docs>fundamentals/locks/named-locks</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public interface INamedLockStore {
  /// <summary>
  /// Acquires every key of <paramref name="acquire"/> or none: re-entry by operation (the same holding, its lease
  /// extended), FIFO (a key anyone waits on is not granted to a newcomer), takeover of void holdings, the run-time order
  /// rule and the upgrade refusal.
  /// </summary>
  /// <param name="acquire">The call.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The result.</returns>
  Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken);

  /// <summary>Releases the holdings <paramref name="tokens"/> names (a stale token is skipped) and hands their keys off.</summary>
  /// <param name="tokens">The holdings.</param>
  /// <param name="reason">Why (stored in the history).</param>
  /// <param name="actor">Who.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken);

  /// <summary>Releases an operation's holdings, of one lock or of all; not held releases nothing.</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="lockName">The lock, or null for all of them.</param>
  /// <param name="reason">Why.</param>
  /// <param name="actor">Who.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was released.</returns>
  Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken);

  /// <summary>Renews the live holdings among <paramref name="tokens"/>; a lapsed or void one is not renewed.</summary>
  /// <param name="tokens">The holdings.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each renewed holding's new lease end, by token.</returns>
  Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken);

  /// <summary>Renews every live holding of an operation (a saga's, on watchdog progress).</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many were renewed.</returns>
  Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken);

  /// <summary>Whether <paramref name="token"/> is a current, valid holding (application fencing).</summary>
  /// <param name="token">The holding.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it holds.</returns>
  Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken);

  /// <summary>Queues a local waiter, granting it at once when the key fits, and breaks a deadlock through it.</summary>
  /// <param name="wait">The wait.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waiter, and what a deadlock check found.</returns>
  Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken);

  /// <summary>
  /// Whether <see cref="ParkAsync"/> can park an inbox command: only a store that keeps the inbox can move its row onto a
  /// waiter and return it on grant. Without it, a Wait command waits in its receptor instead.
  /// </summary>
  bool CanPark { get; }

  /// <summary>
  /// Parks a claimed inbox command as a waiter (D10): its inbox row moves onto the waiter, and on grant the command's
  /// operation holds the key and the row returns to the inbox.
  /// </summary>
  /// <param name="messageId">The inbox message.</param>
  /// <param name="wait">The wait (its message id is the command's).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waiter (null when the row is gone), and what a deadlock check found.</returns>
  Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken);

  /// <summary>A local waiter's poll; a granted waiter picks its holding up and the waiter row goes.</summary>
  /// <param name="requestSeq">The waiter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Its state.</returns>
  Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken);

  /// <summary>A local waiter gives up; a hand-off it never picked up is released.</summary>
  /// <param name="requestSeq">The waiter.</param>
  /// <param name="reason">Why (timeout or canceled).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it was still waiting.</returns>
  Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken);

  /// <summary>Cancels an operation's pending waits; a parked command among them is dropped.</summary>
  /// <param name="operationId">The operation.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waits canceled.</returns>
  Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken);

  /// <summary>
  /// One reaper sweep, each part bounded by <paramref name="batch"/>: expired and void holdings (renewing those live work
  /// still carries, D3), hand-offs never picked up within <paramref name="pickup"/>, and waits past their deadline.
  /// </summary>
  /// <param name="batch">The most rows each part handles.</param>
  /// <param name="pickup">A hand-off's pickup window.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What it reaped.</returns>
  Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken);

  /// <summary>The periodic deadlock scan: finds and breaks up to <paramref name="limit"/> cycles.</summary>
  /// <param name="limit">The most cycles one scan breaks.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The deadlocks broken.</returns>
  Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken);

  /// <summary>The holdings <paramref name="filter"/> matches, by token.</summary>
  /// <param name="filter">The filter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The holdings.</returns>
  Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken);

  /// <summary>The waiters <paramref name="filter"/> matches, in request order.</summary>
  /// <param name="filter">The filter.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The waiters.</returns>
  Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken);

  /// <summary>Deletes history older than <paramref name="historyRetention"/> and idle key rows; tokens never repeat.</summary>
  /// <param name="historyRetention">How long history is kept.</param>
  /// <param name="batch">The most rows of each kind one call deletes.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>How many rows were deleted.</returns>
  Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken);

  /// <summary>
  /// Compares the store's timeline with <paramref name="epoch"/>: on a change, advances the token sequence by
  /// <paramref name="tokenGap"/> and marks holdings granted within <paramref name="suspectWindow"/> as failover suspects.
  /// </summary>
  /// <param name="epoch">The timeline the database reports now.</param>
  /// <param name="suspectWindow">How far back a grant is suspect.</param>
  /// <param name="tokenGap">How far the token sequence jumps.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether it failed over, and the suspects.</returns>
  Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken);

  /// <summary>The definitions whose stored keys hold another kind or permit count (the startup report, D13).</summary>
  /// <param name="definitions">The definitions.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The drift, by lock.</returns>
  Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken);
}

/// <summary>The database's current timeline, as the failover check compares it (11.2); a driver registers one.</summary>
/// <docs>operations/locks/lock-operations#failover</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockStoreEpochSource {
  /// <summary>The timeline the database reports now.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>An opaque text that changes when the database fails over.</returns>
  Task<string> CurrentEpochAsync(CancellationToken cancellationToken);
}
