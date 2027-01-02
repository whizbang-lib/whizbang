// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Core.Exceptions;

namespace Whizbang.Testing.Containers;

/// <summary>
/// Provides a shared PostgreSQL container for all tests.
/// Uses raw Docker commands to ensure container persists across test processes.
/// </summary>
/// <remarks>
/// <para>
/// This container uses a fixed name ("whizbang-test-postgres") and checks for an existing
/// running container before creating a new one. This allows multiple test projects running
/// in parallel to share the same container without race conditions.
/// </para>
/// <para>
/// The container persists after tests complete - it will be reused on subsequent runs.
/// To remove it: <c>docker rm -f whizbang-test-postgres</c>
/// </para>
/// <para>
/// Usage:
/// <code>
/// [Before(Test)]
/// public async Task SetupAsync() {
///   await SharedPostgresContainer.InitializeAsync();
///   var connectionString = SharedPostgresContainer.ConnectionString;
/// }
/// </code>
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2068:Hard-coded credentials are security-sensitive",
  Justification = "Throwaway Testcontainers credential for a local, run-scoped test database that is never " +
    "reachable off the developer machine/CI runner. Shared-container reuse across test processes requires a " +
    "stable password, so a random per-run value would break the reuse path.")]
public static class SharedPostgresContainer {
  private const string CONTAINER_NAME = "whizbang-test-postgres";
  private const string IMAGE_NAME = CiImages.PGVECTOR;
  private const string USERNAME = "whizbang_user";
  private const string PASSWORD = "whizbang_pass";
  private const string DATABASE = "whizbang_test";
  private const int CONTAINER_PORT = 5432;
  private const string BANNER_LINE = "================================================================================";

  private static readonly SemaphoreSlim _initLock = new(1, 1);
  private static string? _connectionString;
  private static bool _initialized;
  private static bool _initializationFailed;
#pragma warning disable S4487 // Written for diagnostics; available in debugger during test failures
  private static Exception? _lastInitializationError;
#pragma warning restore S4487

  /// <summary>
  /// Gets the shared PostgreSQL connection string (base database).
  /// For test isolation, use <see cref="GetPerTestDatabaseConnectionString"/> instead.
  /// </summary>
  /// <exception cref="InvalidOperationException">Thrown if container is not initialized.</exception>
  public static string ConnectionString =>
    _connectionString ?? throw new InvalidOperationException("Shared PostgreSQL not initialized. Call InitializeAsync() first.");

  /// <summary>
  /// Gets whether the container has been successfully initialized.
  /// </summary>
  public static bool IsInitialized => _initialized;

  /// <summary>
  /// Attempts to initialize the shared PostgreSQL container.
  /// Returns true if initialization succeeds, false if Docker is not there. A container that does not become ready while
  /// Docker is there is a failure, and is thrown as <see cref="InitializeAsync"/> throws it (#3458).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>True if the container is ready; false if Docker is not there.</returns>
  /// <exception cref="InvalidOperationException">Docker is there and the container did not become ready.</exception>
  public static Task<bool> TryInitializeAsync(CancellationToken cancellationToken = default) =>
    TryInitializeAsync(SharedRabbitMqContainer.IsDockerAvailableAsync, InitializeAsync, cancellationToken);

  /// <summary>
  /// <see cref="TryInitializeAsync(CancellationToken)"/> with how Docker is looked for and how the container is started.
  /// </summary>
  internal static async Task<bool> TryInitializeAsync(
      Func<CancellationToken, Task<bool>> isDockerAvailable, Func<CancellationToken, Task> initialize, CancellationToken cancellationToken) {
    // Check BOTH flags. Without `_connectionString is not null`, this method can return
    // true after observing _initialized==true but a concurrent DisposeAsync() may have
    // already nulled _connectionString — leaving the caller to throw on the very next
    // ConnectionString read. Reading both fields here closes the race window for the
    // common "lifecycle-test mutates state, downstream test reads state" pattern.
    if (_initialized && _connectionString is not null) {
      return true;
    }

    if (!await isDockerAvailable(cancellationToken)) {
      Console.WriteLine("[SharedPostgresContainer] Docker is not available - skipping container initialization");
      return false;
    }

    await initialize(cancellationToken);
    return true;
  }

  /// <summary>
  /// Initializes the shared PostgreSQL container, or skips the test where Docker is not there.
  /// Use this in <c>[Before(Test)]</c> methods for integration tests that require PostgreSQL.
  /// A skipped test proves nothing, so it skips only on a developer machine without Docker: on CI that fails, and so does
  /// a container that does not become ready while Docker is there, everywhere (#3458).
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="SkipTestException">Docker is not there, and this is not a CI run.</exception>
  /// <exception cref="InvalidOperationException">Docker is not there on CI, or the container did not become ready.</exception>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/SharedContainerReadinessTests.cs:InitializeOrSkip_DockerIsThereAndTheContainerNeverBecomesReady_FailsAndSaysWhyAsync</tests>
  public static Task InitializeOrSkipAsync(CancellationToken cancellationToken = default) =>
    InitializeOrSkipAsync(SharedRabbitMqContainer.IsDockerAvailableAsync, InitializeAsync, SharedContainerRequirement.IsCi, cancellationToken);

  /// <summary>
  /// <see cref="InitializeOrSkipAsync(CancellationToken)"/> with how Docker is looked for, how the container is started and
  /// whether this is a CI run.
  /// </summary>
  internal static async Task InitializeOrSkipAsync(
      Func<CancellationToken, Task<bool>> isDockerAvailable, Func<CancellationToken, Task> initialize, bool isCi,
      CancellationToken cancellationToken) {
    if (!await TryInitializeAsync(isDockerAvailable, initialize, cancellationToken)) {
      throw SharedContainerRequirement.DockerIsAbsent("PostgreSQL", isCi);
    }
  }

  /// <summary>
  /// Initializes the shared PostgreSQL container.
  /// Safe to call multiple times - will only initialize once.
  /// Reuses existing container if one is already running.
  /// </summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <exception cref="InvalidOperationException">Thrown if initialization fails or has previously failed.</exception>
  public static async Task InitializeAsync(CancellationToken cancellationToken = default) {
    // If already initialized successfully, verify the connection is still valid.
    // Don't null out _connectionString on health-check failure — other threads reading
    // the getter concurrently would throw "not initialized" even though a valid (if
    // temporarily stale) connection string still exists. Only flip _initialized so the
    // locked block below performs the full reinit, and let the new connection string
    // replace the old one atomically on success.
    if (_initialized) {
      try {
        // Quick health check - verify we can still connect
        await using var connection = new NpgsqlConnection(_connectionString);
        using var healthCheckCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await connection.OpenAsync(healthCheckCts.Token);
        return; // Connection still works, we're good
      } catch {
        // Connection failed - container may have been removed
        Console.WriteLine("[SharedPostgresContainer] Existing connection failed, reinitializing...");
        _initialized = false;
      }
    }

    // If previous initialization failed, reset and try again (container may have been fixed)
    if (_initializationFailed) {
      Console.WriteLine("[SharedPostgresContainer] Previous initialization failed, retrying...");
      _initializationFailed = false;
      _lastInitializationError = null;
    }

    // Use default timeout of 120 seconds
    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
    var ct = linkedCts.Token;

    await StartOnceAsync(_initLock, () => _initialized, _startAsync, _sweepAsync, ct);
  }

  /// <summary>
  /// The connection string to the container's base database on <paramref name="port"/>, with the setup hang guard
  /// (<see cref="PerTestDatabaseFactory.SETUP_STATEMENT_GUARD_SECONDS"/>) as its connect timeout.
  /// </summary>
  /// <param name="port">The host port the container's PostgreSQL is published on.</param>
  /// <returns>The base connection string every fixture builds its own from.</returns>
  /// <remarks>
  /// <para>
  /// Npgsql bounds a whole open (socket, startup, authentication and, on the first open of a connection string, the
  /// type load) by its connect timeout, 15 seconds by default. Every test process on a machine shares this container,
  /// and beside other shards' load a fresh database's first open took longer than that: fixtures failed in their
  /// <c>[Before(Test)]</c> with "The operation has timed out" before any of their code ran (#3463). Opening a
  /// connection is never what a test asserts on, so the open gets the guard here, where every fixture's connection
  /// string starts, rather than in each fixture.
  /// </para>
  /// <para>
  /// The command timeout keeps Npgsql's default: a query a test makes of the code under test is bounded as before.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/SharedContainerConnectGuardTests.cs</tests>
  private static string _baseConnectionString(int port) =>
    $"Host=localhost;Port={port};Database={DATABASE};Username={USERNAME};Password={PASSWORD};Timeout={PerTestDatabaseFactory.SETUP_STATEMENT_GUARD_SECONDS}";

  /// <summary>
  /// Starts the container once: callers that arrive while it starts wait for it, and find it ready. Whoever started it
  /// also begins <paramref name="tidy"/>, which nobody waits for.
  /// </summary>
  /// <remarks>
  /// Tidying once ran before the gate was released. On a server with databases to drop it outlasted the time a caller
  /// waits for the container, and every test waiting then failed although the container was ready.
  /// </remarks>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/SharedPostgresStartTests.cs:Start_TheSweepNeverEnds_HoldsUpNeitherTheFirstCallerNorTheNextAsync</tests>
  internal static async Task StartOnceAsync(
      SemaphoreSlim gate, Func<bool> isReady, Func<CancellationToken, Task> start, Func<Task> tidy,
      CancellationToken cancellationToken) {
    await gate.WaitAsync(cancellationToken);
    try {
      if (isReady()) {
        return;
      }
      await start(cancellationToken);
    } finally {
      _ = gate.Release();
    }
    _ = tidy();
  }

  /// <summary>
  /// Drops the scratch databases an earlier run abandoned, once the container is known good. See
  /// <see cref="PerTestDatabaseFactory.SweepAbandonedAsync(string?, TimeSpan?, TimeProvider?, CancellationToken)"/> for why
  /// they are worth more than disk: a session left idle in a transaction inside one of them holds a snapshot open, and
  /// that is enough to fail a migration test that is perfectly correct. It runs beside the tests, and what a process does
  /// not get to is the next one's. No caller's cancellation ends it, because no caller waits for it.
  /// </summary>
  private static async Task _sweepAsync() {
    try {
      _ = await PerTestDatabaseFactory.SweepAbandonedAsync();
    } catch (Exception ex) {
      Console.WriteLine($"[SharedPostgresContainer] The sweep of abandoned databases stopped: {ex.Message}");
    }
  }

  /// <summary>Finds the running container or creates it, and returns once it answers.</summary>
  private static async Task _startAsync(CancellationToken ct) {
    Console.WriteLine(BANNER_LINE);
    Console.WriteLine("[SharedPostgresContainer] Initializing shared PostgreSQL container...");
    Console.WriteLine(BANNER_LINE);

    try {
      // Retry loop to handle race conditions with parallel test processes
      const int MAX_RETRIES = 3;
      for (var attempt = 1; attempt <= MAX_RETRIES; attempt++) {
        // Check if container already exists and is running
        var existingPort = await _getExistingContainerPortAsync(ct);
        if (existingPort.HasValue) {
          Console.WriteLine($"[SharedPostgresContainer] Found existing container '{CONTAINER_NAME}' on port {existingPort.Value}");
          _connectionString = _baseConnectionString(existingPort.Value);

          // Verify connection works
          await _verifyConnectionAsync(ct);

          Console.WriteLine(BANNER_LINE);
          Console.WriteLine("[SharedPostgresContainer] Reusing existing PostgreSQL container!");
          Console.WriteLine($"[SharedPostgresContainer] Connection: {_connectionString}");
          Console.WriteLine(BANNER_LINE);
          break;
        }

        // Try to create new container using raw Docker command
        Console.WriteLine($"[SharedPostgresContainer] No existing container found, creating '{CONTAINER_NAME}'... (attempt {attempt}/{MAX_RETRIES})");

        try {
          var hostPort = await _createContainerWithDockerAsync(ct);
          _connectionString = _baseConnectionString(hostPort);

          // Verify connection works
          await _verifyConnectionAsync(ct);

          Console.WriteLine(BANNER_LINE);
          Console.WriteLine("[SharedPostgresContainer] PostgreSQL container ready!");
          Console.WriteLine($"[SharedPostgresContainer] Connection: {_connectionString}");
          Console.WriteLine(BANNER_LINE);
          break;
        } catch (Exception ex) when (attempt < MAX_RETRIES && ex.Message.Contains("Conflict")) {
          // Another process created the container - wait and retry detection
          Console.WriteLine("[SharedPostgresContainer] Container was created by another process, retrying detection...");
          await Task.Delay(2000, ct);
        }
      }

      await _stopWaitingOnTheDiskAsync(ct);
      _initialized = true;
    } catch (Exception ex) {
      // Mark initialization as failed
      _initializationFailed = true;
      _lastInitializationError = ex;

      Console.WriteLine(BANNER_LINE);
      Console.WriteLine($"[SharedPostgresContainer] Initialization FAILED: {ex.Message}");
      Console.WriteLine(BANNER_LINE);

      throw new InvalidOperationException(
        "Failed to initialize shared PostgreSQL container. " +
        $"Error: {ex.Message}. " +
        "Every test that needs it fails.",
        ex
      );
    }
  }

  /// <summary>
  /// The settings that make the server wait on its disk, each turned off: a test database is thrown away with its
  /// container, so durability buys nothing, and it costs every test time.
  /// </summary>
  internal static readonly string[] DurabilitySettings = ["fsync", "synchronous_commit", "full_page_writes"];

  /// <summary>
  /// Turns off the server's durability (<see cref="DurabilitySettings"/>) and reloads its configuration.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Tests run in parallel and each creates and drops a database. Since PostgreSQL 15 a <c>DROP DATABASE</c> forces an
  /// immediate checkpoint and waits for it, so a parallel shard asks for one every second or so; with durability on,
  /// each flushes and syncs what every other test has written, and on a build server whose disk is a shared volume
  /// those took up to 36 seconds and ran tests out of time (#2069).
  /// </para>
  /// <para>
  /// Applied by every process that initializes the container rather than only when it is created, so a container made
  /// before this rule, and kept between runs, gets it too. Each setting is its own statement because
  /// <c>ALTER SYSTEM</c> cannot run inside a transaction, which a multi-statement command is.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/SharedContainerDurabilityTests.cs</tests>
  private static async Task _stopWaitingOnTheDiskAsync(CancellationToken ct) {
    await using var connection = new NpgsqlConnection(_connectionString);
    await connection.OpenAsync(ct);
    foreach (var setting in DurabilitySettings) {
      await using var alter = new NpgsqlCommand($"ALTER SYSTEM SET {setting} = off", connection);
      await alter.ExecuteNonQueryAsync(ct);
    }
    await using var reload = new NpgsqlCommand("SELECT pg_reload_conf()", connection);
    await reload.ExecuteScalarAsync(ct);
  }

  /// <summary>
  /// The <c>docker run</c> arguments the container is created with: detached, and published on a port Docker picks.
  /// </summary>
  /// <tests>tests/Whizbang.Testing.Integration.Tests/Containers/SharedPostgresStartTests.cs:RunArguments_GiveTheServerMoreSharedMemoryThanDockerDoesAsync</tests>
  internal static string RunArguments() =>
    $"run --detach --name {CONTAINER_NAME} " +
      $"-e POSTGRES_USER={USERNAME} " +
      $"-e POSTGRES_PASSWORD={PASSWORD} " +
      $"-e POSTGRES_DB={DATABASE} " +
      $"--publish 0:{CONTAINER_PORT} " +
      "--restart no " +
      // The server keeps its statistics and its parallel queries' memory in /dev/shm, which Docker limits to 64 MB. A
      // container kept for weeks filled that, and a query failed with "could not resize shared memory segment". This is a
      // limit, not a reservation.
      "--shm-size 1g " +
      $"{CiImages.Resolve(IMAGE_NAME)} " +
      "-c max_connections=500 " +
      // Durability off from the start; see _stopWaitingOnTheDiskAsync, which also turns it off on a
      // container made before this rule.
      "-c fsync=off -c synchronous_commit=off -c full_page_writes=off " +
      // Loaded at start because that is the only time it can be. It costs a small
      // fixed allocation and tracks nothing until a database creates the extension,
      // and it is what lets the statement-statistics reader be tested at all.
      "-c shared_preload_libraries=pg_stat_statements";

  /// <summary>
  /// Creates the container using raw Docker CLI command (not Testcontainers library).
  /// This ensures the container persists across test processes.
  /// </summary>
  private static async Task<int> _createContainerWithDockerAsync(CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, RunArguments(), ct);
    var stdOut = result.StandardOutput;
    if (result.ExitCode != 0) {
      throw new InvalidOperationException($"Docker run failed: {result.StandardError}");
    }

    Console.WriteLine($"[SharedPostgresContainer] Container created with ID: {stdOut.Trim()[..12]}");

    // Wait for container to be ready and get the port
    await Task.Delay(2000, ct);

    var port = await _getPortAsync(ct);
    if (!port.HasValue) {
      throw new InvalidOperationException("Failed to get container port after creation");
    }

    return port.Value;
  }

  /// <summary>
  /// Creates a unique database connection string for a specific test.
  /// Each test gets its own database for complete isolation.
  /// </summary>
  /// <returns>Connection string pointing to a unique database.</returns>
  /// <exception cref="InvalidOperationException">Thrown if container is not initialized.</exception>
  public static string GetPerTestDatabaseConnectionString() {
    if (!_initialized) {
      throw new InvalidOperationException("Container must be initialized before creating per-test databases");
    }

    // Generate unique database name using GUID
    var dbName = $"test_{Guid.NewGuid():N}";

    // Build connection string with unique database name
    // IMPORTANT: Use small pool sizes to avoid hitting PostgreSQL's max_connections limit
    var builder = new NpgsqlConnectionStringBuilder(ConnectionString) {
      Database = dbName,
      MinPoolSize = 0,    // Don't keep idle connections
      MaxPoolSize = 2,    // Limit max connections per database
      ConnectionIdleLifetime = 5,  // Close idle connections after 5 seconds
      ConnectionPruningInterval = 3  // Prune connections every 3 seconds
    };

    return builder.ConnectionString;
  }

  /// <summary>
  /// Checks if a container with the expected name exists and is running.
  /// If it exists but is stopped, starts it first.
  /// Returns the mapped host port if found, null otherwise.
  /// </summary>
  private static async Task<int?> _getExistingContainerPortAsync(CancellationToken ct) {
    try {
      // First check if container exists (running or stopped)
      var state = await _getContainerStateAsync(ct);
      if (state == null) {
        return null; // Container doesn't exist
      }

      // If container exists but isn't running, start it
      if (state != "running") {
        Console.WriteLine($"[SharedPostgresContainer] Found stopped container '{CONTAINER_NAME}' (state: {state}), starting it...");
        await _startContainerAsync(ct);
        // Wait a moment for container to be ready
        await Task.Delay(2000, ct);
      }

      // Now get the port
      return await _getPortAsync(ct);
    } catch {
      return null;
    }
  }

  private static async Task<string?> _getContainerStateAsync(CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"inspect --format={{{{.State.Status}}}} {CONTAINER_NAME}", ct);
    return result.ExitCode != 0 ? null : result.StandardOutput.Trim(); // non-zero: the container doesn't exist
  }

  private static async Task _startContainerAsync(CancellationToken ct) {
    _ = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"start {CONTAINER_NAME}", ct);
  }

  private static async Task<int?> _getPortAsync(CancellationToken ct) {
    var result = await ProcessRunner.RunAsync(DockerExecutable.PathOrThrow, $"port {CONTAINER_NAME} {CONTAINER_PORT}", ct);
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
  /// Verifies that the connection string works by attempting to connect.
  /// </summary>
  private static async Task _verifyConnectionAsync(CancellationToken ct) {
    using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, retryTimeout.Token);

    Exception? lastException = null;
    var lastError = "none recorded";
    for (var attempt = 1; attempt <= 15; attempt++) {
      try {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(linked.Token);
        Console.WriteLine($"[SharedPostgresContainer] Connection verified on attempt {attempt}");
        return; // Success
      } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        throw; // Propagate if main token canceled
      } catch (Exception ex) {
        lastException = ex;
        lastError = ex.Message;
        Console.WriteLine($"[SharedPostgresContainer] Connection attempt {attempt} failed: {ex.Message}");
      }

      if (attempt < 15) {
        await Task.Delay(2000, linked.Token);
      }
    }

    throw new InvalidOperationException(
      $"Could not verify connection to PostgreSQL container after 15 attempts. Last error: {lastError}",
      lastException);
  }

  /// <summary>
  /// Resets local state for testing purposes.
  /// Note: Container is NEVER disposed - it persists for reuse across test processes.
  /// To stop the container: docker rm -f whizbang-test-postgres
  /// </summary>
  public static Task DisposeAsync() {
    // NEVER dispose the container - we want it to persist across test processes
    // The container persists until explicitly removed: docker rm -f whizbang-test-postgres
    Console.WriteLine("[SharedPostgresContainer] Keeping container running for reuse");

    // Reset state to allow reinitialization if needed.
    // Order matters: clear _initialized FIRST so any concurrent TryInitializeAsync()
    // observes the disposed state and re-initializes via InitializeAsync() (which
    // takes _initLock and atomically rebuilds both fields). Nulling _connectionString
    // first would leave a window where _initialized==true but _connectionString==null,
    // causing TryInitializeAsync() to return true while the downstream ConnectionString
    // read throws.
    _initialized = false;
    _connectionString = null;
    _initializationFailed = false;
    _lastInitializationError = null;

    return Task.CompletedTask;
  }
}
