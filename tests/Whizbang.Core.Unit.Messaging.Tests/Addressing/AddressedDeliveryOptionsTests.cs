// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Routing;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>#2847: the addressed-delivery settings, their defaults (D3, D7), their binding and their validation.</summary>
public class AddressedDeliveryOptionsTests {
  [Test]
  public async Task Defaults_DirectoryAndStampingOn_AutomaticRetirementOffAsync() {
    // D7: the directory and stamping are on by default (they change no delivery). D3: silence never retires an entry
    // unless automatic retirement is opted into.
    var options = new AddressedDeliveryOptions();

    await Assert.That(options.Enabled).IsTrue();
    await Assert.That(options.AutomaticRetirement).IsFalse();
    await Assert.That(options.AdvertiseInterval).IsEqualTo(TimeSpan.FromSeconds(60));
    await Assert.That(options.Freshness).IsEqualTo(TimeSpan.FromSeconds(180));
    await Assert.That(options.ShrinkDwell).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(options.ChangeDebounce).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(options.RetireAfter).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(options.MaxAdvertisementBytes).IsEqualTo(131_072);
    await Assert.That(AddressedDeliveryOptions.SECTION).IsEqualTo("Whizbang:AddressedDelivery");
  }

  [Test]
  public async Task Binding_ReadsEveryKeyFromItsSection_AndValidatesAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:AddressedDelivery:Enabled"] = "false",
      ["Whizbang:AddressedDelivery:AdvertiseIntervalSeconds"] = "30",
      ["Whizbang:AddressedDelivery:FreshnessIntervals"] = "4",
      ["Whizbang:AddressedDelivery:ShrinkDwellMinutes"] = "20",
      ["Whizbang:AddressedDelivery:ChangeDebounceSeconds"] = "5",
      ["Whizbang:AddressedDelivery:MaxAdvertisementBytes"] = "65536",
      ["Whizbang:AddressedDelivery:AutomaticRetirement"] = "true",
      ["Whizbang:AddressedDelivery:RetireAfterDays"] = "14",
    }).Build());
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<AddressedDeliveryOptions>>().Value;

    await Assert.That(options.Enabled).IsFalse();
    await Assert.That(options.AdvertiseInterval).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(options.Freshness).IsEqualTo(TimeSpan.FromSeconds(120));
    await Assert.That(options.ShrinkDwell).IsEqualTo(TimeSpan.FromMinutes(20));
    await Assert.That(options.ChangeDebounce).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.MaxAdvertisementBytes).IsEqualTo(65_536);
    await Assert.That(options.AutomaticRetirement).IsTrue();
    await Assert.That(options.RetireAfter).IsEqualTo(TimeSpan.FromDays(14));
  }

  [Test]
  public async Task Binding_WithoutConfiguration_KeepsTheDefaultsAsync() {
    var services = new ServiceCollection();
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<AddressedDeliveryOptions>>().Value.Enabled).IsTrue();
  }

  [Test]
  [Arguments(nameof(AddressedDeliveryOptions.AdvertiseIntervalSeconds))]
  [Arguments(nameof(AddressedDeliveryOptions.FreshnessIntervals))]
  [Arguments(nameof(AddressedDeliveryOptions.ShrinkDwellMinutes))]
  [Arguments(nameof(AddressedDeliveryOptions.ChangeDebounceSeconds))]
  [Arguments(nameof(AddressedDeliveryOptions.MaxAdvertisementBytes))]
  [Arguments(nameof(AddressedDeliveryOptions.RetireAfterDays))]
  public async Task Validator_RefusesANonPositiveValue_NamingTheKeyAsync(string key) {
    var options = new AddressedDeliveryOptions();
    switch (key) {
      case nameof(AddressedDeliveryOptions.AdvertiseIntervalSeconds): options.AdvertiseIntervalSeconds = 0; break;
      case nameof(AddressedDeliveryOptions.FreshnessIntervals): options.FreshnessIntervals = 0; break;
      case nameof(AddressedDeliveryOptions.ShrinkDwellMinutes): options.ShrinkDwellMinutes = -1; break;
      case nameof(AddressedDeliveryOptions.ChangeDebounceSeconds): options.ChangeDebounceSeconds = -1; break;
      case nameof(AddressedDeliveryOptions.MaxAdvertisementBytes): options.MaxAdvertisementBytes = 1023; break;
      default: options.RetireAfterDays = 0; break;
    }

    var result = new AddressedDeliveryOptionsValidator().Validate(null, options);

    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains(AddressedDeliveryOptions.SECTION + ":" + key);
  }

  [Test]
  public async Task Validator_AcceptsTheDefaults_AndAZeroDebounceAndDwellAsync() {
    var options = new AddressedDeliveryOptions { ChangeDebounceSeconds = 0, ShrinkDwellMinutes = 0 };

    await Assert.That(new AddressedDeliveryOptionsValidator().Validate(null, options).Succeeded).IsTrue();
    await Assert.That(() => new AddressedDeliveryOptionsValidator().Validate(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Headers_AreTheDesignsNames_AndARecipientUsesTheOneServiceNameNormalizerAsync() {
    // D1, C9, C13: the marker, the broadcast flag and the recipient property, the last built by the normalizer the
    // service's control inbox uses.
    await Assert.That(AddressedDeliveryHeaders.MARKER).IsEqualTo("whizbang.addressed");
    await Assert.That(AddressedDeliveryHeaders.BROADCAST).IsEqualTo("whizbang.broadcast");
    await Assert.That(AddressedDeliveryHeaders.RECIPIENT_PREFIX).IsEqualTo("whizbang.to.");
    await Assert.That(AddressedDeliveryHeaders.RecipientFor(" Order Service/V2 "))
      .IsEqualTo("whizbang.to." + CommandInboxNaming.NormalizeServiceName(" Order Service/V2 "));
    await Assert.That(AddressedDeliveryHeaders.RecipientFor("Order Service/V2")).IsEqualTo("whizbang.to.order-service-v2");
  }
}
