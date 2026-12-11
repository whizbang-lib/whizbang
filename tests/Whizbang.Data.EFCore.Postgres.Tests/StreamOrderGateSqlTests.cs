// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2994: the rule that orders one origin's events within a stream has a version, and the version in force is the highest
/// one every live instance of the service has reached. Each instance's heartbeat says which it folds by
/// (<c>stream_order_level</c> in its registry row's metadata; an earlier release writes none), the maintenance cycle's
/// gate step latches rule 2 once every live instance qualifies, and every SQL path and every replay reads that one flag.
/// The latch is one-way.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1200_AStreamIsOrderedByTheRuleEveryInstanceHasReached.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/StreamOrderGate.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public partial class StreamOrderGateSqlTests : EFCoreTestBase {
  private static readonly JsonSerializerOptions _json = JsonContextRegistry.CreateCombinedOptions();

  [Test]
  public async Task Gate_AFreshService_OpensOnlyOnceThisInstanceHasRegisteredWithItsMarkerAsync() {
    await using var conn = await _openAsync();

    var empty = await _gateAsync();
    await _registerThisBuildAsync();
    var registered = await _gateAsync();

    await Assert.That(empty).IsEqualTo("closed (0 of 0 live instances order streams by origin stream version)")
      .Because("an empty registry has no instance that says it orders by origin stream version");
    await Assert.That(registered).IsEqualTo("opened").Because("the one live instance is this build");
    await Assert.That(await _flagAsync(conn)).IsEqualTo("2");
    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT metadata ->> 'stream_order_level' FROM wh_service_instances LIMIT 1"))
      .IsEqualTo(HeartbeatRequest.STREAM_ORDER_LEVEL.ToString(System.Globalization.CultureInfo.InvariantCulture))
      .Because("the driver's heartbeat wrote the marker");
  }

  [Test]
  [Arguments("gone")]
  [Arguments("stale")]
  public async Task Gate_StaysClosedWhileALiveInstanceLacksTheMarker_AndOpensOnceItIsGoneOrStaleAsync(string how) {
    await using var conn = await _openAsync();
    await _registerThisBuildAsync();
    var earlier = await _registerAnEarlierReleaseAsync(conn);

    var first = await _gateAsync();
    var again = await _gateAsync();
    await Assert.That(await _flagAsync(conn)).IsNull().Because("while closed, no flag is written");
    if (how == "gone") {
      await _executeAsync(conn, "DELETE FROM wh_service_instances WHERE instance_id = @i", ("i", earlier));
    } else {
      await _executeAsync(conn, "UPDATE wh_service_instances SET last_heartbeat_at = now() - interval '1 hour' WHERE instance_id = @i",
        ("i", earlier));
    }
    var after = await _gateAsync();

    await Assert.That(first).IsEqualTo("closed (1 of 2 live instances order streams by origin stream version)");
    await Assert.That(again).IsEqualTo(first).Because("asking again changes nothing while the instance is live");
    await Assert.That(after).IsEqualTo("opened").Because($"an instance that is {how} is not live, so it folds nothing");
    await Assert.That(await _flagAsync(conn)).IsEqualTo("2");
  }

  [Test]
  public async Task Gate_OnceOpen_StaysOpen_AndNamesHowManyLiveInstancesOfAnEarlierReleaseRemainAsync() {
    await using var conn = await _openAsync();
    await _registerThisBuildAsync();
    await Assert.That(await _gateAsync()).IsEqualTo("opened").Because("control");
    var settled = await _gateAsync();

    await _registerAnEarlierReleaseAsync(conn);
    var afterAnEarlierReleaseStarted = await _gateAsync();

    await Assert.That(settled).IsEqualTo("open");
    await Assert.That(afterAnEarlierReleaseStarted)
      .IsEqualTo("open (1 live instance(s) of an earlier release still order by commit sequence)")
      .Because("the latch is one-way: streams are already stored by rule 2, and the instance is reported");
    await Assert.That(await _flagAsync(conn)).IsEqualTo("2");
  }

  [Test]
  public async Task Rule_IsOneUntilTheGateOpens_AndTwoAfterAsync() {
    await using var conn = await _openAsync();

    var before = await _scalarAsync<int>(conn, "SELECT wh_stream_order_rule()");
    await _executeAsync(conn, "INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '1', 'integer')");
    var writtenByHandOtherThanTwo = await _scalarAsync<int>(conn, "SELECT wh_stream_order_rule()");
    await _registerThisBuildAsync();
    await Assert.That(await _gateAsync()).IsEqualTo("opened").Because("control: the latch overwrites any other value");
    var after = await _scalarAsync<int>(conn, "SELECT wh_stream_order_rule()");

    await Assert.That(before).IsEqualTo(1);
    await Assert.That(writtenByHandOtherThanTwo).IsEqualTo(1).Because("only the latched value puts rule 2 in force");
    await Assert.That(after).IsEqualTo(2);
  }

  [Test]
  public async Task TheRuleSource_ReadsRuleOneUntilTheGateOpens_ThenRuleTwo_AndStopsAskingAsync() {
    await using var conn = await _openAsync();
    var opened = 0;
    var source = new PostgresStreamOrderRuleSource(new PostgresArchiveConnection(async ct => {
      Interlocked.Increment(ref opened);
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, "public"));

    var closed = await source.CurrentAsync();
    var stillClosed = await source.CurrentAsync();
    var readsWhileClosed = opened;
    await _registerThisBuildAsync();
    await Assert.That(await _gateAsync()).IsEqualTo("opened").Because("control");
    var open = await source.CurrentAsync();
    var readsToSeeItOpen = opened;
    var openAgain = await source.CurrentAsync();

    await Assert.That(closed).IsEqualTo(StreamOrderRule.SequenceFirst);
    await Assert.That(stillClosed).IsEqualTo(StreamOrderRule.SequenceFirst);
    await Assert.That(readsWhileClosed).IsEqualTo(2).Because("while rule 1 is in force every replay asks, so the switch needs no restart");
    await Assert.That(open).IsEqualTo(StreamOrderRule.VersionFirst);
    await Assert.That(openAgain).IsEqualTo(StreamOrderRule.VersionFirst);
    await Assert.That(opened).IsEqualTo(readsToSeeItOpen).Because("the latch is one-way, so once read open it is never asked again");
    await Assert.That(await PostgresStreamOrderRuleSource.FromServices(_services(schema: null)).CurrentAsync())
      .IsEqualTo(StreamOrderRule.VersionFirst).Because("a source built from a host's services reads the same store");
  }

  [Test]
  public async Task Step_IsNamed_AndRunsTheGateAsync() {
    await using var conn = await _openAsync();
    await _registerThisBuildAsync();
    var step = new StreamOrderGateStep(NullLogger<StreamOrderGateStep>.Instance);

    // No schema: the function is found on the search path rather than schema-qualified.
    await step.RunAsync(_services(schema: null), CancellationToken.None);

    await Assert.That(step.Name).IsEqualTo("stream-order-gate");
    await Assert.That(await _flagAsync(conn)).IsEqualTo("2");
    await Assert.That(StreamOrderGateStep.FromServices(new ServiceCollection().BuildServiceProvider()).Name).IsEqualTo("stream-order-gate");
  }

  [Test]
  public async Task BothDrivers_RegisterTheGateStep_AndTheStoresRuleSourceAsync() {
    // Turn-key: a host that registers a Postgres driver gates the rule on its fleet without naming either type.
    var dapper = new ServiceCollection();
    Whizbang.Data.Dapper.Postgres.ServiceCollectionExtensions.AddWhizbangPostgres(dapper, ConnectionString, _json);
    var efCore = new ServiceCollection();
    efCore.AddLogging();
    efCore.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    _ = new WhizbangPerspectiveBuilder(efCore).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;

    foreach (var services in new[] { dapper, efCore }) {
      await Assert.That(services.Count(d => d.ServiceType == typeof(IStreamOrderRuleSource))).IsEqualTo(1);
      await using var provider = services.BuildServiceProvider();
      await using var scope = provider.CreateAsyncScope();
      await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<StreamOrderGateStep>().Count()).IsEqualTo(1);
    }
  }

  private ServiceProvider _services(string? schema = "public") =>
    new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, schema))
      .BuildServiceProvider();

  private async Task<string> _gateAsync() =>
    await new StreamOrderGateStep(NullLogger<StreamOrderGateStep>.Instance).OpenAsync(_services(), CancellationToken.None);

  /// <summary>Registers an instance of this build through the EF Core driver's heartbeat.</summary>
  private async Task _registerThisBuildAsync() {
    await using var dbContext = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, _json);
    var accepted = await coordinator.RecordHeartbeatAsync(new HeartbeatRequest((Guid)TrackedGuid.New(), "svc", "this-build", 1));
    await Assert.That(accepted).IsTrue();
  }

  /// <summary>Registers a live instance the way a release before #2994 does: its metadata names no stream order level.</summary>
  private static async Task<Guid> _registerAnEarlierReleaseAsync(NpgsqlConnection conn) {
    var id = (Guid)TrackedGuid.New();
    await _executeAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'earlier-release', 2, '{}'::jsonb)", ("i", id));
    return id;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static Task<string?> _flagAsync(NpgsqlConnection conn) =>
    _scalarAsync<string?>(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'stream_order_rule'");

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    var result = await cmd.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
