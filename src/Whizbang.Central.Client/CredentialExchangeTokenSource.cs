// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Core.Security;

namespace Whizbang.Central.Client;

/// <summary>
/// The default <see cref="ICentralTokenSource"/> (#2852): proves possession of the service's enrolled key pair with a
/// short-lived assertion (an ES256 JWT naming the service, the credential and the central service, signed with the private
/// key) and exchanges it for an access token. The private key never leaves the service; only its public half is enrolled.
/// </summary>
/// <docs>fundamentals/security/central-service#tokens</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralTokenSourceTests.cs</tests>
public sealed class CredentialExchangeTokenSource : ICentralTokenSource, IDisposable {
  /// <summary>How long an assertion is valid: long enough to cross the network, short enough to be useless when replayed later.</summary>
  public static readonly TimeSpan AssertionLifetime = TimeSpan.FromMinutes(2);

  private readonly CentralTokenExchange _exchange;
  private readonly TimeProvider _timeProvider;
  private readonly ECDsa _key;
  private readonly string _service;
  private readonly Guid _credentialId;
  private readonly string _audience;

  /// <summary>Creates the source.</summary>
  /// <param name="httpClients">Creates the central-service HTTP client.</param>
  /// <param name="options">The client settings: the service, its credential id and private key.</param>
  /// <param name="timeProvider">The clock.</param>
  /// <exception cref="InvalidOperationException">The service name, credential id or private key is not configured.</exception>
  public CredentialExchangeTokenSource(IHttpClientFactory httpClients, CentralClientOptions options, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(httpClients);
    ArgumentNullException.ThrowIfNull(options);
    ArgumentNullException.ThrowIfNull(timeProvider);
    if (string.IsNullOrWhiteSpace(options.Service) || options.CredentialId is not { } credentialId
        || string.IsNullOrWhiteSpace(options.PrivateKey?.Reveal())) {
      throw new InvalidOperationException(
        $"The central-service client needs this service's enrolled credential: set {CentralClientOptions.SECTION}:Service, "
        + $"{CentralClientOptions.SECTION}:CredentialId and {CentralClientOptions.SECTION}:PrivateKey (the PEM private key "
        + "whose public half was enrolled), or authenticate with a cloud identity (TokenScope and a TokenCredential).");
    }
    _key = ECDsa.Create();
    _key.ImportFromPem(options.PrivateKey.Reveal());
    _service = options.Service;
    _credentialId = credentialId;
    _audience = options.Audience;
    _timeProvider = timeProvider;
    _exchange = new CentralTokenExchange(httpClients, timeProvider);
  }

  /// <inheritdoc />
  public ValueTask<string> GetAccessTokenAsync(bool refresh = false, CancellationToken cancellationToken = default) =>
    _exchange.GetAsync(refresh, _ => ValueTask.FromResult(new TokenRequest(CreateAssertion(), null)), cancellationToken);

  /// <summary>A new assertion: this service's proof of holding its credential's private key, valid for <see cref="AssertionLifetime"/>.</summary>
  /// <returns>The compact ES256 token.</returns>
  public string CreateAssertion() {
    var now = _timeProvider.GetUtcNow();
    return CompactJwt.SignEs256(_key, _credentialId.ToString("D"), writer => {
      writer.WriteString("iss", _service);
      writer.WriteString("sub", _service);
      writer.WriteString("aud", _audience);
      writer.WriteNumber("iat", now.ToUnixTimeSeconds());
      writer.WriteNumber("exp", now.Add(AssertionLifetime).ToUnixTimeSeconds());
      writer.WriteString("jti", ((Guid)Whizbang.Core.ValueObjects.TrackedGuid.New()).ToString("N"));
    });
  }

  /// <inheritdoc />
  public void Dispose() {
    _exchange.Dispose();
    _key.Dispose();
  }
}
