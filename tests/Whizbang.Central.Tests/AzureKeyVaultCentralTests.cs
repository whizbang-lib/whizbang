// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Azure.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.AzureKeyVault;

namespace Whizbang.Central.Tests;

/// <summary>
/// #3065: the Azure Key Vault backend's registration. Its key is bound from configuration or set in code; the vault is
/// reached with the host's <see cref="TokenCredential"/>; without a key or a credential it does not start; and the central
/// service's registration makes it the key backend, in either order, with the key database's own key still readable.
/// </summary>
/// <code-under-test>src/Whizbang.Central.AzureKeyVault/AzureKeyVaultCentralServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.AzureKeyVault/AzureKeyVaultCentralOptions.cs</code-under-test>
public class AzureKeyVaultCentralTests {
  private const string KEY = "https://contoso.vault.azure.net/keys/whizbang-central";

  [Test]
  public async Task TheVaultKey_IsBoundFromConfiguration_AndCodeWinsAsync() {
    await using var configured = _services(KEY + "/").BuildServiceProvider();
    await using var inCode = _services(KEY, options => options.KeyId = new Uri("https://other.vault.azure.net/keys/central")).BuildServiceProvider();
    await using var twice = _services(KEY, more: static s => s.AddWhizbangCentralAzureKeyVault(static o => o.KeyId = new Uri("https://ignored.example/keys/k")))
      .BuildServiceProvider();

    var vault = configured.GetRequiredService<ICentralKeyVault>();

    await Assert.That(vault.Name).IsEqualTo("azure-key-vault");
    await Assert.That(vault.KeyName).IsEqualTo(KEY).Because("the key's identifier, without a trailing slash, names the key encryption key");
    await Assert.That(inCode.GetRequiredService<ICentralKeyVault>().KeyName).IsEqualTo("https://other.vault.azure.net/keys/central");
    await Assert.That(twice.GetRequiredService<ICentralKeyVault>().KeyName).IsEqualTo(KEY).Because("a second call adds nothing");
    await Assert.That(AzureKeyVaultCentralOptions.Read(null).KeyId).IsNull();
    await Assert.That(AzureKeyVaultCentralOptions.Read(new ConfigurationBuilder().Build()).KeyId).IsNull();
    await Assert.That(AzureKeyVaultCentralOptions.Read(_configuration(string.Empty)).KeyId).IsNull();
  }

  [Test]
  public async Task WithoutAKeyOrACredential_TheBackendRefusesToStart_SayingWhatIsMissingAsync() {
    await using var noKey = _services(null).BuildServiceProvider();
    var noCredential = new ServiceCollection();
    noCredential.AddSingleton<IConfiguration>(_configuration(KEY));
    noCredential.AddWhizbangCentralAzureKeyVault();
    await using var noCredentialProvider = noCredential.BuildServiceProvider();

    var missingKey = await Assert.That(() => noKey.GetRequiredService<ICentralKeyVault>()).Throws<InvalidOperationException>();
    var missingCredential = await Assert.That(() => noCredentialProvider.GetRequiredService<ICentralKeyVault>()).Throws<InvalidOperationException>();

    await Assert.That(missingKey!.Message).Contains("Whizbang:Central:AzureKeyVault:KeyId");
    await Assert.That(missingCredential!.Message).Contains("TokenCredential");
  }

  [Test]
  public async Task TheCentralRegistration_MakesTheVaultTheKeyBackend_InEitherOrder_KeepingTheKeyDatabasesKeyReadableAsync() {
    foreach (var vaultFirst in new[] { true, false }) {
      var services = _services(KEY);
      if (vaultFirst) {
        services.AddWhizbangCentral(keyDatabase: _keyDatabase);
      } else {
        var reordered = new ServiceCollection();
        reordered.AddSingleton<IConfiguration>(_configuration(KEY));
        reordered.AddSingleton<TokenCredential>(new NoCredential());
        reordered.AddWhizbangCentral(keyDatabase: _keyDatabase);
        reordered.AddWhizbangCentralAzureKeyVault();
        services = reordered;
      }
      await using var provider = services.BuildServiceProvider();

      var protection = provider.GetRequiredService<CentralKeyProtection>();

      await Assert.That(protection.Backend).IsEqualTo("azure-key-vault");
      await Assert.That(protection.Sources).IsEquivalentTo([WhizbangCentralOptions.KEY_DATABASE_BACKEND]);
      await Assert.That(protection.Wrapper.KeyId).IsEqualTo($"vault:azure-key-vault:{KEY}");
    }
  }

  private static void _keyDatabase(Whizbang.Data.Postgres.DataProtection.SubjectKeyDatabaseOptions options) {
    options.ConnectionString = "Host=central-test-unused";
    options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  }

  private static ServiceCollection _services(string? key, Action<AzureKeyVaultCentralOptions>? configure = null, Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(_configuration(key));
    services.AddSingleton<TokenCredential>(new NoCredential());
    services.AddWhizbangCentralAzureKeyVault(configure);
    more?.Invoke(services);
    return services;
  }

  private static IConfiguration _configuration(string? key) =>
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:Central:AzureKeyVault:KeyId"] = key }).Build();

  /// <summary>A credential no test asks for a token: registration and options only.</summary>
  private sealed class NoCredential : TokenCredential {
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("No vault is called in a unit test.");

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      throw new InvalidOperationException("No vault is called in a unit test.");
  }
}
