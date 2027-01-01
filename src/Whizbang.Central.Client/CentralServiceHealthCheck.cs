// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Whizbang.Central.Client;

/// <summary>
/// Whether the central service is reachable (#2852): its public signing keys answer. Registered as <c>whizbang-central</c>,
/// tagged <c>whizbang</c> and <c>central</c> but not <c>ready</c>: a central-service outage does not take every service out
/// of its load balancer, since cached keys keep working and anything that needs a missing key fails or waits on its own.
/// </summary>
/// <param name="httpClients">Creates the central-service HTTP client.</param>
/// <docs>fundamentals/security/central-service#health</docs>
/// <tests>tests/Whizbang.Central.Client.Tests/CentralClientRegistrationTests.cs</tests>
public sealed class CentralServiceHealthCheck(IHttpClientFactory httpClients) : IHealthCheck {
  /// <summary>The registration's name.</summary>
  public const string NAME = "whizbang-central";

  private readonly IHttpClientFactory _httpClients = httpClients ?? throw new ArgumentNullException(nameof(httpClients));

  /// <inheritdoc />
  public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(context);
    var client = _httpClients.CreateClient(CentralRoutes.HTTP_CLIENT);
    using var request = new HttpRequestMessage(HttpMethod.Get, CentralRoutes.JWKS) {
      Version = System.Net.HttpVersion.Version20,
      VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
    };
    try {
      var reply = await CentralHttp.SendAsync(client, request, CentralJsonContext.Default.JwksResponse, cancellationToken).ConfigureAwait(false);
      return reply.Value is not null
        ? HealthCheckResult.Healthy($"The central service at {client.BaseAddress} answered.")
        : new HealthCheckResult(context.Registration.FailureStatus, $"{client.BaseAddress} is not a central service: {reply.Refusal}.");
    } catch (CentralServiceUnavailableException ex) {
      return new HealthCheckResult(context.Registration.FailureStatus, ex.Message, ex);
    }
  }
}
