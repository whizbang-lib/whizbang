// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Core;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// Base class for PostgreSQL integration tests: each test gets a database of its own on the shared container, a copy of
/// the migrated schema template.
/// </summary>
/// <remarks>
/// <para>
/// Tests deriving from this class run in parallel (#2725). Each owns its database, so what they share is the
/// container's capacity, which the assembly's <see cref="PostgresContainerLimit"/> is sized to. A test that shares
/// something else (a process-wide registry, a static switch) says so with its own <c>[NotInParallel]</c> and a reason;
/// see <c>ai-docs/dapper-test-parallelism.md</c>.
/// </para>
/// <para>
/// The database is a copy of <see cref="DapperSchemaTemplate"/>, built once per process with the infrastructure schema
/// and every migration applied the way the runner applies them, rather than an empty database migrated per test.
/// </para>
/// <para>
/// Dapper type handlers for TrackedGuid and DateTimeOffset are registered via the <see cref="DapperTypeHandlers"/>
/// module initializer.
/// </para>
/// </remarks>
public abstract class PostgresTestBase {
  /// <summary>The prefix of every base-class test's database, so a leftover is traceable.</summary>
  private const string DATABASE_PREFIX = "dapper";

  static PostgresTestBase() {
    // Configure Npgsql to use DateTimeOffset for TIMESTAMPTZ columns globally
    AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", false);

    // Force Whizbang.Data.Dapper.Custom assembly to load, which triggers its module initializer
    // to register TrackedGuidHandler with Dapper. Without this, the assembly might not load
    // until too late, causing TrackedGuid parameters to fail.
    _ = typeof(TrackedGuidHandler).Assembly;
  }

  private string? _testDatabaseName;

  public PostgresConnectionFactory ConnectionFactory { get; private set; } = null!;
  protected string ConnectionString { get; private set; } = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    var setupSucceeded = false;
    try {
      // Initialize shared container (skips tests if Docker/PostgreSQL unavailable)
      await SharedPostgresContainer.InitializeOrSkipAsync();

      // A copy of the migrated template, for this test alone.
      var database = await DapperSchemaTemplate.CreateDatabaseAsync(DATABASE_PREFIX);
      _testDatabaseName = database.Name;

      ConnectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) {
        // TIMESTAMPTZ columns map to DateTimeOffset in UTC, and PostgreSQL errors carry their detail.
        Timezone = "UTC",
        IncludeErrorDetail = true,
        // The container's capacity is budgeted per running test; Npgsql's default would let one test take 100 (#3175).
        MaxPoolSize = PostgresContainerLimit.CONNECTIONS_PER_TEST,
      }.ConnectionString;
      ConnectionFactory = new PostgresConnectionFactory(ConnectionString);

      setupSucceeded = true;
    } finally {
      // Ensure cleanup if setup fails
      if (!setupSucceeded) {
        await TeardownAsync();
      }
    }
  }

  [After(Test)]
  public async Task TeardownAsync() {
    if (_testDatabaseName != null && SharedPostgresContainer.IsInitialized) {
      // Ends the test's sessions and drops the database, never failing the test over tidying up.
      await PerTestDatabaseFactory.DropAsync(_testDatabaseName);
      _testDatabaseName = null;
    }
  }
}
