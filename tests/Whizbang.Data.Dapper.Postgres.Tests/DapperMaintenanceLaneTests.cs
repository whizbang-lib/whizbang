// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2940: a Dapper host gets the maintenance lane the EF Core driver has (#2910). On the maintainer-role holder, every
/// maintenance step the driver registers and the work coordinator a role-gated worker uses run on the lane's slots and
/// open nothing on the pooled path. A Dapper connection named by its <c>ConnectionStrings</c> entry takes that entry's
/// keys: its maintenance variant for the lane, and, marked as behind a transaction pooler, the keep-warm settings.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperMaintenanceLane.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
[NotInParallel("maintenance-lane")] // judges every backend of the database by name after a lane cycle
public class DapperMaintenanceLaneTests : PostgresTestBase {
  private const string POOLED_NAME = "lane-guard-pooled";
  private const string REPORTER_NAME = "lane-guard-reporter";
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  [Test]
  public async Task AddWhizbangPostgres_RegistersTheLane_OnTheDriversOwnStringAsync() {
    await using var provider = _host(Guid.CreateVersion7());

    var lane = provider.GetRequiredService<IMaintenanceLane>();

    await Assert.That(lane).IsTypeOf<MaintenanceLane>();
    await Assert.That(lane.IsAvailable).IsTrue();
    await using var scope = provider.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetService<MaintenanceLaneConnection>()).IsNotNull();
  }

  [Test]
  public async Task AStringWithNoCredential_GetsNoLane_AndMaintenanceStaysOnThePooledPathAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgres("Host=localhost;Database=nowhere;Username=nobody", new JsonSerializerOptions(), false, _noEntries, configureOptions: null);
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IMaintenanceLane>().IsAvailable).IsFalse();
    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(scope.OnLane).IsFalse();
  }

  /// <summary>
  /// The guard, on a Dapper host: every maintenance step the driver registers runs in a heavy lane scope, as the
  /// maintenance worker runs them, and the role-gated workers' coordinator calls run in theirs. A step or coordinator
  /// call that opened its own pooled connection leaves a backend with the pooled path's name idle in the pool.
  /// </summary>
  [Test]
  public async Task EveryMaintenanceStep_AndTheCoordinator_OpenNothingOutsideTheLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);
    var factory = provider.GetRequiredService<IServiceScopeFactory>();
    var ran = new List<string>();
    var failures = new List<string>();
    var offenders = new List<string>();

    await using (var heavy = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, cancellationToken)) {
      await Assert.That(heavy.OnLane).IsTrue();
      var context = new MaintenanceRunContext {
        Services = heavy.ServiceProvider,
        Trigger = MaintenanceRunTrigger.FirstAfterStart,
        Admission = MaintenanceRunAdmission.Ungated,
        StartedAt = new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero),
        Pass = 1,
        Interval = TimeSpan.FromMinutes(5),
        CancellationToken = cancellationToken,
      };
      foreach (var step in heavy.ServiceProvider.GetServices<IMaintenanceStep>()) {
        try {
          await step.RunAsync(context);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          failures.Add($"{step.Name}: {ex.GetType().Name}: {ex.Message}");
        }
        ran.Add(step.Name);
        if ((await _namesAsync(cancellationToken)).Contains(POOLED_NAME)) {
          offenders.Add(step.Name);
          NpgsqlConnection.ClearPool(new NpgsqlConnection(_pooled()));
          while ((await _namesAsync(cancellationToken)).Contains(POOLED_NAME)) {
            cancellationToken.ThrowIfCancellationRequested();
          }
        }
      }
      _ = await heavy.ServiceProvider.GetRequiredService<IWorkCoordinator>().PerformMaintenanceAsync(cancellationToken);
    }
    await using (var light = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      _ = await light.ServiceProvider.GetRequiredService<IWorkCoordinator>().AdvanceIntegrityCheckpointAsync(cancellationToken);
    }

    var names = await _namesAsync(cancellationToken);
    await Assert.That(ran).IsNotEmpty();
    await Assert.That(offenders).IsEmpty().Because($"these steps opened a pooled connection: {string.Join(", ", offenders)}");
    await Assert.That(failures).IsEmpty().Because($"every step runs on the lane's connection: {string.Join(" | ", failures)}");
    await Assert.That(names.Where(n => n == POOLED_NAME)).IsEmpty()
      .Because($"a maintenance step or the coordinator opened a pooled connection; backends seen: {string.Join(", ", names)}");
    await Assert.That(names.Where(n => n.StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId), StringComparison.Ordinal))).IsNotEmpty()
      .Because("the light slot's connection stays open for its next cycle");
  }

  [Test]
  public async Task OffTheLane_TheConnectionFactory_OpensOnThePooledPathAsync(CancellationToken cancellationToken) {
    await using var provider = _host(Guid.CreateVersion7());

    using var connection = await provider.GetRequiredService<IDbConnectionFactory>().CreateConnectionAsync(cancellationToken);

    await Assert.That(new NpgsqlConnectionStringBuilder(connection.ConnectionString).ApplicationName).IsEqualTo(POOLED_NAME);
  }

  [Test]
  public async Task InALaneScope_TheConnectionFactory_OpensOnTheLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);

    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);
    using var connection = await heavy.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnectionAsync(cancellationToken);

    await Assert.That(new NpgsqlConnectionStringBuilder(connection.ConnectionString).ApplicationName)
      .StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId));
  }

  /// <summary>
  /// A Dapper connection named by its <c>ConnectionStrings</c> entry and marked as behind a transaction-mode pooler stays
  /// open long and warm, as the EF Core driver's pooled connections do; unmarked, it keeps Npgsql's settings.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ANamedConnection_MarkedBehindATransactionPooler_GetsTheKeepWarmDefaultsAsync(bool marked, CancellationToken cancellationToken) {
    var settings = new Dictionary<string, string?> { ["ConnectionStrings:orders"] = _pooled() };
    if (marked) {
      settings["Whizbang:Postgres:orders:TransactionPooler"] = "true";
    }
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddWhizbangPostgres(configuration, "orders", JsonContextRegistry.CreateCombinedOptions(), false, _noEntries);
    await using var provider = services.BuildServiceProvider();

    using var connection = await provider.GetRequiredService<IDbConnectionFactory>().CreateConnectionAsync(cancellationToken);
    var opened = new NpgsqlConnectionStringBuilder(connection.ConnectionString);

    await Assert.That(opened.NoResetOnClose).IsEqualTo(marked);
    await Assert.That(opened.ConnectionIdleLifetime).IsEqualTo(marked ? ConnectionLaneOptions.DEFAULT_POOLED_IDLE_LIFETIME_SECONDS : 300);
    await Assert.That(opened.MinPoolSize).IsEqualTo(marked ? ConnectionLaneOptions.DEFAULT_POOLED_MIN_POOL_SIZE : 0);
    await Assert.That(opened.ConnectionLifetime).IsEqualTo(marked ? 0 : 3600);
    await Assert.That(provider.GetRequiredService<IOptions<WhizbangNotificationOptions>>().Value.ConnectionStringKey).IsEqualTo("orders")
      .Because("the signal and coordination lanes resolve the same entry's variants");
  }

  [Test]
  public async Task ANamedConnection_TakesItsMaintenanceVariant_ForTheLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:orders"] = _pooled(),
      ["ConnectionStrings:orders-maintenance"] = new NpgsqlConnectionStringBuilder(ConnectionString) { CommandTimeout = 77 }.ConnectionString,
    }).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgres(configuration, "orders", JsonContextRegistry.CreateCombinedOptions(), false, _noEntries);
    await using var provider = services.BuildServiceProvider();

    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);
    var lane = (NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!;

    await Assert.That(lane.CommandTimeout).IsEqualTo(77).Because("the lane opens on <name>-maintenance before <name>");
  }

  [Test]
  public async Task ANotificationPlanWithNoLaneOfItsOwn_OpensACloneOfTheSlot_InsideAMaintenanceScopeAsync(CancellationToken cancellationToken) {
    // #2940: a plan that holds only a connection string (a host that registered the coordination without the
    // connection lanes) must not take a pooled session while the flow already holds a lane slot.
    const string planName = "lane-guard-plan-own";
    await using var provider = _host(Guid.CreateVersion7());
    var plan = NotificationConnectionPlan.Create(null, new NotificationConnectionStringResolver.Resolution(
      new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = planName }.ConnectionString,
      NotificationConnectionStringResolver.ResolutionSource.DirectKey));

    string? insideName;
    string? slotName;
    await using (var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken)) {
      var slot = (NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!;
      slotName = new NpgsqlConnectionStringBuilder(slot.ConnectionString).ApplicationName;
      await using var inside = await plan.OpenAsync(cancellationToken);
      insideName = new NpgsqlConnectionStringBuilder(inside.ConnectionString).ApplicationName;
    }
    await using var outside = await plan.OpenAsync(cancellationToken);
    var outsideName = new NpgsqlConnectionStringBuilder(outside.ConnectionString).ApplicationName;

    await Assert.That(slotName).IsNotEqualTo(planName).Because("precondition: the slot is named apart from the plan's own string");
    await Assert.That(insideName).IsEqualTo(slotName).Because("inside the scope the plan opens a clone of the slot's connection");
    await Assert.That(outsideName).IsEqualTo(planName).Because("outside a scope the plan opens on its own connection string");
  }

  [Test]
  public async Task ANamedConnection_ThatIsNotConfigured_IsRefusedAsync() {
    var configuration = new ConfigurationBuilder().Build();
    var services = new ServiceCollection();

    await Assert.That(() => services.AddWhizbangPostgres(configuration, "orders", new JsonSerializerOptions(), false, _noEntries))
      .Throws<InvalidOperationException>();
    await Assert.That(() => services.AddWhizbangPostgres(null!, "orders", new JsonSerializerOptions(), false, _noEntries))
      .Throws<ArgumentNullException>();
  }

  // ===== Helpers =====

  private ServiceProvider _host(Guid instanceId) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgres(_pooled(), JsonContextRegistry.CreateCombinedOptions(), false, _noEntries, configureOptions: null);
    return services.BuildServiceProvider();
  }

  private string _pooled() => new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = POOLED_NAME }.ConnectionString;

  // Every backend of this test's database but the reporter's own.
  private async Task<List<string>> _namesAsync(CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) {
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
}
