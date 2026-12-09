// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Client;

/// <summary>
/// Where the central-service client gets the access token it presents on every key call (#2852). The default exchanges
/// the service's key-pair credential (<see cref="CredentialExchangeTokenSource"/>); <see cref="TokenCredentialTokenSource"/>
/// exchanges a cloud identity's token instead. Register your own to take tokens from elsewhere.
/// </summary>
/// <docs>fundamentals/security/central-service#tokens</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralTokenSourceTests.cs</tests>
public interface ICentralTokenSource {
  /// <summary>
  /// An access token for the central service: the cached one while it is fresh, otherwise a new one.
  /// </summary>
  /// <param name="refresh"><see langword="true"/> to get a new token whatever is cached: the central service refused the cached one.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The access token.</returns>
  /// <exception cref="CentralServiceUnavailableException">The central service did not answer.</exception>
  /// <exception cref="CentralAccessDeniedException">The central service refused the credential.</exception>
  ValueTask<string> GetAccessTokenAsync(bool refresh = false, CancellationToken cancellationToken = default);
}

/// <summary>
/// Exchanges a credential for an access token at the central service's token endpoint and keeps it until four fifths of
/// its lifetime has passed, so a token is replaced before it expires. One exchange runs at a time.
/// </summary>
internal sealed class CentralTokenExchange(IHttpClientFactory httpClients, TimeProvider timeProvider) : IDisposable {
  private readonly SemaphoreSlim _gate = new(1, 1);
  private (string Token, DateTimeOffset RefreshAt)? _cached;

  internal async ValueTask<string> GetAsync(bool refresh, Func<CancellationToken, ValueTask<TokenRequest>> credential, CancellationToken cancellationToken) {
    _cached = null;
    throw new NotImplementedException();
  }

  public void Dispose() => _gate.Dispose();

  private string? _fresh() => _cached is { } cached && timeProvider.GetUtcNow() < cached.RefreshAt ? cached.Token : null;
}
