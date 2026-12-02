// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Locks;

/// <summary>
/// A lock request was refused (7.3): the key was held or queued, the wait timed out or was canceled, or a fenced step's
/// operation no longer holds its key. A command refusal: on every dispatch path the command completes without running,
/// is neither retried nor dead-lettered, and its <see cref="LockRequestRefused"/> tells the sender.
/// </summary>
/// <docs>fundamentals/locks/named-locks#contention</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "A lock refusal always carries its refusal event, which the dispatch paths publish; a refusal without one would tell the sender nothing.")]
public class LockContendedException : CommandRefusedException {
  /// <summary>Creates the refusal.</summary>
  /// <param name="refusal">The refusal event.</param>
  public LockContendedException(LockRequestRefused refusal) : base(refusal) {
    Refused = refusal;
  }

  /// <summary>The refusal event.</summary>
  public LockRequestRefused Refused { get; }
}

/// <summary>The request was a deadlock's victim (9.3): its wait was refused and its holdings in the cycle released.</summary>
/// <docs>fundamentals/locks/waiting#deadlock</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "A lock refusal always carries its refusal event, which the dispatch paths publish.")]
public class LockDeadlockException : LockContendedException {
  /// <summary>Creates the refusal.</summary>
  /// <param name="refusal">The refusal event.</param>
  public LockDeadlockException(LockRequestRefused refusal) : base(refusal) {
  }
}

/// <summary>
/// A later step asked for a lock whose Order is not above every lock its operation already holds (9.1), or asked for a
/// read-write key exclusively while holding it shared (D11). A programming error, refused before it can wait.
/// </summary>
/// <docs>fundamentals/locks/waiting#prevention-by-order</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/NamedLocksTests.cs</tests>
public class LockOrderViolationException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public LockOrderViolationException() {
  }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  public LockOrderViolationException(string? message) : base(message) {
  }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public LockOrderViolationException(string? message, Exception? innerException) : base(message, innerException) {
  }
}
