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
/// #2910: the lane sizes bind from <c>Whizbang:ConnectionLanes</c> with turn-key defaults (signal 3, coordination 3,
/// probe 1: at most seven direct connections), and a size outside its range is refused naming its key.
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
    await Assert.That(options.CoordinationSize).IsEqualTo(3);
    await Assert.That(options.ProbeSize).IsEqualTo(1);
    await Assert.That(options.MaxDirectConnections).IsEqualTo(7);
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
    await Assert.That(options.MaxDirectConnections).IsEqualTo(9);
  }

  [Test]
  public async Task AValueThatIsNotANumber_KeepsTheDefaultAsync() {
    var options = _bound(
      ("Whizbang:ConnectionLanes:SignalSize", "many"),
      ("Whizbang:ConnectionLanes:CoordinationSize", ""),
      ("Whizbang:ConnectionLanes:ProbeSize", "1.5"));

    await Assert.That(options.MaxDirectConnections).IsEqualTo(7);
  }

  [Test]
  [Arguments("SignalSize", "1", "between 2 and 16")]
  [Arguments("SignalSize", "17", "between 2 and 16")]
  [Arguments("CoordinationSize", "1", "between 2 and 16")]
  [Arguments("CoordinationSize", "17", "between 2 and 16")]
  [Arguments("ProbeSize", "0", "between 1 and 16")]
  [Arguments("ProbeSize", "17", "between 1 and 16")]
  public async Task ASizeOutsideItsRange_IsRefusedNamingItsKeyAsync(string key, string value, string rule) {
    var failure = await Assert.That(() => _bound(($"Whizbang:ConnectionLanes:{key}", value))).Throws<OptionsValidationException>();

    await Assert.That(failure!.Message).Contains($"Whizbang:ConnectionLanes:{key} must be {rule}; it is {value}.");
  }

  [Test]
  [Arguments(2, 2, 1)]
  [Arguments(16, 16, 16)]
  public async Task TheEdgesOfEachRange_AreAcceptedAsync(int signal, int coordination, int probe) {
    var result = new ConnectionLaneOptionsValidator().Validate(null,
      new ConnectionLaneOptions { SignalSize = signal, CoordinationSize = coordination, ProbeSize = probe });

    await Assert.That(result.Succeeded).IsTrue();
  }

  [Test]
  public async Task TheValidator_RejectsNoOptionsAsync() {
    await Assert.That(() => new ConnectionLaneOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();
  }
}
