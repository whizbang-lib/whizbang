// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Why an erasure ran (#3009): asked for directly, fired by a schedule, or swept by a retention policy. It travels on the
/// selector, so the key store's erasure feed, every service's audit tombstone and the meters all record the same answer.
/// It says why, never which keys: it is no part of what a selector matches.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
public enum SubjectErasureOrigin {
  /// <summary>Asked for through <see cref="ISubjectEraser"/> (or the key store) directly.</summary>
  OnDemand = 0,

  /// <summary>Fired by a scheduled erasure (<see cref="ISubjectErasureScheduler"/>).</summary>
  Scheduled = 1,

  /// <summary>Swept by a retention policy (<see cref="ISubjectRetentionSweeper"/>).</summary>
  Retention = 2,
}

/// <summary>
/// How wide an erasure is (#3009), read from its selector's shape: one subject, one class of one subject, one purpose of
/// one class of one subject, or anything wider (several subjects, a class or purpose across subjects, an age bound).
/// </summary>
/// <docs>operations/observability/metrics#subject-data-protection</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
public enum SubjectErasureLevel {
  /// <summary>Every key of one subject.</summary>
  Subject = 0,

  /// <summary>Every key of one class of one subject.</summary>
  Class = 1,

  /// <summary>One purpose key of one class of one subject.</summary>
  Purpose = 2,

  /// <summary>A bulk selection.</summary>
  Selector = 3,
}

/// <summary>
/// The one stored name of each <see cref="SubjectErasureOrigin"/> (#3009): what the erasure feed, the audit tombstone
/// and the meters' <c>origin</c> tag hold.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#scheduled-erasure</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeySelectorTests.cs</tests>
public static class SubjectErasureOrigins {
#pragma warning disable CA1707 // Repo style: public const fields are ALL_CAPS_SNAKE per editorconfig.
  /// <summary>The stored name of <see cref="SubjectErasureOrigin.OnDemand"/>.</summary>
  public const string ON_DEMAND = "on_demand";

  /// <summary>The stored name of <see cref="SubjectErasureOrigin.Scheduled"/>.</summary>
  public const string SCHEDULED = "scheduled";

  /// <summary>The stored name of <see cref="SubjectErasureOrigin.Retention"/>.</summary>
  public const string RETENTION = "retention";
#pragma warning restore CA1707

  /// <summary>The stored name of <paramref name="origin"/>.</summary>
  /// <param name="origin">The origin.</param>
  /// <returns>The name.</returns>
  public static string NameOf(SubjectErasureOrigin origin) => origin switch {
    SubjectErasureOrigin.Scheduled => SCHEDULED,
    SubjectErasureOrigin.Retention => RETENTION,
    _ => ON_DEMAND,
  };

  /// <summary>
  /// The origin stored as <paramref name="name"/>. A name this release does not know (written by a later one during a
  /// rolling deployment), or none (an entry written before origins were recorded), reads as
  /// <see cref="SubjectErasureOrigin.OnDemand"/>: the origin is a label, and the erasure is applied the same way.
  /// </summary>
  /// <param name="name">The stored name, or <see langword="null"/>.</param>
  /// <returns>The origin.</returns>
  public static SubjectErasureOrigin Parse(string? name) => name switch {
    SCHEDULED => SubjectErasureOrigin.Scheduled,
    RETENTION => SubjectErasureOrigin.Retention,
    _ => SubjectErasureOrigin.OnDemand,
  };
}
