// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2910: the lane sizes bind from <c>Whizbang:ConnectionLanes</c> with turn-key defaults (signal 3: at most three direct
/// connections an instance; coordination 2 and probe 1 through the pooled entry; the stamper's one direct connection on
/// the stamper role holder only; maintenance 2 on the maintainer only, recycled after heavy work and at 600 seconds), and
/// a value outside its range is refused naming its key.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/ConnectionLaneOptions.cs</code-under-test>
[Category("Shard1")]
public class ConnectionLaneOptionsTests {
  private static ConnectionLaneOptions _bound(params (string Key, string Value)[] values) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
      .Build());
    ConnectionLaneRegistration.AddLaneOptions(services);
    return services.BuildServiceProvider().GetRequiredService<IOptions<ConnectionLaneOptions>>().Value;
  }

  [Test]
  public async Task TheDefaults_AreSmallAndBoundedAsync() {
    var options = _bound();

    await Assert.That(options.SignalSize).IsEqualTo(3);
    await Assert.That(options.CoordinationSize).IsEqualTo(2);
    await Assert.That(options.ProbeSize).IsEqualTo(1);
    await Assert.That(options.MaxDirectConnections).IsEqualTo(3)
      .Because("only the signal lane is direct on every instance; coordination and probes go through the pooler");
    await Assert.That(options.MaxPooledConnections).IsEqualTo(3);
    await Assert.That(options.MaintenanceSize).IsEqualTo(2);
    await Assert.That(options.RecycleAfterHeavyCycle).IsTrue();
    await Assert.That(options.MaxLifetimeSeconds).IsEqualTo(600);
    await Assert.That(options.MaxDirectConnectionsOnMaintainer).IsEqualTo(5);
    await Assert.That(options.MaxDirectConnectionsOnStamper).IsEqualTo(4);
    await Assert.That(options.PooledIdleLifetimeSeconds).IsEqualTo(1800);
    await Assert.That(options.PooledMinPoolSize).IsEqualTo(1);
    await Assert.That(options.RecycleSettings).IsEqualTo(Whizbang.Core.Workers.LaneConnectionRecycleSettings.Default);
  }

  [Test]
  public async Task TheMaintenanceLane_BindsFromItsKeysAsync() {
    var options = _bound(
      ("Whizbang:ConnectionLanes:MaintenanceSize", "4"),
      ("Whizbang:ConnectionLanes:RecycleAfterHeavyCycle", "false"),
      ("Whizbang:ConnectionLanes:MaxLifetimeSeconds", "0"));

    await Assert.That(options.MaintenanceSize).IsEqualTo(4);
    await Assert.That(options.RecycleAfterHeavyCycle).IsFalse();
    await Assert.That(options.MaxLifetimeSeconds).IsEqualTo(0);
    await Assert.That(options.MaxDirectConnectionsOnMaintainer).IsEqualTo(7);
    await Assert.That(options.RecycleSettings).IsEqualTo(new Whizbang.Core.Workers.LaneConnectionRecycleSettings(false, TimeSpan.Zero));
  }

  [Test]
  public async Task AMaintenanceValueThatDoesNotParse_KeepsTheDefaultAsync() {
    var options = _bound(
      ("Whizbang:ConnectionLanes:MaintenanceSize", "two"),
      ("Whizbang:ConnectionLanes:RecycleAfterHeavyCycle", "sometimes"),
      ("Whizbang:ConnectionLanes:MaxLifetimeSeconds", "10m"));

    await Assert.That(options.MaintenanceSize).IsEqualTo(2);
    await Assert.That(options.RecycleAfterHeavyCycle).IsTrue();
    await Assert.That(options.MaxLifetimeSeconds).IsEqualTo(600);
  }

  [Test]
  public async Task ANegativeLifetime_IsRefusedNamingItsKeyAsync() {
    var failure = await Assert.That(() => _bound(("Whizbang:ConnectionLanes:MaxLifetimeSeconds", "-1"))).Throws<OptionsValidationException>();

    await Assert.That(failure!.Message).Contains("Whizbang:ConnectionLanes:MaxLifetimeSeconds must be 0 (no cap) or more seconds; it is -1.");
  }

  [Test]
  public async Task EachSize_BindsFromItsKeyAsync() {
    var options = _bound(
      ("Whizbang:ConnectionLanes:SignalSize", "2"),
      ("Whizbang:ConnectionLanes:CoordinationSize", "5"),
      ("Whizbang:ConnectionLanes:ProbeSize", "2"));

    await Assert.That(options.SignalSize).IsEqualTo(2);
    await Assert.That(options.CoordinationSize).IsEqualTo(5);
    await Assert.That(options.ProbeSize).IsEqualTo(2);
    await Assert.That(options.MaxDirectConnections).IsEqualTo(2);
    await Assert.That(options.MaxPooledConnections).IsEqualTo(7);
  }

  [Test]
  public async Task AValueThatIsNotANumber_KeepsTheDefaultAsync() {
    var options = _bound(
      ("Whizbang:ConnectionLanes:SignalSize", "many"),
      ("Whizbang:ConnectionLanes:CoordinationSize", ""),
      ("Whizbang:ConnectionLanes:ProbeSize", "1.5"));

    await Assert.That(options.MaxDirectConnections).IsEqualTo(3);
    await Assert.That(options.MaxPooledConnections).IsEqualTo(3);
  }

  [Test]
  [Arguments("SignalSize", "1", "between 2 and 16")]
  [Arguments("SignalSize", "17", "between 2 and 16")]
  [Arguments("CoordinationSize", "0", "between 1 and 16")]
  [Arguments("CoordinationSize", "17", "between 1 and 16")]
  [Arguments("ProbeSize", "0", "between 1 and 16")]
  [Arguments("ProbeSize", "17", "between 1 and 16")]
  [Arguments("MaintenanceSize", "0", "between 1 and 8")]
  [Arguments("PooledIdleLifetimeSeconds", "9", "between 10 and 86400")]
  [Arguments("PooledIdleLifetimeSeconds", "86401", "between 10 and 86400")]
  [Arguments("PooledMinPoolSize", "-1", "between 0 and 16")]
  [Arguments("PooledMinPoolSize", "17", "between 0 and 16")]
  [Arguments("MaintenanceSize", "9", "between 1 and 8")]
  public async Task ASizeOutsideItsRange_IsRefusedNamingItsKeyAsync(string key, string value, string rule) {
    var failure = await Assert.That(() => _bound(($"Whizbang:ConnectionLanes:{key}", value))).Throws<OptionsValidationException>();

    await Assert.That(failure!.Message).Contains($"Whizbang:ConnectionLanes:{key} must be {rule}; it is {value}.");
  }

  [Test]
  [Arguments(2, 1, 1, 1)]
  [Arguments(16, 16, 16, 8)]
  public async Task TheEdgesOfEachRange_AreAcceptedAsync(int signal, int coordination, int probe, int maintenance) {
    var result = new ConnectionLaneOptionsValidator().Validate(null,
      new ConnectionLaneOptions { SignalSize = signal, CoordinationSize = coordination, ProbeSize = probe, MaintenanceSize = maintenance });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  public async Task ThePooledSettings_BindFromTheirKeys_AndAnUnreadableOneKeepsItsDefaultAsync() {
    var options = _bound(("Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds", "3600"), ("Whizbang:ConnectionLanes:PooledMinPoolSize", "0"));
    var unreadable = _bound(("Whizbang:ConnectionLanes:PooledIdleLifetimeSeconds", "long"), ("Whizbang:ConnectionLanes:PooledMinPoolSize", "few"));

    await Assert.That(options.PooledIdleLifetimeSeconds).IsEqualTo(3600);
    await Assert.That(options.PooledMinPoolSize).IsEqualTo(0);
    await Assert.That(unreadable.PooledIdleLifetimeSeconds).IsEqualTo(1800);
    await Assert.That(unreadable.PooledMinPoolSize).IsEqualTo(1);
  }

  [Test]
  public async Task TheValidator_RejectsNoOptionsAsync() {
    await Assert.That(() => new ConnectionLaneOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();
  }
}
