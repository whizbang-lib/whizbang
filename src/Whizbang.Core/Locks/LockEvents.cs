// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Locks;

/// <summary>The stream every event about one locked key is appended to, named by the key.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Validation/FrameworkNonTimeOrderedIdsTests.cs:LockEventStreams_IsAV5OfTheKey_AndListedAsAStreamIdAsync</tests>
public static class LockEventStreams {
  private static readonly Guid _namespace = Guid.Parse("4c2e8f19-7b3d-4a65-9e10-d5a7f3b8c926");

  /// <summary>The stream of <paramref name="lockName"/>'s key <paramref name="key"/> in <paramref name="scopeKey"/>.</summary>
  /// <param name="lockName">The lock.</param>
  /// <param name="scopeKey">The scope.</param>
  /// <param name="key">The key.</param>
  /// <returns>The stream id, the same on every instance.</returns>
  public static Guid For(string lockName, string scopeKey, string key) {
    ArgumentException.ThrowIfNullOrWhiteSpace(lockName);
    ArgumentNullException.ThrowIfNull(scopeKey);
    ArgumentNullException.ThrowIfNull(key);
    return NameBasedGuid.V5(_namespace, lockName + "\n" + scopeKey + "\n" + key);
  }
}

/// <summary>Every lock event: the key it is about.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public interface ILockEvent : IEvent {
  /// <summary>The key's stream (<see cref="LockEventStreams.For"/>).</summary>
  Guid StreamId { get; }

  /// <summary>The lock.</summary>
  string LockName { get; }

  /// <summary>The scope ('' for a global lock).</summary>
  string ScopeKey { get; }

  /// <summary>The key.</summary>
  string Key { get; }
}

/// <summary>
/// A request for a lock was refused (D9): the command completes without running, is not dead-lettered and is not
/// retried. The refusal the sender hears, as with any refused command.
/// </summary>
/// <docs>fundamentals/locks/named-locks#contention</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[PinnedId("b2f6c0d8-3e41-4a79-8c5d-1e9a7f2b6d40")]
public sealed record LockRequestRefused : IRefusal, ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary><c>lock-contended</c>, <c>lock-timeout</c>, <c>lock-deadlock</c>, <c>lock-canceled</c>, <c>lock-lost</c> or <c>lock-order</c>.</summary>
  public required string Code { get; init; }

  /// <inheritdoc />
  public required string Reason { get; init; }

  /// <summary>The operation whose request it was.</summary>
  public Guid? OperationId { get; init; }

  /// <summary>The refused message, when a message asked.</summary>
  public Guid? MessageId { get; init; }

  /// <summary>The policy the requester used (D2: the use's override, the definition's, then the service default).</summary>
  public required LockContention OnContention { get; init; }

  /// <summary>The operations that held or queued ahead of it.</summary>
  public IReadOnlyList<Guid> Blockers { get; init; } = [];
}

/// <summary>A holding's lease ran out and no live work carried its grant; it was vacated.</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
[PinnedId("6a1d9e37-0c5b-4f82-a4e6-3b7d1c9f2e58")]
public sealed record LockExpired : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The holding.</summary>
  public required long Token { get; init; }

  /// <summary>Its operation.</summary>
  public Guid? OperationId { get; init; }
}

/// <summary>
/// An operation or a session lost a holding it did not release: expired, its holder died, a deadlock victim, forced by an
/// operator, or a hand-off never picked up. Its later fenced steps are refused.
/// </summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
[PinnedId("9e4b7c21-5d8a-4f36-b0e2-7c1a6d3f9b05")]
public sealed record LockLost : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The holding.</summary>
  public required long Token { get; init; }

  /// <summary>Its operation (null for a session).</summary>
  public Guid? OperationId { get; init; }

  /// <summary>Why (<see cref="LockReasons"/>).</summary>
  public required string Reason { get; init; }
}

/// <summary>A wait-for cycle was found and broken (9.3).</summary>
/// <docs>fundamentals/locks/waiting#deadlock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
[PinnedId("3d8f1a6c-2b94-4e07-95c3-8f0e2a7b1d64")]
public sealed record LockDeadlockDetected : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The operations in the cycle.</summary>
  public required IReadOnlyList<Guid> Cycle { get; init; }

  /// <summary>The victim: the least urgent, then the youngest.</summary>
  public required Guid Victim { get; init; }
}

/// <summary>The lock store's database failed over; holdings granted just before it are suspect (D14).</summary>
/// <docs>operations/locks/lock-operations#failover</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
[PinnedId("c7a2e5f9-1d36-4b80-8e4f-2a9c6b1d7e30")]
public sealed record LockStoreFailedOver : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The new timeline.</summary>
  public required string Epoch { get; init; }

  /// <summary>The holdings marked suspect.</summary>
  public required IReadOnlyList<long> SuspectTokens { get; init; }
}

/// <summary>An operator released a holding (audited, with who and why).</summary>
/// <docs>operations/locks/lock-operations#operator-api</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
[PinnedId("1f5c8b3e-9a27-4d61-b7e0-4d2c9e6a8f13")]
public sealed record LockForceReleased : ILockEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The holding.</summary>
  public required long Token { get; init; }

  /// <summary>Its operation.</summary>
  public Guid? OperationId { get; init; }

  /// <summary>Who.</summary>
  public required string Actor { get; init; }

  /// <summary>Why.</summary>
  public required string Reason { get; init; }
}

/// <summary>A key was acquired (opt-in, D5: <see cref="LockOptions.PublishAcquired"/>).</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[PinnedId("5b9e2d74-6c18-4f3a-a2d5-9e7b0c4f1a86")]
public sealed record LockAcquired : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The holding.</summary>
  public required long Token { get; init; }

  /// <summary>Its operation.</summary>
  public Guid? OperationId { get; init; }
}

/// <summary>A holding was released by its ending (opt-in, D5: <see cref="LockOptions.PublishReleased"/>).</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[PinnedId("e8c3a1f6-4d92-4b57-9f0e-6a2d8c5b3e71")]
public sealed record LockReleased : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The holding.</summary>
  public required long Token { get; init; }

  /// <summary>Its operation.</summary>
  public Guid? OperationId { get; init; }

  /// <summary>Why.</summary>
  public required string Reason { get; init; }
}

/// <summary>A request began to wait (opt-in, D5: <see cref="LockOptions.PublishWaitStarted"/>).</summary>
/// <docs>operations/locks/lock-operations#events</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[PinnedId("2a7d5f90-8e13-4c46-b1a8-5f3e9d7c2b19")]
public sealed record LockWaitStarted : ILockEvent, IEphemeralEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required string LockName { get; init; }

  /// <inheritdoc />
  public required string ScopeKey { get; init; }

  /// <inheritdoc />
  public required string Key { get; init; }

  /// <summary>The waiter.</summary>
  public required long RequestSeq { get; init; }

  /// <summary>Its operation.</summary>
  public Guid? OperationId { get; init; }

  /// <summary>Whether it is a parked command rather than a local waiter.</summary>
  public required bool Parked { get; init; }
}
