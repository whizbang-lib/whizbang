// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.OperatingModes;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2714: every IHttpClientFactory client passes the operating state: whizbang.external unless mapped to a capability
/// of its own, so a client nobody listed is sealed in Isolated.
/// </summary>
[Category("OperatingMode")]
public class OperatingModeHttpFilterTests {
  private sealed class CountingHandler : HttpMessageHandler {
    public int Sent { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      Sent++;
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
    }
  }

  private static ServiceProvider _provider(string mode, CountingHandler handler, Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { [OperatingModeOptions.MODE_KEY] = mode }).Build());
    services.AddWhizbangOperatingState();
    services.AddHttpClient("payroll").ConfigurePrimaryHttpMessageHandler(() => handler);
    more?.Invoke(services);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task HttpFilter_UnmappedClient_IsGatedByWhizbangExternal_DefaultDenyInIsolatedAsync() {
    var handler = new CountingHandler();
    await using var provider = _provider(ISOLATED, handler);
    var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("payroll");

    var response = await client.GetAsync(new Uri("https://payroll.example.com/employees"));

    await Assert.That(handler.Sent).IsEqualTo(0);
    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    await Assert.That(response.Headers.GetValues(OperatingModeHttpHandler.HEADER).Single()).IsEqualTo("Suppress");
    await Assert.That(response.ReasonPhrase).Contains(OperatingCapabilities.EXTERNAL);

    await using var normal = _provider(NORMAL, handler);
    var sent = await normal.GetRequiredService<IHttpClientFactory>().CreateClient("payroll").GetAsync(new Uri("https://payroll.example.com/"));
    await Assert.That(sent.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(handler.Sent).IsEqualTo(1);
  }

  [Test]
  public async Task HttpFilter_MappedClient_UsesItsOwnCapabilityAsync() {
    var handler = new CountingHandler();
    await using var provider = _provider(ISOLATED, new CountingHandler(), services => {
      services.AddOperatingCapability("observability.export", c => c.When(ISOLATED, CapabilityOutcome.Allow));
      services.AddHttpClient("collector").RequiresCapability("observability.export").ConfigurePrimaryHttpMessageHandler(() => handler);
    });

    var response = await provider.GetRequiredService<IHttpClientFactory>().CreateClient("collector").GetAsync(new Uri("https://collector.internal/"));

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(handler.Sent).IsEqualTo(1);
    var options = provider.GetRequiredService<IOptions<OperatingModeHttpOptions>>().Value;
    await Assert.That(options.CapabilityOf("collector")).IsEqualTo("observability.export");
    await Assert.That(options.CapabilityOf(null)).IsEqualTo(OperatingCapabilities.EXTERNAL);
    await Assert.That(() => ((IHttpClientBuilder)null!).RequiresCapability("x")).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task HttpFilter_AnInfrastructureClient_IsNotGated_InAnyModeAsync() {
    // #2852: a client Whizbang needs to keep processing at all (the central key store's) is infrastructure, not an
    // outbound effect: a mode that suppresses external effects must not cut a service off from its own keys.
    var handler = new CountingHandler();
    await using var provider = _provider(ISOLATED, new CountingHandler(), services =>
      services.AddHttpClient("keys").AsWhizbangInfrastructure().ConfigurePrimaryHttpMessageHandler(() => handler));

    var response = await provider.GetRequiredService<IHttpClientFactory>().CreateClient("keys").GetAsync(new Uri("https://central.internal/"));

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    await Assert.That(handler.Sent).IsEqualTo(1);
    var options = provider.GetRequiredService<IOptions<OperatingModeHttpOptions>>().Value;
    await Assert.That(options.IsInfrastructure("keys")).IsTrue();
    await Assert.That(options.IsInfrastructure("payroll")).IsFalse();
    await Assert.That(options.IsInfrastructure(null)).IsFalse();
    await Assert.That(() => ((IHttpClientBuilder)null!).AsWhizbangInfrastructure()).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task HttpFilter_ASubstituteResponse_IsReturned_AnythingElseIsNotSentAsync() {
    var handler = new CountingHandler();
    await using var provider = _provider(ISOLATED, handler, services => {
      services.AddOperatingCapability("partners.payroll", c => c.When(ISOLATED, CapabilityOutcome.Substitute));
      services.AddOperatingCapability("partners.bank", c => c.When(ISOLATED, CapabilityOutcome.Substitute));
      services.AddHttpClient("payroll-sub").RequiresCapability("partners.payroll").ConfigurePrimaryHttpMessageHandler(() => handler);
      services.AddHttpClient("bank").RequiresCapability("partners.bank").ConfigurePrimaryHttpMessageHandler(() => handler);
      services.AddExternalEffectSubstitute("partners.payroll", (_, _) => Task.FromResult<object?>(new HttpResponseMessage(HttpStatusCode.Accepted)));
      services.AddExternalEffectSubstitute("partners.bank", (_, _) => Task.FromResult<object?>("not a response"));
    });
    var factory = provider.GetRequiredService<IHttpClientFactory>();

    var substituted = await factory.CreateClient("payroll-sub").GetAsync(new Uri("https://payroll.example.com/"));
    var notAResponse = await factory.CreateClient("bank").GetAsync(new Uri("https://bank.example.com/"));

    await Assert.That(substituted.StatusCode).IsEqualTo(HttpStatusCode.Accepted);
    await Assert.That(notAResponse.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    await Assert.That(handler.Sent).IsEqualTo(0);
  }

  [Test]
  public async Task HttpFilter_Deny_Throws_AndTheHandlerRefusesBadArgumentsAsync() {
    await using var provider = _provider(ISOLATED, new CountingHandler(), services => {
      services.AddOperatingCapability("partners.denied", c => c.When(ISOLATED, CapabilityOutcome.Deny));
      services.AddHttpClient("denied").RequiresCapability("partners.denied");
    });

    await Assert.That(async () => await provider.GetRequiredService<IHttpClientFactory>().CreateClient("denied")
      .GetAsync(new Uri("https://x.example.com/"))).Throws<CapabilityDeniedException>();

    var gate = provider.GetRequiredService<IExternalEffectGate>();
    await Assert.That(() => new OperatingModeHttpHandler(null!, "x")).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeHttpHandler(gate, " ")).Throws<ArgumentException>();
    using var invoker = new HttpMessageInvoker(new OperatingModeHttpHandler(gate, OperatingCapabilities.EXTERNAL) { InnerHandler = new CountingHandler() });
    await Assert.That(async () => await invoker.SendAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    // A request with no address is judged by an empty host.
    using var noUri = new HttpRequestMessage();
    var response = await invoker.SendAsync(noUri, CancellationToken.None);
    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    var filter = new OperatingModeHttpMessageHandlerBuilderFilter(provider.GetRequiredService<ExternalEffectGate>(),
      provider.GetRequiredService<IOptions<OperatingModeHttpOptions>>());
    await Assert.That(() => filter.Configure(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeHttpMessageHandlerBuilderFilter(null!, Options.Create(new OperatingModeHttpOptions())))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new OperatingModeHttpMessageHandlerBuilderFilter(provider.GetRequiredService<ExternalEffectGate>(), null!))
      .Throws<ArgumentNullException>();
  }
}
