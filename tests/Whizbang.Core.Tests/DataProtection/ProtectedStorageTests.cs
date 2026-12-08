// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Tests how a protected member of a perspective model resolves its projection storage: an explicit
/// <see cref="ProtectedAttribute.Storage"/> beats the service default, the default comes from
/// <c>Whizbang:DataProtection:DefaultProjectionStorage</c>, and the shipped default is ciphertext.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Attributes/ProtectedStorage.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/DataProtectionOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedTypes.cs</code-under-test>
public class ProtectedStorageTests {
  private static readonly ProtectedMember _unmarked = new("Email", DataClass.PersonalData, null, 0);

  [Test]
  public async Task TheAttribute_LeavesStorageToTheService_UntilItNamesOneAsync() {
    await Assert.That(new ProtectedAttribute(DataClass.PersonalData).Storage).IsEqualTo(ProtectedStorage.ServiceDefault);
    await Assert.That(new ProtectedAttribute(DataClass.PersonalData) { Storage = ProtectedStorage.Plaintext }.Storage)
      .IsEqualTo(ProtectedStorage.Plaintext);
  }

  [Test]
  [Arguments(ProtectedStorage.Plaintext, ProtectedStorage.Ciphertext, ProtectedStorage.Plaintext)]
  [Arguments(ProtectedStorage.Ciphertext, ProtectedStorage.Plaintext, ProtectedStorage.Ciphertext)]
  [Arguments(ProtectedStorage.ServiceDefault, ProtectedStorage.Plaintext, ProtectedStorage.Plaintext)]
  [Arguments(ProtectedStorage.ServiceDefault, ProtectedStorage.Ciphertext, ProtectedStorage.Ciphertext)]
  [Arguments(ProtectedStorage.ServiceDefault, ProtectedStorage.ServiceDefault, ProtectedStorage.Ciphertext)]
  public async Task AMember_TakesItsOwnStorage_ElseTheServiceDefault_ElseCiphertextAsync(
      ProtectedStorage declared, ProtectedStorage serviceDefault, ProtectedStorage expected) {
    var member = _unmarked with { Storage = declared };

    await Assert.That(member.StorageUnder(serviceDefault)).IsEqualTo(expected);
  }

  [Test]
  public async Task TheShippedDefault_IsCiphertextAsync() {
    await Assert.That(new DataProtectionOptions().DefaultProjectionStorage).IsEqualTo(ProtectedStorage.Ciphertext);
    await using var provider = new ServiceCollection().AddWhizbang().Services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ProtectedPayloadLeases>().DefaultProjectionStorage).IsEqualTo(ProtectedStorage.Ciphertext);
    await Assert.That(provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value.DefaultProjectionStorage)
      .IsEqualTo(ProtectedStorage.Ciphertext);
  }

  [Test]
  [Arguments("Plaintext", ProtectedStorage.Plaintext)]
  [Arguments("plaintext", ProtectedStorage.Plaintext)]
  [Arguments("Ciphertext", ProtectedStorage.Ciphertext)]
  public async Task TheServiceDefault_ComesFromConfiguration_ForTheDefaultLeases_AndAKeyStoresLeasesAsync(string configured, ProtectedStorage expected) {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DataProtection:DefaultProjectionStorage"] = configured })
      .Build();
    var withoutStore = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
    withoutStore.AddWhizbang();
    var withStore = new ServiceCollection().AddSingleton<IConfiguration>(configuration);
    withStore.AddWhizbang();
    withStore.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var defaults = withoutStore.BuildServiceProvider();
    await using var keyed = withStore.BuildServiceProvider();

    await Assert.That(defaults.GetRequiredService<ProtectedPayloadLeases>().DefaultProjectionStorage).IsEqualTo(expected);
    await Assert.That(keyed.GetRequiredService<ProtectedPayloadLeases>().DefaultProjectionStorage).IsEqualTo(expected);
  }

  [Test]
  [Arguments("ServiceDefault")]
  [Arguments("Encrypted")]
  [Arguments("7")]
  public async Task AConfiguredDefault_ThatNamesNoStorage_IsRefused_NamingTheKeyAsync(string configured) {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DataProtection:DefaultProjectionStorage"] = configured })
      .Build();

    await Assert.That(() => DataProtectionOptions.Read(configuration))
      .Throws<InvalidOperationException>()
      .WithMessageContaining("Whizbang:DataProtection:DefaultProjectionStorage");
  }
}
