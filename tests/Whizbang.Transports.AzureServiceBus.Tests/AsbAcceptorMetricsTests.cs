// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707 // Test method names can contain underscores

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;

namespace Whizbang.Transports.AzureServiceBus.Tests;

/// <summary>
/// The orphaned-receiver metrics (issue #2654): constructed with the framework's meter factory,
/// named in the turnkey meter list, and registered by the transport's own service registration so
/// a host exports them without wiring anything.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.AzureServiceBus/AsbAcceptorMetrics.cs</code-under-test>
public class AsbAcceptorMetricsTests {
  private const string FAKE_CONNECTION_STRING =
    "Endpoint=sb://unit-test.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=dGVzdA==";

  [Test]
  public async Task Constructor_NullMetrics_ThrowsAsync() {
    await Assert.That(() => new AsbAcceptorMetrics(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TurnkeyList_CarriesTheMeterName_MatchingTheOwningConstantAsync() {
    await Assert.That(WhizbangMeters.All.Count(n => n == AsbAcceptorMetrics.METER_NAME)).IsEqualTo(1)
      .Because("a consumer wiring AddMeter(WhizbangMeters.All) must export the orphaned-receiver gauge without a hand-list");
  }

  [Test]
  public async Task AddAzureServiceBusTransport_RegistersTheMetricsAsync() {
    var services = new ServiceCollection();

    services.AddAzureServiceBusTransport(FAKE_CONNECTION_STRING);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetService<AsbAcceptorMetrics>()).IsNotNull()
      .Because("the transport factory hands every transport the registration's metrics, so the gauge is on by default");
  }
}
