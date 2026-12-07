// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2910 against a live server, through the Postgres driver's own registration: the maintenance lane's slots are named
/// <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>; every registered maintenance step, and the work coordinator a
/// role-gated worker uses, run on the lane and open nothing on the pooled path; a heavy step that holds the heavy slot
/// does not delay the checkpoint publish's database step on the light slot; and an instance without the maintainer's
/// turn holds no maintenance connection.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/MaintenanceLane.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/DbContextMaintenanceLaneBinder.cs</code-under-test>
[Category("Shard1")]
[NotInParallel("maintenance-lane")]
public class MaintenanceLaneIntegrationTests : EFCoreTestBase {
  // The pooled path's own name: a backend carrying it after a lane cycle was opened outside the lane.
  private const string POOLED_NAME = "lane-guard-pooled";
  private const string REPORTER_NAME = "lane-guard-reporter";

  [Test]
  public async Task TheDriver_RegistersTheLane_FromTheMaintenanceRole_AndBindsItsContextAsync() {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);

    var lane = provider.GetService<IMaintenanceLane>();

    await Assert.That(lane).IsTypeOf<MaintenanceLane>();
    await Assert.That(((MaintenanceLane)lane!).Size).IsEqualTo(2);
    await Assert.That(provider.GetServices<IMaintenanceLaneBinder>()).Count().IsEqualTo(1);
    await using var scope = provider.CreateAsyncScope();
    await Assert.That(scope.ServiceProvider.GetService<MaintenanceLaneConnection>()).IsNotNull();
  }

  [Test]
  public async Task WithNoCredentialBearingString_ThereIsNoLane_AndMaintenanceStaysOnThePooledPathAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "lane-svc", "lane-host", Environment.ProcessId));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetService<IMaintenanceLane>()).IsNull();
    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(scope.OnLane).IsFalse();
  }

  /// <summary>
  /// The guard: every maintenance step the driver registers runs in a heavy lane scope, as the maintenance worker runs
  /// them, and the light and heavy role-gated workers' coordinator calls run in theirs. Afterwards no backend of this
  /// database carries the pooled path's name: a step or worker that opened its own pooled connection, or a context the
  /// lane did not bind, would have left one idle in the pool.
  /// </summary>
  [Test]
  public async Task EveryMaintenanceStep_AndTheRoleGatedWorkersCoordinator_OpenNothingOutsideTheLaneAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);
    var factory = provider.GetRequiredService<IServiceScopeFactory>();
    var ran = new List<string>();

    await using (var heavy = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, cancellationToken)) {
      await Assert.That(heavy.OnLane).IsTrue();
      var context = new MaintenanceRunContext {
        Services = heavy.ServiceProvider,
        Trigger = MaintenanceRunTrigger.FirstAfterStart,
        Admission = MaintenanceRunAdmission.Ungated,
        StartedAt = DateTimeOffset.UtcNow,
        Pass = 1,
        Interval = TimeSpan.FromMinutes(5),
        CancellationToken = cancellationToken,
      };
      foreach (var step in heavy.ServiceProvider.GetServices<IMaintenanceStep>()) {
        try {
          await step.RunAsync(context);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
          // A step's own failure is its business; what it opened is the guard's.
        }
        ran.Add(step.Name);
      }
      _ = await heavy.ServiceProvider.GetRequiredService<IWorkCoordinator>().PerformMaintenanceAsync(cancellationToken);
    }
    await using (var light = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      _ = await light.ServiceProvider.GetRequiredService<IWorkCoordinator>().AdvanceIntegrityCheckpointAsync(cancellationToken);
    }

    var names = await _backendNamesAsync(cancellationToken);
    await Assert.That(ran).Contains("unsequenced-digest-compaction");
    await Assert.That(ran).Contains("index-statistics");
    await Assert.That(names.Where(n => n == POOLED_NAME)).IsEmpty()
      .Because($"a maintenance step or role-gated worker opened a pooled connection; backends seen: {string.Join(", ", names)}");
    await Assert.That(names.Where(n => !_isLane(instanceId, n))).IsEmpty()
      .Because($"every connection a lane cycle opens is one of the instance's named lanes; backends seen: {string.Join(", ", names)}");
  }

  /// <summary>
  /// The starvation test: a heavy step holds the one heavy slot, blocked in the database, and a second heavy borrower
  /// queues behind it; the checkpoint publish's database step (advancing the integrity checkpoint) still runs on the
  /// light slot and completes while the heavy step is held. The waits are on the database's own lock state and on the
  /// tasks themselves, never on time.
  /// </summary>
  [Test]
  public async Task AHeavyStepHoldingTheHeavySlot_DoesNotDelayACheckpointOnTheLightSlotAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);
    var factory = provider.GetRequiredService<IServiceScopeFactory>();
    const long LOCK = 2910;
    await using var gate = await _openReporterAsync(cancellationToken);
    await _executeAsync(gate, $"SELECT pg_advisory_lock({LOCK})", cancellationToken);

    var heavy = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, cancellationToken);
    var heavyContext = heavy.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
    var heavyStep = heavyContext.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_lock({LOCK}); SELECT pg_advisory_unlock({LOCK});", cancellationToken);
    await _waitForLockWaiterAsync(gate, LOCK, cancellationToken);
    var queuedHeavy = MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Heavy, cancellationToken).AsTask();

    string lightName;
    await using (var light = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      _ = await light.ServiceProvider.GetRequiredService<IWorkCoordinator>().AdvanceIntegrityCheckpointAsync(cancellationToken);
      lightName = light.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection is NpgsqlConnection c
        ? new NpgsqlConnectionStringBuilder(c.ConnectionString).ApplicationName!
        : string.Empty;
    }

    await Assert.That(heavyStep.IsCompleted).IsFalse().Because("the heavy step is still held in the database");
    await Assert.That(queuedHeavy.IsCompleted).IsFalse().Because("the one heavy slot is taken, and the light slot is never a heavy one");
    await Assert.That(lightName).IsEqualTo(ConnectionLaneNames.MaintenanceSlot(instanceId, MaintenanceLane.LIGHT_SLOT));

    await _executeAsync(gate, $"SELECT pg_advisory_unlock({LOCK})", cancellationToken);
    _ = await heavyStep;
    await heavy.DisposeAsync();
    await (await queuedHeavy).DisposeAsync();
  }

  /// <summary>
  /// The lane is the role holder's alone: with the maintainer's turn gone, an idle slot's backend closes at once, a
  /// borrowed one closes as it comes back, and the next borrow on the turn opens a fresh one.
  /// </summary>
  [Test]
  public async Task OnRoleLoss_IdleSlotsCloseAtOnce_BorrowedOnesOnReturn_AndTheNextTurnReopensAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var lane = MaintenanceLane.Create(ConnectionString, instanceId, new ConnectionLaneOptions(), NullLogger.Instance, TimeProvider.System);
    var idle = await lane.AcquireAsync(MaintenanceLaneSlot.Light, cancellationToken);
    _ = await idle.OpenAsync(cancellationToken);
    await idle.DisposeAsync();
    var borrowed = await lane.AcquireAsync(MaintenanceLaneSlot.Heavy, cancellationToken);
    _ = await borrowed.OpenAsync(cancellationToken);
    await Assert.That(await _laneNamesAsync(instanceId, cancellationToken)).IsEquivalentTo([
      ConnectionLaneNames.MaintenanceSlot(instanceId, 1), ConnectionLaneNames.MaintenanceSlot(instanceId, 2)]);

    lane.ReleaseOnRoleLoss();
    await _waitForLaneNamesAsync(instanceId, 1, cancellationToken);
    await Assert.That(await _laneNamesAsync(instanceId, cancellationToken)).IsEquivalentTo([ConnectionLaneNames.MaintenanceSlot(instanceId, 2)]);
    await borrowed.DisposeAsync();
    await _waitForLaneNamesAsync(instanceId, 0, cancellationToken);

    var next = await lane.AcquireAsync(MaintenanceLaneSlot.Light, cancellationToken);
    _ = await next.OpenAsync(cancellationToken);
    await Assert.That(await _laneNamesAsync(instanceId, cancellationToken)).IsEquivalentTo([ConnectionLaneNames.MaintenanceSlot(instanceId, 1)]);
    await next.DisposeAsync();
  }

  // ===== Helpers =====

  private ServiceProvider _host(Guid instanceId) {
    var services = new ServiceCollection();
    services.AddLogging();
    var pooled = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = POOLED_NAME }.ConnectionString;
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["ConnectionStrings:db"] = pooled,
    }).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    return services.BuildServiceProvider();
  }

  private static bool _isLane(Guid instanceId, string name) =>
    name.StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId), StringComparison.Ordinal)
    || name == ConnectionLaneNames.Signal(instanceId)
    || name == ConnectionLaneNames.Coordination(instanceId)
    || name == ConnectionLaneNames.Probe(instanceId);

  private async Task<NpgsqlConnection> _openReporterAsync(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) {
      ApplicationName = REPORTER_NAME,
      Pooling = false,
    }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  private static async Task _executeAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(sql, connection);
    _ = await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  // Every backend of this test's database but the reporter's own.
  private async Task<List<string>> _backendNamesAsync(CancellationToken cancellationToken) {
    await using var reporter = await _openReporterAsync(cancellationToken);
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

  private async Task<List<string>> _laneNamesAsync(Guid instanceId, CancellationToken cancellationToken) =>
    [.. (await _backendNamesAsync(cancellationToken)).Where(n => n.StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instanceId), StringComparison.Ordinal))];

  // A closed backend leaves pg_stat_activity once the server reads the client's terminate message: the wait is on that
  // transition (bounded by the test's own timeout), never on a delay.
  private async Task _waitForLaneNamesAsync(Guid instanceId, int count, CancellationToken cancellationToken) {
    while ((await _laneNamesAsync(instanceId, cancellationToken)).Count != count) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  private static async Task _waitForLockWaiterAsync(NpgsqlConnection reporter, long key, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand(
      "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objid::bigint = @key", reporter);
    cmd.Parameters.AddWithValue(nameof(key), (long)(uint)key);
    while ((long)(await cmd.ExecuteScalarAsync(cancellationToken))! == 0) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }
}
