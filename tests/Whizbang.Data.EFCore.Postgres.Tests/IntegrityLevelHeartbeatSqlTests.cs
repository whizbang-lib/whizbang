// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3087: each instance's heartbeat says its integrity capability level (<c>integrity_level</c> in its registry row's
/// metadata), read from the one source the addressed-delivery hello reads. The fleet section of the startup status shows it
/// per instance, and the <c>whizbang.stream_integrity.instances_by_level</c> gauge counts the live instances at each level
/// (migration 1338), so a rolling deploy shows when the last instance of an earlier release is gone.
/// </summary>
/// <docs>messaging/addressed-delivery#the-integrity-capability</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/HeartbeatRequest.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresFleetStatus.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/IntegrityLevelReportStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1338_EachLiveInstanceIsCountedByTheIntegrityLevelItAnnounces.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class IntegrityLevelHeartbeatSqlTests : EFCoreTestBase {
  private const string GAUGE = "whizbang.stream_integrity.instances_by_level";

  [Test]
  public async Task TheEFCoreHeartbeat_WithoutARegisteredLevel_SaysNoneAsync() {
    await using var dbContext = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());
    var instance = (Guid)TrackedGuid.New();

    _ = await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(instance, "svc", "host", 1));

    await Assert.That(await _announcedAsync(instance)).IsEqualTo(IntegrityCapability.NONE.ToString(System.Globalization.CultureInfo.InvariantCulture))
      .Because("a host whose driver registered no capability announces none, and says so rather than leaving the key out");
  }

  /// <summary>
  /// The turnkey path: the Postgres driver registers its capability, and the coordinator the container builds beats at it,
  /// whoever built the request. The report step is registered too, so the gauge needs no wiring.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task ThePostgresDriver_BeatsAtTheLevelItRegistered_AndRegistersTheReportStepAsync(CancellationToken cancellationToken) {
    await using var provider = _efCore();
    await using var scope = provider.CreateAsyncScope();
    var instance = (Guid)TrackedGuid.New();

    _ = await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
      .RecordHeartbeatAsync(new HeartbeatRequest(instance, "svc", "host", 1), cancellationToken);

    await Assert.That(await _announcedAsync(instance)).IsEqualTo("2")
      .Because("the driver's announcement, read through IntegrityCapability.LevelOf as the hello reads it, is the level beaten: "
               + "its receptors set a legacy twin aside (#3242, #3264)");
    await Assert.That(scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<IntegrityLevelReportStep>().Count()).IsEqualTo(1)
      .Because("the gauge is fed every maintenance cycle, turnkey");
  }

  /// <summary>The Dapper driver beats at the level its host registered, and at none without one.</summary>
  [Test]
  [Timeout(120000)]
  public async Task TheDapperHeartbeat_SaysTheLevelItsHostRegistered_AndNoneWithoutOneAsync(CancellationToken cancellationToken) {
    var withLevel = (Guid)TrackedGuid.New();
    var without = (Guid)TrackedGuid.New();
    await using (var registered = _dapper(new IntegrityCapabilityAnnouncement(IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS))) {
      _ = await registered.GetRequiredService<IWorkCoordinator>()
        .RecordHeartbeatAsync(new HeartbeatRequest(withLevel, "svc", "host", 1), cancellationToken);
    }
    await using (var bare = _dapper(null)) {
      _ = await bare.GetRequiredService<IWorkCoordinator>()
        .RecordHeartbeatAsync(new HeartbeatRequest(without, "svc", "host", 2), cancellationToken);
    }

    await Assert.That(await _announcedAsync(withLevel)).IsEqualTo("1");
    await Assert.That(await _announcedAsync(without)).IsEqualTo("0");
  }

  /// <summary>
  /// <c>wh_integrity_instances_by_level()</c> counts the live instances only, one row per level held: an instance that
  /// announced no level, or something that is not a whole number, counts as level 0, and a newer release's higher level is
  /// counted as it said.
  /// </summary>
  [Test]
  public async Task InstancesByLevel_CountsLiveInstancesByTheLevelEachAnnounces_AnUnreadableOneAsNoneAsync() {
    await _seedAsync(
      ("""{"integrity_level": 1}""", true), ("""{"integrity_level": 1}""", true), ("""{"integrity_level": 2}""", true),
      ("{}", true), ("""{"integrity_level": "1"}""", true), ("""{"integrity_level": 1.5}""", true),
      ("""{"integrity_level": -1}""", true), ("""{"integrity_level": 1}""", false));

    var counts = await _countsAsync();

    await Assert.That(counts).IsEquivalentTo(new Dictionary<int, long> { [0] = 4L, [1] = 2L, [2] = 1L })
      .Because("a stale instance is not counted, and a level that is not a whole number from 0 reads as none");
  }

  [Test]
  public async Task InstancesByLevel_NoLiveInstance_IsNoRowAsync() {
    await _seedAsync(("""{"integrity_level": 1}""", false));

    await Assert.That(await _countsAsync()).IsEmpty();
  }

  [Test]
  public async Task Step_PublishesTheCountsToTheGauge_EachCycleAsync() {
    await _seedAsync(("""{"integrity_level": 1}""", true), ("{}", true));
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var measured = new List<(string Level, long Instances)>();
    using var listener = _listen(meters, measured);
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: meters.GetRequiredService<IMeterFactory>()));
    await using var services = new ServiceCollection().AddSingleton(_connection()).AddSingleton(metrics).BuildServiceProvider();
    var step = new IntegrityLevelReportStep();

    var found = await IntegrityLevelReportStep.ReportAsync(services, CancellationToken.None);
    listener.RecordObservableInstruments();

    await Assert.That(found).IsEquivalentTo([new IntegrityLevelInstances(0, 1), new IntegrityLevelInstances(1, 1)]);
    await Assert.That(measured).IsEquivalentTo([("0", 1L), ("1", 1L)]);
    await Assert.That(step.Name).IsEqualTo("integrity-level-report");

    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "UPDATE wh_service_instances SET metadata = '{\"integrity_level\": 1}'::jsonb";
      _ = await cmd.ExecuteNonQueryAsync();
    }
    await step.RunAsync(services, CancellationToken.None);
    measured.Clear();
    listener.RecordObservableInstruments();

    await Assert.That(measured).IsEquivalentTo([("1", 2L)])
      .Because("once every live instance announces the level, level 0 is no longer reported");
  }

  [Test]
  public async Task Step_FromServices_RunsWithoutMetrics_AndRefusesNullsAsync() {
    await _seedAsync(("""{"integrity_level": 1}""", true));
    await using var services = new ServiceCollection().AddSingleton(_connection()).BuildServiceProvider();

    var step = IntegrityLevelReportStep.FromServices(services);
    await step.RunAsync(services, CancellationToken.None);
    var found = await IntegrityLevelReportStep.ReportAsync(services, CancellationToken.None);

    await Assert.That(found).IsEquivalentTo([new IntegrityLevelInstances(1, 1)]);
    await using (var unnamed = new ServiceCollection().AddSingleton(_connection(schema: null)).BuildServiceProvider()) {
      await Assert.That(await IntegrityLevelReportStep.ReportAsync(unnamed, CancellationToken.None)).IsEquivalentTo(found)
        .Because("a connection that names no schema reads the function on its search path");
    }
    await Assert.That(() => IntegrityLevelReportStep.FromServices(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await IntegrityLevelReportStep.ReportAsync(null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await new IntegrityLevelReportStep().RunAsync(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// The fleet section, on either driver, shows each instance's level as it announced it, and none for an instance that
  /// announced no level or one this release cannot read.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task TheFleet_ShowsEachInstancesIntegrityLevel_AndNoneForOneThatAnnouncedNoneAsync(CancellationToken cancellationToken) {
    var ids = await _seedAsync(("""{"integrity_level": 1}""", true), ("{}", true), ("""{"integrity_level": 1.5}""", true),
      ("""{"integrity_level": "1"}""", true));
    await using var efCore = _efCore();
    await using var dapper = _dapper(null);

    foreach (var provider in new[] { efCore, dapper }) {
      var fleet = (await provider.GetRequiredService<IStartupFleetStatusSource>().GetFleetAsync(cancellationToken))
        .ToDictionary(r => r.InstanceId);

      await Assert.That(fleet[ids[0]].IntegrityLevel).IsEqualTo(1);
      await Assert.That(fleet[ids[1]].IntegrityLevel).IsNull().Because("a release before #3087 announces no level");
      await Assert.That(fleet[ids[2]].IntegrityLevel).IsNull().Because("a level that is not a whole number is none this release reads");
      await Assert.That(fleet[ids[3]].IntegrityLevel).IsNull().Because("only a JSON number is a level");
    }
  }

  // ===== helpers =====

  private async Task<string?> _announcedAsync(Guid instance) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT metadata ->> 'integrity_level' FROM wh_service_instances WHERE instance_id = @id";
    cmd.Parameters.AddWithValue("id", instance);
    return await cmd.ExecuteScalarAsync() as string;
  }

  private async Task<Dictionary<int, long>> _countsAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT integrity_level, instances FROM wh_integrity_instances_by_level()";
    var counts = new Dictionary<int, long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      counts.Add(reader.GetInt32(0), reader.GetInt64(1));
    }
    return counts;
  }

  /// <summary>Registers one instance per (metadata, live) pair: live ones beat now, the others an hour ago.</summary>
  private async Task<Guid[]> _seedAsync(params (string Metadata, bool Live)[] instances) {
    var ids = instances.Select(_ => (Guid)TrackedGuid.New()).ToArray();
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    for (var i = 0; i < ids.Length; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_service_instances
          (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, connection_mode,
           liveness_window_seconds, startup_stage, lifecycle_phase, metadata)
        VALUES (@id, 'level-svc', 'level-host', 1, CASE WHEN @live THEN NOW() ELSE NOW() - INTERVAL '1 hour' END,
                NOW() - INTERVAL '2 hours', 'pooled', 30, 70, 'Running', @metadata::jsonb)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue("live", instances[i].Live);
      cmd.Parameters.AddWithValue("metadata", instances[i].Metadata);
      _ = await cmd.ExecuteNonQueryAsync();
    }
    return ids;
  }

  private PostgresArchiveConnection _connection(string? schema = "public") =>
    new(async ct => {
      var connection = new NpgsqlConnection(ConnectionString);
      await connection.OpenAsync(ct);
      return connection;
    }, schema);

  private static MeterListener _listen(ServiceProvider meters, List<(string Level, long Instances)> measured) {
    var factory = meters.GetRequiredService<IMeterFactory>();
    var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Name == GAUGE && instrument.Meter.Scope == factory) {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "level") {
          measured.Add(((string)tag.Value!, value));
        }
      }
    });
    listener.Start();
    return listener;
  }

  private ServiceProvider _efCore() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    services.AddSingleton<IServiceInstanceProvider, ServiceInstanceProvider>();
    // What AddWhizbang registers in a host: the serializer options the work coordinator is built with.
    services.AddSingleton(JsonContextRegistry.CreateCombinedOptions());
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<WorkCoordinationDbContext>(o => o.UseNpgsql(ConnectionString).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    return services.BuildServiceProvider();
  }

  private ServiceProvider _dapper(IntegrityCapabilityAnnouncement? announcement) {
    var services = new ServiceCollection();
    services.AddLogging();
    if (announcement is not null) {
      services.AddSingleton(announcement);
    }
    services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, []);
    return services.BuildServiceProvider();
  }
}
