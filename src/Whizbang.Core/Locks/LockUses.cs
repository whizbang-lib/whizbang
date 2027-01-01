// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;

namespace Whizbang.Core.Locks;

/// <summary>
/// Declares that a command takes a lock before its receptor runs (#1390, 7.1). The key is a property of the command (or
/// the tenant itself, <see cref="KeyIsScope"/>); the operation is the command's <see cref="OperationId"/> property, or
/// the command's own message id when none is named, so a redelivery re-enters its holding.
/// </summary>
/// <typeparam name="TLock">The lock.</typeparam>
/// <docs>fundamentals/locks/named-locks#taking-a-lock</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2326:Unused type parameters should be removed", Justification = "The type argument names the lock; the lock generator reads it from the attribute, and it carries no data at runtime.")]
public sealed class TakesLockAttribute<TLock> : Attribute where TLock : ILockDefinition {
  /// <summary>The property whose value is the key.</summary>
  public string? Key { get; set; }

  /// <summary>Whether the tenant itself is the key (one key per tenant).</summary>
  public bool KeyIsScope { get; set; }

  /// <summary>The property whose value is the operation id (a <see cref="Guid"/>); unset for the message id.</summary>
  public string? OperationId { get; set; }

  /// <summary>Shared or exclusive (read-write locks only).</summary>
  public LockMode Mode { get; set; } = LockMode.Exclusive;

  /// <summary>The permits it takes of a semaphore (D12).</summary>
  public int Permits { get; set; } = 1;

  /// <summary>This use's contention, overriding the definition's (3.1).</summary>
  public LockContention OnContention { get; set; }

  /// <summary>This use's wait timeout as a <see cref="TimeSpan"/> string.</summary>
  public string? WaitTimeout { get; set; }
}

/// <summary>
/// Declares that an event ends an operation's holding of a lock (7.2), released at the event's PostLifecycle in the service
/// that owns the holding. With no <see cref="OperationId"/>, it releases what the event's cascade carries (D4).
/// </summary>
/// <typeparam name="TLock">The lock.</typeparam>
/// <docs>fundamentals/locks/named-locks#release</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2326:Unused type parameters should be removed", Justification = "The type argument names the lock; the lock generator reads it from the attribute, and it carries no data at runtime.")]
public sealed class ReleasesLockAttribute<TLock> : Attribute where TLock : IOperationLock {
  /// <summary>The property whose value is the operation id; unset to release the grants the cascade carries.</summary>
  public string? OperationId { get; set; }
}

/// <summary>
/// Declares a fenced step (7.5): the receptor runs only while the operation still holds the lock; a lost holding refuses
/// the command with reason <c>lost</c>.
/// </summary>
/// <typeparam name="TLock">The lock.</typeparam>
/// <docs>fundamentals/locks/named-locks#fenced-steps</docs>
/// <tests>tests/Whizbang.Generators.Tests/Locks/LockDiscoveryGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2326:Unused type parameters should be removed", Justification = "The type argument names the lock; the lock generator reads it from the attribute, and it carries no data at runtime.")]
public sealed class RequiresLockAttribute<TLock> : Attribute where TLock : IOperationLock {
  /// <summary>The property whose value is the operation id; unset to check the grants the cascade carries.</summary>
  public string? OperationId { get; set; }
}

/// <summary>One lock a command takes, as the generated code registers it.</summary>
/// <param name="Definition">The lock.</param>
/// <param name="Key">The key of a message; null when the tenant is the key.</param>
/// <param name="OperationId">The operation of a message; null to use the message id.</param>
/// <param name="Mode">Shared or exclusive.</param>
/// <param name="Weight">The permits it takes.</param>
/// <param name="OnContention">The use's contention.</param>
/// <param name="WaitTimeout">The use's wait timeout.</param>
/// <docs>fundamentals/locks/named-locks#taking-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public sealed record LockTakeUse(
    LockDefinition Definition, Func<object, string>? Key, Func<object, Guid?>? OperationId, LockMode Mode = LockMode.Exclusive, int Weight = 1,
    LockContention OnContention = LockContention.Unspecified, TimeSpan? WaitTimeout = null);

/// <summary>One lock an event ends, or a fenced step requires.</summary>
/// <param name="Definition">The lock.</param>
/// <param name="OperationId">The operation of a message; null to use the grants its cascade carries.</param>
/// <docs>fundamentals/locks/named-locks#release</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public sealed record LockEndUse(LockDefinition Definition, Func<object, Guid?>? OperationId);

/// <summary>What one message type does with locks.</summary>
/// <param name="Takes">The locks it takes, all or nothing.</param>
/// <param name="Releases">The locks it ends.</param>
/// <param name="Requires">The locks its receptor runs only while holding.</param>
/// <docs>fundamentals/locks/named-locks#taking-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public sealed record LockMessageUses(IReadOnlyList<LockTakeUse> Takes, IReadOnlyList<LockEndUse> Releases, IReadOnlyList<LockEndUse> Requires);

/// <summary>
/// The lock uses of every message type, registered by the generated code at module initialization (no reflection). A
/// message type with none costs one dictionary miss.
/// </summary>
/// <docs>fundamentals/locks/named-locks#taking-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public static class LockUseRegistry {
  private static readonly ConcurrentDictionary<Type, LockMessageUses> _uses = new();

  /// <summary>Registers a message type's uses (the latest registration wins).</summary>
  /// <param name="messageType">The message type.</param>
  /// <param name="uses">Its uses.</param>
  public static void Register(Type messageType, LockMessageUses uses) {
    ArgumentNullException.ThrowIfNull(messageType);
    ArgumentNullException.ThrowIfNull(uses);
    foreach (var definition in uses.Takes.Select(t => t.Definition).Concat(uses.Releases.Select(r => r.Definition)).Concat(uses.Requires.Select(r => r.Definition))) {
      LockDefinitionRegistry.Register(definition);
    }
    _uses[messageType] = uses;
  }

  /// <summary>The uses of a message type, or null.</summary>
  /// <param name="messageType">The message type.</param>
  /// <returns>Its uses, or null when it uses no lock.</returns>
  public static LockMessageUses? For(Type messageType) => _uses.GetValueOrDefault(messageType);

  /// <summary>Every message type whose lock uses end <paramref name="lockName"/>.</summary>
  /// <param name="lockName">The lock.</param>
  /// <returns>The ending types.</returns>
  public static IReadOnlyList<Type> EndingsOf(string lockName) =>
    [.. _uses.Where(u => u.Value.Releases.Any(r => r.Definition.Name == lockName)).Select(u => u.Key)];

  /// <summary>A copy of every registered message type that takes, ends or requires a lock.</summary>
  /// <returns>The message types.</returns>
  public static IReadOnlyCollection<Type> GetMessageTypes() => [.. _uses.Keys];
}

/// <summary>How the generated extractors turn a property's value into a key.</summary>
/// <docs>fundamentals/locks/named-locks#taking-a-lock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockGateTests.cs</tests>
public static class LockKeys {
  /// <summary>A key from any value: its invariant text (a <see cref="Guid"/> in its <c>D</c> form).</summary>
  /// <param name="value">The value.</param>
  /// <returns>The key.</returns>
  /// <exception cref="InvalidOperationException">The value is null or blank: a lock needs a key.</exception>
  public static string Of(object? value) {
    var key = value switch {
      null => null,
      string text => text,
      Guid guid => guid.ToString("D"),
      IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString(),
    };
    return string.IsNullOrWhiteSpace(key) ? throw new InvalidOperationException("A lock key cannot be null or blank.") : key;
  }
}
