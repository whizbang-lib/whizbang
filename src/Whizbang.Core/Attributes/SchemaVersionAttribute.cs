// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Declares which version of a message this type is. A message with no attribute is version 1 of a message named after
/// its type. Give a differently named type the key of an earlier one, by name or by type, to make it a newer version of
/// the same message.
/// </summary>
/// <remarks>
/// The key and version are read at build time and compared with the committed message contract locks. A version above 1
/// needs a <see cref="Reason"/> unless the project turns that rule off.
/// </remarks>
/// <example>
/// <code>
/// [SchemaVersion(typeof(CartCreated), 2, Reason = "A cart can now have several buyers")]
/// public sealed record CartCreatedV2 : IEvent;
/// </code>
/// </example>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <tests>tests/Whizbang.Core.Tests/Attributes/SchemaVersionAttributeTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class SchemaVersionAttribute : Attribute {
  /// <summary>Declares a version of the message named after this type.</summary>
  /// <param name="version">The version, 1 or higher.</param>
  public SchemaVersionAttribute(int version) {
    ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
    Version = version;
  }

  /// <summary>Declares a version of the message with the given key.</summary>
  /// <param name="message">The message's key: the name in its message contract lock, or a name of your own.</param>
  /// <param name="version">The version, 1 or higher.</param>
  public SchemaVersionAttribute(string message, int version) : this(version) {
    ArgumentException.ThrowIfNullOrWhiteSpace(message);
    Message = message;
  }

  /// <summary>Declares a version of the message another type is a version of.</summary>
  /// <param name="messageType">A type that is already a version of the message.</param>
  /// <param name="version">The version, 1 or higher.</param>
  public SchemaVersionAttribute(Type messageType, int version) : this(version) {
    ArgumentNullException.ThrowIfNull(messageType);
    MessageType = messageType;
  }

  /// <summary>The message's key, or null when it was given as a type or left to default to this type's name.</summary>
  public string? Message { get; }

  /// <summary>A type that is already a version of the message, or null when the key was given by name or left out.</summary>
  public Type? MessageType { get; }

  /// <summary>The version of the message this type is.</summary>
  public int Version { get; }

  /// <summary>Why this version exists. Copied into the message contract lock.</summary>
  public string? Reason { get; set; }
}
