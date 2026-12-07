// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Identifies one subject key: the subject, the data class and the purpose. Keys are independent per triple, so destroying
/// one never leaves another derivable. A <see langword="null"/> purpose is the class's default key; an empty purpose is
/// read as none.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#subject-keys</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyRefTests.cs</tests>
public readonly record struct SubjectKeyRef {
  /// <summary>Creates a key reference.</summary>
  /// <param name="subject">The subject the key belongs to.</param>
  /// <param name="dataClass">The data class (<see cref="Attributes.DataClass"/> or a class of your own); never empty.</param>
  /// <param name="purpose">The purpose, or <see langword="null"/> (or empty) for the class's default key.</param>
  /// <exception cref="ArgumentException"><paramref name="dataClass"/> is null or empty.</exception>
  public SubjectKeyRef(Guid subject, string dataClass, string? purpose = null) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    Subject = subject;
    DataClass = dataClass;
    Purpose = string.IsNullOrEmpty(purpose) ? null : purpose;
  }

  /// <summary>The subject the key belongs to.</summary>
  public Guid Subject { get; }

  /// <summary>The data class.</summary>
  public string DataClass { get; }

  /// <summary>The purpose, or <see langword="null"/> for the class's default key.</summary>
  public string? Purpose { get; }
}
