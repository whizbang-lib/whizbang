// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// One retention policy (#3009): the keys of <see cref="DataClass"/> and <see cref="Purpose"/> are erased once they are
/// older than <see cref="Period"/>, whichever subject they belong to.
/// </summary>
/// <remarks>
/// A key's age runs from its creation: the first time data of that class and purpose was written for the subject. Erasing
/// the key erases everything sealed under it; data written afterwards gets a new key, whose age starts then.
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public sealed record SubjectRetentionPolicy {
  /// <summary>Creates a policy.</summary>
  /// <param name="dataClass">The data class; never empty.</param>
  /// <param name="purpose">The purpose, or <see langword="null"/> (or empty) for the class's default key: the members that
  /// name no purpose. A purpose's keys are covered only by a policy that names the purpose.</param>
  /// <param name="period">How long a key is kept; positive.</param>
  /// <exception cref="ArgumentException"><paramref name="dataClass"/> is null or empty.</exception>
  /// <exception cref="ArgumentOutOfRangeException"><paramref name="period"/> is not positive.</exception>
  public SubjectRetentionPolicy(string dataClass, string? purpose, TimeSpan period) {
    ArgumentException.ThrowIfNullOrEmpty(dataClass);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(period, TimeSpan.Zero);
    DataClass = dataClass;
    Purpose = string.IsNullOrEmpty(purpose) ? null : purpose;
    Period = period;
  }

  /// <summary>The data class.</summary>
  public string DataClass { get; }

  /// <summary>The purpose, or <see langword="null"/> for the class's default key.</summary>
  public string? Purpose { get; }

  /// <summary>How long a key is kept.</summary>
  public TimeSpan Period { get; }
}

/// <summary>
/// Retention settings of subject-scoped data protection, bound from <c>Whizbang:DataProtection:Retention</c> (#3009):
/// the policies, how often the sweep runs and how many keys one bulk erasure takes. Policies set in code
/// (<c>AddWhizbangSubjectRetention</c>) are added to the configured ones. With no policy, nothing is swept.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public sealed class SubjectRetentionOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection:Retention";

  /// <summary>
  /// How often the sweep runs (<c>Whizbang:DataProtection:Retention:SweepInterval</c>, default 1 hour). It bounds how
  /// long past its period a key is kept.
  /// </summary>
  public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(1);

  /// <summary>
  /// How many keys one bulk erasure of a sweep takes (<c>Whizbang:DataProtection:Retention:BatchSize</c>, default 500).
  /// Each batch is one entry in the erasure feed, so it bounds the work of one cascade in every service.
  /// </summary>
  public int BatchSize { get; set; } = 500;

  /// <summary>
  /// The policies (<c>Whizbang:DataProtection:Retention:Policies:{n}:DataClass</c>, <c>Purpose</c> and <c>Period</c>),
  /// at most one per (data class, purpose).
  /// </summary>
  public IList<SubjectRetentionPolicy> Policies { get; } = [];

  /// <summary>Checks the settings: a positive interval and batch size, and one policy per (data class, purpose).</summary>
  /// <exception cref="InvalidOperationException">A setting is not positive, or two policies cover the same keys.</exception>
  /// <returns>These options.</returns>
  public SubjectRetentionOptions Validate() {
    if (SweepInterval <= TimeSpan.Zero) {
      throw new InvalidOperationException($"{SWEEP_INTERVAL_KEY} is '{SweepInterval}', which is not a positive time span.");
    }
    if (BatchSize <= 0) {
      throw new InvalidOperationException($"{BATCH_SIZE_KEY} is '{BatchSize}', which is not a positive count.");
    }
    var twice = Policies.GroupBy(static p => (p.DataClass, p.Purpose)).FirstOrDefault(static g => g.Count() > 1);
    if (twice is not null) {
      throw new InvalidOperationException(
        $"{SECTION} has more than one retention policy for data class '{twice.Key.DataClass}' and purpose "
        + $"'{twice.Key.Purpose}': a key has one retention period, so give each (data class, purpose) one policy.");
    }
    return this;
  }

  /// <summary>The options <paramref name="configuration"/> sets, the defaults for what it leaves out.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <returns>The options, not yet validated as a whole.</returns>
  /// <exception cref="InvalidOperationException">A value is not a positive time span or count, or a policy names no class.</exception>
  public static SubjectRetentionOptions Read(IConfiguration? configuration) {
    var options = new SubjectRetentionOptions();
    if (configuration is null) {
      return options;
    }
    if (configuration[SWEEP_INTERVAL_KEY] is { } interval) {
      options.SweepInterval = TimeSpan.TryParse(interval, CultureInfo.InvariantCulture, out var parsed) && parsed > TimeSpan.Zero
        ? parsed
        : throw new InvalidOperationException($"{SWEEP_INTERVAL_KEY} is '{interval}', which is not a positive time span.");
    }
    if (configuration[BATCH_SIZE_KEY] is { } batch) {
      options.BatchSize = int.TryParse(batch, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size > 0
        ? size
        : throw new InvalidOperationException($"{BATCH_SIZE_KEY} is '{batch}', which is not a positive count.");
    }
    foreach (var policy in configuration.GetSection(POLICIES_KEY).GetChildren()) {
      var dataClass = policy[nameof(SubjectRetentionPolicy.DataClass)];
      var period = policy[nameof(SubjectRetentionPolicy.Period)];
      if (string.IsNullOrEmpty(dataClass)) {
        throw new InvalidOperationException($"{policy.Path} names no {nameof(SubjectRetentionPolicy.DataClass)}: a retention policy covers one data class.");
      }
      if (!TimeSpan.TryParse(period, CultureInfo.InvariantCulture, out var kept) || kept <= TimeSpan.Zero) {
        throw new InvalidOperationException(
          $"{policy.Path}:{nameof(SubjectRetentionPolicy.Period)} is '{period}', which is not a positive time span (for example 30.00:00:00 for 30 days).");
      }
      options.Policies.Add(new SubjectRetentionPolicy(dataClass, policy[nameof(SubjectRetentionPolicy.Purpose)], kept));
    }
    return options;
  }

  private const string SWEEP_INTERVAL_KEY = SECTION + ":" + nameof(SweepInterval);
  private const string BATCH_SIZE_KEY = SECTION + ":" + nameof(BatchSize);
  private const string POLICIES_KEY = SECTION + ":" + nameof(Policies);
}
