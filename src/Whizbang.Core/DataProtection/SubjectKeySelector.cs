// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Narrows a bulk key operation on any axis: these subjects, these classes, these purposes, or any combination. A
/// <see langword="null"/> axis matches every value on it. A destroy refuses a fully open selector, so erasing everyone is
/// never an accident.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#bulk-operations</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
public sealed record SubjectKeySelector {
  /// <summary>The subjects to match, or <see langword="null"/> for every subject.</summary>
  public IReadOnlyCollection<Guid>? Subjects { get; init; }

  /// <summary>The data classes to match, or <see langword="null"/> for every class.</summary>
  public IReadOnlyCollection<string>? Classes { get; init; }

  /// <summary>
  /// The purposes to match, or <see langword="null"/> for every purpose. A <see langword="null"/> entry (or an empty one)
  /// matches a class's default key.
  /// </summary>
  public IReadOnlyCollection<string?>? Purposes { get; init; }

  /// <summary>Whether no axis is constrained.</summary>
  public bool IsOpen => throw new NotImplementedException();

  /// <summary>Whether <paramref name="key"/> is one this selector matches.</summary>
  /// <param name="key">The key reference.</param>
  /// <returns>Whether every constrained axis holds the key's value.</returns>
  public bool Matches(SubjectKeyRef key) => throw new NotImplementedException();

  /// <summary>Throws when the selector is fully open: the guard every destroy runs first.</summary>
  /// <exception cref="ArgumentException">No axis is constrained.</exception>
  public void ThrowIfOpen() => throw new NotImplementedException();

  /// <summary>A selector for every key of one subject.</summary>
  /// <param name="subject">The subject.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForSubject(Guid subject) => throw new NotImplementedException();

  /// <summary>A selector for every key of one subject within one class, every purpose included.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForClass(Guid subject, string dataClass) => throw new NotImplementedException();

  /// <summary>A selector for one subject's key for one class and purpose.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="purpose">The purpose, or <see langword="null"/> for the class's default key.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForPurpose(Guid subject, string dataClass, string? purpose) => throw new NotImplementedException();
}
