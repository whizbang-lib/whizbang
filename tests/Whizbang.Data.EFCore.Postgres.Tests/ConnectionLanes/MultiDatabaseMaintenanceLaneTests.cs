// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2939 against a live server: a host whose two DbContexts live on two databases gets a maintenance lane for each
/// database, on the maintainer-role holder only. Each context's work in a lane scope runs on a slot of its own
/// database's lane, never on the other database's and never on the pooled path; a context whose database has no lane
/// stays on the pooled path and is named once in the log; an instance without the turn opens no lane for either
/// context; and losing the role lets both lanes' connections go.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DbContextMaintenanceLanes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DbContextMaintenanceLaneBinder.cs</code-under-test>
[Category("Shard1")]
[NotInParallel("maintenance-lane")] // judges every backend of both databases by name after a lane cycle
public class MultiDatabaseMaintenanceLaneTests : EFCoreTestBase {
  private const string POOLED_NAME = "lane-guard-pooled";
  private const string REPORTER_NAME = "lane-guard-reporter";

  private string _second = null!;
  private string _secondName = null!;
  private NpgsqlDataSource? _secondDataSource;

  [Before(Test)]
  public async Task CreateTheSecondDatabaseAsync() {
    var database = await EFCoreSchemaTemplate.CreateDatabaseAsync("ef2");
    _secondName = database.Name;
    _second = new NpgsqlConnectionStringBuilder(database.ConnectionString) { Timezone = "UTC" }.ConnectionString;
  }

  [After(Test)]
  public async Task DropTheSecondDatabaseAsync() {
    if (_secondDataSource is not null) {
      await _secondDataSource.DisposeAsync();
    }
    NpgsqlConnection.ClearPool(new NpgsqlConnection(_pooled(_second)));
    await PerTestDatabaseFactory.DropAsync(_secondName);
  }

  [Test]
  public async Task EachContext_RunsOnTheLaneOfItsOwnDatabase_AndTheBindersCoverBothAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);
    var factory = provider.GetRequiredService<IServiceScopeFactory>();

    await Assert.That(provider.GetServices<IMaintenanceLaneBinder>()).Count().IsEqualTo(2)
      .Because("every registered context is bound, not only the first");
    await using (var heavy = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, cancellationToken)) {
      await Assert.That(heavy.OnLane).IsTrue();
      var (firstDatabase, firstApplication) = await _whereAsync(heavy.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>(), cancellationToken);
      var (secondDatabase, secondApplication) = await _whereAsync(heavy.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>(), cancellationToken);

      await Assert.That(firstDatabase).IsEqualTo(_databaseOf(ConnectionString));
      await Assert.That(firstApplication).StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId));
      await Assert.That(secondDatabase).IsEqualTo(_secondName)
        .Because("the second context's lane reaches its own database, never the first's");
      await Assert.That(secondApplication).StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId));
      _ = await heavy.ServiceProvider.GetRequiredService<IWorkCoordinator>().PerformMaintenanceAsync(cancellationToken);
    }

    await Assert.That(await _namesAsync(ConnectionString, cancellationToken)).DoesNotContain(POOLED_NAME);
    await Assert.That(await _namesAsync(_second, cancellationToken)).DoesNotContain(POOLED_NAME)
      .Because("nothing in the lane scope opened the second context's pooled connection");
  }

  [Test]
  public async Task OnAnInstanceWithoutTheTurn_NeitherContextGetsALaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId, holder: await _holderAsync(grants: false));

    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Light, cancellationToken)) {
      await Assert.That(scope.OnLane).IsFalse();
      var (_, secondApplication) = await _whereAsync(scope.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>(), cancellationToken);
      await Assert.That(secondApplication).IsEqualTo(POOLED_NAME);
    }

    await Assert.That(await _laneNamesAsync(ConnectionString, instanceId, cancellationToken)).IsEmpty();
    await Assert.That(await _laneNamesAsync(_second, instanceId, cancellationToken)).IsEmpty()
      .Because("the lanes are the maintainer-role holder's alone, on every database");
  }

  [Test]
  public async Task OnRoleLoss_BothDatabasesLanesLetTheirConnectionsGoAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);

    // A light cycle keeps its slot's connection open for the next one, on each database.
    await using (var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Light, cancellationToken)) {
      _ = await _whereAsync(scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>(), cancellationToken);
      _ = await _whereAsync(scope.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>(), cancellationToken);
    }
    await Assert.That(await _laneNamesAsync(ConnectionString, instanceId, cancellationToken)).Count().IsEqualTo(1);
    await Assert.That(await _laneNamesAsync(_second, instanceId, cancellationToken)).Count().IsEqualTo(1);

    // What MaintainerDuty.IsThisInstancesTurn calls on the registered lane each time it answers no.
    provider.GetRequiredService<IMaintenanceLane>().ReleaseOnRoleLoss();
    await _waitForNoLaneAsync(ConnectionString, instanceId, cancellationToken);
    await _waitForNoLaneAsync(_second, instanceId, cancellationToken);

    await Assert.That(await _laneNamesAsync(_second, instanceId, cancellationToken)).IsEmpty();
  }

  /// <summary>
  /// A context whose database no credential-bearing maintenance string reaches stays on the pooled path, and the log
  /// names it once: with no <c>ConnectionStrings</c> entry under its name, with one that reaches another database, with
  /// one that carries no credential, or with a maintenance variant that names another database. It is never bound to a
  /// lane on another database.
  /// </summary>
  [Test]
  [Arguments("none", true)]
  [Arguments("another-database", true)]
  [Arguments("no-credential", false)]
  [Arguments("maintenance-elsewhere", true)]
  public async Task AContextWhoseDatabaseHasNoLane_StaysPooled_AndIsNamedOnceAsync(string entry, bool logging, CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    var logged = new List<string>();
    await using var provider = _host(instanceId, logged: logging ? logged : null, configure: settings => {
      switch (entry) {
        case "none":
          settings.Remove("ConnectionStrings:db2");
          break;
        case "another-database":
          settings["ConnectionStrings:db2"] = _pooled(ConnectionString);
          break;
        case "no-credential":
          settings["ConnectionStrings:db2"] = new NpgsqlConnectionStringBuilder(_pooled(_second)) { Password = null }.ConnectionString;
          break;
        default:
          settings["ConnectionStrings:db2-maintenance"] = ConnectionString;
          break;
      }
    });
    var factory = provider.GetRequiredService<IServiceScopeFactory>();

    await using (var scope = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      await Assert.That(scope.OnLane).IsTrue();
      var (secondDatabase, secondApplication) = await _whereAsync(scope.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>(), cancellationToken);
      await Assert.That(secondDatabase).IsEqualTo(_secondName).Because("never bound to a lane on another database");
      await Assert.That(secondApplication).IsEqualTo(POOLED_NAME);
    }
    await using (var again = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      await Assert.That(again.OnLane).IsTrue();
    }

    await Assert.That(logged.Where(m => m.Contains(nameof(SecondDatabaseDbContext), StringComparison.Ordinal))).Count().IsEqualTo(logging ? 1 : 0);
    await Assert.That(await _laneNamesAsync(_second, instanceId, cancellationToken)).IsEmpty();
  }

  [Test]
  public async Task TwoContextsOnOneDatabase_ShareTheHostLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId, secondOnTheFirstDatabase: true);

    await Assert.That(provider.GetRequiredService<IMaintenanceLane>()).IsTypeOf<MaintenanceLane>()
      .Because("one database, one lane: the host's own");
    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Light, cancellationToken);
    var first = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>().Database.GetDbConnection();
    var second = scope.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>().Database.GetDbConnection();
    await Assert.That(second).IsSameReferenceAs(first);
  }

  [Test]
  public async Task TwoContextsOnTheSecondDatabase_ShareItsLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId, third: true);

    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Light, cancellationToken);
    var second = scope.ServiceProvider.GetRequiredService<SecondDatabaseDbContext>().Database.GetDbConnection();
    var third = scope.ServiceProvider.GetRequiredService<ThirdDatabaseDbContext>().Database.GetDbConnection();

    await Assert.That(third).IsSameReferenceAs(second).Because("one database, one lane, one slot per cycle");
    await Assert.That((await _whereAsync(scope.ServiceProvider.GetRequiredService<ThirdDatabaseDbContext>(), cancellationToken)).Database)
      .IsEqualTo(_secondName);
  }

  [Test]
  public async Task TwoContexts_WithNoCredentialBearingString_HaveNoLaneAsync() {
    await using var provider = _host(Guid.CreateVersion7(), configure: settings => {
      settings["ConnectionStrings:db"] = new NpgsqlConnectionStringBuilder(_pooled(ConnectionString)) { Password = null }.ConnectionString;
      settings["ConnectionStrings:db2"] = new NpgsqlConnectionStringBuilder(_pooled(_second)) { Password = null }.ConnectionString;
      settings.Remove("ConnectionStrings:db3");
    });

    await Assert.That(provider.GetRequiredService<IMaintenanceLane>().IsAvailable).IsFalse();
  }

  [Test]
  public async Task RegisteringAContextTwice_BindsItOnceAsync() {
    var services = _services(Guid.CreateVersion7(), logged: null, configure: null, secondOnTheFirstDatabase: false, third: false);
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<SecondDatabaseDbContext>("db2").WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetServices<IMaintenanceLaneBinder>()).Count().IsEqualTo(2);
  }

  // ===== Helpers =====

  private ServiceProvider _host(Guid instanceId, DutyHolderWorker? holder = null, List<string>? logged = null,
      Action<Dictionary<string, string?>>? configure = null, bool secondOnTheFirstDatabase = false, bool third = false) {
    var services = _services(instanceId, logged, configure, secondOnTheFirstDatabase, third);
    if (holder is not null) {
      services.AddSingleton(holder);
    }
    return services.BuildServiceProvider();
  }

  private ServiceCollection _services(Guid instanceId, List<string>? logged, Action<Dictionary<string, string?>>? configure,
      bool secondOnTheFirstDatabase, bool third) {
    var services = new ServiceCollection();
    services.AddLogging(logging => {
      if (logged is not null) {
        logging.AddProvider(new ListLoggerProvider(logged));
      }
    });
    var secondTarget = secondOnTheFirstDatabase ? ConnectionString : _second;
    var settings = new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = _pooled(ConnectionString),
      ["ConnectionStrings:db2"] = _pooled(secondTarget),
      ["ConnectionStrings:db3"] = _pooled(_second),
    };
    configure?.Invoke(settings);
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    _secondDataSource ??= new NpgsqlDataSourceBuilder(_pooled(secondTarget)).Build();
    var secondDataSource = _secondDataSource;
    services.AddDbContext<SecondDatabaseDbContext>(o => o.UseNpgsql(secondDataSource)
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<SecondDatabaseDbContext>("db2").WithDriver.Postgres;
    if (third) {
      services.AddDbContext<ThirdDatabaseDbContext>(o => o.UseNpgsql(secondDataSource)
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
      _ = new WhizbangPerspectiveBuilder(services).WithEFCore<ThirdDatabaseDbContext>("db3").WithDriver.Postgres;
    }
    return services;
  }

  private static string _pooled(string connectionString) =>
    new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = POOLED_NAME }.ConnectionString;

  private static string _databaseOf(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString).Database!;

  private static async Task<DutyHolderWorker> _holderAsync(bool grants) {
    var holder = new DutyHolderWorker(new Elector(grants), new NoOwedWork(), [new Handler()], [],
      Options.Create(new RoleAssignmentOptions { Roles = { StartupDuties.MIGRATOR } }),
      NullLogger<DutyHolderWorker>.Instance, signalBus: null);
    await holder.RunOnceAsync(CancellationToken.None);
    return holder;
  }

  // Where the context's connection reaches: its database and the application name it opened with.
  private static async Task<(string Database, string Application)> _whereAsync(DbContext context, CancellationToken cancellationToken) {
    var connection = context.Database.GetDbConnection();
    var openedHere = connection.State != System.Data.ConnectionState.Open;
    if (openedHere) {
      await connection.OpenAsync(cancellationToken);
    }
    try {
      await using var command = connection.CreateCommand();
      command.CommandText = "SELECT current_database() || '|' || current_setting('application_name')";
      var parts = ((string)(await command.ExecuteScalarAsync(cancellationToken))!).Split('|');
      return (parts[0], parts[1]);
    } finally {
      if (openedHere) {
        await connection.CloseAsync();
      }
    }
  }

  private static async Task<List<string>> _namesAsync(string connectionString, CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) {
      ApplicationName = REPORTER_NAME,
      Pooling = false,
    }.ConnectionString);
    await reporter.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand(
      "SELECT coalesce(application_name, '') FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND backend_type = 'client backend'",
      reporter);
    var names = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      names.Add(reader.GetString(0));
    }
    return names;
  }

  private static async Task<List<string>> _laneNamesAsync(string connectionString, Guid instanceId, CancellationToken cancellationToken) =>
    [.. (await _namesAsync(connectionString, cancellationToken)).Where(n => n.StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId), StringComparison.Ordinal))];

  // A closed backend leaves pg_stat_activity once the server reads the client's terminate message: the wait is on that
  // transition (bounded by the test's own timeout), never on a delay.
  private static async Task _waitForNoLaneAsync(string connectionString, Guid instanceId, CancellationToken cancellationToken) {
    while ((await _laneNamesAsync(connectionString, instanceId, cancellationToken)).Count != 0) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  private sealed class ListLoggerProvider(List<string> sink) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(sink);
    public void Dispose() {
      // Nothing held.
    }

    private sealed class ListLogger(List<string> sink) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (sink) {
          sink.Add(formatter(state, exception));
        }
      }
    }
  }

  private sealed class Grant : IDutyGrant {
    public string Duty => StartupDuties.MAINTAINER;
    public DateTimeOffset AcquiredAt => DateTimeOffset.UnixEpoch;
    public Task<bool> VerifyStillHeldAsync(CancellationToken cancellationToken) => Task.FromResult(true);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class Elector(bool grants) : IDutyElector {
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      Task.FromResult(grants ? DutyAttempt.Granted(new Grant()) : DutyAttempt.Lost(DutyRefusal.Contended, "held elsewhere"));
  }

  private sealed class NoOwedWork : IPendingDutyWorkStore {
    public Task OweAsync(string role, string workKey, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<PendingDutyWork>> ListOwedAsync(string role, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<PendingDutyWork>>([]);
    public Task<DutyWorkCompletion> CompleteAsync(PendingDutyWork work, IDutyGrant grant, CancellationToken cancellationToken) =>
      Task.FromResult(DutyWorkCompletion.Completed);
    public Task<bool> RecordFailureAsync(PendingDutyWork work, IDutyGrant grant, string failure, CancellationToken cancellationToken) =>
      Task.FromResult(true);
  }

  private sealed class Handler : IDutyWorkHandler {
    public string Role => StartupDuties.MAINTAINER;
    public string WorkKey => "MultiDatabaseLaneTest";
    public ValueTask<DutyWorkResult> RunAsync(IDutyGrant grant, CancellationToken cancellationToken) =>
      ValueTask.FromResult(DutyWorkResult.Done());
  }
}

/// <summary>A context of the host's own, on a database of its own (#2939).</summary>
public sealed class SecondDatabaseDbContext(DbContextOptions<SecondDatabaseDbContext> options) : DbContext(options);

/// <summary>Another context of the host's own, on the same database as <see cref="SecondDatabaseDbContext"/> (#2939).</summary>
public sealed class ThirdDatabaseDbContext(DbContextOptions<ThirdDatabaseDbContext> options) : DbContext(options);
