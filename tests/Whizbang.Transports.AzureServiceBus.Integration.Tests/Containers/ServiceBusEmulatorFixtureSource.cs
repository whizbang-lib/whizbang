// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Interfaces;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

/// <summary>
/// TUnit ClassDataSource for ServiceBus emulator fixture.
/// Provides a single shared emulator instance for all tests in the assembly.
/// </summary>
/// <remarks>
/// <para>
/// The emulator starts in <see cref="InitializeAsync"/>, which TUnit runs before the first test that uses it, never in
/// the constructor (#3275). TUnit constructs class data sources while it discovers tests, and discovery has a deadline of
/// its own (five minutes): a setup that took longer on a loaded host canceled discovery, and the run ended as a "test
/// session failure" with no test run and no cause printed, although the emulator itself came up.
/// </para>
/// <para>
/// The start runs once for the process (<see cref="SharedTestResource{TResource}"/>). A setup that failed fails the first
/// test with its cause and every later one at once naming it, instead of each test running the setup again.
/// </para>
/// </remarks>
public sealed class ServiceBusEmulatorFixtureSource : IAsyncInitializer {
  /// <summary>
  /// How long the setup may take in all: the start deadline every container start has (#3306), not ten minutes of its own.
  /// </summary>
  internal static readonly TimeSpan SetupDeadline = ReaperFreeContainers.DefaultStartDeadline;
  private static readonly SharedTestResource<ServiceBusEmulatorFixture> _started = new("The Service Bus emulator", _startAsync);

  /// <summary>Constructed during test discovery, so it starts nothing.</summary>
  public ServiceBusEmulatorFixtureSource() {
  }

  /// <summary>The emulator every test of the assembly shares; started before the first test that uses it runs.</summary>
  // Instance property because TUnit hands the source to each test class's constructor.
#pragma warning disable CA1822, S2325 // Member does not access instance data
  public ServiceBusEmulatorFixture Emulator => Fixture;
#pragma warning restore CA1822, S2325

  /// <summary>The shared emulator fixture.</summary>
  public static ServiceBusEmulatorFixture Fixture { get; } = new();

  /// <summary>Starts the emulator once per process, before the first test that uses it.</summary>
  public async Task InitializeAsync() => _ = await _started.GetAsync();

  private static async Task<ServiceBusEmulatorFixture> _startAsync(CancellationToken cancellationToken) {
    Console.WriteLine("[EMULATOR FIXTURE SOURCE] Initializing Azure Service Bus Emulator...");
    // A setup that stalls must fail with the step it stalled on, not hang until the CI job is killed (#1366).
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(SetupDeadline);
    try {
      await Fixture.InitializeAsync(deadline.Token);
    } catch (OperationCanceledException) when (deadline.IsCancellationRequested) {
      throw new TimeoutException(
        $"Service Bus emulator setup did not finish within {SetupDeadline.TotalMinutes} minutes; it stopped while {Fixture.CurrentStep}.");
    }
    Console.WriteLine("[EMULATOR FIXTURE SOURCE] Emulator ready.");
    return Fixture;
  }
}
