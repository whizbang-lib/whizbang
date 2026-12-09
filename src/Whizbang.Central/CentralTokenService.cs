// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Central.Client;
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
    throw new NotImplementedException();
  }

  /// <summary>The caller an access token names, or <see langword="null"/> when it is not one of this service's valid tokens.</summary>
  internal async ValueTask<CentralCaller?> ValidateAsync(string? accessToken, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private async ValueTask<(CentralCaller?, string?)> _fromAssertionAsync(string assertion, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  private async ValueTask<(CentralCaller?, string?)> _fromExternalAsync(string external, CancellationToken cancellationToken) {
    throw new NotImplementedException();
  }

  // Unexpired (with the skew), and not issued for later.
  private bool _live(JwtToken token) {
    throw new NotImplementedException();
  }
}
