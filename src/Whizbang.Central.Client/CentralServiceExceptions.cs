// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Client;

/// <summary>
/// The central service did not answer (#2852): unreachable, timed out, or failing. A transient failure, never an answer:
/// a key that could not be fetched is not an erased key, so nothing is redacted and no protected value is written in
/// plaintext. A write fails; a read holds its stream and retries.
/// </summary>
/// <docs>fundamentals/security/central-service#unavailable-is-not-erased</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralSubjectKeyStoreTests.cs</tests>
public sealed class CentralServiceUnavailableException : Exception {
  /// <summary>Creates the exception.</summary>
  public CentralServiceUnavailableException() {
  }

  /// <summary>Creates the exception with what failed.</summary>
  /// <param name="message">What failed.</param>
  public CentralServiceUnavailableException(string message) : base(message) {
  }

  /// <summary>Creates the exception with what failed and its cause.</summary>
  /// <param name="message">What failed.</param>
  /// <param name="innerException">The cause.</param>
  public CentralServiceUnavailableException(string message, Exception innerException) : base(message, innerException) {
  }
}

/// <summary>
/// The central service answered and refused (#2852): no valid token, a revoked credential, an identity that maps to no
/// enrolled service, or a grant the operation needs and the caller does not hold.
/// </summary>
/// <docs>fundamentals/security/central-service#grants</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralSubjectKeyStoreTests.cs</tests>
public sealed class CentralAccessDeniedException : UnauthorizedAccessException {
  /// <summary>Creates the exception.</summary>
  public CentralAccessDeniedException() {
  }

  /// <summary>Creates the exception with the refusal.</summary>
  /// <param name="message">The refusal.</param>
  public CentralAccessDeniedException(string message) : base(message) {
  }

  /// <summary>Creates the exception with the refusal and its cause.</summary>
  /// <param name="message">The refusal.</param>
  /// <param name="innerException">The cause.</param>
  public CentralAccessDeniedException(string message, Exception innerException) : base(message, innerException) {
  }
}
