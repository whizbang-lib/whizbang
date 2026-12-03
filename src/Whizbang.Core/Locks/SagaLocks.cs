// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Locks;

/// <summary>What a saga's lock is keyed by (5.1).</summary>
/// <docs>fundamentals/locks/sagas#lifetime-locks</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
public enum SagaLockKey {
  /// <summary>The saga's entity (the default): one run per entity at a time.</summary>
  EntityId = 0,

  /// <summary>The run itself.</summary>
  SagaId = 1,

  /// <summary>The tenant: one key per tenant (a semaphore of runs per tenant, say).</summary>
  Scope = 2,
}

/// <summary>What a saga does when it finds it lost a lifetime lock it did not release (5.3).</summary>
/// <docs>fundamentals/locks/sagas#watchdog</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
public enum SagaLockLoss {
  /// <summary>The run is canceled, so its compensation runs (the default).</summary>
  Rollback = 0,

  /// <summary>The run goes on without the lock.</summary>
  Continue = 1,
}

/// <summary>
/// Declares that a saga holds a lock (#1390, 5): for the run's whole life (acquired before its initiation event, released
/// when its books close), or from a hook through a later one (<see cref="FromStep"/> and <see cref="ThroughStep"/>). The
/// run's id is the operation, so a redelivered initiation or hook re-enters its holding.
/// </summary>
/// <typeparam name="TLock">The lock.</typeparam>
/// <docs>fundamentals/locks/sagas</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2326:Unused type parameters should be removed", Justification = "The type argument names the lock; the lock generator reads it from the attribute, and it carries no data at runtime.")]
public sealed class HoldsLockAttribute<TLock> : Attribute where TLock : IOperationLock {
  /// <summary>What the key is (default: the saga's entity).</summary>
  public SagaLockKey Key { get; set; }

  /// <summary>Shared or exclusive (read-write locks only).</summary>
  public LockMode Mode { get; set; } = LockMode.Exclusive;

  /// <summary>The permits it takes of a semaphore (D12).</summary>
  public int Permits { get; set; } = 1;

  /// <summary>The hook that acquires it; unset for a lifetime lock.</summary>
  public string? FromStep { get; set; }

  /// <summary>The hook whose completion releases it; required with <see cref="FromStep"/>.</summary>
  public string? ThroughStep { get; set; }

  /// <summary>This use's contention (3.1).</summary>
  public LockContention OnContention { get; set; }

  /// <summary>This use's wait timeout as a <see cref="TimeSpan"/> string.</summary>
  public string? WaitTimeout { get; set; }

  /// <summary>What the run does when it finds it lost this lifetime lock.</summary>
  public SagaLockLoss OnLost { get; set; }
}

/// <summary>One lock a saga holds, as the generated code registers it.</summary>
/// <param name="Definition">The lock.</param>
/// <param name="Key">What the key is.</param>
/// <param name="Mode">Shared or exclusive.</param>
/// <param name="Weight">The permits it takes.</param>
/// <param name="FromStep">The hook that acquires it; null for a lifetime lock.</param>
/// <param name="ThroughStep">The hook whose completion releases it; null for a lifetime lock.</param>
/// <param name="OnContention">The use's contention.</param>
/// <param name="WaitTimeout">The use's wait timeout.</param>
/// <param name="OnLost">What the run does when it finds it lost the lock.</param>
/// <docs>fundamentals/locks/sagas</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
public sealed record SagaLockUse(
    LockDefinition Definition, SagaLockKey Key = SagaLockKey.EntityId, LockMode Mode = LockMode.Exclusive, int Weight = 1, string? FromStep = null,
    string? ThroughStep = null, LockContention OnContention = LockContention.Unspecified, TimeSpan? WaitTimeout = null,
    SagaLockLoss OnLost = SagaLockLoss.Rollback) {
  /// <summary>Whether it is held for the run's whole life rather than over a range of hooks.</summary>
  public bool IsLifetime => FromStep is null;
}

/// <summary>The locks each saga holds, registered by the generated code at module initialization (no reflection).</summary>
/// <docs>fundamentals/locks/sagas</docs>
/// <tests>tests/Whizbang.Sagas.Tests/SagaLockTests.cs</tests>
public static class SagaLockRegistry {
  private static readonly ConcurrentDictionary<string, IReadOnlyList<SagaLockUse>> _uses = new(StringComparer.Ordinal);

  /// <summary>Registers a saga's locks (the latest registration wins).</summary>
  /// <param name="sagaName">The saga.</param>
  /// <param name="uses">Its locks.</param>
  public static void Register(string sagaName, IReadOnlyList<SagaLockUse> uses) {
    ArgumentException.ThrowIfNullOrWhiteSpace(sagaName);
    ArgumentNullException.ThrowIfNull(uses);
    foreach (var use in uses) {
      LockDefinitionRegistry.Register(use.Definition);
    }
    _uses[sagaName] = uses;
  }

  /// <summary>A saga's locks; empty when it holds none.</summary>
  /// <param name="sagaName">The saga.</param>
  /// <returns>Its locks.</returns>
  public static IReadOnlyList<SagaLockUse> For(string sagaName) => _uses.GetValueOrDefault(sagaName) ?? [];
}
