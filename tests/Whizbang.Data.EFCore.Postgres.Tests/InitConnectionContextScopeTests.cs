// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A host initializes the schema of the contexts it registers, and only those, with or without an <c>-init</c>
/// connection. Every context compiled into a loaded assembly registers an initializer process-wide, and the
/// <c>-init</c> path built each one straight from the connection string, so a host with an <c>-init</c> connection
/// migrated every context of its assemblies into its database: a test host of this assembly migrated about twenty, and
/// its startup took minutes.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class InitConnectionContextScopeTests {
  [Test]
  [Timeout(300000)]
  public async Task AHostWithAnInitConnection_InitializesOnlyTheContextsItRegistersAsync(CancellationToken cancellationToken) {
    await SharedPostgresContainer.InitializeAsync(cancellationToken);
    var database = await PerTestDatabaseFactory.CreateAsync("initscope", cancellationToken: cancellationToken);
    try {
      var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
      builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:db"] = database.ConnectionString,
        ["ConnectionStrings:db-init"] = database.ConnectionString,
      });
      _ = builder.Services.AddWhizbang().WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
      using var host = builder.Build();

      await DbContextInitializationRegistry.InitializeAllAsync(host.Services, cancellationToken: cancellationToken);

      await using var connection = new NpgsqlConnection(database.ConnectionString);
      await connection.OpenAsync(cancellationToken);
      await using var named = new NpgsqlCommand(
        "SELECT count(*) FROM information_schema.schemata WHERE schema_name = 'named_svc'", connection);
      await using var outbox = new NpgsqlCommand("SELECT to_regclass('public.wh_outbox') IS NOT NULL", connection);
      await Assert.That((bool)(await outbox.ExecuteScalarAsync(cancellationToken))!).IsTrue()
        .Because("precondition: the registered context's schema was initialized");
      await Assert.That((long)(await named.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(0L)
        .Because("NamedSchemaDbContext is compiled into this assembly but not registered with this host");
    } finally {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(database.Name, cancellationToken: CancellationToken.None);
    }
  }
}
