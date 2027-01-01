// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2988: the probe asks the service's own PostgreSQL database, through the pool its work uses, and what PostgreSQL and
/// Npgsql really throw reads as the reason it stands for.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OperatingMode/PostgresDatastoreProbe.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#probing</docs>
[Category("Integration")]
public class PostgresDatastoreProbeTests : PostgresTestBase {
  private static async Task<string> _reasonAsync(PostgresDatastoreProbe probe, CancellationToken cancellationToken) {
    var failure = await Assert.That(async () => await probe.ProbeAsync(cancellationToken)).ThrowsException();
    return DatastoreFailureReasons.Of(failure!);
  }

  [Test]
  public async Task AReachableDatabase_AnswersAsync(CancellationToken cancellationToken) {
    await PostgresDatastoreProbe.Over(ConnectionString).ProbeAsync(cancellationToken);
  }

  [Test]
  public async Task APortNobodyListensOn_IsConnectionRefusedAsync(CancellationToken cancellationToken) {
    int port;
    using (var listener = new TcpListener(IPAddress.Loopback, 0)) {
      listener.Start();
      port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    var nowhere = new NpgsqlConnectionStringBuilder(ConnectionString) { Host = "127.0.0.1", Port = port }.ConnectionString;

    await Assert.That(await _reasonAsync(PostgresDatastoreProbe.Over(nowhere), cancellationToken)).IsEqualTo(DatastoreFailureReasons.CONNECTION_REFUSED);
  }

  [Test]
  public async Task AWrongPassword_IsAuthenticationFailedAsync(CancellationToken cancellationToken) {
    var wrong = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = "nobody_here", Password = "wrong" }.ConnectionString;

    await Assert.That(await _reasonAsync(PostgresDatastoreProbe.Over(wrong), cancellationToken)).IsEqualTo(DatastoreFailureReasons.AUTHENTICATION_FAILED);
  }

  /// <summary>The pool's one connection is held, so Npgsql itself gives up on it: the message the reason is read from is Npgsql's own.</summary>
  [Test]
  public async Task AnExhaustedPool_IsPoolExhaustedAsync(CancellationToken cancellationToken) {
    await using var source = NpgsqlDataSource.Create(
      new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString);
    await using var held = await source.OpenConnectionAsync(cancellationToken);

    await Assert.That(await _reasonAsync(new PostgresDatastoreProbe(source.OpenConnectionAsync), cancellationToken))
      .IsEqualTo(DatastoreFailureReasons.POOL_EXHAUSTED);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task TheDriver_RegistersTheProbe_AndTheMonitorThatUsesItAsync(bool schemaSqlOverload, CancellationToken cancellationToken) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    if (schemaSqlOverload) {
      services.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, perspectiveSchemaSql: null, configureOptions: null);
    } else {
      services.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, Array.Empty<KeyValuePair<string, string>>());
    }
    await using var provider = services.BuildServiceProvider();

    await provider.GetRequiredService<IDatastoreProbe>().ProbeAsync(cancellationToken);

    await Assert.That(provider.GetRequiredService<DatastoreConnectionMonitor>().Condition).IsEqualTo(DatastoreCondition.Connected);
  }
}
