// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Dapper.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Parity guard (#2559): both Postgres drivers register the shared coordination alike: role assignment (the elector,
/// the duty holder loop, its owed-work store) and the elected partition assigner (its store, the claimers' cached
/// assignment, its subscription and its worker). The pieces are read from the shared registration itself, so a piece
/// added there is checked on both drivers without editing this test, and a driver that stops calling it fails here.
/// Composition only: nothing starts and nothing connects. The behavior side of the same guard, the messaging data plane
/// run on both drivers' coordinators against a database and compared step for step (#3399), is
/// <see cref="DriverDataPlaneParityTests"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PostgresCoordinationRegistration.cs</code-under-test>
[Category("Shard3")]
public class DriverCoordinationParityTests {
  private const string DAPPER_CONNECTION = "Host=localhost;Database=parity";
  private static readonly KeyValuePair<string, string>[] _noPerspectives = [];

  /// <summary>The EF Core driver's coordination, as its registration calls it (the Postgres notifications).</summary>
  private static ServiceCollection _efCore() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider, ServiceInstanceProvider>();
    services.AddSingleton<IWorkNotificationListener, NoOpWorkNotificationListener>();
    services.AddSingleton<ISchemaReadyGate>(SchemaReadyGate.AlreadyReady());
    services.AddWhizbangPostgresNotifications();
    return services;
  }

  private static ServiceCollection _dapper() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangPostgres(DAPPER_CONNECTION, new JsonSerializerOptions(), initializeSchema: false, _noPerspectives);
    return services;
  }

  /// <summary>What a registration is, without building it: the service, the implementation when one is named, the lifetime.</summary>
  private static string _signature(ServiceDescriptor d) {
    var implementation = d.ImplementationType?.FullName
      ?? d.ImplementationInstance?.GetType().FullName
      ?? "factory";
    return $"{d.ServiceType.FullName} <- {implementation} ({d.Lifetime})";
  }

  /// <summary>
  /// The shared coordination's registrations, less the defaults it adds for a driver registered without the core (a
  /// null signal bus, a null connection mode), which a driver legitimately displaces with its own.
  /// </summary>
  private static List<string> _sharedPieces() => [.. new ServiceCollection().AddWhizbangPostgresCoordination()
    .Where(d => d.ImplementationInstance is not INullDefault)
    .Select(_signature)];

  private static List<string> _missingFrom(IServiceCollection driver) {
    // A multiset: each shared registration is matched against one of the driver's, so a piece the shared method adds
    // twice must be there twice.
    var remaining = driver.Select(_signature).ToList();
    return [.. _sharedPieces().Where(piece => !remaining.Remove(piece))];
  }

  [Test]
  public async Task EveryPieceOfTheSharedCoordination_IsRegisteredAlikeByBothDriversAsync() {
    await Assert.That(_sharedPieces().Count).IsGreaterThan(10)
      .Because("a positive control: the shared registration holds the elector, the duty loop and the assigner");
    await Assert.That(_missingFrom(_efCore())).IsEmpty().Because("the EF Core driver registers the shared coordination");
    await Assert.That(_missingFrom(_dapper())).IsEmpty().Because("the Dapper driver registers the shared coordination");
  }

  /// <summary>
  /// A registration with what its factory builds named too, so two hosted workers registered by factory are told
  /// apart (a hosted service's wrapper names its worker).
  /// </summary>
  private static string _builtSignature(ServiceDescriptor d) {
    // A keyed registration keeps its type, instance and factory in the keyed members; the plain ones throw for it.
    var implementation = d.IsKeyedService
      ? d.KeyedImplementationType?.FullName
        ?? d.KeyedImplementationInstance?.GetType().FullName
        ?? d.KeyedImplementationFactory!.GetType().GenericTypeArguments[^1].FullName
      : d.ImplementationType?.FullName
        ?? d.ImplementationInstance?.GetType().FullName
        ?? d.ImplementationFactory!.GetType().GenericTypeArguments[^1].FullName;
    return $"{d.ServiceType.FullName} [{(d.IsKeyedService ? d.ServiceKey : null)}] <- {implementation} ({d.Lifetime})";
  }

  /// <summary>
  /// What the Postgres notifications register over a null default, which the Dapper driver registers itself over its
  /// own connection string before it registers the notifications. Each is a service the driver still registers; only
  /// how it is built differs.
  /// </summary>
  private static readonly HashSet<Type> _registeredByTheDriverItself = [
    typeof(Whizbang.Core.MultiStream.IMultiStreamCommandStore),
  ];

  /// <summary>
  /// #3399: everything the Postgres notifications register (the temporal engine among it: the schedule worker, manager,
  /// claimer, occurrence store, due-schedule poll source, occurrence publish gate and saga deadline scheduler), the
  /// Dapper driver's registration registers too. The pieces are read from the notifications' registration itself, so a
  /// piece added there is checked on the Dapper driver without editing this test, and a driver that stops registering
  /// the notifications fails here.
  /// </summary>
  [Test]
  public async Task EveryPieceOfThePostgresNotifications_IsRegisteredByTheDapperDriverAsync() {
    var pieces = new ServiceCollection().AddWhizbangPostgresNotifications()
      .Where(d => d.ImplementationInstance is not INullDefault && !_registeredByTheDriverItself.Contains(d.ServiceType))
      .Select(_builtSignature).ToList();
    var dapper = _dapper();
    var remaining = dapper.Select(_builtSignature).ToList();
    var missing = pieces.Where(piece => !remaining.Remove(piece)).ToList();

    await Assert.That(pieces).Contains(
        $"{typeof(IHostedService).FullName} [] <- {typeof(StartupStageGatedService<Whizbang.Core.Temporal.ScheduleWorker>).FullName} (Singleton)")
      .Because("a positive control: the notifications host the schedule worker");
    await Assert.That(pieces).Contains(
        $"{typeof(Whizbang.Core.Temporal.IScheduleManager).FullName} [] <- {typeof(PgScheduleManager).FullName} (Singleton)")
      .Because("a positive control: the notifications register the schedule manager");
    await Assert.That(missing).IsEmpty().Because("the Dapper driver registers the Postgres notifications, as the EF Core driver does");
    await Assert.That(dapper.Select(d => d.ServiceType)).Contains(typeof(Whizbang.Core.MultiStream.IMultiStreamCommandStore))
      .Because("what the driver registers itself is still registered");
  }

  [Test]
  public async Task BothDrivers_ResolveTheSameElectorDutyLoopAndAssignerAsync() {
    await using var efCore = _efCore().BuildServiceProvider();
    await using var dapper = _dapper().BuildServiceProvider();

    foreach (var (driver, provider) in new (string, ServiceProvider)[] { ("EF Core", efCore), ("Dapper", dapper) }) {
      await Assert.That(provider.GetRequiredService<IDutyElector>()).IsSameReferenceAs(provider.GetRequiredService<PgRoleElector>())
        .Because($"{driver} elects its exclusive duties");
      await Assert.That(provider.GetRequiredService<IPartitionAssignmentSource>())
        .IsSameReferenceAs(provider.GetRequiredService<PartitionAssignmentCache>())
        .Because($"{driver}'s claims present the published assignment");
      var hosted = provider.GetServices<IHostedService>().ToList();
      await Assert.That(hosted.OfType<StartupStageGatedService<PartitionAssignerWorker>>().Count()).IsEqualTo(1)
        .Because($"{driver} runs the elected assigner");
      await Assert.That(hosted.OfType<StartupStageGatedService<DutyHolderWorker>>().Count()).IsEqualTo(1)
        .Because($"{driver} runs the duty holder loop");
      var roles = provider.GetRequiredService<IOptions<RoleAssignmentOptions>>().Value;
      await Assert.That(roles.Manages(PartitionAssignerOptions.ROLE)).IsTrue();
      await Assert.That(roles.Manages(StartupDuties.MAINTAINER)).IsTrue();
    }
  }

  /// <summary>
  /// #2561: both drivers run the one shared migrator election (<c>MigratorElection</c>), which resolves the elector,
  /// this instance's identity and the migrator's lease from the host. Each driver's container answers all three alike,
  /// so an election is held on either driver: neither falls back to migrating every instance in turn for want of one.
  /// </summary>
  [Test]
  public async Task BothDrivers_ResolveWhatTheMigratorElectionNeedsAsync() {
    await using var efCore = _efCore().BuildServiceProvider();
    await using var dapper = _dapper().BuildServiceProvider();

    foreach (var (driver, provider) in new (string, ServiceProvider)[] { ("EF Core", efCore), ("Dapper", dapper) }) {
      await Assert.That(provider.GetService<IDutyElector>()).IsSameReferenceAs(provider.GetRequiredService<PgRoleElector>())
        .Because($"{driver} votes for the migrator duty through the shared elector");
      await Assert.That(provider.GetService<IServiceInstanceProvider>()).IsNotNull()
        .Because($"{driver} registers this instance before it votes");
      var roles = provider.GetRequiredService<IOptions<RoleAssignmentOptions>>().Value;
      await Assert.That(roles.Manages(StartupDuties.MIGRATOR)).IsTrue()
        .Because($"{driver} holds the migrator duty as a role assignment, which a waiter watches");
      await Assert.That(roles.LeaseFor(StartupDuties.MIGRATOR))
        .IsEqualTo(new RoleAssignmentOptions().LeaseFor(StartupDuties.MIGRATOR))
        .Because($"{driver} holds the migrator to the same lease");
    }
  }
}
