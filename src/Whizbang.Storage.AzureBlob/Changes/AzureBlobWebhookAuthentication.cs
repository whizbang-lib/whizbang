// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Configuration;
using Whizbang.Core.Security;

namespace Whizbang.Storage.AzureBlob;

/// <summary>Decides who may post to the webhook source (#3241), from the request's bearer value alone.</summary>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
internal interface IAzureBlobWebhookAuthentication {
  /// <summary>Why the caller is refused, for this service's log, or <see langword="null"/> when it may post.</summary>
  /// <param name="bearer">What followed <c>Bearer</c> in the <c>Authorization</c> header.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The refusal. It throws when it cannot tell, for example because the signing keys cannot be read.</returns>
  ValueTask<string?> RefusalAsync(string? bearer, CancellationToken cancellationToken);
}

/// <summary>
/// The shared secret (#3241), compared in constant time: both sides are hashed first, so neither the content nor the length
/// of the secret shows in the time taken, and both secrets are always compared.
/// </summary>
/// <param name="secret">The secret.</param>
/// <param name="previous">The one before it, still accepted, or <see langword="null"/>.</param>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobWebhookAuthenticationTests.cs</tests>
internal sealed class SharedSecretAuthentication(SensitiveString secret, SensitiveString? previous) : IAzureBlobWebhookAuthentication {
  private readonly byte[] _secret = _hash(secret.Reveal());
  private readonly byte[] _previous = _hash((previous ?? secret).Reveal());

  /// <inheritdoc />
  public ValueTask<string?> RefusalAsync(string? bearer, CancellationToken cancellationToken) {
    var given = _hash(bearer ?? string.Empty);
    // Both are compared before either answer is used, so how long it takes does not say which one was close.
    var isCurrent = CryptographicOperations.FixedTimeEquals(given, _secret);
    var isPrevious = CryptographicOperations.FixedTimeEquals(given, _previous);
    return ValueTask.FromResult(isCurrent || isPrevious ? null : "it does not carry the shared secret");
  }

  private static byte[] _hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>What Microsoft Entra publishes about one of its token versions: who issues them and where the keys are.</summary>
internal sealed record EntraMetadata(
  [property: JsonPropertyName("issuer")] string Issuer, [property: JsonPropertyName("jwks_uri")] Uri KeysUri);

[JsonSerializable(typeof(EntraMetadata))]
[JsonSerializable(typeof(JwksResponse))]
internal sealed partial class EntraJsonContext : JsonSerializerContext;

/// <summary>
/// Event Grid's Microsoft Entra token (#3241): signed by a key the tenant publishes, issued by the tenant, for the configured
/// audience, to the configured application, and in its lifetime. The issuer and the keys come from the tenant's OpenID
/// metadata, read when first needed, once a day after that, and when a token names a key not seen yet, at most once per
/// <see cref="RetryAfter"/> so a stream of made-up key ids cannot make this service hammer Microsoft Entra.
/// </summary>
/// <remarks>
/// Event Grid never delivers again what is answered 401. So a token is refused only when it was checked against keys just
/// read or already known; when the keys cannot be read, or were read a moment ago, it throws, and the caller is asked to come
/// back.
/// </remarks>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
/// <tests>tests/Whizbang.Storage.AzureBlob.Tests/AzureBlobWebhookAuthenticationTests.cs</tests>
internal sealed partial class EntraTokenAuthentication(
    AzureBlobWebhookOptions options, IHttpClientFactory httpClients, TimeProvider time, ILogger logger) : IAzureBlobWebhookAuthentication, IDisposable {
  /// <summary>The name of the HTTP client the metadata and the keys are read through; Whizbang infrastructure.</summary>
  internal const string HTTP_CLIENT = "Whizbang.Storage.AzureBlob.WebhookKeys";

  /// <summary>How long after one attempt to read a version's keys the next may follow.</summary>
  internal static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

  /// <summary>How long keys are used before they are read again, so a key the tenant withdrew stops working.</summary>
  internal static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(1);

  // What the clocks of two hosts may differ by.
  private static readonly TimeSpan _clockSkew = TimeSpan.FromMinutes(5);

  private readonly PublishedKeys _v1 = new("");
  private readonly PublishedKeys _v2 = new("v2.0/");
  private readonly SemaphoreSlim _gate = new(1, 1);

  /// <inheritdoc />
  public async ValueTask<string?> RefusalAsync(string? bearer, CancellationToken cancellationToken) {
    using var token = CompactJwt.Parse(bearer);
    if (token?.KeyId is not { } keyId) {
      return "it carries no token";
    }
    // Only chooses which of the tenant's two metadata documents the token is checked against; the check covers the claim.
    var isV1 = token.Claim("ver") == "1.0";
    var (issuer, key) = await _findAsync(isV1 ? _v1 : _v2, keyId, cancellationToken).ConfigureAwait(false);
    if (key is null || !CompactJwt.Verify(token, key)) {
      return "its token is not signed by a key of the tenant";
    }
    if (!string.Equals(token.Claim("iss"), issuer, StringComparison.Ordinal)) {
      return "its token is of another issuer";
    }
    if (!token.Claims("aud").Contains(options.Audience, StringComparer.Ordinal)) {
      return "its token is for another audience";
    }
    if (!string.Equals(token.Claim(isV1 ? "appid" : "azp"), options.AllowedApplicationId, StringComparison.OrdinalIgnoreCase)) {
      return "its token was issued to another application";
    }
    var now = time.GetUtcNow();
    return token.Time("exp") is { } expires && expires + _clockSkew > now && (token.Time("nbf") is not { } notBefore || notBefore - _clockSkew <= now)
      ? null
      : "its token is not in its lifetime";
  }

  /// <inheritdoc />
  public void Dispose() => _gate.Dispose();

  // The version's issuer, and its key by that id: null when keys just read do not have it.
  private async ValueTask<(string Issuer, JwkWire? Key)> _findAsync(PublishedKeys published, string keyId, CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try {
      var now = time.GetUtcNow();
      var known = published.Find(keyId);
      var due = known is null || now - published.ReadAt >= RefreshAfter;
      if (due && now - published.TriedAt >= RetryAfter) {
        published.TriedAt = now;
        try {
          await _readAsync(published, cancellationToken).ConfigureAwait(false);
          published.ReadAt = now;
          known = published.Find(keyId);
        } catch (Exception ex) when (known is not null) {
          LogRefreshFailed(logger, ex, RetryAfter.TotalSeconds);
        }
      }
      return known is not null || published.ReadAt == now
        ? (published.Issuer, known)
        : throw new InvalidOperationException("The tenant's signing keys were asked for a moment ago and did not include this token's.");
    } finally {
      _gate.Release();
    }
  }

  private async Task _readAsync(PublishedKeys published, CancellationToken cancellationToken) {
    var client = httpClients.CreateClient(HTTP_CLIENT);
    var address = $"{options.Authority.AbsoluteUri.TrimEnd('/')}/{options.TenantId}/{published.Path}.well-known/openid-configuration";
    var metadata = await client.GetFromJsonAsync(address, EntraJsonContext.Default.EntraMetadata, cancellationToken).ConfigureAwait(false);
    var keys = await client.GetFromJsonAsync(metadata!.KeysUri, EntraJsonContext.Default.JwksResponse, cancellationToken).ConfigureAwait(false);
    published.Issuer = metadata.Issuer;
    published.Keys = keys!.Keys;
  }

  /// <summary>What was last read of one token version's metadata.</summary>
  private sealed class PublishedKeys(string path) {
    public string Path { get; } = path;
    public string Issuer { get; set; } = string.Empty;
    public IReadOnlyList<JwkWire> Keys { get; set; } = [];
    public DateTimeOffset ReadAt { get; set; } = DateTimeOffset.MinValue;
    public DateTimeOffset TriedAt { get; set; } = DateTimeOffset.MinValue;

    public JwkWire? Find(string keyId) => Keys.FirstOrDefault(k => k.Kid == keyId);
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "Storage changes: the tenant's signing keys could not be read again; the known ones stay in use, and are asked for again in {Seconds}s")]
  static partial void LogRefreshFailed(ILogger logger, Exception exception, double seconds);
}
