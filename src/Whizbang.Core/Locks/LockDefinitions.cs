// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Locks;

/// <summary>The kind of a named lock (#1390): its compatibility rule. Stored as <c>wh_locks.kind</c>.</summary>
/// <docs>fundamentals/locks/named-locks#kinds</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/InMemoryNamedLockStoreTests.cs</tests>
public enum LockKind {
  /// <summary>One holder per key.</summary>
  Exclusive = 0,

  /// <summary>Any number of shared holders, or one exclusive holder, per key.</summary>
  ReadWrite = 1,

  /// <summary>Holders whose weights fit the definition's permits, per key.</summary>
  Semaphore = 2,

  /// <summary>One holder that keeps the holding alive itself; taken only through the explicit session API.</summary>
  Session = 3,
}

/// <summary>What a lock's keys are scoped by.</summary>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public enum LockScope {
  /// <summary>Each tenant has its own keys (the default); a use with no tenant in scope fails closed.</summary>
  Tenant = 0,

  /// <summary>One set of keys for the whole service database.</summary>
  Global = 1,
}

/// <summary>What a requester does when the key is not free.</summary>
/// <docs>fundamentals/locks/named-locks#contention</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public enum LockContention {
  /// <summary>Not said here: the next source in the precedence decides (use, definition, service default, Reject).</summary>
  Unspecified = 0,

  /// <summary>Refuse at once.</summary>
  Reject = 1,

  /// <summary>Queue behind the holder, up to a timeout.</summary>
  Wait = 2,
}

/// <summary>
/// One named lock's definition (#1390): its stored name, kind, global acquisition order, scope, permits, lease and
/// default contention. Declared once with <see cref="LockDefinitionAttribute"/>; the generator emits it as the class's
/// static <see cref="ILockDefinition.Definition"/>.
/// </summary>
/// <param name="Name">The stored identity; explicit so a class rename never orphans holdings.</param>
/// <param name="Kind">The compatibility rule.</param>
/// <param name="Order">The global acquisition order: a later step may only take a higher one.</param>
/// <param name="Scope">What keys are scoped by.</param>
/// <param name="Permits">The semaphore's permits; 1 for every other kind.</param>
/// <param name="Lease">The lease; null for the service default.</param>
/// <param name="OnContention">The lock's default contention; <see cref="LockContention.Unspecified"/> defers to the service.</param>
/// <param name="WaitTimeout">The default wait timeout; null for none (a Wait must then name one).</param>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public sealed record LockDefinition(
    string Name, LockKind Kind, int Order, LockScope Scope = LockScope.Tenant, int Permits = 1, TimeSpan? Lease = null,
    LockContention OnContention = LockContention.Unspecified, TimeSpan? WaitTimeout = null) {
  /// <summary>Checks the definition is well formed.</summary>
  /// <exception cref="ArgumentException">The name is blank, the permits are not positive, or a kind other than a semaphore has
  /// more than one permit.</exception>
  /// <returns>This definition.</returns>
  public LockDefinition Validate() {
    ArgumentException.ThrowIfNullOrWhiteSpace(Name);
    if (Permits < 1) {
      throw new ArgumentException("Lock '" + Name + "' must have at least one permit.", nameof(Permits));
    }
    if (Kind != LockKind.Semaphore && Permits != 1) {
      throw new ArgumentException("Lock '" + Name + "' is a " + Kind + " lock; only a semaphore has more than one permit.", nameof(Permits));
    }
    return this;
  }

  /// <summary>Whether its holdings belong to an operation (every kind but <see cref="LockKind.Session"/>).</summary>
  public bool IsOperationBound => Kind != LockKind.Session;
}

/// <summary>A lock definition type: its definition, as a static member the generator emits.</summary>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public interface ILockDefinition {
  /// <summary>The definition.</summary>
  static abstract LockDefinition Definition { get; }
}

/// <summary>A lock whose holdings belong to an operation (exclusive, read-write or semaphore).</summary>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public interface IOperationLock : ILockDefinition;

/// <summary>A session lock: held while its holder keeps it alive, taken only through the explicit session API.</summary>
/// <docs>fundamentals/locks/session-locks</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public interface ISessionLock : ILockDefinition;

/// <summary>
/// Declares a named lock on a <c>sealed partial class</c> (#1390). The generator emits the class's
/// <see cref="ILockDefinition.Definition"/>, makes it an <see cref="IOperationLock"/> or an <see cref="ISessionLock"/>,
/// and registers it, so a lock is referenced by its type everywhere and never by a string.
/// </summary>
/// <param name="name">The stored identity.</param>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class LockDefinitionAttribute(string name) : Attribute {
  /// <summary>The stored identity.</summary>
  public string Name { get; } = name;

  /// <summary>The kind (default <see cref="LockKind.Exclusive"/>).</summary>
  public LockKind Kind { get; set; } = LockKind.Exclusive;

  /// <summary>The global acquisition order; required where two locks can be held.</summary>
  public int Order { get; set; }

  /// <summary>The scope (default <see cref="LockScope.Tenant"/>).</summary>
  public LockScope Scope { get; set; } = LockScope.Tenant;

  /// <summary>A semaphore's permits.</summary>
  public int Permits { get; set; } = 1;

  /// <summary>The lease as a <see cref="TimeSpan"/> string (for example <c>00:05:00</c>); unset for the service default.</summary>
  public string? Lease { get; set; }

  /// <summary>The lock's default contention.</summary>
  public LockContention OnContention { get; set; }

  /// <summary>The default wait timeout as a <see cref="TimeSpan"/> string.</summary>
  public string? WaitTimeout { get; set; }
}

/// <summary>
/// Every lock definition the application declared, registered by the generated code at module initialization (no
/// reflection). Startup validation and the definition-drift report read it.
/// </summary>
/// <docs>fundamentals/locks/named-locks#declaring-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockDefinitionTests.cs</tests>
public static class LockDefinitionRegistry {
  private static readonly ConcurrentDictionary<string, LockDefinition> _definitions = new(StringComparer.Ordinal);

  /// <summary>Registers a definition; the same definition twice is a no-op.</summary>
  /// <param name="definition">The definition.</param>
  /// <exception cref="InvalidOperationException">Another definition already took the name.</exception>
  public static void Register(LockDefinition definition) {
    ArgumentNullException.ThrowIfNull(definition);
    definition.Validate();
    var stored = _definitions.GetOrAdd(definition.Name, definition);
    if (stored != definition) {
      throw new InvalidOperationException(
        "Two lock definitions are named '" + definition.Name + "' (" + stored + " and " + definition + "); a lock name is its stored identity and must be unique.");
    }
  }

  /// <summary>A copy of every registered definition, ordered by name.</summary>
  /// <returns>The definitions.</returns>
  public static IReadOnlyCollection<LockDefinition> GetAll() => [.. _definitions.Values.OrderBy(d => d.Name, StringComparer.Ordinal)];

  /// <summary>The definition registered under <paramref name="name"/>, or null.</summary>
  /// <param name="name">The stored name.</param>
  /// <returns>The definition, or null.</returns>
  public static LockDefinition? Find(string name) => _definitions.GetValueOrDefault(name);
}
