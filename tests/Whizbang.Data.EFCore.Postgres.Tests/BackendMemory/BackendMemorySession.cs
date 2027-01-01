// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.Npgsql;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Functions;

namespace Whizbang.Data.EFCore.Postgres.Tests.BackendMemory;

/// <summary>
/// One PostgreSQL backend, held for the whole measurement: a single unpooled connection that the work coordinator's
/// context runs every statement on, so everything the workload makes the server cache lands in this one backend.
/// </summary>
internal sealed class BackendMemorySession : IAsyncDisposable {
  private readonly NpgsqlDataSource _dataSource;
  private readonly WorkCoordinationDbContext _context;

  private BackendMemorySession(NpgsqlDataSource dataSource, NpgsqlConnection connection, WorkCoordinationDbContext context,
      string seedConnectionString) {
    _dataSource = dataSource;
    Connection = connection;
    _context = context;
    Coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());
    Workload = new BackendMemoryWorkload(Coordinator, seedConnectionString);
  }

  /// <summary>The one connection; its backend is the one measured.</summary>
  public NpgsqlConnection Connection { get; }

  /// <summary>The work coordinator, running on <see cref="Connection"/>.</summary>
  public EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator { get; }

  /// <summary>The workloads, running through <see cref="Coordinator"/>.</summary>
  public BackendMemoryWorkload Workload { get; }

  /// <summary>Opens a fresh backend on <paramref name="connectionString"/>'s database.</summary>
  /// <param name="connectionString">The test database.</param>
  /// <param name="options">Session settings applied once after connecting (for example a plan cache mode), or null.</param>
  public static async Task<BackendMemorySession> OpenAsync(string connectionString, string? options = null,
      CancellationToken cancellationToken = default) {
    var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationName = "backend-memory" };
    var dataSourceBuilder = new NpgsqlDataSourceBuilder(builder.ConnectionString);
    dataSourceBuilder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    dataSourceBuilder.EnableDynamicJson();
    dataSourceBuilder.UseVector();
    var dataSource = dataSourceBuilder.Build();
    var connection = await dataSource.OpenConnectionAsync(cancellationToken);
    if (options is not null) {
      await using var cmd = new NpgsqlCommand(options, connection);
      await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
    var contextOptions = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(connection, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    var session = new BackendMemorySession(dataSource, connection, new WorkCoordinationDbContext(contextOptions), connectionString);
    // The probe's own two statements are planned once here, so the baseline already holds them.
    _ = await session.ReadAsync(cancellationToken);
    return session;
  }

  /// <summary>Reads this session's backend.</summary>
  public Task<BackendMemorySnapshot> ReadAsync(CancellationToken cancellationToken = default) =>
    BackendMemorySnapshot.ReadAsync(Connection, cancellationToken);

  /// <summary>Runs one statement on the measured backend.</summary>
  public async Task ExecuteAsync(string sql, CancellationToken cancellationToken = default) {
    await using var cmd = new NpgsqlCommand(sql, Connection);
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    await _context.DisposeAsync();
    await Connection.DisposeAsync();
    await _dataSource.DisposeAsync();
  }
}
