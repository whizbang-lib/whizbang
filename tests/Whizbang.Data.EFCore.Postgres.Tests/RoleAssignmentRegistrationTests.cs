// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Role assignment is the Postgres driver's default (#966 phase 3): the driver registers the role
/// elector unless the host registered its own, keeps the session-lock elector as its delegate for
/// every duty it does not manage, holds the commit-order stamper's leadership as a role, binds the
/// options from configuration, and releases held roles when the host stops.
/// <c>AddWhizbangRoleAssignment()</c> tunes it in code, before or after the driver. Composed
/// through the real driver against the real container.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/RoleAssignmentServiceCollectionExtensions.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class RoleAssignmentRegistrationTests : EFCoreTestBase {
  private sealed class Pod : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "role-reg-svc";
    public string HostName => "role-reg-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() {
      InstanceId = InstanceId,
      ServiceName = ServiceName,
      HostName = HostName,
      ProcessId = ProcessId,
    };
  }

  private sealed class Step(string name, string capability) : IStartupStep {
    public StartupStepDescriptor Descriptor { get; } = new() { Name = name, RequiredCapability = capability };
    public ValueTask<StartupStepReport> ExecuteAsync(CancellationToken cancellationToken) =>
      ValueTask.FromResult(new StartupStepReport(StartupStepOutcome.Completed));
  }

  private async Task<(ServiceCollection Services, ServiceProvider Provider)> _composeAsync(Pod pod, NpgsqlDataSource dataSource, bool roleAssignmentFirst, CancellationToken ct) {
    await using (var ctx = CreateDbContext()) {
      var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(pod.InstanceId, pod.ServiceName, pod.HostName, 1), ct);
    }
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    services.AddSingleton<IServiceInstanceProvider>(pod);
    services.AddSingleton<IStartupStep>(new Step("Rewrite", StartupDuties.MAINTAINER));
    services.AddSingleton<IStartupStep>(new Step("Everywhere", StartupCapabilities.EVERY_INSTANCE));
    // #2594: a host's own duty is declared once; the elector refuses one nothing declared.
    services.AddWhizbangRole("host-duty", RoleKind.Episodic);
    if (roleAssignmentFirst) {
      services.AddWhizbangRoleAssignment(o => o.CooldownAfterLapse = TimeSpan.FromSeconds(15));
    }
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<WorkCoordinationDbContext>(o => o.UseNpgsql(dataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    if (!roleAssignmentFirst) {
      services.AddWhizbangRoleAssignment(o => o.CooldownAfterLapse = TimeSpan.FromSeconds(15));
      services.AddWhizbangRoleAssignment();
    }
    return (services, services.BuildServiceProvider());
  }

  [Test]
  [Timeout(120000)]
  [Arguments(true)]
  [Arguments(false)]
  public async Task AddWhizbangRoleAssignment_ReplacesTheElector_AndHoldsTheMigratorByAssignmentAsync(
      bool roleAssignmentFirst, CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var (services, provider) = await _composeAsync(pod, dataSource, roleAssignmentFirst, cancellationToken);
    await using var _ = provider;

    var elector = provider.GetRequiredService<IDutyElector>();
    await Assert.That(elector).IsTypeOf<PgRoleElector>();

    var maintainer = await elector.TryAcquireAsync(StartupDuties.MAINTAINER, cancellationToken);
    await Assert.That(maintainer.Grant).IsNotNull()
      .Because($"the maintainer is held by assignment. Refusal: {maintainer.Refusal} — {maintainer.Detail}");
    await Assert.That(maintainer.Grant!.Epoch).IsEqualTo(1L);

    var migrator = await elector.TryAcquireAsync(StartupDuties.MIGRATOR, cancellationToken);
    await Assert.That(migrator.Grant).IsNotNull();
    await Assert.That(migrator.Grant!.Epoch).IsEqualTo(1L).Because("the migrator is held by assignment too (#966 phase 4)");
    await migrator.Grant.DisposeAsync();
    var stamper = await elector.TryAcquireAsync(Whizbang.Core.Notifications.CommitOrderStamperOptions.ROLE, cancellationToken);
    await Assert.That(stamper.Grant!.Epoch).IsEqualTo(1L).Because("the stamper's leadership is a role");
    var assigner = await elector.TryAcquireAsync(Whizbang.Core.Workers.PartitionAssignerOptions.ROLE, cancellationToken);
    await Assert.That(assigner.Grant!.Epoch).IsEqualTo(1L).Because("the partition assigner is a role too (#1254)");
    var unmanaged = await elector.TryAcquireAsync("host-duty", cancellationToken);
    await Assert.That(unmanaged.Grant!.Epoch).IsEqualTo(1L).Because("#2044: every duty is a role assignment, a host's own too");
    var undeclared = await elector.TryAcquireAsync("undeclared-duty", cancellationToken);
    await Assert.That(undeclared.Refusal).IsEqualTo(DutyRefusal.Refused)
      .Because("#2594: the registered elector votes from the one catalog, and nothing declared this duty");
    await unmanaged.Grant.DisposeAsync();

    await Assert.That(provider.GetServices<Whizbang.Core.RunControl.IReleasesHeldRoles>().Single()).IsSameReferenceAs(elector);
    await Assert.That(provider.GetRequiredService<IRoleAssignmentReader>()).IsSameReferenceAs(elector);
    await Assert.That(provider.GetRequiredService<IPendingDutyWorkStore>()).IsTypeOf<PgPendingDutyWorkStore>();
    // Registered through a factory (it reads through a deferred reader), so the descriptor names the type by
    // the factory's return type rather than ImplementationType.
    await Assert.That(services.Count(d => d.ServiceType == typeof(Whizbang.Core.Health.IWhizbangHealthSource)
        && d.ImplementationFactory?.Method.ReturnType == typeof(Whizbang.Core.Health.RoleAssignmentHealthSource))).IsEqualTo(1);
    var health = ActivatorUtilities.CreateInstance<Whizbang.Core.Health.RoleAssignmentHealthSource>(provider);
    await Assert.That((await health.ReportAsync(cancellationToken)).State).IsEqualTo(Whizbang.Core.Health.ComponentState.Operational)
      .Because("this instance holds the maintainer, stamper and assigner roles right now, and the migrator is idle between migrations");
    await stamper.Grant.DisposeAsync();
    await assigner.Grant.DisposeAsync();
    var holder = provider.GetRequiredService<DutyHolderWorker>();
    await Assert.That(holder.Roles).IsEquivalentTo([StartupDuties.MAINTAINER])
      .Because("a duty-bound startup step becomes owed work for its role; an every-instance step does not");
    await Assert.That(services.Count(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory is not null
        && d.Lifetime == ServiceLifetime.Singleton)).IsGreaterThan(0);
    // #2045: roles are released by the one run-control path, not by a hosted service of their own on stop.
    await Assert.That(services.Any(d => d.ServiceType == typeof(IHostedService)
        && d.ImplementationType?.Name == "DutyShutdownReleaseService")).IsFalse();
    await provider.GetServices<Whizbang.Core.RunControl.IReleasesHeldRoles>().Single().ReleaseAllAsync(cancellationToken);
    await Assert.That(await maintainer.Grant.VerifyStillHeldAsync(cancellationToken)).IsFalse()
      .Because("the run-control path's role step released the role");
  }

  [Test]
  [Timeout(120000)]
  public async Task AddWhizbangRoleAssignment_RunsTheHolderLoopAsAHostedService_TheSameInstanceAsync(
      CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var (services, provider) = await _composeAsync(pod, dataSource, roleAssignmentFirst: true, cancellationToken);
    await using var owned = provider;

    var holder = provider.GetRequiredService<DutyHolderWorker>();
    // The hosted-service factory that starts the holder loop, invoked as the host would invoke it. Resolving every
    // hosted service instead would construct the rest of the fixture's workers, which it does not wire up. The loop
    // starts at Coordinate (#1636), so the factory returns the wrapper that waits for that stage.
    var hosted = services
      .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory is not null
        && d.ImplementationFactory.GetType().GenericTypeArguments[^1] == typeof(StartupStageGatedService<DutyHolderWorker>))
      .Select(d => (StartupStageGatedService<DutyHolderWorker>)d.ImplementationFactory!(provider))
      .ToList();

    await Assert.That(hosted).Count().IsEqualTo(1)
      .Because("the host starts the holder loop once");
    await Assert.That(hosted[0].Inner).IsSameReferenceAs(holder)
      .Because("the loop the host runs is the singleton the status and owed-work paths talk to, not a second copy");
    await Assert.That(hosted[0].Stage).IsEqualTo(StartupStage.Coordinate);
  }

  [Test]
  public async Task AddWhizbangRoleAssignment_RefusesANullCollectionAsync() {
    await Assert.That(() => RoleAssignmentServiceCollectionExtensions.AddWhizbangRoleAssignment(null!))
      .Throws<ArgumentNullException>();
  }

  private sealed class HostElector : IDutyElector {
    public Task<DutyAttempt> TryAcquireAsync(string duty, CancellationToken cancellationToken) =>
      Task.FromResult(DutyAttempt.Lost(DutyRefusal.Contended, "the host decides"));
  }

  private static ServiceCollection _driverOnly(Pod pod, NpgsqlDataSource dataSource, IDictionary<string, string?>? settings = null, Action<IServiceCollection>? before = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build());
    services.AddSingleton<IServiceInstanceProvider>(pod);
    before?.Invoke(services);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<WorkCoordinationDbContext>(o => o.UseNpgsql(dataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
    _ = new WhizbangPerspectiveBuilder(services).WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    return services;
  }

  /// <summary>
  /// #2935: the registered <c>roles</c> health component keeps a read for the configured observe interval on the host's
  /// clock, so a probe every few seconds does not read every role's assignment each time. Roles released right after a
  /// read are reported once the interval has passed, not before.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task TheRegisteredRolesHealthComponent_KeepsARead_ForTheConfiguredObserveInterval_OnTheHostsClockAsync(
      CancellationToken cancellationToken) {
    var pod = new Pod();
    var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    await using (var ctx = CreateDbContext()) {
      var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(pod.InstanceId, pod.ServiceName, pod.HostName, 1), cancellationToken);
    }
    var settings = new Dictionary<string, string?> { ["Whizbang:Database:InstanceAssignment:ObserveInterval"] = "00:01:00" };
    var services = _driverOnly(pod, dataSource, settings, before: s => s.AddSingleton<TimeProvider>(time));
    await using var provider = services.BuildServiceProvider();
    var elector = provider.GetRequiredService<IDutyElector>();
    var options = provider.GetRequiredService<IOptions<RoleAssignmentOptions>>().Value;
    var grants = new List<IDutyGrant>();
    foreach (var role in options.Roles.Where(r => options.Manages(r) && !options.IsEpisodic(r))) {
      var attempt = await elector.TryAcquireAsync(role, cancellationToken);
      await Assert.That(attempt.Grant).IsNotNull().Because($"precondition: this instance takes '{role}' ({attempt.Detail})");
      grants.Add(attempt.Grant!);
    }
    // The registered factory, invoked as the host would; resolving every health source would build ones this fixture does
    // not wire up.
    var health = (Whizbang.Core.Health.RoleAssignmentHealthSource)services
      .Single(d => d.ServiceType == typeof(Whizbang.Core.Health.IWhizbangHealthSource)
        && d.ImplementationFactory?.Method.ReturnType == typeof(Whizbang.Core.Health.RoleAssignmentHealthSource))
      .ImplementationFactory!(provider);

    var held = await health.ReportAsync(cancellationToken);
    await provider.GetServices<Whizbang.Core.RunControl.IReleasesHeldRoles>().Single().ReleaseAllAsync(cancellationToken);
    time.Advance(TimeSpan.FromSeconds(59));
    var kept = await health.ReportAsync(cancellationToken);
    time.Advance(TimeSpan.FromSeconds(1));
    var reread = await health.ReportAsync(cancellationToken);

    await Assert.That(held.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Operational)
      .Because($"precondition: this instance holds every standing role ({held.Detail})");
    await Assert.That(kept.Detail).IsEqualTo(held.Detail)
      .Because("inside the configured interval (one minute) the probe reports the kept read, not a new one");
    await Assert.That(reread.State).IsEqualTo(Whizbang.Core.Health.ComponentState.Degraded)
      .Because($"after the interval the probe reads again and sees the released roles ({reread.Detail})");
    GC.KeepAlive(grants);
  }

  [Test]
  [Timeout(120000)]
  public async Task TheDriver_HoldsDutiesByAssignment_WithoutAnExplicitCall_AndTheStamperIsARoleAsync(CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    await using var provider = _driverOnly(pod, dataSource).BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IDutyElector>()).IsTypeOf<PgRoleElector>();
    var options = provider.GetRequiredService<IOptions<RoleAssignmentOptions>>().Value;
    await Assert.That(options.Roles).Contains(Whizbang.Core.Notifications.CommitOrderStamperOptions.ROLE);
    await Assert.That(_driverOnly(pod, dataSource).Any(d => d.ServiceType.Name == "PgDutyElector")).IsFalse();
  }

  /// <summary>
  /// The framework's null elector registered as an instance is still a null default, not a host's own
  /// elector, so the driver replaces it with the role elector exactly as it replaces a type registration.
  /// </summary>
  [Test]
  [Timeout(120000)]
  public async Task TheDriver_ReplacesANullElectorRegisteredAsAnInstanceAsync(CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var services = _driverOnly(pod, dataSource, before: s => s.AddSingleton<IDutyElector>(NullDutyElector.Instance));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IDutyElector>()).IsTypeOf<PgRoleElector>();
  }

  [Test]
  [Timeout(120000)]
  public async Task TheDriver_LeavesAHostsOwnElector_AndRegistersNoRoleElectorAsync(CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var services = _driverOnly(pod, dataSource, before: s => s.AddSingleton<IDutyElector, HostElector>());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IDutyElector>()).IsTypeOf<HostElector>();
    await Assert.That(services.Any(d => d.ServiceType == typeof(PgRoleElector))).IsFalse();
  }

  [Test]
  [Timeout(120000)]
  public async Task TheOptions_BindFromConfiguration_AndADisabledStamperIsNoRoleAsync(CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var dataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var settings = new Dictionary<string, string?> {
      // #2044: removed keys. Neither turns duties back over to a session lock: every duty is a role assignment.
      ["Whizbang:Database:RoleAssignment:Enabled"] = "false",
      ["Whizbang:Database:RoleAssignment:HoldLegacySessionLock"] = "true",
      ["Whizbang:Database:RoleAssignment:RenewInterval"] = "00:00:02",
      ["Whizbang:Database:RoleAssignment:MissedRenewalsBeforeLapse"] = "4",
      ["Whizbang:Database:RoleAssignment:CooldownAfterLapse"] = "00:00:20",
      ["Whizbang:Database:RoleAssignment:OwedWorkRetryBase"] = "00:01:00",
      ["Whizbang:Database:RoleAssignment:ProgressWindow"] = "00:00:45",
      ["Whizbang:Database:RoleAssignment:MigratorStallLimit"] = "00:30:00",
      ["Whizbang:Database:Stamper:DisableStamper"] = "true",
    };
    await using var provider = _driverOnly(pod, dataSource, settings).BuildServiceProvider();
    await using (var ctx = CreateDbContext()) {
      var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(pod.InstanceId, pod.ServiceName, pod.HostName, 1), cancellationToken);
    }

    var options = provider.GetRequiredService<IOptions<RoleAssignmentOptions>>().Value;
    await Assert.That(options.RenewInterval).IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(options.MissedRenewalsBeforeLapse).IsEqualTo(4);
    await Assert.That(options.CooldownAfterLapse).IsEqualTo(TimeSpan.FromSeconds(20));
    await Assert.That(options.OwedWorkRetryBase).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(options.ProgressWindow).IsEqualTo(TimeSpan.FromSeconds(45))
      .Because("an operator tunes how long a connected but stuck holder keeps its role without a code change (#2140)");
    await Assert.That(options.MigratorStallLimit).IsEqualTo(TimeSpan.FromMinutes(30))
      .Because("and how long a migrator may report no progress before its role lapses (#2165)");
    await Assert.That(options.Roles).DoesNotContain(Whizbang.Core.Notifications.CommitOrderStamperOptions.ROLE)
      .Because("a disabled stamper has no leader to elect");
    await Assert.That(options.Manages(StartupDuties.MAINTAINER)).IsTrue()
      .Because("the removed Enabled key turns nothing off");
    var elector = provider.GetRequiredService<IDutyElector>();
    var attempt = await elector.TryAcquireAsync(StartupDuties.MAINTAINER, cancellationToken);
    await using var grant = attempt.Grant;
    await Assert.That(grant?.Epoch).IsEqualTo(1L)
      .Because($"the duty is held in the role table, with an epoch. Refusal: {attempt.Refusal} ({attempt.Detail})");
  }
}
