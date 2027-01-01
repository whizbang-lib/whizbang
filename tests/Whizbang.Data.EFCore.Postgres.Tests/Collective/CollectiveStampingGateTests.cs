// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;
using Whizbang.Core.Versioning;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;
using static Whizbang.Data.EFCore.Postgres.Tests.Perspectives.PerspectiveLivesStandDownFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The collective stamping gate on an upgraded database (#3028): it stays closed while an earlier release is live, opens
/// once every live instance stamps, keeps an apply created before it opened legacy, and, once open, refuses an earlier
/// release at startup with a message that says what to do, as the perspective lives gate does (#3063).
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStampingGateStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1352_ACollectiveApplyStampsTheRecordsItReaches.sql</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard5")]
public class CollectiveStampingGateTests : EFCoreTestBase {
  private const string STAMPING_ROW_PREFIX = "0000_collective applies stamp";
  private const string THIS_BUILD = """{"collective_stamping_level": 1}""";

  [Test]
  public async Task AnUpgradedDatabase_WithAnEarlierReleaseLive_StaysClosedAsync() {
    await using var conn = await _openAsync();
    await _upgradedAsync(conn);
    await _beatAsync(conn, "{}");
    await _beatAsync(conn, THIS_BUILD);

    var status = await _openTheGateAsync();

    await Assert.That(status).IsEqualTo("closed (1 of 2 live instances stamp collective applies)");
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT _wh_collective_stamping_in_force()")).IsFalse();
  }

  [Test]
  public async Task AnUpgradedDatabase_OnceEveryLiveInstanceStamps_Opens_AndRecordsStampingOnceAsync() {
    await using var conn = await _openAsync();
    await _upgradedAsync(conn);
    await _beatAsync(conn, THIS_BUILD);

    var opened = await _openTheGateAsync();
    var again = await _openTheGateAsync();

    await Assert.That(opened).IsEqualTo("opened");
    await Assert.That(again).IsEqualTo("open");
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT _wh_collective_stamping_in_force()")).IsTrue();
    await Assert.That(await ScalarAsync<long>(conn,
        $"SELECT count(*) FROM wh_schema_migrations WHERE file_name LIKE '{STAMPING_ROW_PREFIX}%' AND reversal = 'lossy'"))
      .IsEqualTo(1L).Because("the gate records stamping once, so a release before it stands down at startup");
  }

  [Test]
  public async Task AnUpgradedDatabase_WithNoLiveInstance_StaysClosedAsync() {
    await using var conn = await _openAsync();
    await _upgradedAsync(conn);

    await Assert.That(await _openTheGateAsync()).IsEqualTo("closed (0 of 0 live instances stamp collective applies)");
  }

  [Test]
  public async Task OnceOpen_AnEarlierReleaseThatStartsLater_IsReportedAsync() {
    await using var conn = await _openAsync();
    await _upgradedAsync(conn);
    await _beatAsync(conn, THIS_BUILD);
    _ = await _openTheGateAsync();
    await _beatAsync(conn, "{}");

    await Assert.That(await _openTheGateAsync())
      .IsEqualTo("open (1 live instance(s) of an earlier release do not stamp collective applies)");
  }

  [Test]
  public async Task AFreshDatabase_IsRecordedOnTheGatesFirstCallAsync() {
    await using var conn = await _openAsync();
    await _beatAsync(conn, THIS_BUILD);

    await Assert.That(await _openTheGateAsync()).IsEqualTo("open");
    await Assert.That(await ScalarAsync<long>(conn, $"SELECT count(*) FROM wh_schema_migrations WHERE file_name LIKE '{STAMPING_ROW_PREFIX}%'"))
      .IsEqualTo(1L).Because("a database that started with stamping in force is recorded by the gate's next call");
  }

  [Test]
  public async Task AnApplyCreatedBeforeTheGateOpened_StaysLegacy_AfterItOpensAsync() {
    await using var h = await CollectiveHarness.CreateAsync(s => s.AddCollectiveBatchSize(1));
    var (rows, _) = await h.OpenRowsInIdOrderAsync(2);
    var reset = await h.AppendCollectiveAsync(new StampReset { Scope = CollectiveHarness.Scope(), To = 0m });
    await h.ExecuteAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    await h.ExecuteAsync("SELECT record_heartbeat(@i, 'svc', 'earlier', 1, '{}'::jsonb)", ("i", Guid.CreateVersion7()));

    await h.ApplyPartwayAsync(reset, batches: 1);
    await h.ExecuteAsync("DELETE FROM wh_service_instances");
    await h.ExecuteAsync("SELECT record_heartbeat(@i, 'svc', 'this-build', 1, @m::jsonb)", ("i", Guid.CreateVersion7()), ("m", THIS_BUILD));
    var opened = await _openTheGateAsync(h.ConnectionString);
    await h.ApplyAsync(reset);
    var later = await h.AppendCollectiveAsync(new StampResetOpen { Scope = CollectiveHarness.Scope(), To = 1m });
    await h.ApplyAsync(later);

    await Assert.That(opened).IsEqualTo("opened");
    await Assert.That(await h.ApplyRecordAsync(reset, "stamped")).IsEqualTo("false");
    await Assert.That(await h.StampsAsync(rows[1], reset)).IsEmpty()
      .Because("the apply decided at its first batch that it does not stamp, and keeps that");
    await Assert.That((await h.StampsAsync(rows[1], later)).Count).IsEqualTo(1).Because("an apply created after the gate opened stamps");
  }

  [Test]
  public async Task OnceStampingIsInForce_TheReleaseBeforeIt_StandsDown_NamingItself_AndTheWaysOutAsync() {
    await using var conn = await _openAsync();
    await _beatAsync(conn, THIS_BUILD);
    _ = await _openTheGateAsync();
    var older = await MakeTheReleaseBeforeAsync(conn, "1352", STAMPING_ROW_PREFIX);

    var verdict = await AssessAsync(conn, older, SchemaGateOverrides.None);

    await Assert.That(verdict.Verdict).IsEqualTo(StartupVerdict.StandDown);
    await Assert.That(verdict.Reason).Contains($"library {OLDER_LIBRARY}").Because("it names this release");
    await Assert.That(verdict.Reason).Contains(STAMPING_ROW_PREFIX).Because("it names collective stamping");
    await Assert.That(verdict.Reason).Contains("deploy the release that stamps them or newer");
    await Assert.That(verdict.Reason).Contains("Whizbang:Startup:Platform:AllowLossyRollback");
  }

  // The step as the maintenance worker runs it: resolved from the host's services and given a pass. The connection names
  // no schema here, so the gate is called through the connection's own search path.
  [Test]
  public async Task TheMaintenanceStep_ResolvedFromTheHost_OpensTheGate_ThroughAConnectionThatNamesNoSchemaAsync() {
    await using var conn = await _openAsync();
    await _upgradedAsync(conn);
    await _beatAsync(conn, THIS_BUILD);
    var connectionString = ConnectionString;
    await using var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, Schema: null))
      .BuildServiceProvider();
    var step = CollectiveStampingGateStep.FromServices(services);

    await step.RunAsync(new MaintenanceRunContext {
      Services = services,
      Trigger = MaintenanceRunTrigger.Interval,
      Admission = MaintenanceRunAdmission.Settled,
      StartedAt = DateTimeOffset.UnixEpoch,
    });

    await Assert.That(step.Name).IsEqualTo("collective-stamping-gate");
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT _wh_collective_stamping_in_force()")).IsTrue()
      .Because("every live instance stamps, so the pass opens the gate");
  }

  [Test]
  public async Task TheMaintenanceStep_IsMadeForAHostWithNoLogging_AndRefusesNoServicesOrNoPassAsync() {
    await using var noLogging = new ServiceCollection().BuildServiceProvider();
    await Assert.That(CollectiveStampingGateStep.FromServices(noLogging).Name).IsEqualTo("collective-stamping-gate");
    await Assert.That(() => CollectiveStampingGateStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await new CollectiveStampingGateStep(NullLogger<CollectiveStampingGateStep>.Instance).RunAsync(null!))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await new CollectiveStampingGateStep(NullLogger<CollectiveStampingGateStep>.Instance)
        .OpenAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  // An upgraded database: one an earlier release ran, so it did not start with stamping in force.
  private static Task _upgradedAsync(NpgsqlConnection conn) =>
    ExecuteAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");

  private static Task _beatAsync(NpgsqlConnection conn, string metadata) =>
    ExecuteAsync(conn, "SELECT record_heartbeat(@i, 'svc', 'instance', 1, @m::jsonb)", ("i", Guid.CreateVersion7()), ("m", metadata));

  private Task<string> _openTheGateAsync() => _openTheGateAsync(ConnectionString);

  // As the collective-stamping-gate maintenance step runs it.
  private static async Task<string> _openTheGateAsync(string connectionString) {
    await using var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .BuildServiceProvider();
    return await new CollectiveStampingGateStep(NullLogger<CollectiveStampingGateStep>.Instance).OpenAsync(services, CancellationToken.None);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }
}
