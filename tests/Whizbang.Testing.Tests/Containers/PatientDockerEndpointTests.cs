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
  public async Task TheEndpoint_IsTheOneTestcontainersDiscoveredAsync() {
    var patient = PatientDockerEndpoint.Wrap(_unix, TimeSpan.FromMinutes(5))!;

    await Assert.That(patient.Endpoint).IsEqualTo(_unix.Endpoint);
    await Assert.That(patient.Version).IsEqualTo(_unix.Version);
    await Assert.That(patient.Credentials).IsSameReferenceAs(_unix.Credentials);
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
