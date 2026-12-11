// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Core;

namespace Whizbang.Central.Client;

/// <summary>
/// An <see cref="ICentralTokenSource"/> for a service that authenticates with a cloud identity (#2852), such as Entra
/// workload or managed identity: it asks the <see cref="TokenCredential"/> for a token for the configured scope and
/// exchanges it at the central service, which accepts it only from a trusted issuer and only for an identity mapped to an
/// enrolled service.
/// </summary>
/// <docs>fundamentals/security/central-service#cloud-identity</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralTokenSourceTests.cs</tests>
public sealed class TokenCredentialTokenSource : ICentralTokenSource, IDisposable {
  private readonly CentralTokenExchange _exchange;
  private readonly TokenCredential _credential;
  private readonly TokenRequestContext _context;

  /// <summary>Creates the source.</summary>
  /// <param name="httpClients">Creates the central-service HTTP client.</param>
  /// <param name="credential">The cloud identity.</param>
  /// <param name="scope">The scope to ask the identity for.</param>
  /// <param name="timeProvider">The clock.</param>
  public TokenCredentialTokenSource(IHttpClientFactory httpClients, TokenCredential credential, string scope, TimeProvider timeProvider) {
    ArgumentNullException.ThrowIfNull(httpClients);
    ArgumentNullException.ThrowIfNull(credential);
    ArgumentException.ThrowIfNullOrWhiteSpace(scope);
    ArgumentNullException.ThrowIfNull(timeProvider);
    _credential = credential;
    _context = new TokenRequestContext([scope]);
    _exchange = new CentralTokenExchange(httpClients, timeProvider);
  }

  /// <inheritdoc />
  public ValueTask<string> GetAccessTokenAsync(bool refresh = false, CancellationToken cancellationToken = default) =>
    _exchange.GetAsync(refresh, async ct => {
      var external = await _credential.GetTokenAsync(_context, ct).ConfigureAwait(false);
      return new TokenRequest(null, external.Token);
    }, cancellationToken);

  /// <inheritdoc />
  public void Dispose() => _exchange.Dispose();
}
