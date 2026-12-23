// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Docker.DotNet;
using DotNet.Testcontainers.Configurations;

namespace Whizbang.Testing.Containers;

/// <summary>
/// The Docker endpoint Testcontainers discovered, with every Docker API request allowed to run as long as the start it
/// belongs to may take (#3275).
/// </summary>
/// <remarks>
/// Testcontainers builds its Docker client with Docker.DotNet's default request timeout of 100 seconds. On a loaded
/// Docker host a container create took longer than that, so a fixture whose own deadline was minutes away failed at 100
/// seconds with a canceled HTTP request, and the create it gave up on could still complete on the daemon. The start's
/// own deadline (<see cref="ReaperFreeContainers"/>) bounds every request instead, and what a timed-out start left
/// behind is removed by its label.
/// </remarks>
/// <tests>tests/Whizbang.Testing.Tests/Containers/PatientDockerEndpointTests.cs</tests>
internal sealed class PatientDockerEndpoint : IDockerEndpointAuthenticationConfiguration {
  private readonly IDockerEndpointAuthenticationConfiguration _discovered;
  private readonly TimeSpan _requestTimeout;

  private PatientDockerEndpoint(IDockerEndpointAuthenticationConfiguration discovered, TimeSpan requestTimeout) {
    _discovered = discovered;
    _requestTimeout = requestTimeout;
  }

  /// <summary>
  /// <paramref name="discovered"/> with requests allowed <paramref name="requestTimeout"/>, or nothing when no Docker
  /// endpoint was discovered, so Testcontainers still reports Docker as unavailable in its own words.
  /// </summary>
  internal static PatientDockerEndpoint? Wrap(IDockerEndpointAuthenticationConfiguration? discovered, TimeSpan requestTimeout) =>
    discovered is null ? null : new PatientDockerEndpoint(discovered, requestTimeout);

  /// <inheritdoc/>
  public Version Version => _discovered.Version;

  /// <inheritdoc/>
  public Uri Endpoint => _discovered.Endpoint;

  /// <inheritdoc/>
  public Credentials Credentials => _discovered.Credentials;

  /// <inheritdoc/>
  public DockerClientConfiguration GetDockerClientConfiguration(Guid sessionId = default) {
    // The discovered configuration is not disposed: disposing one disposes its credentials, which the configuration
    // returned here shares. Testcontainers disposes the returned one after creating its client, as it does the default.
    var standard = _discovered.GetDockerClientConfiguration(sessionId);
    return new DockerClientConfiguration(
      standard.EndpointBaseUri, standard.Credentials, _requestTimeout, standard.NamedPipeConnectTimeout,
      standard.DefaultHttpRequestHeaders);
  }
}
