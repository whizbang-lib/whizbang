// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// #3300: a start's Docker requests are bounded by its own deadline. Testcontainers keeps one Docker client per endpoint
/// for the whole process, keyed by the endpoint's address and created by whichever resource is built first, and every
/// <c>new ContainerBuilder(...)</c> builds one first: its port-forwarding container, created on the default endpoint
/// with Docker.DotNet's default 100-second request timeout. So the patient endpoint of #3275 was never used, and on a
/// loaded build server every pooler start whose container create took more than 100 seconds failed at 1m 40s, minutes
/// before its own deadline. These cases stand a daemon that never answers in front of the start, so the start ends only
/// when its client's own request timeout gives up, and that timeout is the one the start asked for or the test hangs.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/Containers/ReaperFreeContainers.cs</code-under-test>
/// <code-under-test>src/Whizbang.Testing/Containers/PatientDockerEndpoint.cs</code-under-test>
[Category("Integration")]
public class ReaperFreeContainersDockerClientTests {
  private const string IMAGE = "whizbang/held-by-the-fake-daemon:1";

  private static ContainerBuilder _builder() => new(IMAGE);

  private static Task _noReadiness(IContainer container, CancellationToken cancellationToken) => Task.CompletedTask;

  /// <summary>
  /// The production shape: Testcontainers already holds its default client (100-second requests) for the endpoint, as
  /// it does once any container builder exists. A start that allows its requests one millisecond still gets exactly
  /// that, not the 100 seconds of the client built before it.
  /// </summary>
  [Test]
  [Timeout(60_000)] // a hang guard only: the start ends on its own request timeout, or not for 100 seconds
  public async Task AStart_BoundsItsDockerRequestsByItsOwnDeadline_NotByTheClientTestcontainersAlreadyHoldsAsync(
      CancellationToken cancellationToken) {
    await using var daemon = new HoldingDockerDaemon();
    var discovered = new DockerEndpointAuthenticationConfiguration(daemon.Endpoint);
#pragma warning disable WHIZ615 // builds Testcontainers' own default client for the endpoint on purpose, and starts nothing
    var standard = _builder().WithDockerEndpoint(discovered).Build();
#pragma warning restore WHIZ615
    await standard.DisposeAsync(); // never created, so its disposal sends the daemon nothing

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await ReaperFreeContainers.StartOnAsync(discovered, _builder(), "the held container", _noReadiness, cancellationToken,
        startDeadline: TimeSpan.FromMilliseconds(1), timeProvider: new FakeTimeProvider()));

    await Assert.That(failure!.InnerException).IsAssignableTo<OperationCanceledException>()
      .Because("the request's own timeout gave up on a daemon that never answers; the start's clock never moved");
  }

  /// <summary>
  /// Two starts with different deadlines each get their own: a start that came first with a long deadline does not
  /// lend its client to a later one with a short deadline.
  /// </summary>
  [Test]
  [Timeout(60_000)] // a hang guard only: the second start ends on its own request timeout, or not for ten minutes
  public async Task EachStart_GetsTheRequestTimeoutOfItsOwnDeadline_WhateverAnEarlierStartAskedForAsync(
      CancellationToken cancellationToken) {
    await using var daemon = new HoldingDockerDaemon();
    var discovered = new DockerEndpointAuthenticationConfiguration(daemon.Endpoint);
    using (var canceled = new CancellationTokenSource()) {
      await canceled.CancelAsync();
      _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        await ReaperFreeContainers.StartOnAsync(discovered, _builder(), "the earlier container", _noReadiness,
          canceled.Token, startDeadline: TimeSpan.FromMinutes(10), timeProvider: new FakeTimeProvider()));
    }

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await ReaperFreeContainers.StartOnAsync(discovered, _builder(), "the later container", _noReadiness,
        cancellationToken, startDeadline: TimeSpan.FromMilliseconds(1), timeProvider: new FakeTimeProvider()));

    await Assert.That(failure!.InnerException).IsAssignableTo<OperationCanceledException>()
      .Because("the later start's own one-millisecond requests gave up, not the earlier start's ten-minute ones");
  }

  /// <summary>
  /// #3301: a network create is a Docker request like a container start's, and on a loaded host it can take longer than
  /// the 100 seconds of Testcontainers' default client. It is bounded by its own deadline instead.
  /// </summary>
  [Test]
  [Timeout(60_000)] // a hang guard only: the create ends on its own request timeout, or not for 100 seconds
  public async Task ANetworkCreate_BoundsItsDockerRequestsByItsOwnDeadline_NotByTheDefaultClientAsync(
      CancellationToken cancellationToken) {
    await using var daemon = new HoldingDockerDaemon();
    var discovered = new DockerEndpointAuthenticationConfiguration(daemon.Endpoint);

    var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
      await ReaperFreeContainers.CreateNetworkOnAsync(discovered, new NetworkBuilder(), cancellationToken,
        createDeadline: TimeSpan.FromMilliseconds(1), timeProvider: new FakeTimeProvider()));

    await Assert.That(failure!.InnerException).IsAssignableTo<OperationCanceledException>()
      .Because("the request's own timeout gave up on a daemon that never answers; the create's clock never moved");
    await Assert.That(failure.Message).StartsWith($"The network labeled {ReaperFreeContainers.START_LABEL}=");
  }

  /// <summary>
  /// A create still unanswered when its deadline passes fails with a timeout that names the network by its start label:
  /// a network that was never created has no name Testcontainers will report.
  /// </summary>
  [Test]
  [Timeout(60_000)] // a hang guard only: the create ends when the fake clock passes its deadline
  public async Task ANetworkCreate_PastItsDeadline_FailsWithATimeoutNamingTheNetworkAsync(CancellationToken cancellationToken) {
    await using var daemon = new HoldingDockerDaemon();
    var discovered = new DockerEndpointAuthenticationConfiguration(daemon.Endpoint);
    var clock = new FakeTimeProvider();
    var deadline = TimeSpan.FromMinutes(10);

    var creating = ReaperFreeContainers.CreateNetworkOnAsync(discovered, new NetworkBuilder(), cancellationToken,
      createDeadline: deadline, timeProvider: clock);
    clock.Advance(deadline);

    var failure = await Assert.ThrowsAsync<TimeoutException>(async () => await creating);
    await Assert.That(failure!.Message).Contains(ReaperFreeContainers.START_LABEL).And.Contains(deadline.ToString());
  }

  [Test]
  public async Task ANetworkCreate_ACallerThatCancels_GetsItsCancellation_NotACreateFailureAsync() {
    await using var daemon = new HoldingDockerDaemon();
    var discovered = new DockerEndpointAuthenticationConfiguration(daemon.Endpoint);
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.ThrowsAsync<OperationCanceledException>(async () =>
      await ReaperFreeContainers.CreateNetworkOnAsync(discovered, new NetworkBuilder(), canceled.Token,
        timeProvider: new FakeTimeProvider()));
  }
}
