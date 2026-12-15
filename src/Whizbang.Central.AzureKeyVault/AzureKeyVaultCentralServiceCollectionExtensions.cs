// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Core;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Whizbang.Central.AzureKeyVault;

/// <summary>Registers Azure Key Vault as the central service's key backend.</summary>
/// <docs>fundamentals/security/central-service#azure-key-vault</docs>
/// <tests>tests/Whizbang.Central.Tests/AzureKeyVaultCentralTests.cs</tests>
public static class AzureKeyVaultCentralServiceCollectionExtensions {
  /// <summary>
  /// Keeps the central service's key encryption key in Azure Key Vault (#3065): binds
  /// <see cref="AzureKeyVaultCentralOptions"/> from <c>Whizbang:Central:AzureKeyVault</c>, then applies
  /// <paramref name="configure"/>, and registers the vault, which <c>AddWhizbangCentral()</c> makes the key backend (unless
  /// <c>Whizbang:Central:KeyBackend</c> names another). The vault is reached with the <c>Azure.Core.TokenCredential</c>
  /// the host registers. A key database's own key encryption key that is still configured stays readable, so its keys are
  /// served while <c>whizbang central migrate-keys</c> moves them; remove it once the migration reports nothing left.
  /// Either order with <c>AddWhizbangCentral()</c> works; a second call adds nothing.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="configure">Sets the options in code; wins over configuration.</param>
  /// <returns>The service collection.</returns>
  public static IServiceCollection AddWhizbangCentralAzureKeyVault(this IServiceCollection services, Action<AzureKeyVaultCentralOptions>? configure = null) {
    ArgumentNullException.ThrowIfNull(services);
    services.TryAddSingleton(sp => {
      var options = AzureKeyVaultCentralOptions.Read(sp.GetService<IConfiguration>());
      configure?.Invoke(options);
      return options;
    });
    services.TryAddSingleton<ICentralKeyVault>(static sp => {
      var options = sp.GetRequiredService<AzureKeyVaultCentralOptions>();
      var keyId = options.KeyId ?? throw new InvalidOperationException(
        $"The central service's Azure Key Vault backend has no key: set {AzureKeyVaultCentralOptions.SECTION}:KeyId to the Key Vault "
        + "key that wraps its key encryption key (for example https://contoso.vault.azure.net/keys/whizbang-central).");
      var credential = sp.GetService<TokenCredential>() ?? throw new InvalidOperationException(
        "The central service's Azure Key Vault backend reaches the vault with the Azure.Core.TokenCredential in the service "
        + "collection, and none is registered: register one (a managed or workload identity, for example).");
      return new AzureKeyVaultCentralKeyVault(keyId, credential, options.KeyClientOptions ?? new KeyClientOptions(),
        options.CryptographyClientOptions ?? new CryptographyClientOptions());
    });
    return services;
  }
}
