// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #2847: <c>MapWhizbangAddressedDeliveryEndpoints</c>, the operator's view of the consumer directory: the "who would
/// receive each type" report, and the fleet-wide retirement of a service gone for good (D3, C20), which answers how many
/// services confirmed. A route group, so a host can require authorization on it.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/AddressedDeliveryEndpoints.cs</code-under-test>
public class AddressedDeliveryEndpointsTests {
  private sealed class FakeDirectory : IConsumerDirectory {
    public List<string> Retired { get; } = [];

    public ConsumerDirectoryState State => ConsumerDirectoryState.Settled;

    public event Action? Changed {
      add { /* the report is read on request */ }
      remove { /* nothing attached */ }
    }

    public IReadOnlyList<string> RecipientsOf(string payloadTypeName) => ["billing"];

    public AddressedDeliveryReport Report() => new(
      ConsumerDirectoryState.WarmingUp,
      [new AddressedDeliveryReportService("billing", 3, "hash-b", 1, true, 1, ["archive.ns"], TimeSpan.FromSeconds(42))],
      [new AddressedDeliveryReportType("Orders.Placed, Orders", ["billing"])]);
  }

  private sealed class FakeFleet : IAddressedDeliveryFleet {
    public List<string> Retired { get; } = [];

    public string? OwnKeepSetHash => "own";

    public Task<AddressedDeliveryRetirement> RetireAsync(string serviceName, CancellationToken cancellationToken) {
      Retired.Add(serviceName);
      return Task.FromResult(new AddressedDeliveryRetirement(serviceName, serviceName == "billing", 2, ["shipping"]));
    }

    public Task ObservePeerHashAsync(string serviceName, string? keepSetHash, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  private static async Task<(IHost Host, FakeFleet Fleet)> _hostAsync(WhizbangAvailabilityExemptions? exemptions = null) {
    var directory = new FakeDirectory();
    var fleet = new FakeFleet();
    var host = new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddSingleton<IConsumerDirectory>(directory);
          s.AddSingleton<IAddressedDeliveryFleet>(fleet);
          if (exemptions is not null) {
            s.AddSingleton(exemptions);
          }
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(e => e.MapWhizbangAddressedDeliveryEndpoints());
        });
      })
      .Build();
    await host.StartAsync();
    return (host, fleet);
  }

  [Test]
  public async Task Report_NamesWhoWouldReceiveEachType_AndEveryEntryAsync() {
    var exemptions = new WhizbangAvailabilityExemptions();
    var (host, _) = await _hostAsync(exemptions);
    using var _ = host;

    var body = await host.GetTestClient().GetStringAsync("/whizbang/addressed-delivery");
    using var json = JsonDocument.Parse(body);
    var root = json.RootElement;

    await Assert.That(root.GetProperty("state").GetString()).IsEqualTo("WarmingUp");
    var service = root.GetProperty("services")[0];
    await Assert.That(service.GetProperty("serviceName").GetString()).IsEqualTo("billing");
    await Assert.That(service.GetProperty("generation").GetInt64()).IsEqualTo(3);
    await Assert.That(service.GetProperty("keepSetHash").GetString()).IsEqualTo("hash-b");
    await Assert.That(service.GetProperty("namespaces")[0].GetString()).IsEqualTo("archive.ns");
    var type = root.GetProperty("types")[0];
    await Assert.That(type.GetProperty("typeName").GetString()).IsEqualTo("Orders.Placed, Orders");
    await Assert.That(type.GetProperty("recipients")[0].GetString()).IsEqualTo("billing");
    await Assert.That(exemptions.IsExempt("/whizbang/addressed-delivery")).IsTrue();
    await host.StopAsync();
  }

  [Test]
  public async Task Retire_RetiresTheServiceFleetWide_AndAnswersWhoConfirmedAsync() {
    var (host, fleet) = await _hostAsync();
    using var _ = host;
    var client = host.GetTestClient();

    var response = await client.PostAsync("/whizbang/addressed-delivery/retire/billing", content: null);
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var root = json.RootElement;

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(fleet.Retired).IsEquivalentTo(["billing"]);
    await Assert.That(root.GetProperty("serviceName").GetString()).IsEqualTo("billing");
    await Assert.That(root.GetProperty("retiredHere").GetBoolean()).IsTrue();
    await Assert.That(root.GetProperty("notified").GetInt32()).IsEqualTo(2);
    await Assert.That(root.GetProperty("confirmed")[0].GetString()).IsEqualTo("shipping");
    await host.StopAsync();
  }

  [Test]
  public async Task Map_RequiresItsArgumentsAsync() {
    await Assert.That(() => AddressedDeliveryEndpoints.MapWhizbangAddressedDeliveryEndpoints(null!)).Throws<ArgumentNullException>();
  }
}
