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

  /// <summary>
  /// When set, only keys created before this time match (#3009): how a retention sweep selects the keys older than its
  /// period. It narrows the axes and is never one itself: a selector that sets nothing else is still open, and refused.
  /// The key store applies it, since only the store knows when a key was created; <see cref="Matches"/> does not.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#retention</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
  public DateTimeOffset? CreatedBefore { get; init; }

  /// <summary>
  /// Why the erasure this selector is given to runs (#3009); <see cref="SubjectErasureOrigin.OnDemand"/> unless a
  /// scheduled erasure or a retention sweep says otherwise. The key store records it in its erasure feed, so every
  /// service's audit tombstone and the meters name it. It is no part of which keys match.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
  public SubjectErasureOrigin Origin { get; init; }

  /// <summary>Whether no axis is constrained.</summary>
  public bool IsOpen => Subjects is null && Classes is null && Purposes is null;

  /// <summary>
  /// How wide the selection is (#3009), read from its shape: one subject alone, one subject's class, one subject's
  /// purpose of a class, or anything wider, which includes any selection with an age bound.
  /// </summary>
  /// <docs>operations/observability/metrics#subject-data-protection</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
  public SubjectErasureLevel Level {
    get {
      if (Subjects?.Count != 1 || CreatedBefore is not null) {
        return SubjectErasureLevel.Selector;
      }
      if (Classes is null) {
        return Purposes is null ? SubjectErasureLevel.Subject : SubjectErasureLevel.Selector;
      }
      if (Classes.Count != 1) {
        return SubjectErasureLevel.Selector;
      }
      if (Purposes is null) {
        return SubjectErasureLevel.Class;
      }
      return Purposes.Count == 1 ? SubjectErasureLevel.Purpose : SubjectErasureLevel.Selector;
    }
  }

  /// <summary>Whether <paramref name="key"/> is one this selector matches.</summary>
  /// <param name="key">The key reference.</param>
  /// <returns>Whether every constrained axis holds the key's value.</returns>
  public bool Matches(SubjectKeyRef key) =>
    Subjects?.Contains(key.Subject) != false
    && Classes?.Contains(key.DataClass, StringComparer.Ordinal) != false
    && Purposes?.Any(purpose => string.Equals(string.IsNullOrEmpty(purpose) ? null : purpose, key.Purpose, StringComparison.Ordinal)) != false;

  /// <summary>Throws when the selector is fully open: the guard every destroy runs first.</summary>
  /// <exception cref="ArgumentException">No axis is constrained.</exception>
  public void ThrowIfOpen() {
    if (IsOpen) {
      throw new ArgumentException(
        "A key selector must constrain at least one of subjects, classes or purposes: an open selector would match every key.");
    }
  }

  /// <summary>A selector for every key of one subject.</summary>
  /// <param name="subject">The subject.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForSubject(Guid subject) => new() { Subjects = [subject] };

  /// <summary>A selector for every key of one subject within one class, every purpose included.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForClass(Guid subject, string dataClass) => new() { Subjects = [subject], Classes = [dataClass] };

  /// <summary>A selector for one subject's key for one class and purpose.</summary>
  /// <param name="subject">The subject.</param>
  /// <param name="dataClass">The class.</param>
  /// <param name="purpose">The purpose, or <see langword="null"/> for the class's default key.</param>
  /// <returns>The selector.</returns>
  public static SubjectKeySelector ForPurpose(Guid subject, string dataClass, string? purpose) =>
    new() { Subjects = [subject], Classes = [dataClass], Purposes = [purpose] };
}
