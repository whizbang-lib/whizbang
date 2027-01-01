// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Azure.Messaging.ServiceBus;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Provides shared ServiceBus emulator and single static ServiceBusClient for all tests.
/// Tests run SEQUENTIALLY with per-test PostgreSQL and hosts.
/// All hosts reuse the same ServiceBusClient to stay under connection quota.
/// </summary>
public static class SharedFixtureSource {
  private static readonly SemaphoreSlim _initLock = new(1, 1);
  private static ServiceBusBatchFixture? _sharedEmulator;
  private static ServiceBusClient? _sharedServiceBusClient;
  private static bool _initialized = false;
  private static bool _initializationFailed = false;
  private static Exception? _lastInitializationError;

  /// <summary>
  /// Gets the single shared ServiceBusClient that all tests and hosts will reuse.
  /// This keeps us under the emulator's connection quota (~25 connections).
  /// </summary>
  public static ServiceBusClient SharedServiceBusClient =>
    _sharedServiceBusClient ?? throw new InvalidOperationException("Shared ServiceBusClient not initialized. Call GetSharedResourcesAsync() first.");

  /// <summary>
  /// Gets the shared ServiceBus emulator connection string.
  /// </summary>
  public static string ConnectionString =>
    _sharedEmulator?.ConnectionString ?? throw new InvalidOperationException("Shared emulator not initialized. Call GetSharedResourcesAsync() first.");

  /// <summary>
  /// Initializes shared ServiceBus emulator and creates single static ServiceBusClient.
  /// Called once before any tests run.
  /// </summary>
  /// <param name="cancellationToken">
  /// Cancellation token. The image pull is bounded by <see cref="IMAGE_PULL_BUDGET"/> and the startup that follows
  /// by <see cref="STARTUP_BUDGET"/>.
  /// </param>
  public static async Task<(string ConnectionString, ServiceBusClient Client)> GetSharedResourcesAsync(
      CancellationToken cancellationToken = default) {

    // If already initialized successfully, return immediately
    if (_initialized) {
      return (ConnectionString, SharedServiceBusClient);
    }

    // If previous initialization failed, throw the error immediately (don't retry)
    if (_initializationFailed) {
      throw new InvalidOperationException(
        "Shared ServiceBus emulator initialization previously failed and cannot be retried. " +
        $"Original error: {_lastInitializationError?.Message}",
        _lastInitializationError
      );
    }

    // The setup inside the lock is bounded (image pull, then startup), so a waiter needs no budget of its own.
    await _initLock.WaitAsync(cancellationToken);
    try {
      // Double-check after acquiring lock
      if (_initialized) {
        return (ConnectionString, SharedServiceBusClient);
      }

      if (_initializationFailed) {
        throw new InvalidOperationException(
          $"Shared ServiceBus emulator initialization previously failed. Original error: {_lastInitializationError?.Message}",
          _lastInitializationError
        );
      }

      Console.WriteLine("================================================================================");
      Console.WriteLine("[SharedFixture] Initializing shared ServiceBus emulator and client...");
      Console.WriteLine("================================================================================");

      try {
        var emulator = new ServiceBusBatchFixture(0);
        _sharedEmulator = emulator;
        await StartWithinBudgetsAsync(
          emulator.PullEmulatorImagesAsync,
          async ct => {
            // Step 1: Start emulator (its images are local by now)
            await emulator.InitializeEmulatorAsync(ct);
            Console.WriteLine("[SharedFixture] ✓ Emulator started");

            // Step 2: Create single static ServiceBusClient
            _sharedServiceBusClient = new ServiceBusClient(ConnectionString);
            Console.WriteLine("[SharedFixture] ✓ Created SINGLE shared ServiceBusClient (will be reused by all hosts)");

            // Step 3: Warmup emulator with timeout protection
            Console.WriteLine("[SharedFixture] Warming up emulator (may take 30-60 seconds)...");
            await emulator.WarmupWithClientAsync(_sharedServiceBusClient, ct);
            Console.WriteLine("[SharedFixture] ✓ Emulator warmed up successfully");
          },
          () => emulator.CurrentStep,
          TimeProvider.System,
          cancellationToken);

        Console.WriteLine("================================================================================");
        Console.WriteLine("[SharedFixture] ✅ Shared resources ready!");
        Console.WriteLine("[SharedFixture] All tests and warmup use the SAME ServiceBusClient");
        Console.WriteLine("================================================================================");

        _initialized = true;
        return (ConnectionString, SharedServiceBusClient);
      } catch (Exception ex) {
        // Mark initialization as failed to prevent retry loops
        _initializationFailed = true;
        _lastInitializationError = ex;

        Console.WriteLine("================================================================================");
        Console.WriteLine($"[SharedFixture] ❌ Initialization FAILED: {ex.Message}");
        Console.WriteLine("================================================================================");

        // Clean up partial initialization
        await _cleanupAfterFailureAsync();

        throw new InvalidOperationException(
          "Failed to initialize shared ServiceBus emulator. " +
          $"Error: {ex.Message}. " +
          "This is a fatal error - remaining tests will be skipped.",
          ex
        );
      }
    } finally {
      _initLock.Release();
    }
  }

  /// <summary>
  /// Fails the calling test at once when the shared emulator has started to refuse everything, instead of letting it time out
  /// (#3381). Runs before every test of the assembly; it costs nothing before the emulator starts or while it works.
  /// </summary>
  [BeforeEvery(Test)]
  public static Task FailWhenTheEmulatorIsStuckAsync(CancellationToken cancellationToken) =>
    _sharedEmulator?.EnsureUsableAsync(cancellationToken) ?? Task.CompletedTask;

  /// <summary>
  /// How long the emulator's images may take to download: the start deadline every container start has
  /// (<see cref="ReaperFreeContainers.DefaultStartDeadline"/>). The images come from mcr.microsoft.com, which the CI image
  /// mirror does not cover (#3127).
  /// </summary>
  internal static readonly TimeSpan IMAGE_PULL_BUDGET = ReaperFreeContainers.DefaultStartDeadline;

  /// <summary>
  /// How long the emulator may take to start, become ready and warm up once its images are local: the start deadline
  /// every container start has (#3306). A budget of its own (240 seconds) passed on a loaded host during
  /// <c>docker compose down</c>, before the emulator had even been created.
  /// </summary>
  internal static readonly TimeSpan STARTUP_BUDGET = ReaperFreeContainers.DefaultStartDeadline;

  /// <summary>
  /// Runs <paramref name="pullImages"/> within <see cref="IMAGE_PULL_BUDGET"/>, then <paramref name="start"/> within
  /// <see cref="STARTUP_BUDGET"/>, which starts only once the pull is done, so a slow download never spends it.
  /// </summary>
  /// <exception cref="TimeoutException">
  /// The pull did not finish within <see cref="IMAGE_PULL_BUDGET"/>, or the startup within <see cref="STARTUP_BUDGET"/>;
  /// the latter names <paramref name="currentStep"/>'s step it stopped in.
  /// </exception>
  internal static async Task StartWithinBudgetsAsync(
      Func<CancellationToken, Task> pullImages,
      Func<CancellationToken, Task> start,
      Func<string> currentStep,
      TimeProvider time,
      CancellationToken cancellationToken) {
    using (var pullBudget = new CancellationTokenSource(IMAGE_PULL_BUDGET, time))
    using (var pullCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pullBudget.Token)) {
      try {
        await pullImages(pullCts.Token);
      } catch (OperationCanceledException ex) when (pullBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
        throw new TimeoutException(
          $"The Service Bus emulator image pull did not finish within {IMAGE_PULL_BUDGET.TotalMinutes:0} minutes. " +
          "The registry (mcr.microsoft.com) is slow or unreachable; pull the images ahead of the run " +
          "(.github/scripts/Get-ServiceBusEmulatorImages.ps1 lists them).",
          ex);
      }
    }

    using var startupBudget = new CancellationTokenSource(STARTUP_BUDGET, time);
    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupBudget.Token);
    try {
      await start(startupCts.Token);
    } catch (OperationCanceledException ex) when (startupBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
      throw new TimeoutException(
        $"The Service Bus emulator did not start within {STARTUP_BUDGET}; it stopped while {currentStep()}.", ex);
    }
  }

  /// <summary>
  /// Cleans up resources after initialization failure.
  /// </summary>
  private static async Task _cleanupAfterFailureAsync() {
    try {
      if (_sharedServiceBusClient != null) {
        await _sharedServiceBusClient.DisposeAsync();
        _sharedServiceBusClient = null;
        Console.WriteLine("[SharedFixture] Disposed ServiceBusClient after failure");
      }

      if (_sharedEmulator != null) {
        await _sharedEmulator.DisposeAsync();
        _sharedEmulator = null;
        Console.WriteLine("[SharedFixture] Disposed emulator after failure");
      }
    } catch (Exception ex) {
      Console.WriteLine($"[SharedFixture] Warning: Error during cleanup: {ex.Message}");
    }
  }

  /// <summary>
  /// Final cleanup: disposes shared ServiceBus emulator and client when tests complete.
  /// Also resets failure state to allow retry if needed.
  /// </summary>
  public static async Task DisposeAsync() {
    if (_sharedServiceBusClient != null) {
      await _sharedServiceBusClient.DisposeAsync();
      _sharedServiceBusClient = null;
      Console.WriteLine("[SharedFixture] Disposed shared ServiceBusClient");
    }

    if (_sharedEmulator != null) {
      await _sharedEmulator.DisposeAsync();
      _sharedEmulator = null;
      Console.WriteLine("[SharedFixture] Disposed shared emulator");
    }

    // Reset all state flags
    _initialized = false;
    _initializationFailed = false;
    _lastInitializationError = null;

    Console.WriteLine("[SharedFixture] All shared resources disposed and state reset.");
  }
}
