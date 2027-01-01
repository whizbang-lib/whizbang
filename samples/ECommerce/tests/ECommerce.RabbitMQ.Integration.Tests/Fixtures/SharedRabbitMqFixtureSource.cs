// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace ECommerce.RabbitMQ.Integration.Tests.Fixtures;

/// <summary>
/// Provides access to shared RabbitMQ and PostgreSQL containers from Whizbang.Testing.
/// Delegates to SharedRabbitMqContainer and SharedPostgresContainer for consistent
/// resource management across all test projects.
/// Tests run SEQUENTIALLY with per-test databases and separate hosts.
/// </summary>
public static class SharedRabbitMqFixtureSource {
  private static bool _initialized = false;
  private static RabbitMqIntegrationFixture? _fixture;
  private static readonly SemaphoreSlim _fixtureLock = new(1, 1);

  /// <summary>
  /// Gets or creates the shared RabbitMQ integration fixture.
  /// Created once, reused across ALL tests. Thread-safe via semaphore.
  /// Tests call CleanupDatabaseAsync between runs for isolation.
  /// </summary>
  public static async Task<RabbitMqIntegrationFixture> GetFixtureAsync(CancellationToken cancellationToken = default) {
    await _fixtureLock.WaitAsync(cancellationToken);
    try {
      if (_fixture == null) {
        await InitializeAsync(cancellationToken);

        var inventoryDbConnection = GetPerTestDatabaseConnectionString();
        var bffDbConnection = GetPerTestDatabaseConnectionString();

        var fixture = new RabbitMqIntegrationFixture(
          RabbitMqConnectionString,
          inventoryDbConnection,
          bffDbConnection,
          ManagementApiUri,
          testId: Guid.NewGuid().ToString("N")[..12]
        );
        await fixture.InitializeAsync(cancellationToken);
        _fixture = fixture;  // Only assign after successful initialization
        Console.WriteLine("[SharedRabbitMqFixture] Shared fixture created and initialized");
      }
      return _fixture;
    } finally {
      _fixtureLock.Release();
    }
  }

  /// <summary>
  /// Gets the shared RabbitMQ connection string.
  /// </summary>
  public static string RabbitMqConnectionString =>
    SharedRabbitMqContainer.DefaultVirtualHostConnectionString;

  /// <summary>
  /// Gets the shared PostgreSQL connection string (base - tests create unique databases).
  /// </summary>
  public static string PostgresConnectionString =>
    SharedPostgresContainer.ConnectionString;

  /// <summary>
  /// Gets the RabbitMQ Management API URI.
  /// </summary>
  public static Uri ManagementApiUri =>
    SharedRabbitMqContainer.ManagementApiUri;

  /// <summary>
  /// Initializes shared RabbitMQ and PostgreSQL containers from Whizbang.Testing.
  /// Safe to call multiple times - delegates to singleton containers which have built-in health checks.
  /// </summary>
  public static async Task InitializeAsync(CancellationToken cancellationToken = default) {
    // ALWAYS call underlying containers - they handle health checks and re-initialization
    // Don't short-circuit here as containers may need to reinitialize if they died

    var wasInitialized = _initialized;

    if (!wasInitialized) {
      Console.WriteLine("================================================================================");
      Console.WriteLine("[SharedRabbitMqFixture] Initializing shared containers from Whizbang.Testing...");
      Console.WriteLine("================================================================================");
    }

    // Initialize both shared containers (they handle their own singleton pattern and health checks)
    // Use InitializeOrSkipAsync to gracefully skip tests when Docker/infrastructure is unavailable
    await SharedPostgresContainer.InitializeOrSkipAsync(cancellationToken);
    if (!wasInitialized) {
      Console.WriteLine("[SharedRabbitMqFixture] SharedPostgresContainer ready");
    }

    await SharedRabbitMqContainer.InitializeOrSkipAsync(cancellationToken);
    if (!wasInitialized) {
      Console.WriteLine("[SharedRabbitMqFixture] SharedRabbitMqContainer ready");
    }

    if (!wasInitialized) {
      Console.WriteLine("================================================================================");
      Console.WriteLine("[SharedRabbitMqFixture] Shared resources ready!");
      Console.WriteLine($"[SharedRabbitMqFixture] RabbitMQ: {RabbitMqConnectionString}");
      Console.WriteLine($"[SharedRabbitMqFixture] PostgreSQL: {PostgresConnectionString}");
      Console.WriteLine($"[SharedRabbitMqFixture] Management API: {ManagementApiUri}");
      Console.WriteLine("================================================================================");
    }

    _initialized = true;
  }

  /// <summary>
  /// Creates a unique database connection string for a specific test.
  /// Each test gets its own database for complete isolation.
  /// </summary>
  public static string GetPerTestDatabaseConnectionString() {
    if (!_initialized) {
      throw new InvalidOperationException("Fixture must be initialized before creating per-test databases");
    }

    // Generate unique database name using GUID
    var dbName = $"test_{Guid.NewGuid():N}";

    // Build connection string with unique database name.
    // Pool size must cover what a HOST needs, not what looks frugal. Each fixture host runs
    // PerspectiveWorker, OutboxDrainWorker, InboxDrainWorker, IntegrityCheckpointWorker and
    // FailureFlushWorker concurrently against this database, plus the shared LISTEN/NOTIFY
    // connection that is held for the host's lifetime and never returned to the pool. Npgsql keys
    // pools by exact connection string, so everything sharing this string shares one MaxPoolSize.
    //
    // Measured: with the cap lifted, one host settles at ~18 concurrent connections. The cap used
    // to be 2, so anything needing a third blocked in OpenAsync until the connection timeout and
    // threw — surfacing in CI as CoordinatorConnectionScope timeouts, a signal-bus doorbell probe
    // that could not round-trip (dropping every hop onto the polling fallback), and a fixture
    // warm-up that then blew its 60s budget, failing an unrelated-looking sanity test in its
    // [Before(Test)] hook. See PerTestDatabasePoolCapacityTests, which locks this floor.
    //
    // 32 leaves headroom over the measured 18 while staying far inside the container's
    // max_connections=500 (two databases per fixture => 64 worst case).
    var builder = new NpgsqlConnectionStringBuilder(PostgresConnectionString) {
      Database = dbName,
      MinPoolSize = 0,
      MaxPoolSize = 32,
      ConnectionIdleLifetime = 5,
      ConnectionPruningInterval = 3
    };

    return builder.ConnectionString;
  }

  /// <summary>
  /// Disposes the shared fixture once, when the test session ends: its hosts stop and its virtual host is deleted with
  /// every queue and exchange in it, so nothing it declared outlives the run on the reused broker. Called by
  /// <see cref="SharedRabbitMqFixtureTeardown"/>.
  /// </summary>
  public static async Task DisposeSharedFixtureAsync(CancellationToken cancellationToken) {
    await _fixtureLock.WaitAsync(cancellationToken);
    try {
      if (_fixture is { } fixture) {
        _fixture = null;
        await fixture.DisposeAsync();
      }
    } finally {
      _fixtureLock.Release();
    }
  }

  /// <summary>
  /// Cleanup is now handled by the global shared containers in Whizbang.Testing.
  /// This method is kept for backward compatibility but does nothing.
  /// </summary>
  public static Task DisposeAsync() {
    // Containers are managed globally by Whizbang.Testing
    // Do NOT dispose them here - other test projects may still be using them
    _initialized = false;
    Console.WriteLine("[SharedRabbitMqFixture] Reset local state (containers managed globally)");
    return Task.CompletedTask;
  }
}

/// <summary>
/// Ends the session's shared fixture (<see cref="SharedRabbitMqFixtureSource.DisposeSharedFixtureAsync"/>). The fixture is
/// shared by every test of the assembly, so only the session's end may dispose it.
/// </summary>
public sealed class SharedRabbitMqFixtureTeardown {
  [After(TestSession)]
  public static Task DisposeSharedFixtureAsync(CancellationToken cancellationToken) =>
    SharedRabbitMqFixtureSource.DisposeSharedFixtureAsync(cancellationToken);
}
