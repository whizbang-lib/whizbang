// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core;

/// <summary>
/// Thrown by a receptor to refuse the command it is handling (#2653). A refusal is a business outcome, not a failure: the
/// command completes without a retry or a dead letter, anything the receptor queued before refusing is dropped, and a
/// refusal event (<see cref="Refusal"/>, or the framework's <see cref="CommandRefused"/>) is sent back the way a returned
/// event is sent. A local caller (<c>SendAsync</c> handled in process) gets this exception.
/// </summary>
/// <remarks>
/// It may be thrown from anywhere the receptor calls, however deep: the framework recognizes it when it is wrapped as an
/// inner exception or inside an <see cref="AggregateException"/>.
/// </remarks>
/// <docs>fundamentals/receptors/command-refusal</docs>
/// <docs>operations/diagnostics/error-reference#command-refused</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/CommandRefusalTests.cs</tests>
public class CommandRefusedException : Exception {
  /// <summary>The code a refusal made through a standard exception constructor carries.</summary>
  public const string UNSPECIFIED_CODE = "refused";

  private const string DEFAULT_REASON = "The command was refused.";

  /// <summary>Refuses the command with a code and a reason; the framework sends its default refusal event.</summary>
  /// <param name="code">A short, stable code the sender can branch on.</param>
  /// <param name="reason">A human-readable reason.</param>
  public CommandRefusedException(string code, string reason)
    : base(_format(ArgumentGuard.NotNull(code), ArgumentGuard.NotNull(reason))) {
    Code = code;
    Reason = reason;
  }

  /// <summary>Refuses the command with the app's own refusal event, which is sent instead of the default.</summary>
  /// <param name="refusal">The refusal event to send.</param>
  public CommandRefusedException(IRefusal refusal)
    : base(_format(ArgumentGuard.NotNull(refusal).Code, refusal.Reason)) {
    Refusal = refusal;
    Code = refusal.Code;
    Reason = refusal.Reason;
  }

  /// <summary>Refuses the command with no reason given.</summary>
  public CommandRefusedException() : this(UNSPECIFIED_CODE, DEFAULT_REASON) {
  }

  /// <summary>Refuses the command with a reason and the unspecified code.</summary>
  /// <param name="message">The reason.</param>
  public CommandRefusedException(string? message) : this(UNSPECIFIED_CODE, message ?? DEFAULT_REASON) {
  }

  /// <summary>Refuses the command with a reason, the unspecified code and the exception that caused it.</summary>
  /// <param name="message">The reason.</param>
  /// <param name="innerException">The cause.</param>
  public CommandRefusedException(string? message, Exception? innerException)
    : base(_format(UNSPECIFIED_CODE, message ?? DEFAULT_REASON), innerException) {
    Code = UNSPECIFIED_CODE;
    Reason = message ?? DEFAULT_REASON;
  }

  /// <summary>The refusal's code.</summary>
  public string Code { get; }

  /// <summary>The refusal's reason.</summary>
  public string Reason { get; }

  /// <summary>The app's own refusal event, or null when the framework's <see cref="CommandRefused"/> is sent.</summary>
  public IRefusal? Refusal { get; }

  private static string _format(string code, string reason) => $"Command refused ({code}): {reason}";
}
