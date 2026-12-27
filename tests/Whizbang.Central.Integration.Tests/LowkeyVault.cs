// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Keys;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Whizbang.Testing.Containers;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// An Azure Key Vault emulator (Lowkey Vault) for the test run, started on first use (#3065). It speaks the Key Vault REST
/// API over TLS with a self-signed certificate and accepts any bearer token, so the Azure SDK reaches it with a placeholder
/// credential, a transport that trusts its certificate, and challenge resource verification off. Each test creates a key of
/// its own, so tests never share one.
/// </summary>
internal static class LowkeyVault {
  private const int PORT = 8443;
  private static Uri? _vault;

  /// <summary>A credential the emulator accepts: any token.</summary>
  internal static TokenCredential Credential { get; } = new PlaceholderCredential();

  /// <summary>Client options that reach the emulator.</summary>
  internal static TOptions Options<TOptions>(TOptions options) where TOptions : ClientOptions {
    options.Transport = new HttpClientTransport(new HttpClientHandler {
      // The emulator serves a self-signed certificate: it is accepted from the emulator's own port and nowhere else.
      ServerCertificateCustomValidationCallback = static (request, _, _, errors) =>
        errors == System.Net.Security.SslPolicyErrors.None || (_vault is { } vault && request.RequestUri?.Port == vault.Port),
    });
    return options;
  }

  /// <summary>Starts the emulator once, creates an RSA key of the test's own, and returns its identifier (without a version).</summary>
  internal static async Task<Uri> CreateKeyAsync(CancellationToken cancellationToken) {
    var vault = await _startAsync(cancellationToken);
    var keys = new KeyClient(vault, Credential, Options(new KeyClientOptions { DisableChallengeResourceVerification = true }));
    var name = "central-" + Guid.NewGuid().ToString("N");
    // Wrap and unwrap are what the central service uses; the emulator also checks encrypt and decrypt for them.
    var options = new CreateRsaKeyOptions(name) { KeySize = 2048 };
    options.KeyOperations.Add(KeyOperation.WrapKey);
    options.KeyOperations.Add(KeyOperation.UnwrapKey);
    options.KeyOperations.Add(KeyOperation.Encrypt);
    options.KeyOperations.Add(KeyOperation.Decrypt);
    await keys.CreateRsaKeyAsync(options, cancellationToken);
    return new Uri(vault, "keys/" + name);
  }

  /// <summary>Makes a new version of <paramref name="key"/> current, as rotating it in Key Vault does (#3089).</summary>
  internal static async Task RotateKeyAsync(Uri key) {
    var keys = new KeyClient(await _startAsync(), Credential, Options(new KeyClientOptions { DisableChallengeResourceVerification = true }));
    var options = new CreateRsaKeyOptions(key.Segments[^1].TrimEnd('/')) { KeySize = 2048 };
    options.KeyOperations.Add(KeyOperation.WrapKey);
    options.KeyOperations.Add(KeyOperation.UnwrapKey);
    options.KeyOperations.Add(KeyOperation.Encrypt);
    options.KeyOperations.Add(KeyOperation.Decrypt);
    await keys.CreateRsaKeyAsync(options);
  }

  /// <summary>The names of every key in the emulator's vault.</summary>
  internal static async Task<List<string>> KeyNamesAsync() {
    var keys = new KeyClient(await _startAsync(), Credential, Options(new KeyClientOptions { DisableChallengeResourceVerification = true }));
    List<string> names = [];
    await foreach (var key in keys.GetPropertiesOfKeysAsync()) {
      names.Add(key.Name);
    }
    return names;
  }

  /// <summary>
  /// The emulator, started once on first use through <see cref="ReaperFreeContainers"/> (#3275): no resource reaper (a
  /// reaper that failed its start under load failed this suite's every test on its name), ready only once the vault has
  /// answered a request, and removed when the process exits. A failed start surfaces once, with its cause.
  /// </summary>
  private static readonly SharedTestResource<IContainer> _emulator = new("Lowkey Vault", cancellationToken =>
    ReaperFreeContainers.StartAsync(
      // Testcontainers applies the CI mirror prefix itself.
      new ContainerBuilder(CiImages.LOWKEY_VAULT)
        .WithPortBinding(PORT, assignRandomHostPort: true)
        // The emulator serves its vault on any port, so the mapped one reaches it.
        .WithEnvironment("LOWKEY_ARGS", "--LOWKEY_VAULT_RELAXED_PORTS=true")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Started [A-Za-z]+App in")),
      "Lowkey Vault",
      static async (container, ready) => {
        var keys = new KeyClient(_vaultOf(container), Credential, Options(new KeyClientOptions { DisableChallengeResourceVerification = true }));
        // One page of the key listing: the vault answered over TLS with the placeholder credential.
        await using var listing = keys.GetPropertiesOfKeysAsync(ready).GetAsyncEnumerator(ready);
        _ = await listing.MoveNextAsync();
      },
      cancellationToken));

  private static async Task<Uri> _startAsync(CancellationToken cancellationToken = default) =>
    _vaultOf(await _emulator.GetAsync(cancellationToken));

  /// <summary>The emulator's vault. The default vault answers to localhost, so a loopback address is named that way.</summary>
  private static Uri _vaultOf(IContainer container) {
    var host = container.Hostname is "127.0.0.1" or "::1" ? "localhost" : container.Hostname;
    return _vault = new Uri($"https://{host}:{container.GetMappedPublicPort(PORT)}/");
  }

  private sealed class PlaceholderCredential : TokenCredential {
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      new("emulator-accepts-any-token", DateTimeOffset.MaxValue);

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      ValueTask.FromResult(GetToken(requestContext, cancellationToken));
  }
}
