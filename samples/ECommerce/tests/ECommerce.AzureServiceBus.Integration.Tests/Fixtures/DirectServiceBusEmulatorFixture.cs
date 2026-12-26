// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Security.Cryptography;
using Whizbang.Testing.Containers;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// Fixture for managing Azure Service Bus Emulator directly via docker-compose (without Aspire).
/// This approach avoids Aspire's memory issues and provides better control over emulator configuration.
/// </summary>
public sealed class DirectServiceBusEmulatorFixture : IAsyncDisposable {
  private readonly string _configFile;
  private readonly string? _customConfigFile;
  private readonly int _port;
  private readonly string _projectName;
  private string? _activeComposeFile;  // The compose file currently in use (persisted for cleanup)
  private bool _isInitialized;
  private bool _imagesPulled;
  private volatile string _currentStep = "not started";

  /// <summary>What the setup is doing now, as a setup that missed its deadline names it (#3306).</summary>
  public string CurrentStep => _currentStep;

  /// <summary>
  /// Creates a fixture using the emulator's default built-in configuration.
  /// </summary>
  public DirectServiceBusEmulatorFixture() : this(5673, null) {
  }

  /// <summary>
  /// Creates a fixture with a custom port and optional custom config file.
  /// </summary>
  /// <param name="port">External port for the emulator (default: 5672)</param>
  /// <param name="configFileName">Optional config file name (e.g., "Config-Default.json"). If null, uses built-in config.</param>
  public DirectServiceBusEmulatorFixture(int port, string? configFileName) {
    _port = port;
    _projectName = $"whizbang-ecommerce-servicebus-{_port}";  // Explicit project name to avoid conflicts
    // Store paths for Config.json
    var testDirectory = AppContext.BaseDirectory;
    _configFile = Path.Combine(testDirectory, "Config.json");

    if (configFileName != null) {
      _customConfigFile = Path.Combine(testDirectory, configFileName);
    }
  }

  /// <summary>
  /// Gets the Service Bus connection string for the emulator.
  /// IMPORTANT: Must include port number or defaults to port 80!
  /// </summary>
  public string ServiceBusConnectionString =>
    $"Endpoint=sb://localhost:{_port};SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

  /// <summary>
  /// Downloads the emulator's images, unless a running emulator from the current images can be reused.
  /// </summary>
  /// <remarks>
  /// Separate from <see cref="InitializeAsync"/> so a caller can bound the download apart from the startup: the
  /// images come from mcr.microsoft.com, and a slow registry used to spend the whole startup budget (#3127).
  /// <see cref="InitializeAsync"/> pulls them itself when this has not run.
  /// </remarks>
  public async Task PullImagesAsync(CancellationToken cancellationToken = default) {
    if (_isInitialized || _imagesPulled) {
      return;
    }

    await _prepareComposeFileAsync(cancellationToken);
    try {
      // A reusable container's images are already local.
      _currentStep = "checking for a running emulator to reuse";
      if (!await _isReusableAsync(cancellationToken)) {
        _currentStep = "pulling the emulator's images (docker compose pull)";
        await _pullImagesAsync(cancellationToken);
      }
      _imagesPulled = true;
    } catch {
      _deleteComposeFile();
      throw;
    }
  }

  /// <summary>
  /// Initializes the emulator by starting docker-compose containers.
  /// </summary>
  public async Task InitializeAsync(CancellationToken cancellationToken = default) {
    if (_isInitialized) {
      return;
    }

    await _prepareComposeFileAsync(cancellationToken);
    var containerName = $"whizbang-test-servicebus-{_port}";

    try {
      // Reuse an emulator left running by a previous run.
      _currentStep = "checking for a running emulator to reuse";
      if (await _isReusableAsync(cancellationToken)) {
        Console.WriteLine($"[DirectEmulator] Reusing existing container '{containerName}'");
        _isInitialized = true;
        return;
      }

      // Not running — clean up and start fresh
      if (await _getContainerStateAsync(containerName, cancellationToken) != null) {
        _currentStep = $"removing the stale emulator '{containerName}' (docker compose down)";
        await _runDockerComposeAsync($"-p {_projectName} down -v --remove-orphans", cancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
      }

      if (!_imagesPulled) {
        _currentStep = "pulling the emulator's images (docker compose pull)";
        await _pullImagesAsync(cancellationToken);
      }
      _currentStep = "creating and starting the emulator and its SQL Server (docker compose up)";
      await _runDockerComposeAsync($"-p {_projectName} up -d --force-recreate", cancellationToken);

      _currentStep = $"waiting for '{containerName}' to log \"{READY_LINE}\"";
      Console.WriteLine("[DirectEmulator] Waiting for emulator to be ready...");
      await WaitUntilReadyAsync(
        ct => ReadContainerLogAsync("docker", containerName, ct),
        ct => Task.Delay(TimeSpan.FromSeconds(5), ct),
        cancellationToken);

      Console.WriteLine("[DirectEmulator] ✅ Emulator is ready!");
      _isInitialized = true;
    } catch {
      _deleteComposeFile();
      throw;
    }
  }

  /// <summary>The line the emulator logs once it serves.</summary>
  internal const string READY_LINE = "Emulator Service is Successfully Up!";

  /// <summary>
  /// Polls the emulator's log, with <paramref name="pause"/> between reads, until it holds <see cref="READY_LINE"/>. It
  /// has no bound of its own (#3306): the setup's startup budget, <paramref name="cancellationToken"/>, ends a wait for an
  /// emulator that never comes up, and the setup's failure names this step.
  /// </summary>
  internal static async Task WaitUntilReadyAsync(
      Func<CancellationToken, Task<string>> readLogs,
      Func<CancellationToken, Task> pause,
      CancellationToken cancellationToken) {
    while (!(await readLogs(cancellationToken)).Contains(READY_LINE)) {
      cancellationToken.ThrowIfCancellationRequested();
      await pause(cancellationToken);
    }
  }

  /// <summary>Writes the compose file for this fixture's configuration, once.</summary>
  private async Task _prepareComposeFileAsync(CancellationToken cancellationToken) {
    if (_activeComposeFile != null) {
      return;
    }

    var configInfo = _customConfigFile != null
      ? $"with custom config: {Path.GetFileName(_customConfigFile)}"
      : "with built-in default config";
    Console.WriteLine($"[DirectEmulator] Starting Azure Service Bus Emulator {configInfo}...");

    // If using custom config, verify it exists
    if (_customConfigFile != null && !File.Exists(_customConfigFile)) {
      throw new FileNotFoundException($"Custom config not found at: {_customConfigFile}");
    }

    // Generate docker-compose file dynamically based on config choice
    // Use a consistent file name based on port (not GUID) so we can find it for cleanup
    var composeFile = Path.Combine(Path.GetTempPath(), $"docker-compose-sb-ecommerce-{_port}.yml");
    await File.WriteAllTextAsync(composeFile, _generateDockerComposeContent(), cancellationToken);
    _activeComposeFile = composeFile;
  }

  /// <summary>
  /// Whether the emulator container is already running (from a previous run) and may be reused. Reuse only when its
  /// SQL sidecar runs the current image: one left by an earlier run from another image is recreated.
  /// </summary>
  private async Task<bool> _isReusableAsync(CancellationToken cancellationToken) =>
    await _getContainerStateAsync($"whizbang-test-servicebus-{_port}", cancellationToken) == "running"
    && ServiceBusEmulatorImages.IsCurrentSqlServer(await _inspectContainerAsync("{{.Config.Image}}", $"whizbang-test-mssql-{_port}", cancellationToken))
    // #3118: and only when it runs this configuration: a container started from an earlier Config-Named.json lacks the
    // entities added since, and its hosts' receive loops then spin on "entity not found".
    && (await _inspectContainerAsync("{{json .Config.Labels}}", $"whizbang-test-servicebus-{_port}", cancellationToken) ?? "")
      .Contains(_configFingerprint(), StringComparison.Ordinal);

  /// <summary>Removes the compose file after a failure (it is kept for a successful run's reuse).</summary>
  private void _deleteComposeFile() {
    if (_activeComposeFile != null && File.Exists(_activeComposeFile)) {
      File.Delete(_activeComposeFile);
    }
    _activeComposeFile = null;
  }

  /// <summary>
  /// Keeps containers running for reuse across test runs.
  /// To remove: docker rm -f whizbang-test-servicebus-{port} whizbang-test-mssql-{port}
  /// </summary>
  public ValueTask DisposeAsync() {
    Console.WriteLine($"[DirectEmulator] Keeping containers running for reuse (port {_port})");
    return ValueTask.CompletedTask;
  }

  /// <summary>
  /// The SHA-256 of the configuration the emulator is started with, recorded as a container label so a running
  /// container is reused only for the same configuration (#3118).
  /// </summary>
  private string _configFingerprint() => _customConfigFile is null
    ? "built-in"
    : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_customConfigFile)));

  private string _generateDockerComposeContent() {
    var serviceBusSection = _customConfigFile != null
      ? $"""
          servicebus-emulator:
            container_name: whizbang-test-servicebus-{_port}
            image: {ServiceBusEmulatorImages.EMULATOR}
            ports:
              - "{_port}:5672"
            labels:
              whizbang.config-sha256: "{_configFingerprint()}"
            environment:
              - ACCEPT_EULA=Y
              - MSSQL_SA_PASSWORD=ServiceBus!Pass
              - SQL_SERVER=mssql
              - CONFIG_PATH=/ServiceBus_Emulator/ConfigFiles/Config.json
            volumes:
              - "{_customConfigFile}:/ServiceBus_Emulator/ConfigFiles/Config.json:ro"
            depends_on:
              - mssql
            mem_limit: 4g
        """
      : $"""
          servicebus-emulator:
            container_name: whizbang-test-servicebus-{_port}
            image: {ServiceBusEmulatorImages.EMULATOR}
            ports:
              - "{_port}:5672"
            labels:
              whizbang.config-sha256: "{_configFingerprint()}"
            environment:
              - ACCEPT_EULA=Y
              - MSSQL_SA_PASSWORD=ServiceBus!Pass
              - SQL_SERVER=mssql
            depends_on:
              - mssql
            mem_limit: 4g
        """;

    return $"""
      services:
      {serviceBusSection}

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

  private async Task _runDockerComposeAsync(string arguments, CancellationToken cancellationToken = default) {
    var (exitCode, error) = await _runDockerComposeProcessAsync(arguments, cancellationToken);
    if (exitCode != 0) {
      throw new InvalidOperationException($"docker compose failed: {error}");
    }
  }

  /// <summary>
  /// Pulls the compose file's images before <c>up</c>, retrying a pull that a registry dropped.
  /// </summary>
  /// <remarks>
  /// The images come from mcr.microsoft.com, which the CI image mirror does not cover, so a reset connection
  /// mid-pull used to fail the fixture and every test in the suite with it. Only a failure
  /// <see cref="IsTransientPullFailure"/> recognizes is retried: a missing image or a stopped daemon fails at once.
  /// </remarks>
  private async Task _pullImagesAsync(CancellationToken cancellationToken) {
    var error = string.Empty;
    for (var attempt = 1; attempt <= MAX_PULL_ATTEMPTS; attempt++) {
      int exitCode;
      (exitCode, error) = await _runDockerComposeProcessAsync($"-p {_projectName} pull", cancellationToken);
      if (exitCode == 0) {
        return;
      }

      if (!IsTransientPullFailure(error)) {
        throw new InvalidOperationException($"docker compose pull failed: {error}");
      }

      if (attempt < MAX_PULL_ATTEMPTS) {
        Console.WriteLine($"[DirectEmulator] Image pull attempt {attempt} lost its registry connection; retrying: {error.Trim()}");
        await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken);
      }
    }

    throw new InvalidOperationException($"docker compose pull failed after {MAX_PULL_ATTEMPTS} attempts: {error}");
  }

  internal const int MAX_PULL_ATTEMPTS = 4;

  private static readonly string[] _transientPullMarkers = [
    "connection reset by peer",
    "i/o timeout",
    "TLS handshake timeout",
    "unexpected EOF",
    "Client.Timeout exceeded",
    "502 Bad Gateway",
    "503 Service Unavailable",
    "504 Gateway Timeout",
    "toomanyrequests",
  ];

  /// <summary>Whether a failed pull's error is a registry network failure worth another attempt.</summary>
  internal static bool IsTransientPullFailure(string error) =>
    _transientPullMarkers.Any(marker => error.Contains(marker, StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// Runs <c>docker compose</c> and returns its exit code and standard error.
  /// </summary>
  /// <remarks>
  /// Both streams are read while the process runs: reading them only after it exits lets a long pull log fill the
  /// pipe, and the process then blocks writing to it and never exits.
  /// </remarks>
  private async Task<(int ExitCode, string Error)> _runDockerComposeProcessAsync(string arguments, CancellationToken cancellationToken) {
    if (_activeComposeFile == null) {
      throw new InvalidOperationException("No active compose file - call InitializeAsync first");
    }

    // Use "docker compose" (v2) instead of "docker-compose" (v1)
    // GitHub Actions ubuntu-24.04 only has docker compose v2
    var psi = new ProcessStartInfo {
      FileName = "docker",
      Arguments = $"compose -f \"{_activeComposeFile}\" {arguments}",
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true
    };

    using var process = Process.Start(psi)
      ?? throw new InvalidOperationException("Failed to start docker compose process");

    var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
    var error = process.StandardError.ReadToEndAsync(cancellationToken);
    await process.WaitForExitAsync(cancellationToken);
    await output;
    return (process.ExitCode, await error);
  }

  private static Task<string?> _getContainerStateAsync(string containerName, CancellationToken ct) =>
    _inspectContainerAsync("{{.State.Status}}", containerName, ct);

  /// <summary>Runs <c>docker inspect --format</c>; null when the container does not exist.</summary>
  private static async Task<string?> _inspectContainerAsync(string format, string containerName, CancellationToken ct) {
    var psi = new ProcessStartInfo {
      FileName = "docker",
      Arguments = $"inspect --format={format} {containerName}",
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true
    };

    using var process = Process.Start(psi);
    if (process == null) {
      return null;
    }

    var output = await process.StandardOutput.ReadToEndAsync(ct);
    await process.WaitForExitAsync(ct);

    return process.ExitCode != 0 ? null : output.Trim();
  }

  /// <summary>Everything <paramref name="containerName"/> has logged, as <paramref name="docker"/> prints it.</summary>
  internal static async Task<string> ReadContainerLogAsync(string docker, string containerName, CancellationToken cancellationToken) {
    var psi = new ProcessStartInfo {
      FileName = docker,
      Arguments = $"logs {containerName}",
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true
    };

    using var process = Process.Start(psi);
    if (process == null) {
      return string.Empty;
    }

    await process.WaitForExitAsync(cancellationToken);

    var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
    var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);

    return stdout + stderr;
  }
}
