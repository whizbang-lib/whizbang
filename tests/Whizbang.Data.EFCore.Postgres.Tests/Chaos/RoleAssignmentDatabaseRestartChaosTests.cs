// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.EFCore.Postgres.Tests.TestSupport;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Chaos;

/// <summary>
/// Requirement 8 of #966 for real: the database server restarts while an instance holds a role.
/// Assignments are rows, not session locks, so the role survives; the holder's next renewal
/// presents the same epoch and is accepted, and the work owed before the restart runs exactly once
/// after it. In a server of its own, so restarting it disturbs no other test.
/// </summary>
/// <remarks>
/// The server and its schema are provisioned once for the class, before the test, so the test's own bound covers only
/// what it exercises: a restart and two passes, a few seconds. Starting a container and applying every migration to a
/// fresh database costs time in proportion to how busy the machine is (half a minute idle, nearly two beside the full
/// suite), and inside the test's bound it once used up the whole five minutes. Nothing the test waits on is a guess: the
/// server is ready when its own log says so, and the lease outlasts the test's bound, so the database's real clock never
/// decides whether the holder keeps the role.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgRoleElector.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/184_RoleAssignmentResilience.sql</code-under-test>
[Category("Integration")]
[Category("Chaos")]
[Category("Shard3")]
public class RoleAssignmentDatabaseRestartChaosTests {
  /// <summary>
  /// Renewals a holder may miss before its lease lapses: with a 30-second renewal interval, a six-minute lease, longer
  /// than the test's own bound, however long the restart takes on a busy machine.
  /// </summary>
  private const int MISSED_RENEWALS_BEFORE_LAPSE = 12;

  private static DedicatedPostgresServer? _server;
  private static NpgsqlDataSource? _source;
  private static DbContextOptions<WorkCoordinationDbContext>? _options;

  /// <summary>Starts the class's own server and applies the framework's schema to it.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the server holds the schema.</returns>
  [Before(Class)]
  public static async Task ProvisionAsync(CancellationToken cancellationToken) {
    _server = await DedicatedPostgresServer.StartAsync(cancellationToken);
    _source = _dataSource(_server.ConnectionString);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    _options = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(_source, npgsql => npgsql.UseWhizbangFunctions()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
    await using (var init = new WorkCoordinationDbContext(_options)) {
      await init.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);
    }
    await ChaosPod.ExecuteAsync(_server.ConnectionString, ChaosPod.EFFECTS_DDL, cancellationToken);
  }

  /// <summary>Removes the class's server.</summary>
  /// <returns>A task that completes when the container is gone.</returns>
  [After(Class)]
  public static async Task RemoveAsync() {
    if (_source is not null) {
      await _source.DisposeAsync();
    }
    if (_server is not null) {
      await _server.DisposeAsync();
    }
  }

  [Before(Test)]
  public async Task SetupAsync() => await SharedPostgresContainer.InitializeAsync();

  [Test]
  [Timeout(300000)]
  public async Task DatabaseRestart_TheAssignmentSurvives_AndTheHolderKeepsItsEpochAsync(CancellationToken cancellationToken) {
    var server = _server ?? throw new InvalidOperationException("the class's server was not provisioned");
    var options = _options!;
    RoleAssignmentOptions tuned() => new() { RenewInterval = TimeSpan.FromSeconds(30), MissedRenewalsBeforeLapse = MISSED_RENEWALS_BEFORE_LAPSE };
    var holder = await ChaosPod.JoinAsync(server.ConnectionString, () => new WorkCoordinationDbContext(options), cancellationToken);
    var other = await ChaosPod.JoinAsync(server.ConnectionString, () => new WorkCoordinationDbContext(options), cancellationToken);
    holder.Build(server.ConnectionString, server.ConnectionString, null, null, new FakeTimeProvider(), [], tuned());
    other.Build(server.ConnectionString, server.ConnectionString, null, null, new FakeTimeProvider(), [], tuned());
    await holder.PassAsync(cancellationToken);
    var epoch = await ChaosPod.EpochAsync(server.ConnectionString, StartupDuties.MAINTAINER, cancellationToken);
    await other.Store.OweAsync(RoleAssignmentChaosTests.ROLE, RoleAssignmentChaosTests.WORK, cancellationToken);

    await server.RestartAsync(cancellationToken);
    NpgsqlConnection.ClearAllPools();

    holder.Time.Advance(TimeSpan.FromSeconds(30));
    await holder.PassAsync(cancellationToken);
    await other.PassAsync(cancellationToken);

    await Assert.That(holder.Worker.Holds(StartupDuties.MAINTAINER)).IsTrue()
      .Because("the assignment is a row, so the restart did not take it away, and the renewal was accepted");
    await Assert.That(await ChaosPod.EpochAsync(server.ConnectionString, StartupDuties.MAINTAINER, cancellationToken)).IsEqualTo(epoch);
    await Assert.That(other.Worker.Holds(StartupDuties.MAINTAINER)).IsFalse();
    var effects = await ChaosPod.EffectsAsync(server.ConnectionString, cancellationToken);
    await Assert.That(effects.Count).IsEqualTo(1);
    await Assert.That(effects[0].Epoch).IsEqualTo(epoch!.Value);
  }

  private static NpgsqlDataSource _dataSource(string connectionString) {
    var builder = new NpgsqlDataSourceBuilder(connectionString);
    builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
    builder.EnableDynamicJson();
    builder.UseVector();
    return builder.Build();
  }
}
