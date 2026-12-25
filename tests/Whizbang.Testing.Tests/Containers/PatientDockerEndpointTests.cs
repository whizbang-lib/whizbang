// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// #3275: every Docker API request Testcontainers makes gives up after Docker.DotNet's default 100 seconds. On a loaded
/// Docker host one container create took longer than that four times in one run (a pooler, two reapers), each failing a
/// fixture whose own start deadline was minutes away, and a create the client gave up on can still complete on the
/// daemon. The fixtures' endpoint lets a request run as long as the start it belongs to may take.
/// </summary>
public class PatientDockerEndpointTests {
  private static readonly DockerEndpointAuthenticationConfiguration _unix = new(new Uri("unix:///var/run/docker.sock"));

  [Test]
  public async Task GetDockerClientConfiguration_WaitsAsLongAsTheStartMay_AndKeepsEverythingElseAsync() {
    var sessionId = Guid.NewGuid();
    var patient = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(5))!;
    using var standard = _unix.GetDockerClientConfiguration(sessionId);

    using var configuration = patient.GetDockerClientConfiguration(sessionId);

    await Assert.That(configuration.DefaultTimeout).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(configuration.EndpointBaseUri).IsEqualTo(standard.EndpointBaseUri);
    await Assert.That(configuration.NamedPipeConnectTimeout).IsEqualTo(standard.NamedPipeConnectTimeout);
    await Assert.That(configuration.DefaultHttpRequestHeaders).IsEquivalentTo(standard.DefaultHttpRequestHeaders);
  }

  [Test]
  public async Task TheEndpoint_IsTheDaemonTestcontainersDiscovered_AndItsVersionAndCredentialsAsync() {
    var patient = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(5))!;

    await Assert.That(patient.Endpoint.Scheme).IsEqualTo(_unix.Endpoint.Scheme);
    await Assert.That(patient.Endpoint.Host).IsEqualTo(_unix.Endpoint.Host)
      .Because("Testcontainers reads a container's host name from the endpoint's scheme and host");
    await Assert.That(patient.Endpoint.AbsolutePath).IsEqualTo(_unix.Endpoint.AbsolutePath);
    await Assert.That(patient.Version).IsEqualTo(_unix.Version);
    await Assert.That(patient.Credentials).IsSameReferenceAs(_unix.Credentials);
  }

  /// <summary>
  /// #3300: Testcontainers keeps one Docker client per endpoint address for the process, and its port-forwarding
  /// container takes the discovered address, with the default 100-second timeout, before any start runs. The endpoint is
  /// therefore an address of its own for each request timeout, while the client still connects to the discovered one.
  /// </summary>
  [Test]
  public async Task TheEndpoint_IsAKeyOfItsOwnForEachRequestTimeout_WhileTheClientConnectsToTheDiscoveredAddressAsync() {
    var threeMinutes = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(3))!;
    var alsoThreeMinutes = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(3))!;
    var fifteenMinutes = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(15))!;

    using var configuration = threeMinutes.GetDockerClientConfiguration();

    await Assert.That(threeMinutes.Endpoint).IsNotEqualTo(_unix.Endpoint)
      .Because("the discovered address already holds Testcontainers' default client");
    await Assert.That(threeMinutes.Endpoint).IsNotEqualTo(fifteenMinutes.Endpoint);
    await Assert.That(threeMinutes.Endpoint).IsEqualTo(alsoThreeMinutes.Endpoint)
      .Because("starts with the same deadline share one client");
    await Assert.That(configuration.EndpointBaseUri).IsEqualTo(_unix.Endpoint);
  }

  [Test]
  public async Task TheEndpoint_KeepsAQueryTheDiscoveredAddressAlreadyHasAsync() {
    var withQuery = new DockerEndpointAuthenticationConfiguration(new Uri("tcp://docker:2375/?existing=1"));

    var patient = PatientDockerEndpoint.Wrap(withQuery, TimeSpan.FromMinutes(1))!;

    await Assert.That(patient.Endpoint.Query).StartsWith("?existing=1&")
      .And.Contains($"{PatientDockerEndpoint.REQUEST_TIMEOUT_MARK}={TimeSpan.FromMinutes(1).Ticks}");
  }

  [Test]
  public async Task Wrap_WithNoDockerDiscovered_IsNothing_SoTestcontainersStillSaysDockerIsUnavailableAsync() {
    await Assert.That(PatientDockerEndpoint.Wrap(null, TimeSpan.FromMinutes(5))).IsNull();
  }

  [Test]
  public async Task Wrap_WithCredentials_PassesThemOnAsync() {
    var credentials = new AnonymousCredentials();
    var withCredentials = new DockerEndpointAuthenticationConfiguration(new Uri("tcp://docker:2375"), credentials);

    using var configuration = PatientDockerEndpoint.Wrap(withCredentials, TimeSpan.FromMinutes(1))!.GetDockerClientConfiguration();

    await Assert.That(configuration.Credentials).IsSameReferenceAs(credentials);
  }
}
