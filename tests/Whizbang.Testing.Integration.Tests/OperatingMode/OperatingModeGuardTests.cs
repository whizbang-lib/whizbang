// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.OperatingMode;
using Whizbang.Testing.OperatingMode;

namespace Whizbang.Testing.Tests.OperatingMode;

/// <summary>An outbound client an application registers.</summary>
internal interface IGuardMailClient;

/// <summary>Another, reviewed and allowed to leave.</summary>
internal interface IGuardTelemetryExporter;

internal sealed class GuardMailClient : IGuardMailClient;

internal sealed class GuardTelemetryExporter : IGuardTelemetryExporter;

internal sealed class RawHandler : HttpClientHandler;

/// <summary>#2714: the guard a test writes so a new outbound client cannot skip the operating state.</summary>
[Category("OperatingMode")]
public class OperatingModeGuardTests {
  [Test]
  public async Task OperatingModeGuard_FailsNamingAnUngatedClient_PassesWhenGatedOrAllowlistedAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IGuardMailClient, GuardMailClient>();
    services.AddSingleton<IGuardTelemetryExporter, GuardTelemetryExporter>();

    var ungated = OperatingModeGuard.FindUngatedClients(services, guard => guard.OutboundTypes<IGuardMailClient>().OutboundTypes<IGuardTelemetryExporter>());

    await Assert.That(ungated).Count().IsEqualTo(2);
    await Assert.That(ungated[0]).Contains(nameof(IGuardMailClient));

    // Gated through AddExternalEffect (the registration it leaves behind), and the exporter reviewed and allowed.
    services.AddSingleton(new ExternalEffectRegistration(typeof(IGuardMailClient), "billing.email"));
    var clean = OperatingModeGuard.FindUngatedClients(services, guard => guard
      .OutboundTypes<IGuardMailClient>()
      .OutboundTypes<IGuardTelemetryExporter>()
      .Allow<IGuardTelemetryExporter>("own collector inside the environment"));

    await Assert.That(clean).IsEmpty();
  }

  [Test]
  public async Task OperatingModeGuard_FlagsADirectHttpClient_AndAFactoryWithoutTheFilterAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(new HttpClient());
    services.AddSingleton<RawHandler>();
    services.AddHttpClient();

    var findings = OperatingModeGuard.FindUngatedClients(services, _ => { });

    await Assert.That(findings).Count().IsEqualTo(3);
    await Assert.That(findings.Any(f => f.Contains(nameof(HttpClient), StringComparison.Ordinal) && f.Contains("directly", StringComparison.Ordinal))).IsTrue();
    await Assert.That(findings.Any(f => f.Contains(nameof(RawHandler), StringComparison.Ordinal))).IsTrue();
    await Assert.That(findings[^1]).Contains("without the operating state's filter");

    services.AddWhizbangOperatingState();
    var withFilter = OperatingModeGuard.FindUngatedClients(services, guard => guard.Allow<HttpClient>("reviewed").Allow<RawHandler>("reviewed"));
    await Assert.That(withFilter).IsEmpty();
  }

  [Test]
  public async Task OperatingModeGuard_RefusesMissingArgumentsAsync() {
    await Assert.That(() => OperatingModeGuard.FindUngatedClients(null!, _ => { })).Throws<ArgumentNullException>();
    await Assert.That(() => OperatingModeGuard.FindUngatedClients(new ServiceCollection(), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeGuardBuilder().Allow<HttpClient>(" ")).Throws<ArgumentException>();
  }
}
