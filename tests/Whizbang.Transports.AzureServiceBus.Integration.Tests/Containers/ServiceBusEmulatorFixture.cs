// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

/// <summary>
/// The Azure Service Bus emulator this test process uses, and the client its tests share.
/// </summary>
/// <remarks>
/// <see cref="ServiceBusEmulatorHost"/> starts it, or reuses the one an earlier run left, in a slot no other run on the
/// machine holds (#3308). Each target framework's process takes a slot of its own, so a release build can test every
/// framework at once on one machine.
/// </remarks>
public sealed class ServiceBusEmulatorFixture : IAsyncDisposable {
  // Loopback ports 21720 to 21735 hold this suite's slots; the e-commerce sample's are 21700 to 21715.
  private const int FIRST_SLOT_PORT = 21_720;

  private readonly ServiceBusEmulatorHost _emulator;
  // Every setup step is recorded so a failed setup leaves a report CI prints (#2759).
  private readonly ContainerSetupReport _report = new("ServiceBusEmulator");
  private bool _isInitialized;
  private ServiceBusClient? _client;
  private ServiceBusThrottleGuard? _throttling;

  /// <summary>
  /// Known topic/subscription pairs configured in Config.json.
  /// Used for dead letter queue monitoring.
  /// </summary>
  private static readonly (string Topic, string Subscription)[] _knownSubscriptions = [
    ("topic-00", "sub-00-a"),
    ("topic-01", "sub-01-a")
  ];

  /// <summary>Creates the fixture; nothing starts here.</summary>
  public ServiceBusEmulatorFixture() {
    _emulator = new("transport", FIRST_SLOT_PORT, Path.Combine(AppContext.BaseDirectory, "Config.json"), _report.Step);
  }

  /// <summary>
  /// Gets the Service Bus connection string for the emulator.
  /// </summary>
  public string ConnectionString => _emulator.ConnectionString;

  /// <summary>
  /// Gets the ServiceBusClient for the emulator.
  /// </summary>
  public ServiceBusClient Client =>
    _client ?? throw new InvalidOperationException("Call InitializeAsync() first.");

  /// <summary>The setup step in progress, so a setup that misses its deadline can say where it stopped (#1366).</summary>
  public string CurrentStep => _report.CurrentStep;

  /// <summary>
  /// Starts or reuses the emulator and sends a message through it. A failed setup writes
  /// <c>TestResults/servicebus-emulator-setup-{name}.log</c> beside the test assembly before it removes the containers.
  /// </summary>
  public async Task InitializeAsync(CancellationToken cancellationToken = default) {
    if (_isInitialized) {
      return;
    }

    try {
      var reused = await _emulator.StartAsync(_saysWhenATopicIsMissingAsync, cancellationToken);
      if (!reused) {
        // Wait for AMQP connections to be fully ready
        _report.Step("waiting 40 seconds for AMQP connections to stabilize");
        await Task.Delay(TimeSpan.FromSeconds(40), cancellationToken); // review-checks:allow the emulator is another process and nothing it reports says its AMQP listener has settled; the setup deadline bounds the wait
      }

      _client = new ServiceBusClient(ConnectionString);
      _report.Step($"warming up the {(reused ? "reused" : "new")} emulator");
      await _warmupAsync(cancellationToken);

      _emulator.KeepForReuse();
      _throttling = new(_emulator.Name, _checkTopicAnswersAsync, _emulator.RemoveAfterUse);
      Console.WriteLine($"[ServiceBusEmulator] '{_emulator.Name}' is ready");
      _isInitialized = true;
    } catch (Exception failure) {
      // Before the disposal removes the containers, and with them their logs.
      await _writeSetupReportAsync(failure);
      await _emulator.DisposeAsync();
      throw;
    }
  }

  /// <summary>
  /// Fails the calling test at once when the emulator has started to refuse everything (#3381); returns while it works, and
  /// before it has started.
  /// </summary>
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
  /// Whether the emulator answers a send to a topic it does not have. A healthy one says so within a second, whatever its
  /// age. One got stuck so that it held each such send for 30 seconds and then reported a timeout, while its own topics
  /// worked, and the test that expects "not found" failed in every run that reused it.
  /// </summary>
  private static async Task<bool> _saysWhenATopicIsMissingAsync(string connectionString, CancellationToken cancellationToken) {
    await using var client = new ServiceBusClient(connectionString, new ServiceBusClientOptions {
      RetryOptions = new ServiceBusRetryOptions { MaxRetries = 0, TryTimeout = TimeSpan.FromSeconds(15) }
    });
    await using var sender = client.CreateSender("topic-this-configuration-lacks");
    try {
      await sender.SendMessageAsync(new ServiceBusMessage("{}"), cancellationToken);
      return false;
    } catch (ServiceBusException answer) {
      return answer.Reason == ServiceBusFailureReason.MessagingEntityNotFound;
    }
  }

  /// <summary>
  /// Writes the setup report with both containers' logs. It runs on its own short deadline: the setup's token may be
  /// the very deadline that just failed it. A report that cannot be written is said so, and never hides the failure.
  /// </summary>
  private async Task _writeSetupReportAsync(Exception failure) {
    try {
      using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(60));
      var path = await _report.WriteAsync(
        Path.Combine(AppContext.BaseDirectory, "TestResults"), $"servicebus-emulator-setup-{_emulator.Name}.log",
        failure, await _emulator.ReadLogsAsync(capture.Token), capture.Token);
      Console.WriteLine($"[ServiceBusEmulator] Setup failed; report written to {path}");
    } catch (Exception reportFailure) {
      Console.WriteLine($"[ServiceBusEmulator] Setup failed and its report could not be written: {reportFailure}");
    }
  }

  /// <summary>
  /// Prints what the dead letter queues hold and ends this process's use of the emulator (<see cref="ServiceBusEmulatorHost"/>
  /// says when it stays for the next run).
  /// </summary>
  public async ValueTask DisposeAsync() {
    _throttling?.Dispose();
    _throttling = null;
    if (_client != null) {
      await CheckDeadLetterQueuesAsync();
      await _client.DisposeAsync();
      _client = null;
    }
    await _emulator.DisposeAsync();
  }

  /// <summary>
  /// Checks all known dead letter queues and prints diagnostics if any messages are found.
  /// Call this to diagnose why messages might not be reaching handlers.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Total count of dead-lettered messages across all subscriptions.</returns>
  public async Task<int> CheckDeadLetterQueuesAsync(CancellationToken cancellationToken = default) {
    if (_client == null) {
      return 0;
    }

    var totalDeadLettered = 0;
    Console.WriteLine("[ServiceBusEmulator] Checking dead letter queues...");

    foreach (var (topic, subscription) in _knownSubscriptions) {
      try {
        // Create receiver for the dead letter sub-queue
        // The dead letter queue path is: {topic}/Subscriptions/{subscription}/$DeadLetterQueue
        var dlqReceiver = _client.CreateReceiver(
          topic,
          subscription,
          new ServiceBusReceiverOptions {
            SubQueue = SubQueue.DeadLetter,
            ReceiveMode = ServiceBusReceiveMode.PeekLock
          }
        );

        try {
          // Peek messages (don't consume them) to see what's in the DLQ
          var messages = await dlqReceiver.PeekMessagesAsync(
            maxMessages: 100,
            cancellationToken: cancellationToken
          );

          if (messages.Count > 0) {
            totalDeadLettered += messages.Count;
            Console.WriteLine($"[ServiceBusEmulator] ⚠️ DEAD LETTER QUEUE: {topic}/{subscription} has {messages.Count} message(s):");

            foreach (var msg in messages) {
              var deadLetterReason = msg.DeadLetterReason ?? "Unknown";
              var deadLetterDescription = msg.DeadLetterErrorDescription ?? "No description";
              var envelopeType = msg.ApplicationProperties.TryGetValue("EnvelopeType", out var et) ? et?.ToString() : "Unknown";

              Console.WriteLine($"  - MessageId: {msg.MessageId}");
              Console.WriteLine($"    EnvelopeType: {envelopeType}");
              Console.WriteLine($"    DeadLetterReason: {deadLetterReason}");
              Console.WriteLine($"    DeadLetterDescription: {deadLetterDescription}");
              Console.WriteLine($"    DeliveryCount: {msg.DeliveryCount}");
              Console.WriteLine($"    EnqueuedTime: {msg.EnqueuedTime}");

              // Try to show body preview (first 200 chars)
              try {
                var bodyText = msg.Body.ToString();
                if (bodyText.Length > 200) {
                  bodyText = bodyText[..200] + "...";
                }
                Console.WriteLine($"    Body: {bodyText}");
              } catch {
                Console.WriteLine("    Body: [Unable to read]");
              }
            }
          }
        } finally {
          await dlqReceiver.DisposeAsync();
        }
      } catch (Exception ex) {
        Console.WriteLine($"[ServiceBusEmulator] Warning: Could not check DLQ for {topic}/{subscription}: {ex.Message}");
      }
    }

    if (totalDeadLettered == 0) {
      Console.WriteLine("[ServiceBusEmulator] ✅ No dead-lettered messages found");
    } else {
      Console.WriteLine($"[ServiceBusEmulator] ⚠️ Total dead-lettered messages: {totalDeadLettered}");
    }

    return totalDeadLettered;
  }

  private async Task _warmupAsync(CancellationToken cancellationToken = default) {
    if (_client == null) {
      return;
    }

    Console.WriteLine("[ServiceBusEmulator] Warming up...");

    // Warmup topic-00
    const string topicName = "topic-00";
    const string subscriptionName = "sub-00-a";

    var sender = _client.CreateSender(topicName);
    var receiver = _client.CreateReceiver(topicName, subscriptionName);

    try {
      var message = new ServiceBusMessage("{\"warmup\":true}") {
        MessageId = Whizbang.Core.ValueObjects.TrackedGuid.New().Value.ToString(),
        ContentType = "application/json"
      };

      await sender.SendMessageAsync(message, cancellationToken);

      // Wait for message with retries
      ServiceBusReceivedMessage? received = null;
      for (int attempt = 0; attempt < 20; attempt++) {
        received = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(5), cancellationToken);
        if (received != null) {
          await receiver.CompleteMessageAsync(received, cancellationToken);
          break;
        }

        var delayMs = Math.Min(500 * (1 << attempt), 8000);
        await Task.Delay(delayMs, cancellationToken);
      }

      if (received == null) {
        throw new TimeoutException($"Warmup message to {topicName} never received - emulator may not be fully ready");
      }

      Console.WriteLine("[ServiceBusEmulator] ✓ Warmup complete");
    } finally {
      await sender.DisposeAsync();
      await receiver.DisposeAsync();
    }
  }
}
