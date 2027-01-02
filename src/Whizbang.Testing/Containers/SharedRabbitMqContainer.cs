// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http;
using TUnit.Core.Exceptions;

namespace Whizbang.Testing.Containers;

/// <summary>
/// Provides a shared RabbitMQ container for all tests.
/// Uses raw Docker commands to ensure container persists across test processes.
/// </summary>
/// <remarks>
/// <para>
/// This container uses a fixed name ("whizbang-test-rabbitmq") and checks for an existing
/// running container before creating a new one. This allows multiple test projects running
/// in parallel to share the same container without race conditions.
/// </para>
/// <para>
/// The container persists after tests complete - it will be reused on subsequent runs.
/// To remove it: <c>docker rm -f whizbang-test-rabbitmq</c>
/// </para>
/// <para>
/// Because it persists, a fixture runs on a virtual host of its own (#2973), so nothing it sends or declares reaches
/// another suite or outlives it:
/// <code>
/// [Before(Test)]
/// public async Task SetupAsync() {
///   _virtualHost = await SharedRabbitMqContainer.CreateVirtualHostAsync("orders");
///   var connectionString = _virtualHost.ConnectionString;
/// }
///
/// [After(Test)]
/// public async Task CleanupAsync() => await _virtualHost.DisposeAsync();
/// </code>
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2068:Hard-coded credentials are security-sensitive",
  Justification = "Throwaway Testcontainers credential (the RabbitMQ image's stock default) for a local, " +
    "run-scoped test broker never reachable off the developer machine/CI runner. Shared-container reuse " +
    "across test processes requires stable credentials.")]
public static class SharedRabbitMqContainer {
  private const string CONTAINER_NAME = "whizbang-test-rabbitmq";
  private const string IMAGE_NAME = CiImages.RABBITMQ;
  private const string USERNAME = "guest";
  private const string PASSWORD = "guest";
  private const int AMQP_PORT = 5672;
  private const int MANAGEMENT_PORT = 15672;
  private const string BANNER_LINE = "================================================================================";

  private static readonly SemaphoreSlim _initLock = new(1, 1);
  private static string? _connectionString;
  private static Uri? _managementApiUri;
  private static bool _initialized;
  private static bool _initializationFailed;
#pragma warning disable S4487 // Written for diagnostics; available in debugger during test failures
  private static Exception? _lastInitializationError;
#pragma warning restore S4487

  /// <summary>
  /// Gets the connection string to the shared broker's default virtual host, which every suite that uses it shares and no
  /// run cleans up. A fixture takes a virtual host of its own instead (<see cref="CreateVirtualHostAsync"/>).
  /// </summary>
  /// <exception cref="InvalidOperationException">Thrown if container is not initialized.</exception>
  public static string DefaultVirtualHostConnectionString =>
    _connectionString ?? throw new InvalidOperationException("Shared RabbitMQ not initialized. Call InitializeAsync() first.");

  /// <summary>
  /// Gets the RabbitMQ Management API URI (port 15672).
  /// </summary>
  /// <exception cref="InvalidOperationException">Thrown if container is not initialized.</exception>
  public static Uri ManagementApiUri =>
    _managementApiUri ?? throw new InvalidOperationException("Shared RabbitMQ not initialized. Call InitializeAsync() first.");

  /// <summary>
  /// Gets whether the container has been successfully initialized.
  /// </summary>
  public static bool IsInitialized => _initialized;

  /// <summary>
  /// Checks whether Docker is available on this machine.
  /// Returns true if the <c>docker info</c> command succeeds.
  /// </summary>
  public static Task<bool> IsDockerAvailableAsync(CancellationToken cancellationToken = default) =>
    // `docker info` writes several kilobytes; ProcessRunner reads it while waiting so the check cannot stall (#1366).
    IsDockerAvailableAsync(DockerExecutable.Path, (docker, ct) => ProcessRunner.RunAsync(docker, "info", ct), cancellationToken);

  /// <summary>
  /// <see cref="IsDockerAvailableAsync(CancellationToken)"/> with where the Docker CLI is and how it is asked. A canceled
  /// check says nothing about Docker, so it is thrown rather than read as "no Docker", which would skip the test.
  /// </summary>
  internal static async Task<bool> IsDockerAvailableAsync(
      string? dockerPath, Func<string, CancellationToken, Task<ProcessRunner.Result>> dockerInfo, CancellationToken cancellationToken) {
    if (dockerPath is null) {
      return false;
    }

    try {
      var result = await dockerInfo(dockerPath, cancellationToken);
      return result.ExitCode == 0;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      Console.WriteLine($"[SharedRabbitMqContainer] Docker could not be asked whether it is there: {ex.Message}");
      return false;
    }
  }

  /// <summary>
  /// Attempts to initialize the shared RabbitMQ container.
  /// Returns true if initialization succeeds, false if Docker is not there. A container that does not become ready while
  /// Docker is there is a failure, and is thrown as <see cref="InitializeAsync"/> throws it (#3458).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True if the container is ready; false if Docker is not there.</returns>
  /// <exception cref="InvalidOperationException">Docker is there and the container did not become ready.</exception>
  public static Task<bool> TryInitializeAsync(CancellationToken cancellationToken = default) =>
    TryInitializeAsync(IsDockerAvailableAsync, InitializeAsync, cancellationToken);

  /// <summary>
  /// <see cref="TryInitializeAsync(CancellationToken)"/> with how Docker is looked for and how the container is started.
  /// </summary>
  internal static async Task<bool> TryInitializeAsync(
      Func<CancellationToken, Task<bool>> isDockerAvailable, Func<CancellationToken, Task> initialize, CancellationToken cancellationToken) {
    if (_initialized) {
      return true;
    }

    if (!await isDockerAvailable(cancellationToken)) {
      Console.WriteLine("[SharedRabbitMqContainer] Docker is not available - skipping container initialization");
      return false;
    }

    await initialize(cancellationToken);
    return true;
  }

  /// <summary>
  /// Initializes the shared RabbitMQ container, or skips the test where Docker is not there.
  /// Use this in <c>[Before(Test)]</c> methods for integration tests that require RabbitMQ.
  /// A skipped test proves nothing, so it skips only on a developer machine without Docker: on CI that fails, and so does
  /// a container that does not become ready while Docker is there, everywhere (#3458).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="SkipTestException">Docker is not there, and this is not a CI run.</exception>
  /// <exception cref="InvalidOperationException">Docker is not there on CI, or the container did not become ready.</exception>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/SharedContainerReadinessTests.cs:InitializeOrSkip_DockerIsThereAndTheContainerNeverBecomesReady_FailsAndSaysWhyAsync</tests>
  public static Task InitializeOrSkipAsync(CancellationToken cancellationToken = default) =>
    InitializeOrSkipAsync(IsDockerAvailableAsync, InitializeAsync, SharedContainerRequirement.IsCi, cancellationToken);

  /// <summary>
  /// <see cref="InitializeOrSkipAsync(CancellationToken)"/> with how Docker is looked for, how the container is started and
  /// whether this is a CI run.
  /// </summary>
  internal static async Task InitializeOrSkipAsync(
      Func<CancellationToken, Task<bool>> isDockerAvailable, Func<CancellationToken, Task> initialize, bool isCi,
      CancellationToken cancellationToken) {
    if (!await TryInitializeAsync(isDockerAvailable, initialize, cancellationToken)) {
      throw SharedContainerRequirement.DockerIsAbsent("RabbitMQ", isCi);
    }
  }

  /// <summary>
  /// Starts or reuses the shared broker and gives the caller a virtual host of its own on it, deleted with everything in it
  /// when disposed. Skips the test where Docker is not there, and fails, as <see cref="InitializeOrSkipAsync(CancellationToken)"/> does.
  /// </summary>
  /// <param name="purpose">What the fixture tests, in lowercase letters, digits and hyphens; part of the name.</param>
  /// <param name="options">The opt-out and the age at which an earlier run's leftover is removed; null for the defaults.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The virtual host.</returns>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/Containers/RabbitMqTestVirtualHostIntegrationTests.cs:Dispose_DeletesTheHostWithEverythingInItAsync</tests>
  public static async Task<RabbitMqTestVirtualHost> CreateVirtualHostAsync(
      string purpose, RabbitMqTestVirtualHostOptions? options = null, CancellationToken cancellationToken = default) {
    await InitializeOrSkipAsync(cancellationToken);
    return await RabbitMqTestVirtualHost.CreateAsync(
      ManagementApiUri, new Uri(DefaultVirtualHostConnectionString), purpose, options, cancellationToken);
  }

  /// <summary>
  /// Initializes the shared RabbitMQ container.
  /// Safe to call multiple times - will only initialize once.
  /// Reuses existing container if one is already running.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="InvalidOperationException">Thrown if initialization fails or has previously failed.</exception>
  public static async Task InitializeAsync(CancellationToken cancellationToken = default) {
    // If already initialized successfully, verify the connection is still valid
    if (_initialized) {
      try {
        // Quick health check - verify we can still connect to management API
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var authBytes = System.Text.Encoding.ASCII.GetBytes($"{USERNAME}:{PASSWORD}");
        httpClient.DefaultRequestHeaders.Authorization =
          new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
        var response = await httpClient.GetAsync($"{_managementApiUri}api/overview", cancellationToken);
        if (response.IsSuccessStatusCode) {
          return; // Connection still works, we're good
        }
      } catch {
        // Connection failed - container may have been removed
      }
      // Reset state and reinitialize
      Console.WriteLine("[SharedRabbitMqContainer] Existing connection failed, reinitializing...");
      _initialized = false;
      _connectionString = null;
      _managementApiUri = null;
    }

    // If previous initialization failed, reset and try again (container may have been fixed)
    if (_initializationFailed) {
      Console.WriteLine("[SharedRabbitMqContainer] Previous initialization failed, retrying...");
      _initializationFailed = false;
      _lastInitializationError = null;
    }

    // Use default timeout of 120 seconds
    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
    var ct = linkedCts.Token;

    await _initLock.WaitAsync(ct);
    try {
      // Double-check after acquiring lock
      if (_initialized) {
        return;
      }

      Console.WriteLine(BANNER_LINE);
      Console.WriteLine("[SharedRabbitMqContainer] Initializing shared RabbitMQ container...");
      Console.WriteLine(BANNER_LINE);

      try {
        // Retry loop to handle race conditions with parallel test processes
        const int MAX_RETRIES = 3;
        for (var attempt = 1; attempt <= MAX_RETRIES; attempt++) {
          // Check if container already exists and is running
          var existingPorts = await _getExistingContainerPortsAsync(ct);
          if (existingPorts.HasValue) {
            var (amqpPort, mgmtPort) = existingPorts.Value;
            Console.WriteLine($"[SharedRabbitMqContainer] Found existing container '{CONTAINER_NAME}' on ports {amqpPort}/{mgmtPort}");
            _connectionString = $"amqp://{USERNAME}:{PASSWORD}@localhost:{amqpPort}";
            _managementApiUri = new Uri($"http://localhost:{mgmtPort}");

            // Verify connection works
            await _verifyConnectionAsync(ct);

            Console.WriteLine(BANNER_LINE);
            Console.WriteLine("[SharedRabbitMqContainer] Reusing existing RabbitMQ container!");
            Console.WriteLine($"[SharedRabbitMqContainer] Connection: {_connectionString}");
            Console.WriteLine($"[SharedRabbitMqContainer] Management API: {_managementApiUri}");
            Console.WriteLine(BANNER_LINE);
            break;
          }

          // Try to create new container using raw Docker command
          Console.WriteLine($"[SharedRabbitMqContainer] No existing container found, creating '{CONTAINER_NAME}'... (attempt {attempt}/{MAX_RETRIES})");

          try {
            var (amqpPort, mgmtPort) = await _createContainerWithDockerAsync(ct);
            _connectionString = $"amqp://{USERNAME}:{PASSWORD}@localhost:{amqpPort}";
            _managementApiUri = new Uri($"http://localhost:{mgmtPort}");

            // Verify connection works
            await _verifyConnectionAsync(ct);

            Console.WriteLine(BANNER_LINE);
            Console.WriteLine("[SharedRabbitMqContainer] RabbitMQ container ready!");
            Console.WriteLine($"[SharedRabbitMqContainer] Connection: {_connectionString}");
            Console.WriteLine($"[SharedRabbitMqContainer] Management API: {_managementApiUri}");
            Console.WriteLine(BANNER_LINE);
            break;
          } catch (Exception ex) when (attempt < MAX_RETRIES && ex.Message.Contains("Conflict")) {
            // Another process created the container - wait and retry detection
            Console.WriteLine("[SharedRabbitMqContainer] Container was created by another process, retrying detection...");
            await Task.Delay(3000, ct);
          }
        }

        _initialized = true;
      } catch (Exception ex) {
        // Mark initialization as failed
        _initializationFailed = true;
        _lastInitializationError = ex;

        Console.WriteLine(BANNER_LINE);
        Console.WriteLine($"[SharedRabbitMqContainer] Initialization FAILED: {ex.Message}");
        Console.WriteLine(BANNER_LINE);

        throw new InvalidOperationException(
          "Failed to initialize shared RabbitMQ container. " +
          $"Error: {ex.Message}. " +
          "Every test that needs it fails.",
          ex
        );
      }
    } finally {
      _initLock.Release();
    }
  }

  /// <summary>
  /// How many files a new broker may have open. Recovering the queues earlier runs left behind takes a file handle each, and
  /// with Docker's default soft limit of 1,024 a broker with 2,712 of them never finished starting again (#3458).
  /// </summary>
  internal const int OPEN_FILES_LIMIT = 65536;

  /// <summary>The <c>docker</c> arguments that create a broker named <paramref name="containerName"/>, detached so it persists.</summary>
  /// <param name="containerName">The container's name.</param>
  /// <tests>tests/Whizbang.Transports.RabbitMQ.Integration.Tests/Containers/SharedRabbitMqContainerLimitTests.cs:CreateArguments_ABrokerCreatedWithThem_MayOpen65536FilesAsync</tests>
  internal static string CreateArguments(string containerName) =>
    $"run --detach --name {containerName} " +
    $"-e RABBITMQ_DEFAULT_USER={USERNAME} " +
    $"-e RABBITMQ_DEFAULT_PASS={PASSWORD} " +
    $"--publish 0:{AMQP_PORT} " +
    $"--publish 0:{MANAGEMENT_PORT} " +
    $"--ulimit nofile={OPEN_FILES_LIMIT}:{OPEN_FILES_LIMIT} " +
    "--restart no " +
    CiImages.Resolve(IMAGE_NAME);

  /// <summary>
  /// Creates the container using raw Docker CLI command (not Testcontainers library).
  /// This ensures the container persists across test processes.
  /// </summary>
  private static async Task<(int AmqpPort, int MgmtPort)> _createContainerWithDockerAsync(CancellationToken ct) {
    var arguments = CreateArguments(CONTAINER_NAME);

    // A first run writes the image pull's progress to standard error; ProcessRunner reads both streams at once, so it
    // cannot fill a pipe while the other stream is being read (#3310).
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, arguments, ct);
    var stdOut = result.StandardOutput;
    if (result.ExitCode != 0) {
      throw new InvalidOperationException($"Docker run failed: {result.StandardError}");
    }

    Console.WriteLine($"[SharedRabbitMqContainer] Container created with ID: {stdOut.Trim()[..12]}");

    // Wait for container to be ready and get the ports
    await Task.Delay(3000, ct);

    var amqpPort = await _getPortAsync(AMQP_PORT, ct);
    var mgmtPort = await _getPortAsync(MANAGEMENT_PORT, ct);

    if (!amqpPort.HasValue || !mgmtPort.HasValue) {
      throw new InvalidOperationException("Failed to get container ports after creation");
    }

    return (amqpPort.Value, mgmtPort.Value);
  }

  /// <summary>
  /// Checks if a container with the expected name exists and is running.
  /// If it exists but is stopped, starts it first.
  /// Returns the mapped host ports (AMQP, Management) if found, null otherwise.
  /// </summary>
  private static async Task<(int AmqpPort, int ManagementPort)?> _getExistingContainerPortsAsync(CancellationToken ct) {
    try {
      // First check if container exists (running or stopped)
      var state = await _getContainerStateAsync(ct);
      if (state == null) {
        return null; // Container doesn't exist
      }

      // If container exists but isn't running, start it
      if (state != "running") {
        Console.WriteLine($"[SharedRabbitMqContainer] Found stopped container '{CONTAINER_NAME}' (state: {state}), starting it...");
        await _startContainerAsync(ct);
        // Wait a moment for container to be ready
        await Task.Delay(3000, ct);
      }

      // Get AMQP port
      var amqpPort = await _getPortAsync(AMQP_PORT, ct);
      if (!amqpPort.HasValue) {
        return null;
      }

      // Get Management port
      var mgmtPort = await _getPortAsync(MANAGEMENT_PORT, ct);
      if (!mgmtPort.HasValue) {
        return null;
      }

      return (amqpPort.Value, mgmtPort.Value);
    } catch {
      return null;
    }
  }

  private static async Task<string?> _getContainerStateAsync(CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect --format={{{{.State.Status}}}} {CONTAINER_NAME}", ct);
    return result.ExitCode != 0 ? null : result.StandardOutput.Trim(); // null: the container doesn't exist
  }

  private static async Task _startContainerAsync(CancellationToken ct) =>
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"start {CONTAINER_NAME}", ct);

  private static async Task<int?> _getPortAsync(int containerPort, CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"port {CONTAINER_NAME} {containerPort}", ct);
    if (result.ExitCode != 0) {
      return null;
    }

    // Output is like "0.0.0.0:54321" or "[::]:54321"
    var parts = result.StandardOutput.Trim().Split(':');
    if (parts.Length >= 2 && int.TryParse(parts[^1], out var port)) {
      return port;
    }

    return null;
  }

  /// <summary>
  /// Verifies that the RabbitMQ container is accepting connections via management API.
  /// </summary>
  private static async Task _verifyConnectionAsync(CancellationToken ct) {
    using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, retryTimeout.Token);
    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

    // RabbitMQ management API requires authentication
    var authBytes = System.Text.Encoding.ASCII.GetBytes($"{USERNAME}:{PASSWORD}");
    httpClient.DefaultRequestHeaders.Authorization =
      new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

    string? lastError = null;
    for (var attempt = 1; attempt <= 15; attempt++) {
      try {
        // Check management API overview endpoint (simpler than health check)
        var url = $"{_managementApiUri}api/overview";
        var response = await httpClient.GetAsync(url, linked.Token);
        if (response.IsSuccessStatusCode) {
          Console.WriteLine($"[SharedRabbitMqContainer] Connection verified on attempt {attempt}");
          return; // Success
        }
        lastError = $"HTTP {(int)response.StatusCode} from {url}";
        Console.WriteLine($"[SharedRabbitMqContainer] Connection attempt {attempt}: {lastError}");
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        throw; // Propagate if main token canceled
      } catch (Exception ex) {
        lastError = ex.Message;
        Console.WriteLine($"[SharedRabbitMqContainer] Connection attempt {attempt} failed: {lastError}");
      }

      if (attempt < 15) {
        await Task.Delay(2000, linked.Token);
      }
    }

    throw new InvalidOperationException(
      $"Could not verify connection to RabbitMQ container after 15 attempts. Last error: {lastError}");
  }

  /// <summary>
  /// Resets local state for testing purposes.
  /// Note: Container is NEVER disposed - it persists for reuse across test processes.
  /// To stop the container: docker rm -f whizbang-test-rabbitmq
  /// </summary>
  public static Task DisposeAsync() {
    // NEVER dispose the container - we want it to persist across test processes
    // The container persists until explicitly removed: docker rm -f whizbang-test-rabbitmq
    Console.WriteLine("[SharedRabbitMqContainer] Keeping container running for reuse");

    // Reset state to allow reinitialization if needed
    _connectionString = null;
    _managementApiUri = null;
    _initialized = false;
    _initializationFailed = false;
    _lastInitializationError = null;

    return Task.CompletedTask;
  }
}
