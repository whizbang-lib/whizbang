// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Cryptography;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Startup;

namespace Whizbang.Central.Client.Tests;

/// <summary>
/// #2852: <c>AddWhizbangCentralClient</c> makes the central service the service's key store, with its settings from
/// configuration, a token source, a reachability health check and a readiness step; its HTTP client is infrastructure, so
/// no operating mode cuts the service off from its keys; and a service holding the central role cannot register it too.
/// </summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralClientServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralClientOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralKeyStoreStartupStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralServiceHealthCheck.cs</code-under-test>
public class CentralClientRegistrationTests {
  private static readonly Guid _credential = Guid.Parse("0193b0a0-0000-7000-8000-0000000000c2");

  private static ServiceProvider _provider(FakeCentral central, Dictionary<string, string?>? settings = null,
      Action<IServiceCollection>? more = null, Action<CentralClientOptions>? configure = null) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var values = new Dictionary<string, string?> {
      ["Whizbang:Central:Client:Address"] = FakeCentral.Address.ToString(),
      ["Whizbang:Central:Client:Service"] = "orders",
      ["Whizbang:Central:Client:CredentialId"] = _credential.ToString(),
      ["Whizbang:Central:Client:PrivateKey"] = key.ExportPkcs8PrivateKeyPem(),
    };
    foreach (var (name, value) in settings ?? []) {
      values[name] = value;
    }
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    services.AddSingleton<TimeProvider>(new FakeTimeProvider());
    more?.Invoke(services);
    services.AddWhizbangCentralClient(configure);
    services.AddHttpClient(CentralRoutes.HTTP_CLIENT).ConfigurePrimaryHttpMessageHandler(() => central);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task TheClient_IsTheServicesKeyStore_ReachedWithAnExchangedTokenAsync() {
    var central = new FakeCentral().OnToken("access-1").OnJson(CentralRoutes.GET, """{"keys":[]}""");
    await using var provider = _provider(central);

    var keys = await provider.GetRequiredService<ISubjectKeyStore>().GetManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData")]);

    await Assert.That(keys.Count).IsEqualTo(0);
    await Assert.That(central.Requests.Select(static r => r.Path)).IsEquivalentTo([CentralRoutes.TOKEN, CentralRoutes.GET]);
    await Assert.That(central.Requests[1].Authorization).IsEqualTo("Bearer access-1");
    await Assert.That(provider.GetRequiredService<ICentralTokenSource>()).IsTypeOf<CredentialExchangeTokenSource>();
    await Assert.That(provider.GetRequiredService<ISubjectKeyCache>()).IsNotNull();
  }

  [Test]
  public async Task AKeyAnswersFeedHead_WakesTheServicesErasureFollowerAsync() {
    var central = new FakeCentral().OnToken().OnJson(CentralRoutes.GET, """{"keys":[],"erasureSequence":3}""");
    await using var provider = _provider(central);

    await provider.GetRequiredService<ISubjectKeyStore>().GetManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData")]);
    var follower = provider.GetRequiredService<SubjectErasureFollower>();

    await Assert.That(follower.SequenceSeen(3)).IsFalse().Because("the answer already handed head 3 to the follower");
    await Assert.That(follower.SequenceSeen(4)).IsTrue();
  }

  [Test]
  public async Task TheClientsHttpClient_IsInfrastructure_SoAnIsolatedServiceStillReachesItsKeysAsync() {
    // Fails if the client is gated: Isolated suppresses whizbang.external, which every unmapped client is held by.
    var central = new FakeCentral().OnToken().OnJson(CentralRoutes.GET, """{"keys":[]}""");
    await using var provider = _provider(central, new() { [OperatingModeOptions.MODE_KEY] = OperatingModes.ISOLATED },
      static services => services.AddWhizbangOperatingState());

    await provider.GetRequiredService<ISubjectKeyStore>().GetManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData")]);

    await Assert.That(provider.GetRequiredService<IOptions<OperatingModeHttpOptions>>().Value.IsInfrastructure(CentralRoutes.HTTP_CLIENT)).IsTrue();
    await Assert.That(central.Requests.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Settings_AreReadFromConfiguration_AndCodeWinsAsync() {
    var central = new FakeCentral();
    await using var provider = _provider(central, new() {
      ["Whizbang:Central:Client:TokenScope"] = "api://central/.default",
      ["Whizbang:Central:Client:Audience"] = "central-prod",
      ["Whizbang:Central:Client:Timeout"] = "00:00:03",
    }, configure: static o => o.Service = "billing");

    var options = provider.GetRequiredService<CentralClientOptions>();
    var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(CentralRoutes.HTTP_CLIENT);

    await Assert.That(options.Address).IsEqualTo(FakeCentral.Address);
    await Assert.That(options.Service).IsEqualTo("billing");
    await Assert.That(options.CredentialId).IsEqualTo(_credential);
    await Assert.That(options.PrivateKey!.Reveal()).Contains("PRIVATE KEY");
    await Assert.That(options.TokenScope).IsEqualTo("api://central/.default");
    await Assert.That(options.Audience).IsEqualTo("central-prod");
    await Assert.That(options.Timeout).IsEqualTo(TimeSpan.FromSeconds(3));
    await Assert.That(client.BaseAddress).IsEqualTo(FakeCentral.Address);
    await Assert.That(client.Timeout).IsEqualTo(TimeSpan.FromSeconds(3));
    // A scope without a TokenCredential registered still uses the key pair.
    await Assert.That(provider.GetRequiredService<ICentralTokenSource>()).IsTypeOf<CredentialExchangeTokenSource>();
  }

  [Test]
  public async Task ACloudIdentity_IsUsed_WhenAScopeIsSetAndATokenCredentialIsRegisteredAsync() {
    var central = new FakeCentral();
    await using var provider = _provider(central, new() { ["Whizbang:Central:Client:TokenScope"] = "api://central/.default" },
      static services => services.AddSingleton<TokenCredential>(new FakeTokenCredential("entra")));

    await Assert.That(provider.GetRequiredService<ICentralTokenSource>()).IsTypeOf<TokenCredentialTokenSource>();
  }

  [Test]
  public async Task WithoutConfiguration_TheDefaultsHold_AndNoAddressFailsNamingTheSettingAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangCentralClient();
    await using var provider = services.BuildServiceProvider();

    var refused = await Assert.That(() => provider.GetRequiredService<CentralClientOptions>()).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("Whizbang:Central:Client:Address");
    var defaults = CentralClientOptions.Read(null);
    await Assert.That(defaults.Audience).IsEqualTo("whizbang-central");
    await Assert.That(defaults.Timeout).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(CentralClientOptions.Read(new ConfigurationBuilder().Build()).Address).IsNull();
  }

  [Test]
  public async Task AServiceHoldingTheCentralRole_CannotRegisterTheClient_AndASecondCallAddsNothingAsync() {
    var central = new ServiceCollection().AddSingleton(CentralServiceRole.Instance);
    var twice = new ServiceCollection().AddWhizbangCentralClient();
    var count = twice.Count;

    var refused = await Assert.That(() => central.AddWhizbangCentralClient()).Throws<InvalidOperationException>();
    twice.AddWhizbangCentralClient();

    await Assert.That(refused!.Message).Contains("AddWhizbangCentral");
    await Assert.That(twice.Count).IsEqualTo(count);
    await Assert.That(() => ((IServiceCollection)null!).AddWhizbangCentralClient()).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheReadinessStep_CompletesWhenTheCentralServiceAcceptsTheCredential_AndFailsWhenItDoesNotAnswerAsync() {
    await using var provider = _provider(new FakeCentral().OnToken());
    await using var downProvider = _provider(new FakeCentral().On(CentralRoutes.TOKEN, static (_, _) => throw new HttpRequestException("down")));
    var step = provider.GetServices<IStartupStep>().OfType<CentralKeyStoreStartupStep>().Single();
    var down = downProvider.GetServices<IStartupStep>().OfType<CentralKeyStoreStartupStep>().Single();

    var report = await step.ExecuteAsync(CancellationToken.None);
    var failed = await Assert.That(async () => await down.ExecuteAsync(CancellationToken.None)).Throws<CentralServiceUnavailableException>();

    await Assert.That(step.Descriptor.Name).IsEqualTo(CentralKeyStoreStartupStep.STEP_NAME);
    await Assert.That(step.Descriptor.Blocking).IsTrue();
    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(report.Reason).Contains(FakeCentral.Address.Host);
    await Assert.That(failed!.Message).Contains("could not be reached");
    await Assert.That(() => new CentralKeyStoreStartupStep(null!, new CentralClientOptions())).Throws<ArgumentNullException>();
    await Assert.That(() => new CentralKeyStoreStartupStep(new CountingTokens(), null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheHealthCheck_ReportsReachability_AndIsNotAReadinessCheckAsync() {
    var central = new FakeCentral()
      .OnJson(CentralRoutes.JWKS, """{"keys":[]}""")
      .On(CentralRoutes.JWKS, static (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound))
      .On(CentralRoutes.JWKS, static (_, _) => throw new HttpRequestException("down"));
    await using var provider = _provider(central);
    var registration = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
      .Single(static r => r.Name == CentralServiceHealthCheck.NAME);
    var check = registration.Factory(provider);
    var context = new HealthCheckContext { Registration = registration };

    var healthy = await check.CheckHealthAsync(context);
    var notCentral = await check.CheckHealthAsync(context);
    var down = await check.CheckHealthAsync(context);

    await Assert.That(healthy.Status).IsEqualTo(HealthStatus.Healthy);
    await Assert.That(notCentral.Status).IsEqualTo(HealthStatus.Unhealthy);
    await Assert.That(notCentral.Description).Contains("404");
    await Assert.That(down.Status).IsEqualTo(HealthStatus.Unhealthy);
    await Assert.That(down.Exception).IsTypeOf<CentralServiceUnavailableException>();
    await Assert.That(registration.Tags).IsEquivalentTo(["whizbang", "central"]);
    await Assert.That(async () => await check.CheckHealthAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new CentralServiceHealthCheck(null!)).Throws<ArgumentNullException>();
  }
}
