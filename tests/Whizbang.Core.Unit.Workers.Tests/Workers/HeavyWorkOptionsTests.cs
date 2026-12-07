// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The server-wide admission of heavy work (#2913) is on by default, binds from <c>Whizbang:HeavyWork</c>, and refuses
/// at start any setting no admission could honor, naming its key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/HeavyWorkServiceCollectionExtensions.cs</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#server-wide-admission-of-heavy-work</docs>
[Category("Workers")]
public class HeavyWorkOptionsTests {
  private sealed class NoAdmission : IHeavyWorkAdmission {
    public Task<IAsyncDisposable?> TryAdmitAsync(string kind, CancellationToken cancellationToken = default) =>
      Task.FromResult<IAsyncDisposable?>(null);
  }

  private static ServiceProvider _provider(Dictionary<string, string?> settings, IHeavyWorkAdmission? first = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    if (first is not null) {
      services.AddSingleton(first);
    }
    services.AddWhizbangHeavyWorkAdmission(_ => new NoAdmission());
    services.AddWhizbangHeavyWorkAdmission(_ => new NoAdmission());
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task WithoutConfiguration_ThreeAtOnce_UnderFourFifthsOfTheConnections_WaitingUpToAMinuteAsync() {
    await using var provider = _provider([]);
    var options = provider.GetRequiredService<IOptions<HeavyWorkOptions>>().Value;

    await Assert.That(options.Enabled).IsTrue().Because("turn-key: a shared server is protected without configuring anything");
    await Assert.That(options.MaxConcurrent).IsEqualTo(3);
    await Assert.That(options.MaxBackendShare).IsEqualTo(0.8);
    await Assert.That(options.RetryDelay).IsEqualTo(TimeSpan.FromSeconds(15));
    await Assert.That(options.MaxWait).IsEqualTo(TimeSpan.FromMinutes(1));
  }

  [Test]
  public async Task EverySetting_BindsFromTheHeavyWorkSectionAsync() {
    await using var provider = _provider(new Dictionary<string, string?> {
      ["Whizbang:HeavyWork:Enabled"] = "false",
      ["Whizbang:HeavyWork:MaxConcurrent"] = "2",
      ["Whizbang:HeavyWork:MaxBackendShare"] = "0.5",
      ["Whizbang:HeavyWork:RetryDelay"] = "00:00:05",
      ["Whizbang:HeavyWork:MaxWait"] = "00:00:00",
    });
    var options = provider.GetRequiredService<IOptions<HeavyWorkOptions>>().Value;

    await Assert.That(options.Enabled).IsFalse();
    await Assert.That(options.MaxConcurrent).IsEqualTo(2);
    await Assert.That(options.MaxBackendShare).IsEqualTo(0.5);
    await Assert.That(options.RetryDelay).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.MaxWait).IsEqualTo(TimeSpan.Zero);
  }

  [Test]
  [Arguments("MaxConcurrent", "0")]
  [Arguments("MaxBackendShare", "0")]
  [Arguments("MaxBackendShare", "1.5")]
  [Arguments("MaxBackendShare", "NaN")]
  [Arguments("RetryDelay", "00:00:00")]
  [Arguments("MaxWait", "-00:00:01")]
  public async Task ASettingNoAdmissionCouldHonor_IsRefusedNamingItsKeyAsync(string setting, string value) {
    await using var provider = _provider(new Dictionary<string, string?> { ["Whizbang:HeavyWork:" + setting] = value });

    var exception = Assert.Throws<OptionsValidationException>(() => _ = provider.GetRequiredService<IOptions<HeavyWorkOptions>>().Value);

    await Assert.That(exception.Message).Contains("Whizbang:HeavyWork:" + setting);
  }

  [Test]
  public async Task RegisteringTwice_RegistersOneValidatorAndOneAdmission_AndKeepsTheHostsOwnAsync() {
    var hosts = new NoAdmission();
    await using var provider = _provider([], first: hosts);

    await Assert.That(provider.GetServices<IValidateOptions<HeavyWorkOptions>>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetServices<IHeavyWorkAdmission>().Single()).IsSameReferenceAs(hosts);
  }

  [Test]
  public async Task AHostWithNoConfiguration_GetsTheDefaultsAsync() {
    await using var provider = new ServiceCollection().AddWhizbangHeavyWorkAdmission(_ => new NoAdmission()).BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<HeavyWorkOptions>>().Value.MaxConcurrent).IsEqualTo(3);
  }

  [Test]
  public async Task TheRegistration_RefusesNoServicesOrNoAdmissionAsync() {
    await Assert.That(() => HeavyWorkServiceCollectionExtensions.AddWhizbangHeavyWorkAdmission(null!, _ => new NoAdmission()))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new ServiceCollection().AddWhizbangHeavyWorkAdmission(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheValidator_RefusesNoOptionsAsync() =>
    await Assert.That(() => new HeavyWorkOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();
}
