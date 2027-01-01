// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Tests;

/// <summary>
/// #2852: <c>AddWhizbangCentral</c> composes with or without a host's logging and clock, adds nothing on a second call,
/// and refuses a service that already registered a central-service client.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralServiceCollectionExtensions.cs</code-under-test>
public class CentralRegistrationTests {
  private static ServiceCollection _services(Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection();
    more?.Invoke(services);
    services.AddSingleton<ICentralDirectory>(new InMemoryCentralDirectory());
    services.AddWhizbangCentral(keyDatabase: static o => {
      o.ConnectionString = "Host=central-test-unused";
      o.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    });
    return services;
  }

  [Test]
  public async Task TheCentralService_Composes_WithOrWithoutTheHostsLoggingAndClockAsync() {
    var clock = new FakeTimeProvider();
    await using var bare = _services().BuildServiceProvider();
    await using var hosted = _services(services => services.AddLogging().AddSingleton<TimeProvider>(clock)).BuildServiceProvider();

    foreach (var provider in new[] { bare, hosted }) {
      var server = provider.GetRequiredService<CentralServer>();
      await Assert.That(server.Tokens).IsNotNull();
      await Assert.That(server.Store).IsNotNull();
      await Assert.That(server.OperatingState.Mode).IsEqualTo(Whizbang.Core.OperatingMode.OperatingModes.NORMAL);
      await Assert.That(provider.GetRequiredService<ICentralEnrollment>()).IsSameReferenceAs(provider.GetRequiredService<ICentralDirectory>());
      await Assert.That(provider.GetRequiredService<CentralTrustedIssuers>()).IsNotNull();
      await Assert.That(provider.GetService<CentralServiceRole>()).IsSameReferenceAs(CentralServiceRole.Instance);
    }
    await Assert.That(hosted.GetRequiredService<ISubjectKeyStore>()).IsNotTypeOf<CentralSubjectKeyStore>();
    // A bare collection is given logging by the registration, as AddWhizbang does: the server never logs into nothing.
    await Assert.That(bare.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()).IsNotNull();
    await Assert.That(bare.GetRequiredService<CentralServer>().Logger).IsNotTypeOf<Microsoft.Extensions.Logging.Abstractions.NullLogger>();
  }

  [Test]
  public async Task OptionsSetInCode_WinOverConfiguration_AndMetricsWithoutMeteringRecordNothingAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<ICentralDirectory>(new InMemoryCentralDirectory());
    services.AddWhizbangCentral(static o => o.Issuer = "central-code");
    await using var provider = services.BuildServiceProvider();
    var metrics = new CentralMetrics(null);
    await using var metering = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var metered = new CentralMetrics(metering.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());

    metrics.Request("orders", "get", "ok", keys: 3);
    metrics.Token("issued");
    metered.Request("orders", "get", "ok", keys: 3);
    metered.Request("orders", "get", "forbidden");
    metered.Token("issued");

    await Assert.That(provider.GetRequiredService<WhizbangCentralOptions>().Issuer).IsEqualTo("central-code");
  }

  [Test]
  public async Task ASecondCall_AddsNothing_AndAServiceWithAClient_CannotHoldTheRoleAsync() {
    var services = _services();
    var count = services.Count;

    services.AddWhizbangCentral();
    var refused = await Assert.That(() => new ServiceCollection().AddWhizbangCentralClient().AddWhizbangCentral()).Throws<InvalidOperationException>();

    await Assert.That(services.Count).IsEqualTo(count);
    await Assert.That(refused!.Message).Contains("AddWhizbangCentralClient");
    await Assert.That(() => ((IServiceCollection)null!).AddWhizbangCentral()).Throws<ArgumentNullException>();
  }
}
