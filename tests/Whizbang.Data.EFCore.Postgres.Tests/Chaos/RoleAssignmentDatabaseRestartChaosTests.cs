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
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgRoleElector.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/184_RoleAssignmentResilience.sql</code-under-test>
[Category("Integration")]
[Category("Chaos")]
[Category("Shard3")]
public class RoleAssignmentDatabaseRestartChaosTests {
  [Before(Test)]
  public async Task SetupAsync() => await SharedPostgresContainer.InitializeAsync();

  [Test]
  [Timeout(300000)]
  public async Task DatabaseRestart_TheAssignmentSurvives_AndTheHolderKeepsItsEpochAsync(CancellationToken cancellationToken) {
    await using var server = await DedicatedPostgresServer.StartAsync(cancellationToken);
    await using var dataSource = _dataSource(server.ConnectionString);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(dataSource, npgsql => npgsql.UseWhizbangFunctions()).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options;
    await using (var init = new WorkCoordinationDbContext(options)) {
      await init.EnsureWhizbangDatabaseInitializedAsync(cancellationToken: cancellationToken);
    }
    await ChaosPod.ExecuteAsync(server.ConnectionString, ChaosPod.EFFECTS_DDL, cancellationToken);
    // A lease long enough to outlast the restart itself: what is under test is that the row survives,
    // not how long the server takes to come back.
    RoleAssignmentOptions tuned() => new() { RenewInterval = TimeSpan.FromSeconds(30) };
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
