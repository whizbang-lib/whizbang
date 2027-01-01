// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3164: the integrity health report in the logs is on by default, every hour at Warning, bound from
/// <c>Whizbang:StreamIntegrity:HealthLog</c>; an interval that is not positive fails host start naming the key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityHealthLogOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamIntegrityOptionsValidator.cs</code-under-test>
public class IntegrityHealthLogOptionsTests {
  [Test]
  public async Task HealthLog_IsOnByDefault_HourlyAtWarningAsync() {
    var log = new StreamIntegrityOptions().HealthLog;

    await Assert.That(log.Enabled).IsTrue()
      .Because("turnkey: an operator who configures nothing can still tell from the logs whether the data is verified");
    await Assert.That(log.Interval).IsEqualTo(TimeSpan.FromHours(1));
    await Assert.That(log.Level).IsEqualTo(LogLevel.Warning)
      .Because("an unverified pair needs attention, and default filters drop Information");
    await Assert.That(log.DegradedAfter).IsEqualTo(TimeSpan.FromHours(24))
      .Because("#3190: a pair pinned longer than 24 hours degrades the service health check by default");
  }

  [Test]
  public async Task HealthLog_BindsFromItsSectionAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:StreamIntegrity:HealthLog:Enabled"] = "false",
      ["Whizbang:StreamIntegrity:HealthLog:Interval"] = "00:15:00",
      ["Whizbang:StreamIntegrity:HealthLog:Level"] = "Error",
      ["Whizbang:StreamIntegrity:HealthLog:DegradedAfter"] = "02:00:00",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var log = provider.GetRequiredService<IOptions<StreamIntegrityOptions>>().Value.HealthLog;

    await Assert.That(log.Enabled).IsFalse();
    await Assert.That(log.Interval).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(log.Level).IsEqualTo(LogLevel.Error);
    await Assert.That(log.DegradedAfter).IsEqualTo(TimeSpan.FromHours(2));
  }

  [Test]
  public async Task HealthLog_ZeroDegradedAfter_IsValidAndDisablesDegradedCheckAsync() {
    var result = new StreamIntegrityOptionsValidator().Validate(
      null, new StreamIntegrityOptions { HealthLog = { DegradedAfter = TimeSpan.Zero } });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  public async Task HealthLog_NegativeDegradedAfter_FailsNamingTheKeyAsync() {
    var result = new StreamIntegrityOptionsValidator().Validate(
      null, new StreamIntegrityOptions { HealthLog = { DegradedAfter = TimeSpan.FromMinutes(-1) } });

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:HealthLog:DegradedAfter");
  }

  [Test]
  [Arguments(0)]
  [Arguments(-1)]
  public async Task HealthLog_AnIntervalThatIsNotPositive_FailsNamingTheKeyAsync(int minutes) {
    var result = new StreamIntegrityOptionsValidator().Validate(
      null, new StreamIntegrityOptions { HealthLog = { Interval = TimeSpan.FromMinutes(minutes) } });

    await Assert.That(result.Failed).IsTrue()
      .Because("an empty interval would log the full report on every maintenance tick");
    await Assert.That(result.FailureMessage).Contains("Whizbang:StreamIntegrity:HealthLog:Interval");
  }
}
