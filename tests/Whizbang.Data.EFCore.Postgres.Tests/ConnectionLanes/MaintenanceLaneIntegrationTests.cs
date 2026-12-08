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
  private const string INIT_NAME = "lane-guard-init";

  // The steps that still reach the database through a singleton built on the pooled data source, each with its reason.
  // The list only shrinks: an entry that no longer opens a pooled connection fails the guard.
  private static readonly Dictionary<string, string> _pooledByDesignForNow = new(StringComparer.Ordinal) {
    ["stream-disposition"] = "IStreamDispositionLedger is a singleton over the registered archive connection; a singleton needs an ambient lane connection (#2910 follow-up)",
    ["received-stream-resequence"] = "a singleton step over IReceivedStreamResequencer, a singleton over the pooled data source; same follow-up",
  };

  [Test]
  public async Task TheDriver_RegistersTheLane_FromTheMaintenanceRole_AndBindsItsContextAsync() {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId);

    var lane = provider.GetService<IMaintenanceLane>();

    await Assert.That(lane).IsTypeOf<MaintenanceLane>();
    await Assert.That(lane!.IsAvailable).IsTrue();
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

    await Assert.That(provider.GetRequiredService<IMaintenanceLane>().IsAvailable).IsFalse();
    await using var scope = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(scope.OnLane).IsFalse();
  }

  /// <summary>
  /// The guard: every maintenance step the driver registers runs in a heavy lane scope, as the maintenance worker runs
  /// them, and the light and heavy role-gated workers' coordinator calls run in theirs. Afterwards no backend of this
  /// database carries the pooled path's name: a step or worker that opened its own pooled connection, or a context the
  /// lane did not bind, would have left one idle in the pool.
  /// </summary>
  /// <remarks>
  /// With a schema-initialization string configured, the steps that need the owner role (DDL, <c>ANALYZE</c>) open it
  /// as their own connection, by design: a different credential, never the pooled path. Its name is allowed.
  /// </remarks>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task EveryMaintenanceStep_AndTheRoleGatedWorkersCoordinator_OpenNothingOutsideTheLaneAsync(bool withInitString, CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _host(instanceId, withInitString);
    var factory = provider.GetRequiredService<IServiceScopeFactory>();
    var ran = new List<string>();
    var failures = new List<string>();
    var offenders = new List<string>();
    var pooled = provider.GetRequiredService<NpgsqlDataSource>();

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
          // A step that cannot run on the lane's connection (a type it cannot map, a context it cannot use) fails here.
          failures.Add($"{step.Name}: {ex.GetType().Name}: {ex.Message}");
        }
        ran.Add(step.Name);
        // A pooled connection stays idle in its pool after use, so a step that opened one leaves a backend behind. The
        // pool is emptied after each step, so each step is judged on what it opened itself.
        if ((await _backendNamesAsync(cancellationToken)).Contains(POOLED_NAME)) {
          offenders.Add(step.Name);
          pooled.Clear();
          while ((await _backendNamesAsync(cancellationToken)).Contains(POOLED_NAME)) {
            cancellationToken.ThrowIfCancellationRequested();
          }
        }
      }
      _ = await heavy.ServiceProvider.GetRequiredService<IWorkCoordinator>().PerformMaintenanceAsync(cancellationToken);
    }
    await using (var light = await MaintenanceLaneScope.CreateAsync(factory, MaintenanceLaneSlot.Light, cancellationToken)) {
      _ = await light.ServiceProvider.GetRequiredService<IWorkCoordinator>().AdvanceIntegrityCheckpointAsync(cancellationToken);
    }

    var names = await _backendNamesAsync(cancellationToken);
    await Assert.That(ran).Contains("unsequenced-digest-compaction");
    await Assert.That(ran).Contains("index-statistics");
    await Assert.That(offenders.Where(o => !_pooledByDesignForNow.ContainsKey(o))).IsEmpty()
      .Because($"these steps opened a pooled connection: {string.Join(", ", offenders)}");
    await Assert.That(_pooledByDesignForNow.Keys.Where(k => !offenders.Contains(k))).IsEmpty()
      .Because("a step on the allowlist no longer opens a pooled connection; remove it from the list");
    await Assert.That(failures).IsEmpty().Because($"every step runs on the lane's connection: {string.Join(" | ", failures)}");
    await Assert.That(names.Where(n => n == POOLED_NAME)).IsEmpty()
      .Because($"a maintenance step or role-gated worker opened a pooled connection; backends seen: {string.Join(", ", names)}");
    await Assert.That(names.Where(n => !_isLane(instanceId, n) && n != INIT_NAME)).IsEmpty()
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
    await using var lane = MaintenanceLane.Create(ConnectionString, instanceId, new ConnectionLaneOptions(), NullLogger.Instance, new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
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

  /// <summary>
  /// #2910 with #2913: through the driver's own registration, a heavy step's admission lease in a heavy lane scope is the
  /// heavy slot's connection, named <c>whizbang-heavy-&lt;kind&gt;</c> while the step holds it and given back the slot's
  /// name on release, still open; no other connection is opened for it. Outside a lane scope the lease opens its own.
  /// </summary>
  [Test]
  public async Task AHeavyStepsLease_RunsOnTheHeavySlotsConnection_AndReleasingItRestoresTheSlotsNameAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    var kind = "lane-lease-" + instanceId.ToString("N")[..12];
    await using var provider = _host(instanceId, heavyWorkUncapped: true);
    var admission = provider.GetRequiredService<IHeavyWorkAdmission>();

    string held;
    string restored;
    List<string> whileHeld;
    System.Data.ConnectionState state;
    await using (var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken)) {
      var slot = (NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!;
      var lease = await admission.TryAdmitAsync(kind, cancellationToken);
      held = await _sessionNameAsync(slot, cancellationToken);
      whileHeld = await _backendNamesAsync(cancellationToken);
      await lease!.DisposeAsync();
      restored = await _sessionNameAsync(slot, cancellationToken);
      state = slot.State;
    }
    var offLane = await admission.TryAdmitAsync(kind, cancellationToken);
    var offLaneNames = await _backendNamesAsync(cancellationToken);
    await offLane!.DisposeAsync();

    await Assert.That(held).IsEqualTo(PostgresHeavyWorkAdmission.APPLICATION_NAME_PREFIX + kind);
    await Assert.That(whileHeld.Where(n => n.EndsWith(kind, StringComparison.Ordinal))).Count().IsEqualTo(1)
      .Because($"the slot's connection is the lease; backends seen: {string.Join(", ", whileHeld)}");
    await Assert.That(whileHeld.Where(n => n == POOLED_NAME)).IsEmpty();
    await Assert.That(restored).IsEqualTo(ConnectionLaneNames.MaintenanceSlot(instanceId, 2));
    await Assert.That(state).IsEqualTo(System.Data.ConnectionState.Open).Because("the slot owns its connection");
    await Assert.That(offLaneNames.Where(n => n.EndsWith(kind, StringComparison.Ordinal))).Count().IsEqualTo(1)
      .Because("off the lane the lease opens a connection of its own");
  }

  private static async Task<string> _sessionNameAsync(NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("SELECT current_setting('application_name')", connection);
    return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
  }

  // ===== Helpers =====

  private ServiceProvider _host(Guid instanceId, bool withInitString = false, bool heavyWorkUncapped = false) {
    var services = new ServiceCollection();
    services.AddLogging();
    var pooled = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = POOLED_NAME }.ConnectionString;
    var settings = new Dictionary<string, string?> { ["ConnectionStrings:db"] = pooled };
    if (withInitString) {
      settings["ConnectionStrings:db-init"] = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = INIT_NAME }.ConnectionString;
    }
    if (heavyWorkUncapped) {
      // Other cases share the server: the admission must not defer this one for their heavy work.
      settings["Whizbang:HeavyWork:MaxConcurrent"] = "1000";
      settings["Whizbang:HeavyWork:MaxBackendShare"] = "1";
    }
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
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
