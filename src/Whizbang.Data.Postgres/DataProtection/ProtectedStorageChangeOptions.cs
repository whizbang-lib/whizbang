// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// The timings of the rebuild that follows a change to how a protected perspective member is stored (#3186), bound from
/// <c>Whizbang:DataProtection:StorageChange</c> by both Postgres drivers (#3298). A service that sets nothing checks every
/// 30 seconds and queues an unfinished rebuild again after 5 minutes.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageChangeOptionsTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs</tests>
public sealed class ProtectedStorageChangeOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:DataProtection:StorageChange";

  /// <summary>
  /// How often a running instance reconciles the stored forms of protected members again
  /// (<c>Whizbang:DataProtection:StorageChange:CheckInterval</c>, default 30 seconds). It bounds how long a rebuild that
  /// waited for a mixed fleet waits after the last instance writing another form is gone, and how long an instance keeps
  /// querying a member in the database after another instance recorded a change toward ciphertext.
  /// </summary>
  public TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// How long a rebuild that ended without settling waits before another is queued
  /// (<c>Whizbang:DataProtection:StorageChange:RetryAfter</c>, default 5 minutes), measured on the database's clock from
  /// when the last one was queued or finished, whichever is later.
  /// </summary>
  public TimeSpan RetryAfter { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>Checks the settings: each is a positive time span.</summary>
  /// <returns>These options.</returns>
  /// <exception cref="InvalidOperationException">A setting is zero or negative; the message names it.</exception>
  public ProtectedStorageChangeOptions Validate() {
    _positive(CHECK_INTERVAL_KEY, CheckInterval);
    _positive(RETRY_AFTER_KEY, RetryAfter);
    return this;
  }

  /// <summary>The options <paramref name="configuration"/> sets, the defaults for what it leaves out, validated.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/> for the defaults.</param>
  /// <returns>The options.</returns>
  /// <exception cref="InvalidOperationException">A value is not a positive time span; the message names the setting.</exception>
  public static ProtectedStorageChangeOptions Read(IConfiguration? configuration) {
    var options = new ProtectedStorageChangeOptions();
    if (configuration?[CHECK_INTERVAL_KEY] is { } interval) {
      options.CheckInterval = _parse(CHECK_INTERVAL_KEY, interval);
    }
    if (configuration?[RETRY_AFTER_KEY] is { } retry) {
      options.RetryAfter = _parse(RETRY_AFTER_KEY, retry);
    }
    return options.Validate();
  }

  private static TimeSpan _parse(string key, string value) =>
    TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var parsed)
      ? parsed
      : throw _notPositive(key, value);

  private static void _positive(string key, TimeSpan value) {
    if (value <= TimeSpan.Zero) {
      throw _notPositive(key, value.ToString("c", CultureInfo.InvariantCulture));
    }
  }

  private static InvalidOperationException _notPositive(string key, string value) =>
    new($"{key} is '{value}', which is not a positive time span (for example 00:00:30 for 30 seconds).");

  private const string CHECK_INTERVAL_KEY = SECTION + ":" + nameof(CheckInterval);
  private const string RETRY_AFTER_KEY = SECTION + ":" + nameof(RetryAfter);
}
