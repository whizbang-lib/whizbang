// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Whizbang.Testing.Containers;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Manages a single ServiceBus emulator instance for test execution.
/// All tests share the same 2 topics (topic-00 and topic-01).
/// Message draining provides isolation between tests and test runs.
/// The emulator is warmed up before tests run to eliminate cold-start delays.
/// </summary>
/// <remarks>
/// Creates a fixture for the single ServiceBus emulator.
/// </remarks>
/// <param name="batchIndex">Zero-based batch index (always 0 for single emulator)</param>
public sealed class ServiceBusBatchFixture(int batchIndex) : IAsyncDisposable {
  private static readonly string[] _warmupTopics = ["topic-00", "topic-01"];
  // Loopback ports 21700 to 21715 hold this suite's slots; the transport tests' are 21720 to 21735.
  private const int FIRST_SLOT_PORT = 21_700;
  private ServiceBusEmulatorHost? _emulator;
  private ServiceBusThrottleGuard? _throttling;
  private readonly int _batchIndex = batchIndex;
  private ServiceBusClient? _externalSharedClient;  // Client provided externally (not owned by this fixture)
  private string? _sharedConnectionString;  // Connection string when reusing shared emulator

  /// <summary>
  /// Gets the Service Bus connection string for this batch's emulator instance.
  /// </summary>
  public string ConnectionString => _sharedConnectionString
    ?? _emulator?.ConnectionString
    ?? throw new InvalidOperationException("Emulator not initialized. Call InitializeAsync() or InitializeWithSharedEmulatorAsync() first.");

  /// <summary>What the emulator's setup is doing now, as a setup that missed its budget names it.</summary>
  public string CurrentStep => _currentStep;

  private volatile string _currentStep = "not started";

  /// <summary>
  /// Downloads the emulator's images, so <see cref="InitializeEmulatorAsync"/> that follows spends its time
  /// starting the emulator, not waiting on the registry (#3127).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token bounding the download.</param>
  public Task PullEmulatorImagesAsync(CancellationToken cancellationToken = default) =>
    _getEmulator().PullImagesAsync(cancellationToken);

  // Generic topic config; created once so the pull and the start share one emulator slot (#3308).
  private ServiceBusEmulatorHost _getEmulator() =>
    _emulator ??= new("ecommerce", FIRST_SLOT_PORT, Path.Combine(AppContext.BaseDirectory, "Config-Named.json"), step => {
      _currentStep = step;
      Console.WriteLine($"[Batch {_batchIndex}] {step}");
    });

  /// <summary>
  /// Initializes ONLY the emulator instance (no warmup).
  /// Call WarmupWithClientAsync() after creating a shared ServiceBusClient.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  public async Task InitializeEmulatorAsync(CancellationToken cancellationToken = default) {
    Console.WriteLine($"[Batch {_batchIndex}] Starting ServiceBus emulator...");

    _ = await _getEmulator().StartAsync(cancellationToken);

    Console.WriteLine($"[Batch {_batchIndex}] Emulator '{_getEmulator().Name}' started (warmup not yet performed).");
  }

  /// <summary>
  /// Warms up the emulator using the provided shared ServiceBusClient.
  /// Must be called after InitializeEmulatorAsync().
  /// </summary>
  /// <param name="sharedClient">The shared ServiceBusClient to use for warmup.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  public async Task WarmupWithClientAsync(ServiceBusClient sharedClient, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(sharedClient);

    if (_emulator == null) {
      throw new InvalidOperationException("Emulator not initialized. Call InitializeEmulatorAsync() first.");
    }

    _externalSharedClient = sharedClient;
    Console.WriteLine($"[Batch {_batchIndex}] Using provided shared ServiceBusClient for warmup");

    // Left set: a setup that fails here names the warmup as the step it stopped in.
    _currentStep = "warming up the emulator through the shared client";
    await _warmupAsync(cancellationToken);
    // Only an emulator that carried a message is left for the next run.
    _emulator.KeepForReuse();
    _throttling = new(_emulator.Name, _checkTopicAnswersAsync, _emulator.RemoveAfterUse);

    Console.WriteLine($"[Batch {_batchIndex}] Ready! Emulator warmed up.");
  }

  /// <summary>Fails the calling test at once when the emulator has started to refuse everything (#3381).</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  public Task EnsureUsableAsync(CancellationToken cancellationToken) =>
    _throttling?.EnsureUsableAsync(cancellationToken) ?? Task.CompletedTask;

  /// <summary>One send and receive on a topic no test uses, by a client of its own: a client that was refused holds its
  /// next requests back for ten seconds, whatever the emulator would answer.</summary>
  private async Task _checkTopicAnswersAsync(CancellationToken cancellationToken) {
    await using var client = new ServiceBusClient(ConnectionString, new ServiceBusClientOptions {
      RetryOptions = new ServiceBusRetryOptions { MaxRetries = 0, TryTimeout = TimeSpan.FromSeconds(15) }
    });
    await using var sender = client.CreateSender("emulator-check");
    await sender.SendMessageAsync(new ServiceBusMessage("{}"), cancellationToken);
    await using var receiver = client.CreateReceiver("emulator-check", "sub-emulator-check",
      new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete });
    _ = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(15), cancellationToken)
      ?? throw new TimeoutException("The emulator took a message and did not deliver it within 15 seconds.");
  }

  /// <summary>
  /// Initializes the emulator and warms it up (backwards compatibility).
  /// Creates a temporary ServiceBusClient for warmup if none provided.
  /// </summary>
  /// <param name="sharedClient">Optional shared ServiceBusClient to use for warmup.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  [Obsolete("Use InitializeEmulatorAsync() followed by WarmupWithClientAsync() instead.")]
  public async Task InitializeAsync(ServiceBusClient? sharedClient = null, CancellationToken cancellationToken = default) {
    await InitializeEmulatorAsync(cancellationToken);

    if (sharedClient != null) {
      await WarmupWithClientAsync(sharedClient, cancellationToken);
    } else {
      // Create temporary client for warmup
      Console.WriteLine($"[Batch {_batchIndex}] No shared client provided, creating temporary one for warmup");
      await _warmupAsync(cancellationToken);
    }
  }

  /// <summary>
  /// Initializes the fixture to use a shared emulator (already running).
  /// This avoids Docker container conflicts when multiple fixture types need the same emulator.
  /// </summary>
  /// <param name="connectionString">Connection string to the shared emulator.</param>
  /// <param name="sharedClient">Shared ServiceBusClient instance.</param>
  public Task InitializeWithSharedEmulatorAsync(
    string connectionString,
    ServiceBusClient sharedClient) {

    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    ArgumentNullException.ThrowIfNull(sharedClient);

    _sharedConnectionString = connectionString;
    _externalSharedClient = sharedClient;

    Console.WriteLine($"[Batch {_batchIndex}] Using shared emulator (connection reused, no Docker container started)");
    Console.WriteLine($"[Batch {_batchIndex}] Ready! Shared emulator configured.");

    return Task.CompletedTask;
  }

  /// <summary>
  /// Warms up the topics defined in Config-Named.json (products, inventory) by sending test messages.
  /// This eliminates cold-start delays during actual test execution.
  /// Uses the external shared ServiceBusClient if provided, otherwise creates a temporary one.
  /// </summary>
  private async Task _warmupAsync(CancellationToken cancellationToken = default) {
    var sw = Stopwatch.StartNew();

    ServiceBusClient clientToUse;
    ServiceBusClient? temporaryClient = null;
    bool usingTemporaryClient = false;

    if (_externalSharedClient != null) {
      clientToUse = _externalSharedClient;
    } else {
      // Create temporary client for warmup (will be disposed after warmup)
      temporaryClient = new ServiceBusClient(ConnectionString);
      clientToUse = temporaryClient;
      usingTemporaryClient = true;
    }

    try {
      // Send warmup messages to generic topics used by GenericTopicRoutingStrategy
      // These match the topics that InventoryWorker publishes to and BFF subscribes from
      var warmupTasks = _warmupTopics.Select(async topicName => await _sendWarmupMessageAsync(clientToUse, topicName, cancellationToken));

      await Task.WhenAll(warmupTasks);

      Console.WriteLine($"[Batch {_batchIndex}] Warmup completed in {sw.Elapsed.TotalSeconds:F1}s" +
                       (usingTemporaryClient ? " (using temporary client)" : " (using shared client)"));
    } finally {
      // Only dispose if we created a temporary client
      if (temporaryClient != null) {
        await temporaryClient.DisposeAsync();
      }
    }
  }

  /// <summary>
  /// Sends a warmup message to a topic and verifies it can be received.
  /// This ensures the emulator is fully ready for bidirectional message flow (send→receive→complete).
  /// Retries with backoff to handle emulator propagation delay after startup.
  /// </summary>
  private static async Task _sendWarmupMessageAsync(
    ServiceBusClient client,
    string topicName,
    CancellationToken cancellationToken = default
  ) {
    var sender = client.CreateSender(topicName);

    // Use first subscription for warmup verification
    var subscriptionName = topicName == "topic-00" ? "sub-00-a" : "sub-01-a";
    var receiver = client.CreateReceiver(topicName, subscriptionName);

    try {
      var message = new ServiceBusMessage($"{{\"warmup\":true,\"topic\":\"{topicName}\"}}") {
        MessageId = Whizbang.Core.ValueObjects.TrackedGuid.New().Value.ToString(),
        ContentType = "application/json"
      };

      // Send message
      await sender.SendMessageAsync(message, cancellationToken);

      // CRITICAL: Verify we can receive it (retry with backoff for emulator readiness)
      // The emulator may report "Successfully Up!" but still need time for message propagation
      ServiceBusReceivedMessage? received = null;
      for (int attempt = 0; attempt < 20; attempt++) {
        received = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(5), cancellationToken);
        if (received != null) {
          await receiver.CompleteMessageAsync(received, cancellationToken);
          break;
        }
        // Exponential backoff: 500ms, 1s, 2s, 4s, 8s, 8s, 8s...
        var delayMs = Math.Min(500 * (1 << attempt), 8000);
        await Task.Delay(delayMs, cancellationToken);
      }

      if (received == null) {
        throw new TimeoutException($"Warmup message sent to {topicName} but never received after 20 attempts - emulator not ready for message flow");
      }

      Console.WriteLine($"  [Warmup] ✓ {topicName} (send→receive verified)");
    } catch (Exception ex) {
      Console.WriteLine($"  [Warmup] ✗ {topicName}: {ex.Message}");
      throw;
    } finally {
      await sender.DisposeAsync();
      await receiver.DisposeAsync();
    }
  }

  /// <summary>
  /// Disposes the emulator instance. Does NOT dispose the external shared client (not owned by this fixture).
  /// </summary>
  public async ValueTask DisposeAsync() {
    _throttling?.Dispose();
    _throttling = null;
    // Note: We don't dispose _externalSharedClient because we don't own it
    // It will be disposed by SharedFixtureSource

    // Dispose emulator
    if (_emulator != null) {
      Console.WriteLine($"[Batch {_batchIndex}] Disposing emulator instance...");
      await _emulator.DisposeAsync();
      _emulator = null;
    }
  }
}
