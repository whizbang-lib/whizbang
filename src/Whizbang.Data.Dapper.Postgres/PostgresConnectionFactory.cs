// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Whizbang.Core.Data;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// PostgreSQL-specific implementation of IDbConnectionFactory.
/// Returns connections that are already opened to ensure proper async initialization.
/// </summary>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresTestBase.cs:SetupAsync</tests>
public class PostgresConnectionFactory : IDbConnectionFactory {
  private readonly string _connectionString;

  /// <summary>
  /// Initializes a new instance of the PostgresConnectionFactory with the specified connection string.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/PostgresTestBase.cs:SetupAsync</tests>
  public PostgresConnectionFactory(string connectionString) {
    ArgumentNullException.ThrowIfNull(connectionString);
    _connectionString = connectionString;
  }

  /// <summary>
  /// Creates and opens a new PostgreSQL database connection asynchronously; in a maintenance-lane scope's flow, a clone
  /// of the lane slot's connection (#2940), so maintenance work that opens through the factory stays on the lane.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ChurnTableAutovacuumSqlTests.cs:ChurnTable_HasAggressiveAutovacuumSettingsAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMaintenanceLaneTests.cs:InALaneScope_TheConnectionFactory_OpensOnTheLaneAsync</tests>
  public async Task<IDbConnection> CreateConnectionAsync(CancellationToken cancellationToken = default) =>
    await DapperConnections.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
}
