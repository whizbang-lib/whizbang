// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// A service on the Dapper driver whose schema is named by a reserved word, or by a name with upper-case letters and
/// special characters, initializes its schema and runs its work coordinator (#3535).
/// </summary>
/// <remarks>
/// The initializer renders every migration for the schema the connection resolves, and rendered the name bare:
/// <c>order.wh_inbox</c> is a syntax error (42601) and <c>Fleet-Orders 2.wh_inbox</c> names nothing. Every other
/// schema in this project is lower-case and unreserved, where a bare and a quoted name are the same schema.
/// </remarks>
/// <docs>operations/infrastructure/migrations#schema-names</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/PostgresSchemaInitializer.cs</code-under-test>
[Category("Integration")]
public class DapperUnusualSchemaNameTests {
  private const string RESERVED_WORD = "order";
  private const string SPECIAL_CHARACTERS = "Fleet-Orders 2";

  private PerTestDatabase _database;

  [Before(Test)]
  public async Task SetupAsync() {
    await SharedPostgresContainer.InitializeAsync();
    _database = await PerTestDatabaseFactory.CreateAsync("dapper_unusual");
  }

  [After(Test)]
  public async Task TeardownAsync() => await PerTestDatabaseFactory.DropAsync(_database.Name);

  [Test]
  [Arguments(RESERVED_WORD)]
  [Arguments(SPECIAL_CHARACTERS)]
  [Timeout(300000)]
  public async Task SchemaInitialization_CreatesTheSchemaUnderItsExactName_AndReRunsAsync(string schema, CancellationToken cancellationToken) {
    var initializer = new PostgresSchemaInitializer(_connectionStringFor(schema), perspectiveEntries: []);

    await initializer.InitializeSchemaAsync(cancellationToken);
    await initializer.InitializeSchemaAsync(cancellationToken);

    await using var connection = new NpgsqlConnection(_database.ConnectionString);
    var schemas = (await connection.QueryAsync<string>(
      "SELECT DISTINCT n.nspname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace "
      + "WHERE c.relkind IN ('r', 'p') AND c.relname LIKE 'wh\\_%' ORDER BY 1")).ToList();
    await Assert.That(schemas).IsEquivalentTo([schema])
      .Because("every framework table belongs to the schema the connection names, and to no other");
  }

  [Test]
  [Arguments(RESERVED_WORD)]
  [Arguments(SPECIAL_CHARACTERS)]
  [Timeout(300000)]
  public async Task TheWorkCoordinator_RunsInTheSchemaAsync(string schema, CancellationToken cancellationToken) {
    await new PostgresSchemaInitializer(_connectionStringFor(schema), perspectiveEntries: []).InitializeSchemaAsync(cancellationToken);
    // The coordinator's own session has the server's default path, as a pooled connection has: only a qualified,
    // quoted name reaches the schema.
    var coordinator = new DapperWorkCoordinator(
      _database.ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(),
      NullLogger<DapperWorkCoordinator>.Instance, schema: schema);
    var instanceId = Guid.Parse("01940000-0000-7000-8000-0000000000b1");

    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(instanceId, "unusual-schema-svc", "unusual-schema-host", 7), cancellationToken);
    var batch = await coordinator.ClaimWorkAsync(new ClaimWorkRequest(
      instanceId, "unusual-schema-svc", "unusual-schema-host", 7, MaxStreams: 10, PartitionCount: 100, LeaseSeconds: 300), cancellationToken);
    var statistics = await coordinator.GatherStatisticsAsync(cancellationToken);
    await coordinator.DeregisterInstanceAsync(instanceId, cancellationToken);

    await Assert.That(batch.PerspectiveStreamIds).IsEmpty();
    await Assert.That(statistics.PendingOutbox).IsEqualTo(0);
  }

  /// <summary>The connection string of a service that names its schema, quoted so the server takes the name literally.</summary>
  private string _connectionStringFor(string schema) =>
    new NpgsqlConnectionStringBuilder(_database.ConnectionString) { SearchPath = $"\"{schema}\"" }.ConnectionString;
}
