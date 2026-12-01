// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #2712: <c>MapWhizbangOperatingState</c>, the read-only endpoint a banner or a gateway reads: the effective mode, its
/// reason and since, every source and every capability's outcome. It exempts itself from the availability gate.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/OperatingStateEndpoints.cs</code-under-test>
public class OperatingStateEndpointsTests {
  [Test]
  public async Task OperatingStateEndpoint_ReturnsModeReasonSinceSourcesAndCapabilitiesAsync() {
    var exemptions = new WhizbangAvailabilityExemptions();
    using var host = new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddSingleton<IConfiguration>(new ConfigurationManager { ["Whizbang:OperatingMode"] = "Isolated" });
          s.AddSingleton(exemptions);
          s.AddWhizbangOperatingState();
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(e => e.MapWhizbangOperatingState());
        });
      })
      .Build();
    await host.StartAsync();

    var body = await host.GetTestClient().GetStringAsync("/whizbang/operating-state");
    using var json = JsonDocument.Parse(body);
    var root = json.RootElement;

    await Assert.That(root.GetProperty("mode").GetString()).IsEqualTo("Isolated");
    await Assert.That(root.GetProperty("reason").GetString()).Contains("configured");
    await Assert.That(root.TryGetProperty("since", out _)).IsTrue();
    await Assert.That(root.GetProperty("resolved").GetBoolean()).IsTrue();
    await Assert.That(root.GetProperty("sources")[0].GetProperty("source").GetString()).IsEqualTo("Configuration");
    await Assert.That(root.GetProperty("capabilities").GetProperty("whizbang.external").GetString()).IsEqualTo("Suppress");
    await Assert.That(exemptions.IsExempt("/whizbang/operating-state")).IsTrue();
    await host.StopAsync();
  }

  [Test]
  public async Task OperatingStateEndpoint_IsServedOnItsOwnRoute_WithoutAnAvailabilityGateRegisteredAsync() {
    // A host that maps the endpoint without the availability gate has no exemptions to add the route to.
    using var host = new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddSingleton<IConfiguration>(new ConfigurationManager { ["Whizbang:OperatingMode"] = "ReadOnly" });
          s.AddWhizbangOperatingState();
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(e => e.MapWhizbangOperatingState("/ops/state"));
        });
      })
      .Build();
    await host.StartAsync();

    var body = await host.GetTestClient().GetStringAsync("/ops/state");
    using var json = JsonDocument.Parse(body);

    await Assert.That(json.RootElement.GetProperty("mode").GetString()).IsEqualTo("ReadOnly");
    await Assert.That(host.Services.GetService<WhizbangAvailabilityExemptions>()).IsNull();
    await host.StopAsync();
  }

  [Test]
  public async Task MapWhizbangOperatingState_RequiresARouteBuilderAndAPatternAsync() {
    await Assert.That(() => OperatingStateEndpoints.MapWhizbangOperatingState(null!)).Throws<ArgumentNullException>();
  }
}
