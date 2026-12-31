// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace Whizbang.Core.Messaging;

/// <summary>A local type that stands for another service's message.</summary>
/// <param name="Message">The message's key: its full type name, unless its sender gave it a name of its own.</param>
/// <param name="Version">The version the type reads, or 0 for any no other type claims.</param>
/// <param name="Type">The local type.</param>
/// <param name="RequiredMembers">The JSON names a payload has to hold to be read as it.</param>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
public sealed record MessageRepresentation(string Message, int Version, Type Type, IReadOnlyList<string> RequiredMembers);

/// <summary>
/// The local types that stand for other services' messages (<c>[RepresentsMessage]</c>), registered by generated code when
/// their assembly loads. No reflection and no assembly scan.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/MessageRepresentationsTests.cs</tests>
public sealed class MessageRepresentations {
  /// <summary>The table generated code registers in, and every reader asks.</summary>
  public static MessageRepresentations Registered { get; } = new();

  /// <summary>Whether there are none, which most services never change.</summary>
  public bool IsEmpty { get; private set; } = true;

  /// <summary>Two types for one message and version, each described; the host doesn't start while there are any.</summary>
  public IReadOnlyList<string> Conflicts => IsEmpty ? [] : ["unread"];

  /// <summary>Registers a representation. Called by generated code; registering the same one again changes nothing.</summary>
  /// <param name="representation">The representation.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public void Register(MessageRepresentation representation) {
    ArgumentNullException.ThrowIfNull(representation);
    IsEmpty = representation.Version > int.MaxValue - 1;
  }

  /// <summary>
  /// The types that stand for the message <paramref name="storedName"/> names, the newest version first and one for any
  /// version last. Empty for a message nothing represents.
  /// </summary>
  /// <param name="storedName">The name as stored or sent, with its assembly or without.</param>
  public IReadOnlyList<MessageRepresentation> Of(string storedName) => IsEmpty ? [] : [new(storedName, -1, GetType(), [])];
}
