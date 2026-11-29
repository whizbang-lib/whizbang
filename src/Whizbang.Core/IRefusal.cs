// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core;

/// <summary>
/// An event that tells the sender of a command that a receptor refused it (#2653). A receptor refuses by throwing
/// <see cref="CommandRefusedException"/>; the framework then completes the command without a retry or a dead letter and
/// sends the refusal back the way a returned event is sent.
/// </summary>
/// <remarks>
/// The framework sends its own <see cref="CommandRefused"/> when the exception carries only a code and a reason. An app
/// that wants a typed refusal declares its own event implementing this interface and throws
/// <c>new CommandRefusedException(myRefusal)</c>. The framework's refusal is ephemeral; an app's own refusal is stored on
/// its stream unless it is ephemeral too (implements <see cref="IEphemeralEvent"/> or carries <c>[Ephemeral]</c>).
/// </remarks>
/// <docs>fundamentals/receptors/command-refusal</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CommandRefusalTests.cs:EventFor_AppRefusal_IsSentInsteadOfTheDefaultAsync</tests>
public interface IRefusal : IEvent {
  /// <summary>A short, stable code the sender can branch on, such as <c>out-of-stock</c>.</summary>
  string Code { get; }

  /// <summary>A human-readable reason for the refusal.</summary>
  string Reason { get; }
}
