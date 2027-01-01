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

/// <summary>#2847: the addressed-delivery settings, their defaults (D7), their binding and their validation.</summary>
public class AddressedDeliveryOptionsTests {
  [Test]
  public async Task Defaults_DirectoryAndStampingOn_WithTheHandshakesBoundsAsync() {
    // D7: the directory and stamping are on by default (they change no delivery).
    var options = new AddressedDeliveryOptions();

    await Assert.That(options.Enabled).IsTrue();
    await Assert.That(options.HandshakeTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(options.ShrinkDwell).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(options.ChangeDebounce).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(options.MaxKeepSetBytes).IsEqualTo(131_072);
    await Assert.That(AddressedDeliveryOptions.SECTION).IsEqualTo("Whizbang:AddressedDelivery");
  }

  [Test]
  public async Task Binding_ReadsEveryKeyFromItsSection_AndValidatesAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:AddressedDelivery:Enabled"] = "false",
      ["Whizbang:AddressedDelivery:HandshakeTimeoutSeconds"] = "45",
      ["Whizbang:AddressedDelivery:ShrinkDwellMinutes"] = "20",
      ["Whizbang:AddressedDelivery:ChangeDebounceSeconds"] = "5",
      ["Whizbang:AddressedDelivery:MaxKeepSetBytes"] = "65536",
    }).Build());
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<AddressedDeliveryOptions>>().Value;

    await Assert.That(options.Enabled).IsFalse();
    await Assert.That(options.HandshakeTimeout).IsEqualTo(TimeSpan.FromSeconds(45));
    await Assert.That(options.ShrinkDwell).IsEqualTo(TimeSpan.FromMinutes(20));
    await Assert.That(options.ChangeDebounce).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(options.MaxKeepSetBytes).IsEqualTo(65_536);
  }

  [Test]
  public async Task Binding_WithoutConfiguration_KeepsTheDefaultsAsync() {
    var services = new ServiceCollection();
    AddressedDeliveryServiceCollectionExtensions.AddAddressedDeliveryOptions(services);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<AddressedDeliveryOptions>>().Value.Enabled).IsTrue();
  }

  [Test]
  [Arguments(nameof(AddressedDeliveryOptions.HandshakeTimeoutSeconds))]
  [Arguments(nameof(AddressedDeliveryOptions.ShrinkDwellMinutes))]
  [Arguments(nameof(AddressedDeliveryOptions.ChangeDebounceSeconds))]
  [Arguments(nameof(AddressedDeliveryOptions.MaxKeepSetBytes))]
  public async Task Validator_RefusesANonPositiveValue_NamingTheKeyAsync(string key) {
    var options = new AddressedDeliveryOptions();
    switch (key) {
      case nameof(AddressedDeliveryOptions.HandshakeTimeoutSeconds): options.HandshakeTimeoutSeconds = 0; break;
      case nameof(AddressedDeliveryOptions.ShrinkDwellMinutes): options.ShrinkDwellMinutes = -1; break;
      case nameof(AddressedDeliveryOptions.ChangeDebounceSeconds): options.ChangeDebounceSeconds = -1; break;
      default: options.MaxKeepSetBytes = 1023; break;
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
