// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3379: on the maintenance lane each call of the disposition ledger and of the archive store opened a session of its own.
/// While the ledger keeps its connection open they share one, under the slot's name, and it ends with the run.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresArchiveConnection.cs</code-under-test>
[NotInParallel("maintenance-lane")] // looks for its own lane's backends by name
public class LaneSessionReuseTests : PostgresTestBase {
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  private ServiceProvider _host() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), false, _noEntries, configureOptions: null);
    return services.BuildServiceProvider();
  }

  // The backend one call ran on, and its session's name.
  private static async Task<(int Pid, string Name)> _callAsync(PostgresArchiveConnection database, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT pg_backend_pid(), current_setting('application_name')", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    _ = await reader.ReadAsync(cancellationToken);
    return (reader.GetInt32(0), reader.GetString(1));
  }

  private async Task _waitUntilGoneAsync(int pid, CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(ConnectionString);
    await reporter.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", reporter) { Parameters = { new() { Value = pid } } };
    while ((bool)(await command.ExecuteScalarAsync(cancellationToken))!) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  [Test]
  public async Task KeptOpen_TheLedgersCallsShareOneSession_AndItEndsWithTheRunAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);
    var slot = new NpgsqlConnectionStringBuilder(((NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!).ConnectionString).ApplicationName;

    (int Pid, string Name) first, second;
    await using (ledger.KeepConnectionOpen()) {
      first = await _callAsync(database, cancellationToken);
      _ = await ledger.GetCursorsAsync(Guid.CreateVersion7(), cancellationToken);
      second = await _callAsync(database, cancellationToken);
    }
    var after = await _callAsync(database, cancellationToken);

    await Assert.That(second.Pid).IsEqualTo(first.Pid).Because("a session per call pays its handshake and compiles its functions again each time");
    await Assert.That(first.Name).IsEqualTo(slot);
    await Assert.That(after.Pid).IsNotEqualTo(first.Pid);
    // Ends only when the kept session was closed: the wait is on the backend itself.
    await _waitUntilGoneAsync(first.Pid, cancellationToken);
  }

  [Test]
  public async Task KeptOpen_InAnotherKeepersFlow_TheOuterOneStaysInForce_AndOneThatOpenedNothingEndsAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);

    await using var outer = ledger.KeepConnectionOpen();
    var before = await _callAsync(database, cancellationToken);
    await using (ledger.KeepConnectionOpen()) {
      // Opens nothing.
    }
    var after = await _callAsync(database, cancellationToken);

    await Assert.That(after.Pid).IsEqualTo(before.Pid);
  }
}
