// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using DotNet.Testcontainers.Containers;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Pooler;
using Whizbang.Data.Postgres;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The gate and the writers key a schema on the name the server gives its database, not the name a connection string
/// asks for (#2518). Behind a pooler the writers' connection string names an alias, and a coordinator can use a
/// connection string of its own; keyed on those names the writer would never see the gate open, keep writing the object
/// form, say so in its heartbeat, and the stored-form rewrite would never start. Here the gate is asked on a direct
/// connection and the writers go through a pgbouncer alias of the same database.
/// </summary>
/// <docs>fundamentals/identity/whizbang-ids#stored-form-switch</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresServerDatabase.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/StrongIdDocumentTarget.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/ServerDatabaseNameInterceptor.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class StrongIdPooledDatabaseNameTests : EFCoreTestBase {
  /// <summary>
  /// Bounded so a pooler that never starts, or a statement that never returns through it, fails the test in minutes,
  /// naming what it waited for, rather than holding the run (round 9).
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task AWriterThroughAPoolerAlias_SeesTheGateOpenedOnADirectConnection_AndSaysSoInItsHeartbeatAsync(
      CancellationToken cancellationToken) {
    await using var pooler = await _startPoolerAsync("orders_alias", cancellationToken);
    var aliased = _aliasedConnectionString(pooler, "orders_alias");
    await using (var direct = new NpgsqlConnection(ConnectionString)) {
      await direct.OpenAsync(cancellationToken);
      await _beatAsync(direct, """{"stored_form_level":2,"strong_id_document_level":1}""");
      await Assert.That((await StrongIdDocumentGate.CheckAsync(direct, "public", cancellationToken: cancellationToken)).State)
        .IsEqualTo(StrongIdDocumentGateState.Open);
    }
    var (dataSource, options) = CreateContextOptions(aliased);
    await using var _ = dataSource;
    var streamId = (Guid)TrackedGuid.New();
    var instance = (Guid)TrackedGuid.New();

    await using (var context = new WorkCoordinationDbContext(options)) {
      var store = new EFCorePostgresPerspectiveStore<Order>(context, "wh_per_order", new PostgresUpsertStrategy());
      await store.UpsertAsync(streamId, new Order { OrderId = new TestOrderId(streamId), Amount = 5m, Status = "Created" }, cancellationToken);
    }
    await using (var context = new WorkCoordinationDbContext(options)) {
      var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
        context, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
      await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(instance, "svc", "pooled", 1), cancellationToken);
    }

    await Assert.That(new NpgsqlConnectionStringBuilder(aliased).Database).IsEqualTo("orders_alias");
    await Assert.That(await _scalarAsync("SELECT data::text FROM wh_per_order WHERE id = @row", streamId))
      .Contains($"\"OrderId\": \"{streamId}\"")
      .Because("the gate is open for the database the alias reaches, whatever the alias is called");
    await Assert.That(await _scalarAsync("SELECT metadata::text FROM wh_service_instances WHERE instance_id = @row", instance))
      .Contains("\"strong_id_document_form\": \"uuid-string\"")
      .Because("the heartbeat says what this process writes, so the stored-form rewrite can start");
  }

  /// <summary>The image the fixture pulls is the one CI pins, digest and all.</summary>
  [Test]
  public async Task ThePoolerImage_IsTheOneCiPins_ByDigestAsync() {
    var pinned = await File.ReadAllLinesAsync(Path.GetFullPath(Path.Combine(
      AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".github", "ci-images.txt")));

    await Assert.That(PgBouncerPooler.IMAGE).Contains("@sha256:");
    await Assert.That(pinned.Select(l => l.Trim())).Contains(PgBouncerPooler.IMAGE);
  }

  /// <summary>A pooler that misses its deadline fails at once, saying what it was waiting for, rather than hanging.</summary>
  [Test]
  [ContainerStartTimeout(60_000)]
  public async Task APoolerThatMissesItsDeadline_FailsNamingWhatItWaitedForAsync(CancellationToken cancellationToken) {
    var missed = await Assert.ThrowsAsync<TimeoutException>(
      async () => await _startPoolerAsync("orders_alias", cancellationToken, startDeadline: TimeSpan.FromMilliseconds(1)));

    await Assert.That(missed!.Message).Contains(PgBouncerPooler.IMAGE).And.Contains("pulling the image")
      .And.Contains(PgBouncerPooler.PORT.ToString(System.Globalization.CultureInfo.InvariantCulture));
  }

  private Task<IContainer> _startPoolerAsync(string alias, CancellationToken cancellationToken, TimeSpan? startDeadline = null) =>
    PgBouncerPooler.StartAsync(ConnectionString, alias, cancellationToken, startDeadline);

  private string _aliasedConnectionString(IContainer pooler, string alias) =>
    PgBouncerPooler.AliasedConnectionString(ConnectionString, pooler, alias);

  /// <summary>A live instance of this build, which reads the UUID string.</summary>
  private static async Task _beatAsync(NpgsqlConnection conn, string metadata) {
    await using var cmd = new NpgsqlCommand("SELECT record_heartbeat(@i, 'svc', 'host', 2, @m::jsonb, NULL, '1.0.0')", conn);
    cmd.Parameters.AddWithValue("i", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("m", metadata);
    await cmd.ExecuteNonQueryAsync();
  }

  private async Task<string?> _scalarAsync(string sql, Guid row) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue(nameof(row), row);
    return (await cmd.ExecuteScalarAsync())?.ToString();
  }
}
