// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Json;
using System.Text.Json;
using Whizbang.Central.Client;

namespace Whizbang.Central;
using Whizbang.Core.Security;

/// <summary>
/// The trusted external issuers' signing keys (#2852): read from the configured JSON Web Key Set, inline or fetched from
/// the issuer's address and fetched again when a token names a key not seen yet (an issuer rotating its keys), at most once
/// a minute per issuer so a stream of tokens with made-up key ids cannot make the central service hammer the issuer.
/// </summary>
internal sealed class CentralTrustedIssuers(WhizbangCentralOptions options, IHttpClientFactory httpClients, TimeProvider timeProvider) : IDisposable {
  /// <summary>The name of the HTTP client trusted issuers' keys are fetched through; Whizbang infrastructure, like the key client.</summary>
  internal const string HTTP_CLIENT = "Whizbang.Central.TrustedIssuers";

  private static readonly TimeSpan _refetchAfter = TimeSpan.FromMinutes(1);
  private readonly Dictionary<string, (IReadOnlyList<JwkWire> Keys, DateTimeOffset FetchedAt)> _keys = new(StringComparer.Ordinal);
  private readonly SemaphoreSlim _gate = new(1, 1);

  /// <summary>The trusted issuer named exactly <paramref name="issuer"/>, or <see langword="null"/>.</summary>
  internal CentralTrustedIssuer? Find(string issuer) =>
    options.TrustedIssuers.FirstOrDefault(t => string.Equals(t.Issuer, issuer, StringComparison.Ordinal));

  /// <summary>The issuer's key <paramref name="keyId"/>, or <see langword="null"/> when it publishes none by that id.</summary>
  internal async ValueTask<JwkWire?> FindKeyAsync(CentralTrustedIssuer issuer, string keyId, CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var now = timeProvider.GetUtcNow();
      if (!_keys.TryGetValue(issuer.Issuer, out var known)
          || (known.Keys.All(k => k.Kid != keyId) && now - known.FetchedAt >= _refetchAfter)) {
        known = (await _fetchAsync(issuer, cancellationToken).ConfigureAwait(false), now);
        _keys[issuer.Issuer] = known;
      }
      return known.Keys.FirstOrDefault(k => k.Kid == keyId);
    } finally {
      _gate.Release();
    }
  }

  public void Dispose() => _gate.Dispose();

  private async ValueTask<IReadOnlyList<JwkWire>> _fetchAsync(CentralTrustedIssuer issuer, CancellationToken cancellationToken) {
    if (!string.IsNullOrWhiteSpace(issuer.Jwks)) {
      return JsonSerializer.Deserialize(issuer.Jwks, CentralJsonContext.Default.JwksResponse)?.Keys ?? [];
    }
    if (issuer.JwksUri is null) {
      throw new InvalidOperationException(
        $"Trusted issuer {issuer.Issuer} has neither Jwks nor JwksUri: set one in {WhizbangCentralOptions.SECTION}:TrustedIssuers.");
    }
    var client = httpClients.CreateClient(HTTP_CLIENT);
    return (await client.GetFromJsonAsync(issuer.JwksUri, CentralJsonContext.Default.JwksResponse, cancellationToken).ConfigureAwait(false))?.Keys ?? [];
  }
}
