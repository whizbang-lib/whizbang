// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Temporal;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3399: the Dapper driver's registration alone registers the temporal engine, as the EF Core driver's does: the
/// schedule manager, the claimer, the occurrence store, the due-schedule poll source, the occurrence publish gate, the
/// saga deadline scheduler and the hosted schedule worker. An application that also registers the Postgres
/// notifications itself, before or after the driver, changes nothing. Composition only: nothing starts and nothing
/// connects.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/ConnectionLaneRegistration.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine</docs>
public class DapperTemporalEngineRegistrationTests {
  private const string DRIVER_DATABASE = "driver_database";
  private const string OTHER_DATABASE = "another_database";
  private const string DRIVER_CONNECTION = "Host=driver-host;Database=" + DRIVER_DATABASE + ";Username=driver;Password=driver-secret";
  private const string OTHER_CONNECTION = "Host=other-host;Database=" + OTHER_DATABASE + ";Username=other;Password=other-secret";
  private const string ENTRIES = "entries";
  private const string SCHEMA_SQL = "schemaSql";
  private const string MANAGED_OBJECTS = "managedObjects";
  private const string NAMED = "named";
  private static readonly KeyValuePair<string, string>[] _noPerspectives = [];

  /// <summary>A host's collection with the driver registered through one of its overloads, and nothing else of Whizbang.</summary>
  private static ServiceCollection _services(string overload, Dictionary<string, string?>? settings = null) {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);
    _addDriver(services, overload, configuration);
    return services;
  }

  private static void _addDriver(IServiceCollection services, string overload, IConfiguration configuration) {
    var json = new JsonSerializerOptions();
    _ = overload switch {
      ENTRIES => services.AddWhizbangPostgres(DRIVER_CONNECTION, json, initializeSchema: false, _noPerspectives),
      SCHEMA_SQL => services.AddWhizbangPostgres(DRIVER_CONNECTION, json, initializeSchema: false, perspectiveSchemaSql: null),
      MANAGED_OBJECTS => services.AddWhizbangPostgres(DRIVER_CONNECTION, json, initializeSchema: false, _noPerspectives, managedObjects: []),
      NAMED => services.AddWhizbangPostgres(configuration, "db", json, initializeSchema: false, _noPerspectives),
      _ => throw new ArgumentOutOfRangeException(nameof(overload), overload, "not an overload this test registers"),
    };
  }

  private static Dictionary<string, string?> _namedSettings() => new() { ["ConnectionStrings:db"] = DRIVER_CONNECTION };

  private static int _hostedCount(IServiceCollection services) => services.Count(d => d.ServiceType == typeof(IHostedService));

  [Test]
  [Arguments(ENTRIES)]
  [Arguments(SCHEMA_SQL)]
  [Arguments(MANAGED_OBJECTS)]
  [Arguments(NAMED)]
  public async Task AddWhizbangPostgres_Alone_RegistersTheTemporalEngineAsync(string overload) {
    await using var provider = _services(overload, _namedSettings()).BuildServiceProvider();

    await Assert.That(provider.GetService<IScheduleManager>()).IsTypeOf<PgScheduleManager>()
      .Because("a schedule can be created on a host that registered the driver and nothing more");
    await Assert.That(provider.GetService<IScheduleClaimer>()).IsTypeOf<PgScheduleClaimer>();
    await Assert.That(provider.GetService<IScheduleOccurrenceStore>()).IsTypeOf<PgScheduleOccurrenceStore>();
    await Assert.That(provider.GetService<ISagaDeadlineScheduler>()).IsTypeOf<SagaDeadlineScheduler>();
    await Assert.That(provider.GetService<IOccurrencePublishGate>()).IsTypeOf<ScheduleOccurrencePublishGate>()
      .Because("an occurrence is published through the schedule's pre-fire gate, not the pass-through default");
    await Assert.That(provider.GetServices<ISignalSource>().OfType<PgScheduleDuePollSource>().Count()).IsEqualTo(1)
      .Because("a due schedule rings the worker even when no notification arrives");
    var hosted = provider.GetServices<IHostedService>().OfType<StartupStageGatedService<ScheduleWorker>>().ToList();
    await Assert.That(hosted.Count).IsEqualTo(1).Because("the schedule worker is hosted, once");
    await Assert.That(hosted[0].Service).IsSameReferenceAs(provider.GetRequiredService<ScheduleWorker>());
  }

  [Test]
  [Arguments(ENTRIES)]
  [Arguments(SCHEMA_SQL)]
  [Arguments(MANAGED_OBJECTS)]
  [Arguments(NAMED)]
  public async Task RegisteringTheNotificationsAfterTheDriver_ChangesNothingAsync(string overload) {
    var services = _services(overload, _namedSettings());
    var hostedByTheDriver = _hostedCount(services);

    services.AddWhizbangPostgresNotifications();

    await Assert.That(_hostedCount(services)).IsEqualTo(hostedByTheDriver)
      .Because("the driver registered every notification worker already, so the application's own call adds none");
    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetServices<IHostedService>().OfType<StartupStageGatedService<ScheduleWorker>>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetServices<ISignalSource>().OfType<PgScheduleDuePollSource>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetServices<IScheduleManager>().Count()).IsEqualTo(1);
  }

  [Test]
  [Arguments(ENTRIES)]
  [Arguments(SCHEMA_SQL)]
  [Arguments(MANAGED_OBJECTS)]
  [Arguments(NAMED)]
  public async Task RegisteringTheNotificationsBeforeTheDriver_ChangesNothingAsync(string overload) {
    var alone = _services(overload, _namedSettings());
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(_namedSettings()).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);

    services.AddWhizbangPostgresNotifications();
    _addDriver(services, overload, configuration);

    await Assert.That(_hostedCount(services)).IsEqualTo(_hostedCount(alone))
      .Because("an application that registered the notifications itself hosts what the driver alone hosts, once each");
    await using var provider = services.BuildServiceProvider();
    await Assert.That(provider.GetServices<IHostedService>().OfType<StartupStageGatedService<ScheduleWorker>>().Count()).IsEqualTo(1);
    await Assert.That(provider.GetService<IScheduleManager>()).IsTypeOf<PgScheduleManager>();
  }

  /// <summary>
  /// The driver was given its connection string in code, and configuration also holds a credential-bearing entry for
  /// another database. Every lane the temporal engine and the coordination open connections on is the driver's
  /// database: a lane never guesses a database from configuration when the driver named one.
  /// </summary>
  [Test]
  [Arguments(ENTRIES)]
  [Arguments(SCHEMA_SQL)]
  [Arguments(MANAGED_OBJECTS)]
  public async Task ADriverGivenItsStringInCode_KeepsEveryLaneOnItsOwnDatabaseAsync(string overload) {
    await using var provider = _services(overload, new() { ["ConnectionStrings:another"] = OTHER_CONNECTION }).BuildServiceProvider();

    await Assert.That(_databaseOf(provider.GetService<ICoordinationDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE)
      .Because("schedules are stored and claimed in the database the driver was registered with");
    await Assert.That(_databaseOf(provider.GetService<IProbeDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
    await Assert.That(_databaseOf(provider.GetService<INotificationDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
    await Assert.That(_databaseOf(provider.GetService<IStamperDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
  }

  /// <summary>The driver registered by name keeps the lanes on the entry it names, whatever else configuration holds.</summary>
  [Test]
  public async Task ADriverRegisteredByName_KeepsEveryLaneOnTheNamedEntryAsync() {
    await using var provider = _services(NAMED, new() {
      ["ConnectionStrings:another"] = OTHER_CONNECTION,
      ["ConnectionStrings:db"] = DRIVER_CONNECTION,
    }).BuildServiceProvider();

    await Assert.That(_databaseOf(provider.GetService<ICoordinationDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
    await Assert.That(_databaseOf(provider.GetService<IProbeDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
    await Assert.That(_databaseOf(provider.GetService<INotificationDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
    await Assert.That(_databaseOf(provider.GetService<IStamperDataSource>()?.DataSource)).IsEqualTo(DRIVER_DATABASE);
  }

  /// <summary>
  /// The operator's notification configuration still wins over the driver's string: a direct connection string named
  /// under <c>Whizbang:Database</c> is what the signal lane (the LISTEN connection) opens.
  /// </summary>
  [Test]
  public async Task TheNotificationConfiguration_StillWinsOverTheDriversStringAsync() {
    await using var provider = _services(ENTRIES, new() { ["Whizbang:Database:DirectConnectionString"] = OTHER_CONNECTION })
      .BuildServiceProvider();

    await Assert.That(_databaseOf(provider.GetService<INotificationDataSource>()?.DataSource)).IsEqualTo(OTHER_DATABASE)
      .Because("the driver's string answers only when no notification configuration does");
  }

  private static string? _databaseOf(NpgsqlDataSource? dataSource) =>
    dataSource is null ? null : new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database;
}
