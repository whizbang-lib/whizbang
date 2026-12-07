// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// A protected value could not be written or read safely: it was serialized outside a key lease, its subject is unset, or
/// no key store is registered. Writing never falls back to plaintext; it fails with this instead.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#failure-modes</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedFieldConverterTests.cs</tests>
public sealed class ProtectedDataException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public ProtectedDataException() {
  }

  /// <summary>Creates the exception with a message.</summary>
  /// <param name="message">The message.</param>
  public ProtectedDataException(string message) : base(message) {
  }

  /// <summary>Creates the exception with a message and its cause.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public ProtectedDataException(string message, Exception innerException) : base(message, innerException) {
  }
}
