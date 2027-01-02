// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Health;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>#2988: every timing of the datastore watch is a setting with a default, and one it could not honor is refused.</summary>
/// <code-under-test>src/Whizbang.Core/OperatingMode/DatastoreConnection.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#settings</docs>
[Category("OperatingMode")]
public class DatastoreConnectionOptionsTests {
  private static ServiceProvider _host(Dictionary<string, string?> settings, WhizbangHealthOptions? health = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    if (health is not null) {
      services.AddSingleton(health);
      services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
    }
    services.AddWhizbangOperatingState();
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Defaults_AreTheDocumentedOnesAsync() {
    var options = new DatastoreConnectionOptions();

    await Assert.That(options.Enabled).IsTrue();
    await Assert.That(options.ProbeInterval).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.RetryInterval).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.ProbeTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.MinProbeSpacing).IsEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(options.UnansweredProbes).IsEqualTo(3);
    await Assert.That(options.FaultWindow).IsNull();
    await Assert.That(new DatastoreConnectionOptionsValidator().Validate(null, options).Succeeded).IsTrue();
  }

  [Test]
  public async Task EverySetting_BindsFromItsKeyAsync() {
    await using var host = _host(new() {
      ["Whizbang:DatastoreConnection:Enabled"] = "false",
      ["Whizbang:DatastoreConnection:ProbeInterval"] = "00:00:02",
      ["Whizbang:DatastoreConnection:RetryInterval"] = "00:00:03",
      ["Whizbang:DatastoreConnection:ProbeTimeout"] = "00:00:04",
      ["Whizbang:DatastoreConnection:MinProbeSpacing"] = "00:00:00",
      ["Whizbang:DatastoreConnection:UnansweredProbes"] = "7",
      ["Whizbang:DatastoreConnection:FaultWindow"] = "00:01:00",
    });

    var options = host.GetRequiredService<IOptions<DatastoreConnectionOptions>>().Value;

    await Assert.That(options.Enabled).IsFalse();
    await Assert.That(options.ProbeInterval).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(options.RetryInterval).IsEqualTo(TimeSpan.FromSeconds(3));
    await Assert.That(options.ProbeTimeout).IsEqualTo(TimeSpan.FromSeconds(4));
    await Assert.That(options.MinProbeSpacing).IsEqualTo(TimeSpan.Zero);
    await Assert.That(options.UnansweredProbes).IsEqualTo(7);
    await Assert.That(host.GetRequiredService<DatastoreConnectionMonitor>().FaultWindow).IsEqualTo(TimeSpan.FromMinutes(1));
  }

  [Test]
  public async Task TheFaultWindow_IsTheHealthChecksWindow_UnlessSetAsync() {
    await using var plain = _host([]);
    await using var health = _host([], new WhizbangHealthOptions { FaultAfter = TimeSpan.FromSeconds(90) });

    await Assert.That(plain.GetRequiredService<DatastoreConnectionMonitor>().FaultWindow).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(health.GetRequiredService<DatastoreConnectionMonitor>().FaultWindow).IsEqualTo(TimeSpan.FromSeconds(90));
  }

  [Test]
  public async Task ASettingThatCannotBeHonored_IsRefused_NamingItsKeyAsync() {
    var result = new DatastoreConnectionOptionsValidator().Validate(null, new DatastoreConnectionOptions {
      ProbeInterval = TimeSpan.Zero,
      RetryInterval = TimeSpan.Zero,
      ProbeTimeout = TimeSpan.FromSeconds(-1),
      MinProbeSpacing = TimeSpan.FromSeconds(-1),
      UnansweredProbes = 0,
      FaultWindow = TimeSpan.FromSeconds(-1),
    });

    List<string> failures = [.. result.Failures ?? []];
    await Assert.That(failures).Count().IsEqualTo(6);
    foreach (var key in new[] { "ProbeInterval", "RetryInterval", "ProbeTimeout", "MinProbeSpacing", "UnansweredProbes", "FaultWindow" }) {
      await Assert.That(failures.Any(f => f.StartsWith("Whizbang:DatastoreConnection:" + key + " must", StringComparison.Ordinal))).IsTrue();
    }
    await Assert.That(() => new DatastoreConnectionOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();
  }
}
