// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Whizbang.Core.Notifications;
using Whizbang.Core.Signals;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// The coordination every Postgres driver registers, through this one method so no driver can drift from another
/// (#2559): role assignment (the elector, the duty holder loop and its owed-work store) and the elected partition
/// assigner (its store, the claimers' cached assignment, its subscription and its worker). The published partition
/// assignment is the one source of stream ownership, so every driver runs the assigner.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DriverCoordinationParityTests.cs:EveryPieceOfTheSharedCoordination_IsRegisteredAlikeByBothDriversAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperCoordinationTests.cs:AddWhizbangPostgres_RegistersRoleAssignmentAndTheElectedAssignerAsync</tests>
internal static class PostgresCoordinationRegistration {
  /// <summary>
  /// Registers role assignment and the elected partition assigner, over whatever connection the notification options
  /// resolve. Safe to call more than once.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <returns>The same collection.</returns>
  internal static IServiceCollection AddWhizbangPostgresCoordination(this IServiceCollection services) {
    services.AddOptions<WhizbangNotificationOptions>();
    // The defaults the core registers, for a driver registered without it; each gives way to the real one, in either
    // order: a signal bus, and this instance's connection mode (a driver with an alive-lock registers its own).
    services.TryAddSingleton<ISignalBus>(NullSignalBus.Instance);
    services.TryAddSingleton<IInstanceConnectionModeSource>(NullInstanceConnectionModeSource.Instance);
    services.AddWhizbangRoleAssignmentByDefault();
    services.AddWhizbangPartitionAssigner();
    // #2595: each instance reads, logs and reports its own assignment, on every driver alike.
    services.AddWhizbangInstanceAssignmentMonitor();
    // #2596: the fleet-wide cap on concurrent heavy starts, bound from configuration with a default.
    services.AddWhizbangStartupWorkCap();
    // #2712: the operating state's runtime row and the environment fence's binding, in this database.
    services.TryAddSingleton(static sp => new Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore(
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<WhizbangNotificationOptions>>(),
      sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>() ?? new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
      () => sp.GetService<INotificationConnectionStringFallback>(),
      () => sp.GetService<ICoordinationDataSource>()) {
      // #2910: the database's place is the direct connection's, not the pooler's the coordination lane goes through.
      DirectPlace = () => sp.GetService<IStamperDataSource>(),
    });
    services.TryAddSingleton<Whizbang.Core.OperatingMode.IOperatingStateStore>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>());
    services.TryAddSingleton<Whizbang.Core.OperatingMode.IEnvironmentBindingStore>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>());
    // #2713: the fleet-state view, shared by every instance of the service; it replaces the in-process view whichever
    // registration ran first.
    services.Replace(ServiceDescriptor.Singleton<Whizbang.Core.OperatingMode.Fleet.IOperatingFleetStore>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>()));
    // #2714: the lock tables, and the operating mode's locks over them: a capability on Hold is a holding, a message that
    // needs it is parked on it (as are its stream's later messages), and it returns when the capability does. The
    // inbox worker finds the locks in its scope; they are also a gate, a health source and a hosted service.
    services.TryAddSingleton<Whizbang.Core.Locks.ILockStore>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>());
    services.TryAddSingleton(static sp => new Whizbang.Core.OperatingMode.OperatingModeLocks(
      sp.GetRequiredService<Whizbang.Core.Locks.ILockStore>(),
      sp.GetRequiredService<Whizbang.Core.OperatingMode.IOperatingState>(),
      () => sp.GetService<Whizbang.Core.Observability.IServiceInstanceProvider>()?.InstanceId ?? Guid.Empty,
      () => sp.GetService<ISignalBus>(),
      sp.GetService<TimeProvider>() ?? TimeProvider.System,
      sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Core.OperatingMode.OperatingModeLocks>>()
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<Whizbang.Core.OperatingMode.OperatingModeLocks>.Instance,
      sp.GetService<System.Diagnostics.Metrics.IMeterFactory>()));
    // #1390: the named-lock engine in this database (it replaces the in-process one whichever registration ran first),
    // the timeline its failover check compares, and the engine itself. The operator's surface routes the operating
    // mode's own holdings to it, which refuses to release a capability that still holds (changing the mode does that).
    services.Replace(ServiceDescriptor.Singleton<Whizbang.Core.Locks.INamedLockStore>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>()));
    services.TryAddSingleton<Whizbang.Core.Locks.ILockStoreEpochSource>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>());
    Whizbang.Core.Locks.LockServiceCollectionExtensions.AddWhizbangLocks(services);
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.OperatingMode.IOperatingModeGate, Whizbang.Core.OperatingMode.OperatingModeLocks>(
      static sp => sp.GetRequiredService<Whizbang.Core.OperatingMode.OperatingModeLocks>()));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Health.IWhizbangHealthSource, Whizbang.Core.OperatingMode.OperatingModeLocks>(
      static sp => sp.GetRequiredService<Whizbang.Core.OperatingMode.OperatingModeLocks>()));
    Whizbang.Core.Startup.StartupStageGatedServiceCollectionExtensions.AddHostedServiceAtStage(services, Whizbang.Core.Startup.StartupStage.Coordinate,
      static sp => sp.GetRequiredService<Whizbang.Core.OperatingMode.OperatingModeLocks>());
    // #2714: the dry-run ledger, in this database, in place of the logged one.
    services.TryAddSingleton(static sp => new Whizbang.Data.Postgres.OperatingMode.PgDryRunLedger(
      sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgOperatingStateStore>(),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Data.Postgres.OperatingMode.PgDryRunLedger>>()
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<Whizbang.Data.Postgres.OperatingMode.PgDryRunLedger>.Instance));
    services.Replace(ServiceDescriptor.Singleton<Whizbang.Core.OperatingMode.IDryRunLedger>(
      static sp => sp.GetRequiredService<Whizbang.Data.Postgres.OperatingMode.PgDryRunLedger>()));
    Whizbang.Core.OperatingMode.OperatingModeServiceCollectionExtensions.AddWhizbangOperatingState(services);
    // #2847: the consumer directory in this database (D4); it replaces the in-process store whichever registration ran
    // first, so every instance of the service shares one fleet keep set and one directory.
    services.Replace(ServiceDescriptor.Singleton<Whizbang.Core.Addressing.IConsumerDirectoryStore>(
      static sp => new Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore(
        sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<WhizbangNotificationOptions>>(),
        sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>() ?? new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
        () => sp.GetService<INotificationConnectionStringFallback>(),
        () => sp.GetService<ICoordinationDataSource>())));
    return services;
  }

  /// <summary>
  /// The coordination over a driver's own connection string, for a driver without a notification connection of its
  /// own (Dapper): the string answers when no notification configuration does, as the EF Core driver's context does.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="connectionString">The driver's connection string.</param>
  /// <returns>The same collection.</returns>
  internal static IServiceCollection AddWhizbangPostgresCoordination(this IServiceCollection services, string connectionString) {
    ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
    services.TryAddSingleton<INotificationConnectionStringFallback>(new DriverConnectionStringFallback(connectionString));
    // #2988: what the instance probes to know whether it reaches its datastore.
    services.AddWhizbangDatastoreProbe(_ => () => new Npgsql.NpgsqlConnection(connectionString));
    return services.AddWhizbangPostgresCoordination();
  }

  /// <summary>
  /// Registers what the instance asks to know whether it reaches its datastore (#2988): a session of its own, opened as
  /// the service's work opens one and outside its pool.
  /// </summary>
  /// <param name="services">The service collection.</param>
  /// <param name="template">
  /// Gives the connection whose settings and credentials the session takes, or null when the host has none to give; then
  /// nothing is watched.
  /// </param>
  /// <returns>The same collection.</returns>
  internal static IServiceCollection AddWhizbangDatastoreProbe(
      this IServiceCollection services, Func<IServiceProvider, Func<Npgsql.NpgsqlConnection>?> template) {
    services.TryAddSingleton<Whizbang.Core.OperatingMode.IDatastoreProbe>(sp => template(sp) is { } connection ? _probe(sp, connection) : null!);
    return services;
  }

  private static Whizbang.Data.Postgres.OperatingMode.PostgresDatastoreProbe _probe(IServiceProvider sp, Func<Npgsql.NpgsqlConnection> connection) {
    var instance = sp.GetService<Whizbang.Core.Observability.IServiceInstanceProvider>();
    return new(connection,
      instance is null ? null : ConnectionLaneNames.Datastore(instance.InstanceId),
      sp.GetService<Microsoft.Extensions.Logging.ILogger<Whizbang.Data.Postgres.OperatingMode.PostgresDatastoreProbe>>()
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<Whizbang.Data.Postgres.OperatingMode.PostgresDatastoreProbe>.Instance);
  }
}

/// <summary>A driver's own connection string, as the last resort for the coordination's connections.</summary>
/// <param name="connectionString">The driver's connection string.</param>
/// <docs>fundamentals/work-coordinator/partition-assignment</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperCoordinationTests.cs:AddWhizbangPostgres_RegistersRoleAssignmentAndTheElectedAssignerAsync</tests>
internal sealed class DriverConnectionStringFallback(string connectionString) : INotificationConnectionStringFallback {
  /// <inheritdoc />
  public string? GetConnectionString() => connectionString;
}
