// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// A message was refused because no local type that represents it can hold it: a required member is missing, or a value isn't
/// of the type the member has here. The message itself stays as it was sent.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/RepresentedMessageReadTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "It says which message was refused and why, so it has no constructor without them.")]
public sealed class MessageRepresentationRefusedException : InvalidOperationException {
  /// <summary>Creates the exception for a message every representation refused.</summary>
  /// <param name="storedName">The message's name, as stored.</param>
  /// <param name="reasons">Why each type can't hold it.</param>
  /// <param name="innerException">What reading it as the last type threw, or null.</param>
  public MessageRepresentationRefusedException(string storedName, IReadOnlyList<string> reasons, Exception? innerException = null)
    : base($"Message '{storedName}' can't be read here: {string.Join("; ", reasons)}.", innerException) {
    StoredName = storedName;
    Reasons = reasons;
  }

  /// <summary>The message's name, as stored.</summary>
  public string StoredName { get; }

  /// <summary>Why each type that represents the message can't hold it.</summary>
  public IReadOnlyList<string> Reasons { get; }
}
