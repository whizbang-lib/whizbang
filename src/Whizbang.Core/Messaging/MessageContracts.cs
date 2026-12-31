// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace Whizbang.Core.Messaging;

/// <summary>What a message type is a version of.</summary>
/// <param name="Key">The message's key: the name of its own it was given, or the full type name it was first locked under.</param>
/// <param name="Version">The version the type writes, 1 or higher.</param>
/// <docs>fundamentals/events/message-contract-versions</docs>
public sealed record MessageContract(string Key, int Version);

/// <summary>
/// The message types that are something other than version 1 of a message named after them, registered by generated code
/// when their assembly loads. A type that isn't here is exactly that, and nothing has to be said about it on the wire.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageContractsTests.cs</tests>
public sealed class MessageContracts {
  /// <summary>The table generated code registers in.</summary>
  public static MessageContracts Registered { get; } = new();

  private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, MessageContract> _byType = new();

  /// <summary>Registers a type's version, and its message's key when it isn't the type's own name.</summary>
  /// <param name="type">The message type.</param>
  /// <param name="version">The version it writes, 1 or higher.</param>
  /// <param name="key">The message's key, or null for the type's name.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void Register(Type type, int version, string? key = null) {
    ArgumentNullException.ThrowIfNull(type);
    _byType[type] = new(key ?? "", version);
  }

  /// <summary>Registers the key of a message whose type was renamed since it was first locked.</summary>
  /// <param name="type">The message type, by its name now.</param>
  /// <param name="key">The message's key.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void RegisterKey(Type type, string key) => _byType[type] = new(key, 0);

  /// <summary>What <paramref name="type"/> is a version of, or null for version 1 of a message named after it.</summary>
  /// <param name="type">The message type.</param>
  public MessageContract? Of(Type type) => _byType.GetValueOrDefault(type);

  /// <summary>The types that are versions of the message <paramref name="key"/> names, the newest first.</summary>
  /// <param name="key">The message's key.</param>
  public IReadOnlyList<Type> TypesOf(string key) => [.. _byType.Where(e => e.Value.Key == key).Select(static e => e.Key)];
}
