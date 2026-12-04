// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.ReadModels;

/// <summary>The test body failed under one or more storage layouts (#2774); each failure is kept by its layout.</summary>
/// <docs>operations/testing/read-model-sql#the-storage-layout-matrix</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/StorageLayoutMatrixTests.cs</tests>
public sealed class StorageLayoutMatrixException : Exception {
  /// <summary>Creates the exception with no failures.</summary>
  public StorageLayoutMatrixException() { }

  /// <summary>Creates the exception with a message and no failures.</summary>
  /// <param name="message">The message.</param>
  public StorageLayoutMatrixException(string message) : base(message) { }

  /// <summary>Creates the exception with a message and its cause, and no failures.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public StorageLayoutMatrixException(string message, Exception innerException) : base(message, innerException) { }

  /// <summary>Creates the exception over the failures, in the order the layouts ran.</summary>
  /// <param name="failures">Each failing layout with what the body threw.</param>
  public StorageLayoutMatrixException(IReadOnlyList<KeyValuePair<StorageLayout, Exception>> failures)
    : base(_message(failures), failures.Count > 0 ? failures[0].Value : null) {
    Failures = failures;
    Layouts = [.. failures.Select(f => f.Key)];
  }

  /// <summary>Each failing layout with what the body threw, in the order the layouts ran.</summary>
  public IReadOnlyList<KeyValuePair<StorageLayout, Exception>> Failures { get; } = [];

  /// <summary>The failing layouts, in the order they ran.</summary>
  public IReadOnlyList<StorageLayout> Layouts { get; } = [];

  private static string _message(IReadOnlyList<KeyValuePair<StorageLayout, Exception>> failures) {
    ArgumentNullException.ThrowIfNull(failures);
    return "The test body failed under "
      + string.Join(", ", failures.Select(f => f.Key)) + ":"
      + string.Concat(failures.Select(f => $"{Environment.NewLine}  {f.Key}: {f.Value.Message}"));
  }
}
