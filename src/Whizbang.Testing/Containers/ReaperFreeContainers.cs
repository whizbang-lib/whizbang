// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Testing.Containers;

/// <summary>
/// The one way a test fixture starts a Testcontainers resource (#3275): with no resource reaper, waiting on Docker as
/// long as the start's own deadline, ready only once the fixture's own round trip has answered, and removed outright when
/// its start fails. The build rejects a Testcontainers builder built anywhere else in test code (WHIZ615).
/// </summary>
/// <remarks>
/// <para>
/// <b>No reaper.</b> Testcontainers starts one resource reaper per process under a name fixed for the process. A reaper
/// whose start failed on a loaded Docker host stays created under that name, and every later container of the process
/// that wanted it failed at once on the name conflict, so one slow start failed a whole suite (#3274). A resource started
/// here is removed by its disposal instead: Docker removes a container when its disposal stops it, and a network is
/// deleted when it is disposed. The process-wide reaper setting is also turned off, so a module builder's own inner
/// resources (a Service Bus emulator's SQL Server) want no reaper either.
/// </para>
/// <para>
/// <b>Waiting on Docker.</b> Every Docker API request is allowed as long as the start may take
/// (<see cref="PatientDockerEndpoint"/>), not Docker.DotNet's default 100 seconds, so a create that is slow on a loaded
/// host is not given up on while the daemon still completes it.
/// </para>
/// <para>
/// <b>A failed start.</b> Every container started here carries a label unique to its start. When the start fails, misses
/// its deadline or fails its readiness check, the container is disposed and everything carrying that label is removed,
/// including a container whose create the client gave up on and so never knew the id of. The failure names the resource
/// and keeps the cause: a <see cref="TimeoutException"/> when the deadline passed, otherwise an
/// <see cref="InvalidOperationException"/>. A caller's own cancellation is rethrown as it is.
/// </para>
/// </remarks>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ReaperFreeContainersTests.cs</tests>
public static class ReaperFreeContainers {
#pragma warning disable CA1707 // project convention: public const strings use UPPER_CASE with underscores
  /// <summary>The label every container started here carries, its value unique to the start.</summary>
  public const string START_LABEL = "whizbang.test.container-start";
#pragma warning restore CA1707

  /// <summary>
  /// How long a start may take by default, the image pull and the readiness check included. Fifteen minutes: a first pull
  /// of a large image on a loaded host took more than five (#3275), and a shared resource's start is not canceled by a
  /// test that stops waiting for it, so it can still serve the tests after it. The bound is for a start that hangs.
  /// </summary>
  public static readonly TimeSpan DefaultStartDeadline = TimeSpan.FromMinutes(15);

  /// <summary>
  /// Starts the container <paramref name="builder"/> describes and returns it once <paramref name="readiness"/> has
  /// answered; dispose it to remove it.
  /// </summary>
  /// <typeparam name="TBuilder">The builder type.</typeparam>
  /// <typeparam name="TContainer">The container type.</typeparam>
  /// <typeparam name="TConfiguration">The builder's configuration type.</typeparam>
  /// <param name="builder">The container, unbuilt.</param>
  /// <param name="name">What the container is, as a failure names it.</param>
  /// <param name="readiness">A real round trip to the started container (a query, a request); the start returns once it completes.</param>
  /// <param name="cancellationToken">The caller's cancellation.</param>
  /// <param name="startDeadline">How long the start may take in all; <see cref="DefaultStartDeadline"/> by default.</param>
  /// <param name="timeProvider">The clock the deadline runs on; the system clock by default.</param>
  /// <returns>The started, ready container.</returns>
  [WaitsOnContainerStart]
  public static async Task<TContainer> StartAsync<TBuilder, TContainer, TConfiguration>(
      ContainerBuilder<TBuilder, TContainer, TConfiguration> builder,
      string name,
      Func<TContainer, CancellationToken, Task> readiness,
      CancellationToken cancellationToken,
      TimeSpan? startDeadline = null,
      TimeProvider? timeProvider = null)
      where TBuilder : ContainerBuilder<TBuilder, TContainer, TConfiguration>
      where TContainer : IContainer
      where TConfiguration : IContainerConfiguration =>
    await StartOnAsync(TestcontainersSettings.OS.DockerEndpointAuthConfig, builder, name, readiness, cancellationToken,
      startDeadline, timeProvider);

  /// <summary>
  /// <see cref="StartAsync{TBuilder, TContainer, TConfiguration}"/> on the Docker endpoint <paramref name="discovered"/>
  /// rather than the one Testcontainers discovered, so a test can stand a daemon of its own in front of the start.
  /// </summary>
  internal static async Task<TContainer> StartOnAsync<TBuilder, TContainer, TConfiguration>(
      IDockerEndpointAuthenticationConfiguration? discovered,
      ContainerBuilder<TBuilder, TContainer, TConfiguration> builder,
      string name,
      Func<TContainer, CancellationToken, Task> readiness,
      CancellationToken cancellationToken,
      TimeSpan? startDeadline = null,
      TimeProvider? timeProvider = null)
      where TBuilder : ContainerBuilder<TBuilder, TContainer, TConfiguration>
      where TContainer : IContainer
      where TConfiguration : IContainerConfiguration {
    ArgumentNullException.ThrowIfNull(builder);
    ArgumentNullException.ThrowIfNull(readiness);
    TestcontainersSettings.ResourceReaperEnabled = false;
    var allowed = startDeadline ?? DefaultStartDeadline;
    var start = TrackedGuid.New().Value.ToString("N");
    var container = builder
      .WithCleanUp(false)
      .WithAutoRemove(true)
      .WithLabel(START_LABEL, start)
      .WithDockerEndpoint(PatientDockerEndpoint.Wrap(discovered, allowed)!)
      .Build();
    using var expiry = new CancellationTokenSource(allowed, timeProvider ?? TimeProvider.System);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
    try {
      await container.StartAsync(deadline.Token);
      await readiness(container, deadline.Token);
      return container;
    } catch (Exception failure) {
      await _discardAsync(container, start);
      if (cancellationToken.IsCancellationRequested) {
        throw;
      }
      if (expiry.IsCancellationRequested) {
        throw new TimeoutException(
          $"{name} did not start and answer its readiness check within {allowed}: pulling the image, creating and "
          + $"starting the container, or the readiness check: {failure.Message}", failure);
      }
      throw new InvalidOperationException($"{name} did not start: {failure.Message}", failure);
    }
  }

  /// <summary>
  /// Creates the network <paramref name="builder"/> describes, with no reaper, its Docker requests allowed as long as
  /// <see cref="DefaultStartDeadline"/>; dispose the result to delete it.
  /// </summary>
  /// <param name="builder">The network, unbuilt.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The created network.</returns>
  /// <remarks>
  /// A create is bounded the way a start is: by its own deadline (<see cref="PatientDockerEndpoint"/>), not by the
  /// 100-second request timeout of Testcontainers' default client, which a create on a loaded host can outlast (#3301).
  /// A create that fails is removed by its label, since the daemon can still complete one its client gave up on, and the
  /// failure names the network: a <see cref="TimeoutException"/> when the deadline passed, otherwise an
  /// <see cref="InvalidOperationException"/>. A caller's own cancellation is rethrown as it is.
  /// </remarks>
  [WaitsOnContainerStart]
  public static Task<ReaperFreeNetwork> CreateNetworkAsync(NetworkBuilder builder, CancellationToken cancellationToken) =>
    CreateNetworkOnAsync(TestcontainersSettings.OS.DockerEndpointAuthConfig, builder, cancellationToken);

  /// <summary>
  /// <see cref="CreateNetworkAsync"/> on the Docker endpoint <paramref name="discovered"/> rather than the one
  /// Testcontainers discovered, so a test can stand a daemon of its own in front of the create.
  /// </summary>
  internal static async Task<ReaperFreeNetwork> CreateNetworkOnAsync(
      IDockerEndpointAuthenticationConfiguration? discovered,
      NetworkBuilder builder,
      CancellationToken cancellationToken,
      TimeSpan? createDeadline = null,
      TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(builder);
    TestcontainersSettings.ResourceReaperEnabled = false;
    var allowed = createDeadline ?? DefaultStartDeadline;
    var start = TrackedGuid.New().Value.ToString("N");
    var network = builder
      .WithCleanUp(false)
      .WithLabel(START_LABEL, start)
      .WithDockerEndpoint(PatientDockerEndpoint.Wrap(discovered, allowed)!)
      .Build();
    using var expiry = new CancellationTokenSource(allowed, timeProvider ?? TimeProvider.System);
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
    try {
      await network.CreateAsync(deadline.Token);
      return new ReaperFreeNetwork(network);
    } catch (Exception failure) {
      await _removeLabeledNetworksAsync(start);
      await network.DisposeAsync();
      if (cancellationToken.IsCancellationRequested) {
        throw;
      }
      // A network that was never created has no name to read yet; its label is what identifies it.
      var which = $"The network labeled {START_LABEL}={start}";
      if (expiry.IsCancellationRequested) {
        throw new TimeoutException($"{which} was not created within {allowed}: {failure.Message}", failure);
      }
      throw new InvalidOperationException($"{which} was not created: {failure.Message}", failure);
    }
  }

  /// <summary>
  /// Removes everything a failed start left and disposes the container. Everything carrying the start's label is removed
  /// first, synchronously, whether it runs, stopped or was only created: Docker's removal on stop does not reach a
  /// container that never ran, and a create the client gave up on left one whose id it never learned. Disposal then finds
  /// nothing to stop. The removal runs without the start's token, which may be the deadline that just passed.
  /// </summary>
  private static async Task _discardAsync(IContainer container, string start) {
    _failedStarts.Enqueue(start);
    await _removeLabeledAsync(start);
    await container.DisposeAsync();
  }

  /// <summary>Every failed start of this process, swept again when it exits.</summary>
  private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _failedStarts = _sweepAtExit();

  private static System.Collections.Concurrent.ConcurrentQueue<string> _sweepAtExit() {
    AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    return new();
  }

  /// <summary>Sweeps every failed start again as the process exits.</summary>
  internal static void OnProcessExit(object? sender, EventArgs e) => _sweepFailedStartsAsync().GetAwaiter().GetResult();

  /// <summary>
  /// Removes again whatever carries a failed start's label: a create the client gave up on at its deadline can still
  /// complete on the daemon after the start's own sweep. Runs when the process exits.
  /// </summary>
  private static async Task _sweepFailedStartsAsync() {
    foreach (var start in _failedStarts) {
      await _removeLabeledAsync(start);
    }
  }

  private static Task _removeLabeledAsync(string start) => _removeEverythingLabeledAsync("ps -aq", "rm -f", start);

  /// <summary>
  /// Removes the networks carrying a failed create's label: the daemon can still complete a create its client gave up
  /// on. Runs without the create's token, which may be the deadline that just passed.
  /// </summary>
  private static Task _removeLabeledNetworksAsync(string start) => _removeEverythingLabeledAsync("network ls -q", "network rm", start);

  /// <summary>Lists what carries the start's label with <paramref name="list"/> and removes it with <paramref name="remove"/>.</summary>
  private static async Task _removeEverythingLabeledAsync(string list, string remove, string start) {
    var left = await ProcessRunner.RunAsync(
      DockerExecutable.PathOrThrow, $"{list} --filter label={START_LABEL}={start}", CancellationToken.None);
    var ids = left.StandardOutput.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (ids.Length > 0) {
      _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"{remove} {string.Join(' ', ids)}", CancellationToken.None);
    }
  }
}

/// <summary>A network created by <see cref="ReaperFreeContainers.CreateNetworkAsync"/>, deleted when it is disposed.</summary>
/// <param name="network">The created network.</param>
/// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/ReaperFreeContainersTests.cs:ANetwork_IsCreatedWithNoReaper_AndDeletedWhenDisposedAsync</tests>
public sealed class ReaperFreeNetwork(INetwork network) : IAsyncDisposable {
  /// <summary>The network, to hand to the containers that join it.</summary>
  public INetwork Network { get; } = network;

  /// <summary>Deletes the network: no reaper will.</summary>
  public async ValueTask DisposeAsync() {
    await Network.DeleteAsync();
    await Network.DisposeAsync();
  }
}
