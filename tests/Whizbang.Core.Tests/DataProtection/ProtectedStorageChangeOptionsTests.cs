// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// #3298: how often a running instance reconciles the stored forms of protected perspective members, and how long a
/// rebuild that ended without settling waits before another is queued, read from
/// <c>Whizbang:DataProtection:StorageChange</c>. A service that sets nothing keeps 30 seconds and 5 minutes; a value that
/// is not a positive time span fails start with an error that names the setting.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/ProtectedStorageChangeOptions.cs</code-under-test>
public class ProtectedStorageChangeOptionsTests {
  private const string CHECK_INTERVAL = "Whizbang:DataProtection:StorageChange:CheckInterval";
  private const string RETRY_AFTER = "Whizbang:DataProtection:StorageChange:RetryAfter";

  [Test]
  public async Task Read_WithNothingSet_KeepsThirtySecondsAndFiveMinutesAsync() {
    var withoutConfiguration = ProtectedStorageChangeOptions.Read(null);
    var withAnEmptyOne = ProtectedStorageChangeOptions.Read(_config());
    var constructed = new ProtectedStorageChangeOptions();

    foreach (var options in new[] { withoutConfiguration, withAnEmptyOne, constructed }) {
      await Assert.That(options.CheckInterval).IsEqualTo(TimeSpan.FromSeconds(30));
      await Assert.That(options.RetryAfter).IsEqualTo(TimeSpan.FromMinutes(5));
    }
    await Assert.That(ProtectedStorageChangeOptions.SECTION).IsEqualTo("Whizbang:DataProtection:StorageChange");
  }

  [Test]
  public async Task Read_TakesEachValueConfiguredAsync() {
    var options = ProtectedStorageChangeOptions.Read(_config((CHECK_INTERVAL, "00:00:07"), (RETRY_AFTER, "02:00:00")));

    await Assert.That(options.CheckInterval).IsEqualTo(TimeSpan.FromSeconds(7));
    await Assert.That(options.RetryAfter).IsEqualTo(TimeSpan.FromHours(2));
  }

  [Test]
  [Arguments(CHECK_INTERVAL, "00:00:00")]
  [Arguments(CHECK_INTERVAL, "-00:00:01")]
  [Arguments(CHECK_INTERVAL, "soon")]
  [Arguments(RETRY_AFTER, "00:00:00")]
  [Arguments(RETRY_AFTER, "-00:05:00")]
  [Arguments(RETRY_AFTER, "later")]
  public async Task Read_AValueThatIsNotAPositiveTimeSpan_FailsNamingTheSettingAsync(string key, string value) {
    await Assert.That(() => ProtectedStorageChangeOptions.Read(_config((key, value))))
      .Throws<InvalidOperationException>().WithMessageContaining(key).And.WithMessageContaining($"'{value}'");
  }

  [Test]
  public async Task Validate_RefusesAValueSetInCodeThatIsNotPositive_NamingTheSetting_AndPassesTheDefaultsAsync() {
    var defaults = new ProtectedStorageChangeOptions();

    await Assert.That(defaults.Validate()).IsSameReferenceAs(defaults);
    await Assert.That(() => new ProtectedStorageChangeOptions { CheckInterval = TimeSpan.Zero }.Validate())
      .Throws<InvalidOperationException>().WithMessageContaining(CHECK_INTERVAL);
    await Assert.That(() => new ProtectedStorageChangeOptions { RetryAfter = TimeSpan.FromSeconds(-1) }.Validate())
      .Throws<InvalidOperationException>().WithMessageContaining(RETRY_AFTER);
  }

  private static IConfiguration _config(params (string Key, string Value)[] pairs) =>
    new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))).Build();
}
