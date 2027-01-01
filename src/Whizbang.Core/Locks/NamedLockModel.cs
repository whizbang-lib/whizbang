// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Priority;

namespace Whizbang.Core.Locks;

/// <summary>One key a call asks for (#1390).</summary>
/// <param name="Definition">The lock.</param>
/// <param name="ScopeKey">The scope ('' for a global lock, the tenant otherwise).</param>
/// <param name="Key">The key.</param>
/// <param name="Mode">Shared or exclusive; only a read-write lock is ever held shared.</param>
/// <param name="Weight">The permits it takes of a semaphore (D12); 1 for every other kind.</param>
/// <param name="Lease">The lease of the holding it creates.</param>
/// <docs>fundamentals/locks/named-locks#acquire</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockRequest(LockDefinition Definition, string ScopeKey, string Key, LockMode Mode, int Weight, TimeSpan Lease) {
  /// <summary>The mode the holding is stored with: shared only for a read-write lock asked shared.</summary>
  public LockMode EffectiveMode => Definition.Kind == LockKind.ReadWrite ? Mode : LockMode.Exclusive;

  /// <summary>Checks the request is well formed.</summary>
  /// <returns>This request.</returns>
  /// <exception cref="ArgumentException">A blank key, a non-positive lease, or a weight that is not 1 outside a semaphore (or
  /// above the semaphore's permits).</exception>
  public LockRequest Validate() {
    Definition.Validate();
    ArgumentNullException.ThrowIfNull(ScopeKey);
    ArgumentException.ThrowIfNullOrWhiteSpace(Key);
    if (Lease <= TimeSpan.Zero) {
      throw new ArgumentException("A lock request needs a positive lease.", nameof(Lease));
    }
    if (Weight < 1 || Weight > Definition.Permits) {
      throw new ArgumentException(
        "Lock '" + Definition.Name + "' has " + Definition.Permits + " permits; a request may take 1 to " + Definition.Permits + ", not " + Weight + ".",
        nameof(Weight));
    }
    return this;
  }
}

/// <summary>An acquire of one or several keys, all or nothing.</summary>
/// <param name="Requests">The keys.</param>
/// <param name="OperationId">The operation that holds them (a saga's id for a saga); null for a session.</param>
/// <param name="HolderKind">Who holds them.</param>
/// <param name="InstanceId">The acquiring instance (a session holding lives as long as it does).</param>
/// <param name="Priority">The acquiring message's bucket (deadlock victim choice).</param>
/// <param name="MessageId">The acquiring message; its holdings are the ones a failed receptor compensates.</param>
/// <param name="SagaName">The saga, for a saga holding.</param>
/// <param name="SagaId">The saga instance, for a saga holding.</param>
/// <docs>fundamentals/locks/named-locks#acquire</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockAcquireCall(
    IReadOnlyList<LockRequest> Requests, Guid? OperationId, LockHolderKind HolderKind, Guid? InstanceId,
    WorkBucket Priority = WorkBucket.Standard, Guid? MessageId = null, string? SagaName = null, Guid? SagaId = null);

/// <summary>A key held.</summary>
/// <param name="Token">The fencing token.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="Mode">How it is held.</param>
/// <param name="OperationId">The operation; null for a session.</param>
/// <param name="Reentered">Whether the operation already held it (an earlier step's holding, not this call's).</param>
/// <param name="LeaseExpiresAt">When its lease runs out.</param>
/// <docs>fundamentals/locks/named-locks#fencing</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockGrant(
    long Token, string LockName, string ScopeKey, string LockKey, LockMode Mode, Guid? OperationId, bool Reentered,
    DateTimeOffset LeaseExpiresAt);

/// <summary>What stands in a request's way: another holding, or a waiter queued ahead of it.</summary>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="Token">The holding's token, or the waiter's request number.</param>
/// <param name="OperationId">Its operation, when it has one.</param>
/// <param name="Mode">How it holds or waits.</param>
/// <param name="Until">Its lease end, or the waiter's deadline.</param>
/// <param name="Queued">Whether it is a waiter, not a holding.</param>
/// <docs>fundamentals/locks/named-locks#contention</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockBlocker(
    string LockName, string ScopeKey, string LockKey, long Token, Guid? OperationId, LockMode Mode, DateTimeOffset Until, bool Queued);

/// <summary>A holding that ended without its holder releasing it, or was renewed by the work that carries it.</summary>
/// <param name="Token">The holding.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="OperationId">Its operation, when it had one.</param>
/// <param name="HolderKind">Who held it.</param>
/// <param name="Reason">
/// <c>expired</c>, <c>holder_dead</c>, <c>stuck_waiter</c>, <c>deadlock_victim</c>, <c>forced</c> or <c>renewed</c>
/// (passive renewal: it still holds).
/// </param>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockVacancy(
    long Token, string LockName, string ScopeKey, string LockKey, Guid? OperationId, LockHolderKind HolderKind, string Reason) {
  /// <summary>Whether it was renewed by live work instead of vacated.</summary>
  public bool Renewed => Reason == LockReasons.RENEWED;
}

/// <summary>The reasons a holding or a wait ends, as stored in <c>wh_lock_history.reason</c> and carried on events.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public static class LockReasons {
  /// <summary>Released by its ending.</summary>
  public const string RELEASED = "released";

  /// <summary>Released because the receptor that took it failed (acquire, then compensate).</summary>
  public const string COMPENSATED = "compensated";

  /// <summary>Its lease ran out and no live work carried it.</summary>
  public const string EXPIRED = "expired";

  /// <summary>A session holding whose instance was evicted or is gone.</summary>
  public const string HOLDER_DEAD = "holder_dead";

  /// <summary>A hand-off a local waiter never picked up.</summary>
  public const string STUCK_WAITER = "stuck_waiter";

  /// <summary>Released to break a deadlock.</summary>
  public const string DEADLOCK_VICTIM = "deadlock_victim";

  /// <summary>Released by an operator.</summary>
  public const string FORCED = "forced";

  /// <summary>Its lease ran out but live work carries its grant, so it was renewed (D3).</summary>
  public const string RENEWED = "renewed";

  /// <summary>A saga ended (completed, rolled back or abandoned).</summary>
  public const string SAGA_ENDED = "saga_ended";

  /// <summary>A session's holder disposed its handle.</summary>
  public const string SESSION_ENDED = "session_ended";

  /// <summary>A wait ran out of time.</summary>
  public const string TIMEOUT = "timeout";

  /// <summary>A wait was canceled.</summary>
  public const string CANCELED = "canceled";

  /// <summary>The key was held or queued.</summary>
  public const string CONTENDED = "contended";

  /// <summary>A wait was refused to break a deadlock.</summary>
  public const string DEADLOCK = "deadlock";

  /// <summary>A fenced step found its operation no longer holds the key.</summary>
  public const string LOST = "lost";
}

/// <summary>How an acquire ended.</summary>
/// <docs>fundamentals/locks/named-locks#acquire</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public enum LockAcquireOutcome {
  /// <summary>Every key is held.</summary>
  Granted = 0,

  /// <summary>A key is held or queued by someone else; nothing was granted.</summary>
  Contended = 1,

  /// <summary>The operation already holds a lock with a higher Order (9.1); nothing was granted.</summary>
  OrderViolation = 2,

  /// <summary>The operation holds a read-write key shared and asked for it exclusively (D11); nothing was granted.</summary>
  UpgradeRefused = 3,
}

/// <summary>An acquire's result.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Grants">The keys held, when granted.</param>
/// <param name="Blockers">What stood in the way (or the higher-ordered holdings, or the shared holding).</param>
/// <param name="Vacancies">Void holdings taken over on the way (or renewed by live work).</param>
/// <docs>fundamentals/locks/named-locks#acquire</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockAcquireResult(
    LockAcquireOutcome Outcome, IReadOnlyList<LockGrant> Grants, IReadOnlyList<LockBlocker> Blockers, IReadOnlyList<LockVacancy> Vacancies) {
  /// <summary>Whether every key is held.</summary>
  public bool IsGranted => Outcome == LockAcquireOutcome.Granted;
}

/// <summary>A wait for one key.</summary>
/// <param name="Request">The key.</param>
/// <param name="OperationId">The operation (null for a session).</param>
/// <param name="HolderKind">Who will hold it.</param>
/// <param name="InstanceId">The waiting instance.</param>
/// <param name="Priority">The bucket (deadlock victim choice).</param>
/// <param name="MessageId">The message waiting (the parked command, or the acquiring message).</param>
/// <param name="Wait">How long it may wait.</param>
/// <docs>fundamentals/locks/waiting</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockWaitCall(
    LockRequest Request, Guid? OperationId, LockHolderKind HolderKind, Guid? InstanceId, WorkBucket Priority, Guid? MessageId, TimeSpan Wait);

/// <summary>A wait that ended without a grant.</summary>
/// <param name="RequestSeq">The waiter.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="OperationId">The operation.</param>
/// <param name="MessageId">The parked command, for a parked waiter.</param>
/// <param name="MessageType">The parked command's type, for a parked waiter.</param>
/// <param name="Parked">Whether it was a parked command (dropped and refused) rather than a local waiter.</param>
/// <param name="Reason"><c>timeout</c>, <c>canceled</c> or <c>deadlock</c>.</param>
/// <docs>fundamentals/locks/waiting</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockRefusedWait(
    long RequestSeq, string LockName, string ScopeKey, string LockKey, Guid? OperationId, Guid? MessageId, string? MessageType,
    bool Parked, string Reason);

/// <summary>A deadlock found and broken (9.3).</summary>
/// <param name="Cycle">The operations in the cycle, from the one checked round to it.</param>
/// <param name="Victim">The operation chosen: the least urgent, then the youngest.</param>
/// <param name="Released">The victim's holdings released to break the cycle.</param>
/// <param name="RefusedWaits">The victim's waits refused.</param>
/// <docs>fundamentals/locks/waiting#deadlock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockDeadlock(
    IReadOnlyList<Guid> Cycle, Guid Victim, IReadOnlyList<LockVacancy> Released, IReadOnlyList<LockRefusedWait> RefusedWaits);

/// <summary>An enqueue's result.</summary>
/// <param name="RequestSeq">The waiter; null when it was refused as a deadlock victim at once.</param>
/// <param name="GrantedToken">The holding it was handed at once, when the key was free.</param>
/// <param name="Deadlock">A deadlock the enqueue found and broke, when it found one.</param>
/// <docs>fundamentals/locks/waiting</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockEnqueueResult(long? RequestSeq, long? GrantedToken, LockDeadlock? Deadlock);

/// <summary>A local waiter's state.</summary>
/// <docs>fundamentals/locks/waiting#local-waits</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public enum LockPickupState {
  /// <summary>Still waiting.</summary>
  Pending = 0,

  /// <summary>Granted and picked up: the holding is the caller's.</summary>
  Granted = 1,

  /// <summary>Gone: refused (a deadlock victim, a timeout the reaper saw, a cancellation).</summary>
  Gone = 2,
}

/// <summary>A local waiter's poll.</summary>
/// <param name="State">Its state.</param>
/// <param name="Token">The holding, when granted.</param>
/// <param name="LeaseExpiresAt">Its lease end, when granted.</param>
/// <docs>fundamentals/locks/waiting#local-waits</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockPickup(LockPickupState State, long? Token, DateTimeOffset? LeaseExpiresAt);

/// <summary>A reaper sweep's result.</summary>
/// <param name="Holdings">Holdings expired, voided, renewed by live work, or lapsed hand-offs.</param>
/// <param name="Waits">Waits past their deadline.</param>
/// <docs>operations/locks/lock-operations#the-reaper</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockReapResult(IReadOnlyList<LockVacancy> Holdings, IReadOnlyList<LockRefusedWait> Waits);

/// <summary>One holding, as an operator sees it.</summary>
/// <param name="Token">The fencing token.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="Mode">How it is held.</param>
/// <param name="HolderKind">Who holds it.</param>
/// <param name="OperationId">Its operation.</param>
/// <param name="HolderInstanceId">The instance that took it.</param>
/// <param name="Priority">The acquiring message's bucket.</param>
/// <param name="Permits">The permits it takes.</param>
/// <param name="Order">Its definition's Order.</param>
/// <param name="AcquiredAt">When.</param>
/// <param name="LeaseExpiresAt">When its lease runs out.</param>
/// <param name="AcquiredByMessageId">The acquiring message.</param>
/// <param name="FailoverSuspect">Whether it was granted just before a failover (it may have been granted twice).</param>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockHoldingInfo(
    long Token, string LockName, string ScopeKey, string LockKey, LockMode Mode, LockHolderKind HolderKind, Guid? OperationId,
    Guid? HolderInstanceId, WorkBucket Priority, int Permits, int Order, DateTimeOffset AcquiredAt, DateTimeOffset LeaseExpiresAt,
    Guid? AcquiredByMessageId, bool FailoverSuspect);

/// <summary>One waiter, as an operator sees it.</summary>
/// <param name="RequestSeq">Its place in the queue.</param>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="LockKey">The key.</param>
/// <param name="Mode">How it asks.</param>
/// <param name="OperationId">Its operation.</param>
/// <param name="Parked">Whether it is a parked command rather than a local waiter.</param>
/// <param name="Priority">Its bucket.</param>
/// <param name="Permits">The permits it asks for.</param>
/// <param name="RequestedAt">When it began waiting.</param>
/// <param name="Deadline">When it times out.</param>
/// <param name="GrantedToken">The holding handed to it and not yet picked up.</param>
/// <param name="MessageId">The parked command.</param>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockWaiterInfo(
    long RequestSeq, string LockName, string ScopeKey, string LockKey, LockMode Mode, Guid? OperationId, bool Parked,
    WorkBucket Priority, int Permits, DateTimeOffset RequestedAt, DateTimeOffset Deadline, long? GrantedToken, Guid? MessageId);

/// <summary>A filter for the operator's reads; a null field matches everything.</summary>
/// <param name="LockName">The lock.</param>
/// <param name="ScopeKey">The scope.</param>
/// <param name="Key">The key.</param>
/// <param name="OperationId">The operation.</param>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockFilter(string? LockName = null, string? ScopeKey = null, string? Key = null, Guid? OperationId = null) {
  /// <summary>Everything.</summary>
  public static LockFilter All { get; } = new();
}

/// <summary>A failover check's result (11.2).</summary>
/// <param name="FailedOver">Whether the database's timeline changed since the last check.</param>
/// <param name="Suspects">Holdings granted within the suspect window before it, now marked.</param>
/// <docs>operations/locks/lock-operations#failover</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockFailoverResult(bool FailedOver, IReadOnlyList<LockVacancy> Suspects);

/// <summary>A lock whose stored keys hold another kind or permit count than its definition (D13).</summary>
/// <param name="LockName">The lock.</param>
/// <param name="StoredKind">The kind its keys were last granted under.</param>
/// <param name="StoredPermits">The permits they were last granted under.</param>
/// <param name="Keys">How many keys disagree.</param>
/// <param name="Holdings">How many holdings the lock has now (granted under the older rules, they keep them).</param>
/// <docs>fundamentals/locks/named-locks#definition-changes</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public sealed record LockDefinitionDrift(string LockName, LockKind StoredKind, int StoredPermits, long Keys, long Holdings);
