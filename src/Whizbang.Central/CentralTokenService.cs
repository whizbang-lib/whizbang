// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Central.Client;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Central;

/// <summary>
/// The central service's token issuer (#2852). It exchanges a service's proof of identity for a short-lived ES256 access
/// token that names the service and carries its grants: either an assertion signed with an enrolled, unrevoked credential's
/// private key, or a token from a trusted external issuer for an identity mapped to an enrolled service. Every key call
/// presents that access token, and nothing else is accepted.
/// </summary>
internal sealed class CentralTokenService(
    ICentralDirectory directory, CentralSigningKeys signingKeys, CentralTrustedIssuers trustedIssuers, WhizbangCentralOptions options,
    TimeProvider timeProvider) {
  /// <summary>The longest an assertion may live: a service's assertions are made for one exchange, not to be kept.</summary>
  internal static readonly TimeSpan MaxAssertionLifetime = TimeSpan.FromMinutes(5);

  internal const string GRANTS_CLAIM = "grants";
  internal const string IDENTITY_CLAIM = "wid";

  /// <summary>An access token for the identity <paramref name="request"/> proves, or why the proof is refused.</summary>
  internal async ValueTask<(TokenResponse? Token, string? Refusal)> ExchangeAsync(TokenRequest request, CancellationToken cancellationToken) {
    var (caller, refusal) = request switch {
      { Assertion: { Length: > 0 } assertion, ExternalToken: null } => await _fromAssertionAsync(assertion, cancellationToken).ConfigureAwait(false),
      { Assertion: null, ExternalToken: { Length: > 0 } external } => await _fromExternalAsync(external, cancellationToken).ConfigureAwait(false),
      _ => (null, "A token request carries exactly one of an assertion and an external token."),
    };
    if (caller is null) {
      return (null, refusal);
    }
    var (keyId, key) = await signingKeys.CurrentAsync(cancellationToken).ConfigureAwait(false);
    var now = timeProvider.GetUtcNow();
    var token = CompactJwt.SignEs256(key, keyId, writer => {
      writer.WriteString("iss", options.Issuer);
      writer.WriteString("aud", options.Issuer);
      writer.WriteString("sub", caller.Service);
      writer.WriteNumber("iat", now.ToUnixTimeSeconds());
      writer.WriteNumber("exp", now.Add(options.AccessTokenLifetime).ToUnixTimeSeconds());
      writer.WriteString("jti", ((Guid)TrackedGuid.New()).ToString("N"));
      writer.WriteString(IDENTITY_CLAIM, caller.Identity);
      writer.WriteStartArray(GRANTS_CLAIM);
      foreach (var grant in caller.Grants) {
        writer.WriteStringValue(grant);
      }
      writer.WriteEndArray();
    });
    return (new TokenResponse(token, (int)options.AccessTokenLifetime.TotalSeconds, "Bearer"), null);
  }

  /// <summary>The caller an access token names, or <see langword="null"/> when it is not one of this service's valid tokens.</summary>
  internal async ValueTask<CentralCaller?> ValidateAsync(string? accessToken, CancellationToken cancellationToken) {
    using var token = CompactJwt.Parse(accessToken);
    if (token?.KeyId is not { } keyId || await signingKeys.FindAsync(keyId, cancellationToken).ConfigureAwait(false) is not { } key
        || !CompactJwt.Verify(token, key) || token.Claim("iss") != options.Issuer || !token.Claims("aud").Contains(options.Issuer)
        || !_live(token) || token.Claim("sub") is not { Length: > 0 } service) {
      return null;
    }
    return new CentralCaller(service, token.Claims(GRANTS_CLAIM), token.Claim(IDENTITY_CLAIM) ?? service);
  }

  private async ValueTask<(CentralCaller?, string?)> _fromAssertionAsync(string assertion, CancellationToken cancellationToken) {
    using var token = CompactJwt.Parse(assertion);
    if (token is null) {
      return (null, "The assertion is not a token.");
    }
    if (!Guid.TryParse(token.KeyId, out var credentialId)
        || await directory.FindCredentialAsync(credentialId, cancellationToken).ConfigureAwait(false) is not { } credential) {
      return (null, "The assertion names no enrolled credential.");
    }
    if (credential.Revoked) {
      return (null, $"Credential {credentialId} of {credential.Service} is revoked.");
    }
    using (var publicKey = ECDsa.Create()) {
      publicKey.ImportSubjectPublicKeyInfo(credential.PublicKey, out _);
      if (!CompactJwt.VerifyEs256(token, publicKey)) {
        return (null, $"The assertion is not signed by credential {credentialId}.");
      }
    }
    if (token.Claim("iss") != credential.Service || token.Claim("sub") != credential.Service) {
      return (null, $"The assertion does not name {credential.Service}, the service credential {credentialId} belongs to.");
    }
    if (!token.Claims("aud").Contains(options.Issuer)) {
      return (null, $"The assertion is not addressed to {options.Issuer}.");
    }
    if (!_live(token) || token.Time("exp")!.Value > timeProvider.GetUtcNow() + MaxAssertionLifetime + options.ClockSkew) {
      return (null, $"The assertion has expired, or lives longer than {MaxAssertionLifetime.TotalMinutes} minutes.");
    }
    if (token.Claim("jti") is not { Length: > 0 } assertionId
        || !await directory.RecordAssertionAsync($"{credentialId:N}:{assertionId}", token.Time("exp")!.Value, cancellationToken).ConfigureAwait(false)) {
      return (null, "The assertion has no id, or was already used.");
    }
    return (new CentralCaller(credential.Service, credential.Grants, $"credential:{credentialId}"), null);
  }

  private async ValueTask<(CentralCaller?, string?)> _fromExternalAsync(string external, CancellationToken cancellationToken) {
    using var token = CompactJwt.Parse(external);
    if (token is null) {
      return (null, "The external token is not a token.");
    }
    if (token.Claim("iss") is not { } issuerName || trustedIssuers.Find(issuerName) is not { } issuer) {
      return (null, $"'{token.Claim("iss")}' is not a trusted issuer.");
    }
    if (token.KeyId is not { } keyId || await trustedIssuers.FindKeyAsync(issuer, keyId, cancellationToken).ConfigureAwait(false) is not { } key
        || !CompactJwt.Verify(token, key)) {
      return (null, $"The external token is not signed by a key {issuer.Issuer} publishes.");
    }
    if (!token.Claims("aud").Contains(issuer.Audience) || !_live(token)) {
      return (null, $"The external token is not addressed to {issuer.Audience}, or has expired.");
    }
    if (token.Claim(issuer.SubjectClaim) is not { Length: > 0 } subject
        || await directory.FindExternalIdentityAsync(issuer.Issuer, subject, cancellationToken).ConfigureAwait(false) is not { } mapped) {
      return (null, $"The identity '{token.Claim(issuer.SubjectClaim)}' of {issuer.Issuer} maps to no enrolled service.");
    }
    return (new CentralCaller(mapped.Service, mapped.Grants, $"external:{issuer.Issuer}|{subject}"), null);
  }

  // Unexpired (with the skew), and not issued for later.
  private bool _live(JwtToken token) {
    var now = timeProvider.GetUtcNow();
    return token.Time("exp") is { } expires && now < expires + options.ClockSkew
      && (token.Time("nbf") is not { } notBefore || now >= notBefore - options.ClockSkew);
  }
}
