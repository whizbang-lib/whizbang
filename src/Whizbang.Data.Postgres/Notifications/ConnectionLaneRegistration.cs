// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core.Configuration;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// The instance's connection lanes (#2910): the reserved signal lane (<see cref="INotificationDataSource"/>), the
/// coordination lane (<see cref="ICoordinationDataSource"/>), the probe lane (<see cref="IProbeDataSource"/>) and the
/// stamper lane (<see cref="IStamperDataSource"/>), each its own small data source sized by
/// <see cref="ConnectionLaneOptions"/> and named per lane. They replace the single notification pool of eight that every
/// notification component shared.
/// </summary>
/// <remarks>
/// <para>
/// Each lane resolves its connection string through the one resolver with its own role (#2917). The direct lanes read
/// <c>&lt;key&gt;-direct</c> before <c>&lt;key&gt;</c> (the signal lane reads <c>&lt;key&gt;-signal</c> first), and a
/// string given to <see cref="PostgresNotificationsServiceCollectionExtensions.AddWhizbangNotificationDataSource"/>
/// wins over configuration for them. The coordination and probe lanes keep no session, so they take the pooled
/// <c>&lt;key&gt;</c>, a transaction-mode pooler's entry, and the given string only when no <c>&lt;key&gt;</c> is
/// configured; an entry marked <c>Whizbang:Postgres:&lt;name&gt;:TransactionPooler</c> skips the session reset on close
/// (#2347). With no string from those, a lane takes the connection string a driver was registered with in code
/// (the Dapper driver's, #3399), then the first credential-bearing <c>ConnectionStrings</c> entry, and with none it
/// borrows the application's own data source, as the single pool did.
/// </para>
/// <para>
/// The signal lane is never borrowed, evicted, recycled or queued by anything else: only the LISTEN connection, its
/// self-test and the signal sends take <see cref="INotificationDataSource"/>, which a source guard enforces.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTemporalEngineRegistrationTests.cs:ADriverGivenItsStringInCode_KeepsEveryLaneOnItsOwnDatabaseAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTemporalEngineRegistrationTests.cs:TheNotificationConfiguration_StillWinsOverTheDriversStringAsync</tests>
internal static class ConnectionLaneRegistration {
  /// <summary>Registers the lane options and the four lanes. Idempotent; a host's own lane is left in place.</summary>
  /// <param name="services">The service collection.</param>
  internal static void AddConnectionLanes(IServiceCollection services) {
    AddLaneOptions(services);
    services.TryAddSingleton<INotificationDataSource>(sp => {
      var (dataSource, owns) = Build(sp, ConnectionRole.Signal);
      return new NotificationDataSource(dataSource, owns);
    });
    services.TryAddSingleton<ICoordinationDataSource>(sp => {
      var (dataSource, owns) = Build(sp, ConnectionRole.Coordination);
      return new ConnectionLaneDataSource(dataSource, owns);
    });
    services.TryAddSingleton<IProbeDataSource>(sp => {
      var (dataSource, owns) = Build(sp, ConnectionRole.Probe);
      return new ConnectionLaneDataSource(dataSource, owns);
    });
    services.TryAddSingleton<IStamperDataSource>(sp => {
      var (dataSource, owns) = Build(sp, ConnectionRole.Stamper);
      return new ConnectionLaneDataSource(dataSource, owns);
    });
  }

  /// <summary>
  /// Whether a lane goes through the pooled <c>&lt;key&gt;</c>: the coordination and probe lanes, which keep no session.
  /// </summary>
  /// <param name="role">The lane's role.</param>
  /// <returns>True for a lane a transaction-mode pooler serves.</returns>
  internal static bool IsPooledLane(ConnectionRole role) => role is ConnectionRole.Coordination or ConnectionRole.Probe;

  /// <summary>Registers <see cref="ConnectionLaneOptions"/>, bound from <c>Whizbang:ConnectionLanes</c> and validated.</summary>
  /// <param name="services">The service collection.</param>
  internal static void AddLaneOptions(IServiceCollection services) {
    services.AddOptions<ConnectionLaneOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<ConnectionLaneOptions>, ConnectionLaneOptionsBinding>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ConnectionLaneOptions>, ConnectionLaneOptionsValidator>());
  }

  /// <summary>Builds one lane's data source, or borrows the application's, or finds none.</summary>
  /// <param name="sp">The service provider.</param>
  /// <param name="role">
  /// The lane's role: <see cref="ConnectionRole.Signal"/>, <see cref="ConnectionRole.Coordination"/>,
  /// <see cref="ConnectionRole.Probe"/> or <see cref="ConnectionRole.Stamper"/>.
  /// </param>
  /// <returns>The data source and whether the lane owns it.</returns>
  internal static (NpgsqlDataSource? DataSource, bool Owns) Build(IServiceProvider sp, ConnectionRole role) {
    // A host that only called AddWhizbangNotificationDataSource may register no configuration.
    var configuration = sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build();
    var options = sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>().Value;
    var lanes = sp.GetRequiredService<IOptions<ConnectionLaneOptions>>().Value;
    var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Data.Postgres.Notifications") ?? NullLogger.Instance;

    var resolution = _resolve(sp, configuration, options, role, logger);
    var connectionString = resolution.ConnectionString ?? _firstCredentialBearing(configuration);
    if (connectionString is null) {
      // No credential in configuration. Under UseNpgsql(NpgsqlDataSource) the string path cannot work either (Npgsql
      // redacts the password from every ConnectionString surface), but the application's own data source still holds
      // the credentials: borrow it, never disposed here and used as-is. Reported once, by the signal lane.
      var borrowed = sp.GetService<INotificationDataSourceFallback>()?.GetDataSource() ?? sp.GetService<NpgsqlDataSource>();
      if (borrowed is not null && role == ConnectionRole.Signal) {
        NotificationDataSourceDiscoveryLog.ReusingApplicationDataSource(logger);
      }
      return (borrowed, false);
    }

    var builder = new NpgsqlDataSourceBuilder(connectionString);
    // The connection's own timeout key (Whizbang:Postgres:<name>, the entry the string came from) wins over a Command
    // Timeout written in the string.
    if (resolution.ConnectionName is { } timeoutConnection) {
      PostgresCommandTimeouts.Apply(configuration, timeoutConnection, builder.ConnectionStringBuilder);
    }
    // Multi-schema deployments: the lanes issue unqualified table and function SQL that lives in the SERVICE schema.
    _applySearchPath(builder, options, sp);
    var instanceId = sp.GetRequiredService<IServiceInstanceProvider>().InstanceId;
    builder.ConnectionStringBuilder.MaxPoolSize = SizeOf(lanes, role);
    builder.ConnectionStringBuilder.ApplicationName = ApplicationNameOf(instanceId, role);
    // #2347, #2910: a pooled lane on an entry behind a transaction-mode pooler skips the session reset on close and stays
    // open long and warm, as the pooled path does: its client connections hold no backend between transactions, and each
    // new one costs the pooler a login. A direct lane is a server backend and keeps Npgsql's settings.
    if (IsPooledLane(role) && resolution.ConnectionName is { } pooledEntry) {
      PostgresTransactionPooler.Apply(configuration, pooledEntry, builder.ConnectionStringBuilder);
    }
    // The stamper's one connection lives for its tenure: unpooled, so an instance that lost the role holds nothing.
    if (role == ConnectionRole.Stamper) {
      builder.ConnectionStringBuilder.Pooling = false;
    }
    // TCP keepalive so the kernel detects a silently dead connection within minutes, not the OS default of hours.
    PostgresNotificationsServiceCollectionExtensions.ApplyTcpKeepAlive(builder.ConnectionStringBuilder, options);
    return (builder.Build(), true);
  }

  // A pooled lane reads the pooled <key> before the string given in code, which is the direct (notification) one; a
  // direct lane takes the given string first. Either way the one resolver decides the rest.
  private static NotificationConnectionStringResolver.Resolution _resolve(
      IServiceProvider sp, IConfiguration configuration, WhizbangNotificationOptions options, ConnectionRole role, ILogger logger) {
    var key = string.IsNullOrWhiteSpace(options.ConnectionStringKey) ? null : options.ConnectionStringKey;
    if (IsPooledLane(role)
        && WhizbangConnectionStrings.Resolve(configuration, new ConnectionStringRequest(role, key), logger) is { ConnectionString: { } pooled } pooledResolution) {
      return new NotificationConnectionStringResolver.Resolution(pooled, NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback) {
        ConnectionName = pooledResolution.Name,
      };
    }
    var explicitString = sp.GetService<ExplicitNotificationConnectionString>()?.Value;
    // #3399: a driver registered with its connection string in code (Dapper) has named its database, so its string
    // answers when no notification configuration does, before a lane takes the first credential-bearing entry
    // configuration happens to hold, which may be another database. An EF Core context's string is not asked here: it
    // may be redacted, and its data source is borrowed instead.
    var driverString = sp.GetService<INotificationConnectionStringFallback>() as DriverConnectionStringFallback;
    return explicitString is null
      ? NotificationConnectionStringResolver.Resolve(options, configuration, driverString, role, logger)
      : new NotificationConnectionStringResolver.Resolution(explicitString, NotificationConnectionStringResolver.ResolutionSource.ExplicitOption);
  }

  /// <summary>
  /// Builds the maintenance lane (#2910) from the connection string the one resolver gives the
  /// <see cref="ConnectionRole.Maintenance"/> role (<c>&lt;key&gt;-maintenance</c>, then <c>&lt;key&gt;-direct</c>, then
  /// <c>&lt;key&gt;</c>), or from the string given to the notification data source. Opens nothing.
  /// </summary>
  /// <remarks>
  /// A slot's connection is unpooled and must carry its own credentials, so with no credential-bearing string there is no
  /// lane: the maintenance work stays on the pooled path, as before, and that is logged once. The application's data
  /// source cannot be borrowed here, because closing one of its connections returns it to its pool and the backend keeps
  /// the memory the lane exists to give back.
  /// </remarks>
  /// <param name="sp">The service provider.</param>
  /// <param name="configure">Configures each slot's data source as the service's own is (JSON, type mappings), or null.</param>
  /// <returns>The lane, or <see langword="null"/> when no credential-bearing string is configured.</returns>
  internal static MaintenanceLane? BuildMaintenanceLane(IServiceProvider sp, Action<NpgsqlDataSourceBuilder>? configure) {
    var configuration = sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build();
    var options = sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>().Value;
    var logger = MaintenanceLaneLogger(sp);

    var explicitString = sp.GetService<ExplicitNotificationConnectionString>()?.Value;
    var resolution = explicitString is null
      ? NotificationConnectionStringResolver.Resolve(options, configuration, fallback: null, ConnectionRole.Maintenance, logger)
      : new NotificationConnectionStringResolver.Resolution(explicitString, NotificationConnectionStringResolver.ResolutionSource.ExplicitOption);
    var connectionString = resolution.ConnectionString is { } resolved && ConnectionStringCredentialMarkerSummary.Summarize(resolved).HasSecret
      ? resolved
      : _firstCredentialBearing(configuration);
    if (connectionString is null) {
      MaintenanceLaneLog.NoCredentialBearingString(logger);
      return null;
    }
    return CreateMaintenanceLane(sp, connectionString, resolution.ConnectionName, configure);
  }

  /// <summary>The maintenance lane's logger: the host's, or none when the host registers no logging.</summary>
  /// <param name="sp">The service provider.</param>
  /// <returns>The logger.</returns>
  internal static ILogger MaintenanceLaneLogger(IServiceProvider sp) =>
    sp.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Data.Postgres.MaintenanceLane") ?? NullLogger.Instance;

  /// <summary>
  /// Builds a maintenance lane on one credential-bearing connection string (#2910, #2939): the connection's own command
  /// timeout and TCP keepalive applied, each slot named <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>. Opens nothing.
  /// </summary>
  /// <param name="sp">The service provider.</param>
  /// <param name="connectionString">The credential-bearing connection string.</param>
  /// <param name="connectionName">The <c>ConnectionStrings</c> entry it came from, whose timeout key applies, or null.</param>
  /// <param name="configure">Configures each slot's data source as the service's own is, or null.</param>
  /// <returns>The lane.</returns>
  internal static MaintenanceLane CreateMaintenanceLane(
      IServiceProvider sp, string connectionString, string? connectionName, Action<NpgsqlDataSourceBuilder>? configure) {
    var configuration = sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build();
    var options = sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>().Value;
    var lanes = sp.GetRequiredService<IOptions<ConnectionLaneOptions>>().Value;
    var logger = MaintenanceLaneLogger(sp);
    var builder = new NpgsqlConnectionStringBuilder(connectionString);
    if (connectionName is { } timeoutConnection) {
      PostgresCommandTimeouts.Apply(configuration, timeoutConnection, builder);
    }
    PostgresNotificationsServiceCollectionExtensions.ApplyTcpKeepAlive(builder, options);
    return MaintenanceLane.Create(builder.ConnectionString, sp.GetRequiredService<IServiceInstanceProvider>().InstanceId, lanes,
      logger, sp.GetService<TimeProvider>() ?? TimeProvider.System, configure);
  }

  /// <summary>A lane's size from the options.</summary>
  /// <param name="lanes">The lane options.</param>
  /// <param name="role">The lane's role; anything but signal, coordination, maintenance or stamper is the probe lane.</param>
  /// <returns>The lane's maximum connection count.</returns>
  internal static int SizeOf(ConnectionLaneOptions lanes, ConnectionRole role) => role switch {
    ConnectionRole.Signal => lanes.SignalSize,
    ConnectionRole.Coordination => lanes.CoordinationSize,
    ConnectionRole.Maintenance => lanes.MaintenanceSize,
    ConnectionRole.Stamper => ConnectionLaneOptions.STAMPER_SIZE,
    _ => lanes.ProbeSize,
  };

  /// <summary>A lane's application name.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <param name="role">The lane's role; anything but signal, coordination, maintenance or stamper is the probe lane.</param>
  /// <returns>
  /// The application name its connections carry; for the maintenance lane, the name each slot suffixes with its number.
  /// </returns>
  internal static string ApplicationNameOf(Guid instanceId, ConnectionRole role) => role switch {
    ConnectionRole.Signal => ConnectionLaneNames.Signal(instanceId),
    ConnectionRole.Coordination => ConnectionLaneNames.Coordination(instanceId),
    ConnectionRole.Maintenance => ConnectionLaneNames.Maintenance(instanceId),
    ConnectionRole.Stamper => ConnectionLaneNames.Stamper(instanceId),
    _ => ConnectionLaneNames.Probe(instanceId),
  };

  private static string? _firstCredentialBearing(IConfiguration configuration) =>
    configuration.GetSection("ConnectionStrings").GetChildren()
      .Select(child => child.Value)
      .FirstOrDefault(value => !string.IsNullOrEmpty(value) && ConnectionStringCredentialMarkerSummary.Summarize(value).HasSecret);

  // The resolved search path (explicit option, else the registered fallback's schema), unless the string carries one.
  // Only a named schema is sent: public is the server's default, and a transaction-mode pooler that does not track
  // search_path (Azure's built-in PgBouncer) refuses it as a startup parameter with FATAL 08P01 (#2947).
  private static void _applySearchPath(NpgsqlDataSourceBuilder builder, WhizbangNotificationOptions options, IServiceProvider sp) {
    var searchPath = !string.IsNullOrWhiteSpace(options.SearchPath)
      ? options.SearchPath
      : sp.GetService<INotificationConnectionStringFallback>()?.GetSearchPath();
    if (PgSearchPath.NeedsStartupParameter(searchPath) && string.IsNullOrWhiteSpace(builder.ConnectionStringBuilder.SearchPath)) {
      builder.ConnectionStringBuilder.SearchPath = searchPath;
    }
  }
}

/// <summary>
/// The connection string given to <see cref="PostgresNotificationsServiceCollectionExtensions.AddWhizbangNotificationDataSource"/>:
/// every lane builds its own data source from it, ahead of configuration.
/// </summary>
/// <param name="Value">The credential-bearing connection string.</param>
internal sealed record ExplicitNotificationConnectionString(string Value);

/// <summary>Source-generated logging for the maintenance lane's registration.</summary>
internal static partial class MaintenanceLaneLog {
  [LoggerMessage(Level = LogLevel.Information,
    Message = "No maintenance lane: no credential-bearing connection string resolves for the maintenance role (ConnectionStrings:<key>-maintenance, <key>-direct or <key>), so maintenance and integrity work run on the pooled connections")]
  public static partial void NoCredentialBearingString(ILogger logger);
}
