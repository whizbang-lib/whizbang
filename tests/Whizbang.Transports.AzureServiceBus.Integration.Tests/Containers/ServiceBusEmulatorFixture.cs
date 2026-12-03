// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.AzureServiceBus.Integration.Tests.Containers;

/// <summary>
/// Manages Azure Service Bus Emulator for integration tests.
/// Uses docker-compose to start both the emulator and required SQL Server instance.
/// </summary>
public sealed class ServiceBusEmulatorFixture : IAsyncDisposable {
  private readonly int _port;
  private readonly string _configFilePath;
  private readonly string _dockerComposeFile;
  private bool _isInitialized;
  private ServiceBusClient? _client;

  /// <summary>
  /// Known topic/subscription pairs configured in Config.json.
  /// Used for dead letter queue monitoring.
  /// </summary>
  private static readonly (string Topic, string Subscription)[] _knownSubscriptions = [
    ("topic-00", "sub-00-a"),
    ("topic-01", "sub-01-a")
  ];

  /// <summary>
  /// The default emulator port for the running framework: 5672 on net11.0, ten lower or higher for each major
  /// version away from it (5682 on net10.0). A release build tests every target framework at once on one runner,
  /// and a shared port and container name made the second framework's compose fail with a name conflict.
  /// </summary>
  public static int DefaultPort { get; } = 5672 + ((11 - Environment.Version.Major) * 10);

  /// <summary>
  /// Creates a fixture on <see cref="DefaultPort"/>, so each target framework gets its own emulator.
  /// </summary>
  public ServiceBusEmulatorFixture() : this(DefaultPort) {
  }

  /// <summary>
  /// Creates a fixture with a custom port.
  /// </summary>
  public ServiceBusEmulatorFixture(int port) {
    _port = port;
    _configFilePath = Path.Combine(AppContext.BaseDirectory, "Config.json");
    _dockerComposeFile = Path.Combine(Path.GetTempPath(), $"docker-compose-sb-test-{_port}.yml");
  }

  /// <summary>
  /// Gets the Service Bus connection string for the emulator.
  /// </summary>
  public string ConnectionString =>
    $"Endpoint=sb://localhost:{_port};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

  /// <summary>
  /// Gets the ServiceBusClient for the emulator.
  /// </summary>
  public ServiceBusClient Client =>
    _client ?? throw new InvalidOperationException("Call InitializeAsync() first.");

  // Every setup step is recorded so a failed setup leaves a report CI prints (#2759).
  private readonly ContainerSetupReport _report = new("ServiceBusEmulator");

  /// <summary>The setup step in progress, so a setup that misses its deadline can say where it stopped (#1366).</summary>
  public string CurrentStep => _report.CurrentStep;

  private void _step(string step) => _report.Step(step);

  /// <summary>
  /// Initializes the emulator by starting docker containers. A failed setup writes
  /// <c>TestResults/servicebus-emulator-setup-{port}.log</c> beside the test assembly before it removes the containers.
  /// </summary>
  public async Task InitializeAsync(CancellationToken cancellationToken = default) {
    if (_isInitialized) {
      return;
    }

    // Verify config file exists
    if (!File.Exists(_configFilePath)) {
      throw new FileNotFoundException(
        $"Config.json not found at: {_configFilePath}. Ensure the file is copied to output directory.",
        _configFilePath
      );
    }

    Console.WriteLine($"[ServiceBusEmulator] Initializing Azure Service Bus Emulator (port {_port})...");

    // Generate docker-compose content (use consistent file path)
    var dockerComposeContent = _generateDockerComposeContent();
    await File.WriteAllTextAsync(_dockerComposeFile, dockerComposeContent, cancellationToken);

    var containerName = $"whizbang-test-servicebus-{_port}";
    var projectName = $"whizbang-azure-servicebus-{_port}";

    try {
      // Check if emulator container is already running (reuse from previous test run).
      // Reuse is only valid when the running container was created from the SAME
      // Config.json — the emulator reads its topology once at startup, so a container
      // started from an older config silently lacks newly added entities.
      _step($"inspecting container {containerName}");
      var existingState = await _getContainerStateAsync(containerName, cancellationToken);
      if (existingState == "running") {
        if (await _configMatchesRunningContainerAsync(containerName, cancellationToken)
            && await _sqlSidecarIsCurrentAsync(cancellationToken)) {
          Console.WriteLine($"[ServiceBusEmulator] Reusing existing container '{containerName}'");
          _client = new ServiceBusClient(ConnectionString);

          // Quick warmup to verify connectivity
          _step("warming up the reused emulator");
          await _warmupAsync(cancellationToken);

          Console.WriteLine("[ServiceBusEmulator] ✅ Existing emulator verified and ready!");
          _isInitialized = true;
          return;
        }

        Console.WriteLine($"[ServiceBusEmulator] Running container '{containerName}' was created from a DIFFERENT Config.json or SQL sidecar image, recreating...");
      }

      // Container not running (or running with a stale topology) — start fresh
      if (existingState != null) {
        Console.WriteLine($"[ServiceBusEmulator] Found stopped container '{containerName}' (state: {existingState}), cleaning up...");
        await _runDockerComposeAsyncIgnoreErrors($"-p {projectName} down -v --remove-orphans", _dockerComposeFile, cancellationToken);
        await _removeNetworkAsync($"{projectName}_default", cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
      } else {
        // No container at all — clean up any stale artifacts
        await _forceCleanupContainersAsync(cancellationToken);
      }

      // Start containers
      _step($"starting containers for {containerName}");
      await _runDockerComposeAsync($"-p {projectName} up -d --force-recreate", _dockerComposeFile, cancellationToken);

      // Wait for emulator to be ready
      _step("waiting for the emulator to report it is up (up to 180 seconds)");
      const int maxWaitSeconds = 180;
      const int pollIntervalSeconds = 5;
      var elapsed = 0;

      while (elapsed < maxWaitSeconds) {
        var logs = await _getDockerLogsAsync(containerName, cancellationToken);
        if (logs.Contains("Emulator Service is Successfully Up!")) {
          Console.WriteLine($"[ServiceBusEmulator] Emulator ready after {elapsed} seconds");
          break;
        }

        if (elapsed % 30 == 0 && elapsed > 0) {
          Console.WriteLine($"[ServiceBusEmulator] Still waiting... ({elapsed}s elapsed)");
        }

        await Task.Delay(TimeSpan.FromSeconds(pollIntervalSeconds), cancellationToken);
        elapsed += pollIntervalSeconds;
      }

      // Final verification
      var finalLogs = await _getDockerLogsAsync(containerName, cancellationToken);
      if (!finalLogs.Contains("Emulator Service is Successfully Up!")) {
        throw new InvalidOperationException(
          $"Service Bus Emulator failed to start within {maxWaitSeconds} seconds. Check logs:\n{finalLogs}"
        );
      }

      // Wait for AMQP connections to be fully ready
      _step("waiting 40 seconds for AMQP connections to stabilize");
      await Task.Delay(TimeSpan.FromSeconds(40), cancellationToken);

      // Create client and verify connectivity
      _client = new ServiceBusClient(ConnectionString);

      // Warmup: Send and receive a test message
      _step("warming up the new emulator");
      await _warmupAsync(cancellationToken);

      Console.WriteLine("[ServiceBusEmulator] ✅ Emulator is ready!");
      _isInitialized = true;
    } catch (Exception failure) {
      // Before the cleanup below removes the containers, and with them their logs.
      await _writeSetupReportAsync(failure, containerName);
      throw;
    } finally {
      // Clean up on failure (keep compose file for dispose)
      if (!_isInitialized) {
        try {
          await _runDockerComposeAsync("down", _dockerComposeFile, cancellationToken);
        } catch {
          // Ignore cleanup errors
        }
        if (File.Exists(_dockerComposeFile)) {
          File.Delete(_dockerComposeFile);
        }
      }
    }
  }

  /// <summary>
  /// Writes the setup report with both containers' logs. It runs on its own short deadline: the setup's token may be
  /// the very deadline that just failed it. A report that cannot be written is said so, and never hides the failure.
  /// </summary>
  private async Task _writeSetupReportAsync(Exception failure, string containerName) {
    try {
      using var capture = new CancellationTokenSource(TimeSpan.FromSeconds(60));
      ContainerLog[] logs = [
        new(containerName, await _getDockerLogsAsync(containerName, capture.Token)),
        new($"whizbang-test-mssql-{_port}", await _getDockerLogsAsync($"whizbang-test-mssql-{_port}", capture.Token))
      ];
      var path = await _report.WriteAsync(
        Path.Combine(AppContext.BaseDirectory, "TestResults"), $"servicebus-emulator-setup-{_port}.log", failure, logs, capture.Token);
      Console.WriteLine($"[ServiceBusEmulator] Setup failed; report written to {path}");
    } catch (Exception reportFailure) {
      Console.WriteLine($"[ServiceBusEmulator] Setup failed and its report could not be written: {reportFailure}");
    }
  }

  /// <summary>
  /// Stops the emulator containers.
  /// </summary>
  public async ValueTask DisposeAsync() {
    if (!_isInitialized) {
      return;
    }

    // Check dead letter queues before shutdown for diagnostics
    if (_client != null) {
      await CheckDeadLetterQueuesAsync();
      await _client.DisposeAsync();
    }

    // Keep containers running for reuse across test runs.
    // To remove: docker rm -f whizbang-test-servicebus-{port} whizbang-test-mssql-{port}
    Console.WriteLine($"[ServiceBusEmulator] Keeping containers running for reuse (port {_port})");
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

  private string _generateDockerComposeContent() {
    // Mounts Config.json which defines:
    // - topic-00 with sub-00-a subscription
    // - topic-01 with sub-01-a subscription
    return $"""
services:
  servicebus-emulator:
    container_name: whizbang-test-servicebus-{_port}
    image: mcr.microsoft.com/azure-messaging/servicebus-emulator:latest
    ports:
      - "{_port}:5672"
    environment:
      - ACCEPT_EULA=Y
      - MSSQL_SA_PASSWORD=ServiceBus!Pass
      - SQL_SERVER=mssql
      - CONFIG_PATH=/ServiceBus_Emulator/ConfigFiles/Config.json
    labels:
      - "whizbang.config.sha256={_computeConfigHash()}"
    volumes:
      - "{_configFilePath}:/ServiceBus_Emulator/ConfigFiles/Config.json:ro"
    depends_on:
      - mssql
    mem_limit: 4g

  mssql:
    container_name: whizbang-test-mssql-{_port}
    image: {ServiceBusEmulatorImages.SQL_SERVER}
    ports:
      - "{_port + 10000}:1433"
    environment:
      - ACCEPT_EULA=Y
      - MSSQL_SA_PASSWORD=ServiceBus!Pass
    mem_limit: 4g

""";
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

  private static async Task _runDockerComposeAsync(
    string arguments,
    string composeFile,
    CancellationToken cancellationToken = default
  ) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"compose -f \"{composeFile}\" {arguments}", cancellationToken);
    if (result.ExitCode != 0) {
      throw new InvalidOperationException($"docker compose {arguments} failed: {result.StandardError}");
    }
  }

  /// <summary>
  /// Run docker compose command ignoring errors (for cleanup operations).
  /// </summary>
  private static async Task _runDockerComposeAsyncIgnoreErrors(
    string arguments,
    string composeFile,
    CancellationToken cancellationToken = default
  ) {
    // The exit code is ignored: cleanup fails when there is nothing to clean up. A canceled setup is not ignored.
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"compose -f \"{composeFile}\" {arguments}", cancellationToken);
  }

  private static async Task<string> _getDockerLogsAsync(
    string containerName,
    CancellationToken cancellationToken = default
  ) {
    // The emulator's log grows past a pipe buffer during startup; ProcessRunner reads it while docker writes it (#1366).
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"logs {containerName}", cancellationToken);
    return result.StandardOutput + result.StandardError;
  }

  /// <summary>
  /// Remove a Docker network by name (ignores errors if network doesn't exist).
  /// </summary>
  private static async Task _removeNetworkAsync(string networkName, CancellationToken cancellationToken = default) {
    // The exit code is ignored: the network may not exist.
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"network rm {networkName}", cancellationToken);
  }

  /// <summary>
  /// Content hash of the current Config.json — stamped as a compose label on the emulator
  /// container so reuse can verify the running topology matches the current config.
  /// </summary>
  private string _computeConfigHash() {
    var bytes = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_configFilePath));
    return Convert.ToHexStringLower(bytes);
  }

  /// <summary>
  /// True when the running container carries the current Config.json's content hash in its
  /// <c>whizbang.config.sha256</c> label. The emulator loads its topology ONCE at startup,
  /// so a reused container started from an older config would silently lack any entity
  /// added since — tests would then fail with entity-not-found instead of pointing at the
  /// real cause. Label-based (stamped at compose time) because the bind-mount source path
  /// from docker inspect is not reliably readable across Docker Desktop platforms. Any
  /// doubt (no label, inspection failure) counts as a mismatch → recreate.
  /// </summary>
  private async Task<bool> _configMatchesRunningContainerAsync(string containerName, CancellationToken ct) {
    // {{json .Config.Labels}} deliberately contains no spaces: the arguments are argv-split on whitespace.
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect --format={{{{json .Config.Labels}}}} {containerName}", ct);
    if (result.ExitCode != 0) {
      return false;
    }
    try {
      using var labels = System.Text.Json.JsonDocument.Parse(result.StandardOutput.Trim());
      var runningHash = labels.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
          && labels.RootElement.TryGetProperty("whizbang.config.sha256", out var hashElement)
        ? hashElement.GetString()
        : null;
      return !string.IsNullOrEmpty(runningHash)
        && string.Equals(runningHash, _computeConfigHash(), StringComparison.OrdinalIgnoreCase);
    } catch (System.Text.Json.JsonException) {
      return false; // unreadable labels: recreate (slow but correct)
    }
  }

  /// <summary>
  /// True when the SQL sidecar was started from <see cref="ServiceBusEmulatorImages.SQL_SERVER"/>. A sidecar
  /// left by an earlier run from another image (the old Intel-only one, or an older pin) means recreate.
  /// </summary>
  private async Task<bool> _sqlSidecarIsCurrentAsync(CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect --format={{{{.Config.Image}}}} whizbang-test-mssql-{_port}", ct);
    return result.ExitCode == 0 && ServiceBusEmulatorImages.IsCurrentSqlServer(result.StandardOutput);
  }

  /// <summary>
  /// Gets the Docker container state (running, exited, etc.) or null if container doesn't exist.
  /// </summary>
  private static async Task<string?> _getContainerStateAsync(string containerName, CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect --format={{{{.State.Status}}}} {containerName}", ct);
    return result.ExitCode != 0 ? null : result.StandardOutput.Trim();
  }

  /// <summary>
  /// Force cleanup any stale containers from previous test runs.
  /// This handles the case where tests were aborted without proper cleanup.
  /// </summary>
  private async Task _forceCleanupContainersAsync(CancellationToken cancellationToken = default) {
    // Exit codes are ignored throughout: a container or network that does not exist is already cleaned up.
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f whizbang-test-servicebus-{_port}", cancellationToken);
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"rm -f whizbang-test-mssql-{_port}", cancellationToken);
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, "network prune -f", cancellationToken);
  }
}
