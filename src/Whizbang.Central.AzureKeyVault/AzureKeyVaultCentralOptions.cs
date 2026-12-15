// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.Configuration;

namespace Whizbang.Central.AzureKeyVault;

/// <summary>
/// Settings of the central service's Azure Key Vault backend (#3065), bound from <c>Whizbang:Central:AzureKeyVault</c>
/// (environment form <c>Whizbang__Central__AzureKeyVault__KeyId</c>). Code set in the registration's callback wins over
/// configuration. The vault is reached with the <c>Azure.Core.TokenCredential</c> the host registers (managed or workload
/// identity), so no secret is in configuration.
/// </summary>
/// <docs>fundamentals/security/central-service#azure-key-vault</docs>
/// <tests>tests/Whizbang.Central.Tests/AzureKeyVaultCentralTests.cs</tests>
public sealed class AzureKeyVaultCentralOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:Central:AzureKeyVault";

  /// <summary>
  /// The Key Vault key that wraps the central service's key encryption key (<c>Whizbang:Central:AzureKeyVault:KeyId</c>),
  /// for example <c>https://contoso.vault.azure.net/keys/whizbang-central</c>: an RSA key (2048 bits or more, or RSA-HSM)
  /// that permits wrapKey and unwrapKey. Name it without a version to wrap under its current version; each wrap records the
  /// exact version, so a rotated key still unwraps what an earlier version wrapped. The identity needs get, wrapKey and
  /// unwrapKey on it (the Key Vault Crypto User role). Required.
  /// </summary>
  public Uri? KeyId { get; set; }

  /// <summary>
  /// The options of the client that wraps and unwraps, for retries, a proxy, or an emulator's transport; set in code only.
  /// The Azure SDK's defaults when <see langword="null"/>.
  /// </summary>
  public CryptographyClientOptions? CryptographyClientOptions { get; set; }

  /// <summary>
  /// The options of the client that reads the key's current version before a wrap (a key named without a version); set in
  /// code only. The Azure SDK's defaults when <see langword="null"/>.
  /// </summary>
  public KeyClientOptions? KeyClientOptions { get; set; }

  /// <summary>Reads the options from <c>Whizbang:Central:AzureKeyVault</c>; absent keys keep their defaults.</summary>
  /// <param name="configuration">The configuration, or <see langword="null"/>.</param>
  /// <returns>The options.</returns>
  internal static AzureKeyVaultCentralOptions Read(IConfiguration? configuration) =>
    new() { KeyId = configuration?.GetSection(SECTION)["KeyId"] is { Length: > 0 } key ? new Uri(key, UriKind.Absolute) : null };
}
