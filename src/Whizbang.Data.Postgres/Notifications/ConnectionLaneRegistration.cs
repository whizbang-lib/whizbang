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
/// The instance's direct connection lanes (#2910): the reserved signal lane (<see cref="INotificationDataSource"/>), the
/// coordination lane (<see cref="ICoordinationDataSource"/>) and the probe lane (<see cref="IProbeDataSource"/>), each
/// its own small data source sized by <see cref="ConnectionLaneOptions"/> and named per lane. They replace the single
/// notification pool of eight that every notification component shared.
/// </summary>
/// <remarks>
/// <para>
/// Each lane resolves its connection string through the one resolver with its own role (#2917): the signal lane reads
/// <c>&lt;key&gt;-signal</c> first, and every lane then reads <c>&lt;key&gt;-direct</c> and <c>&lt;key&gt;</c>. A
/// string given to <see cref="PostgresNotificationsServiceCollectionExtensions.AddWhizbangNotificationDataSource"/>
/// wins over all of them. With no credential-bearing string, a lane takes the first credential-bearing
/// <c>ConnectionStrings</c> entry, and with none it borrows the application's own data source, as the single pool did.
/// </para>
/// <para>
/// The signal lane is never borrowed, evicted, recycled or queued by anything else: only the LISTEN connection, its
/// self-test and the signal sends take <see cref="INotificationDataSource"/>, which a source guard enforces.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/ConnectionLaneRegistrationTests.cs</tests>
internal static class ConnectionLaneRegistration {
  /// <summary>Registers the lane options and the three lanes. Idempotent; a host's own lane is left in place.</summary>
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
  }

  /// <summary>Registers <see cref="ConnectionLaneOptions"/>, bound from <c>Whizbang:ConnectionLanes</c> and validated.</summary>
  /// <param name="services">The service collection.</param>
  internal static void AddLaneOptions(IServiceCollection services) {
    services.AddOptions<ConnectionLaneOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<ConnectionLaneOptions>, ConnectionLaneOptionsBinding>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ConnectionLaneOptions>, ConnectionLaneOptionsValidator>());
  }

  /// <summary>Builds one lane's data source, or borrows the application's, or finds none.</summary>
  /// <param name="sp">The service provider.</param>
  /// <param name="role">The lane's role: <see cref="ConnectionRole.Signal"/>, <see cref="ConnectionRole.Coordination"/> or <see cref="ConnectionRole.Probe"/>.</param>
  /// <returns>The data source and whether the lane owns it.</returns>
  internal static (NpgsqlDataSource? DataSource, bool Owns) Build(IServiceProvider sp, ConnectionRole role) {
    // A host that only called AddWhizbangNotificationDataSource may register no configuration.
    var configuration = sp.GetService<IConfiguration>() ?? new ConfigurationBuilder().Build();
    var options = sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>().Value;
    var lanes = sp.GetRequiredService<IOptions<ConnectionLaneOptions>>().Value;
    var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Data.Postgres.Notifications") ?? NullLogger.Instance;

    var explicitString = sp.GetService<ExplicitNotificationConnectionString>()?.Value;
    var resolution = explicitString is null
      ? NotificationConnectionStringResolver.Resolve(options, configuration, fallback: null, role, logger)
      : new NotificationConnectionStringResolver.Resolution(explicitString, NotificationConnectionStringResolver.ResolutionSource.ExplicitOption);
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
    // TCP keepalive so the kernel detects a silently dead connection within minutes, not the OS default of hours.
    PostgresNotificationsServiceCollectionExtensions.ApplyTcpKeepAlive(builder.ConnectionStringBuilder, options);
    return (builder.Build(), true);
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
    var lanes = sp.GetRequiredService<IOptions<ConnectionLaneOptions>>().Value;
    var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Whizbang.Data.Postgres.MaintenanceLane") ?? NullLogger.Instance;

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

    var builder = new NpgsqlConnectionStringBuilder(connectionString);
    if (resolution.ConnectionName is { } timeoutConnection) {
      PostgresCommandTimeouts.Apply(configuration, timeoutConnection, builder);
    }
    PostgresNotificationsServiceCollectionExtensions.ApplyTcpKeepAlive(builder, options);
    return MaintenanceLane.Create(builder.ConnectionString, sp.GetRequiredService<IServiceInstanceProvider>().InstanceId, lanes,
      logger, sp.GetService<TimeProvider>() ?? TimeProvider.System, configure);
  }

  /// <summary>A lane's size from the options.</summary>
  /// <param name="lanes">The lane options.</param>
  /// <param name="role">The lane's role; anything but signal, coordination or maintenance is the probe lane.</param>
  /// <returns>The lane's maximum connection count.</returns>
  internal static int SizeOf(ConnectionLaneOptions lanes, ConnectionRole role) => role switch {
    ConnectionRole.Signal => lanes.SignalSize,
    ConnectionRole.Coordination => lanes.CoordinationSize,
    ConnectionRole.Maintenance => lanes.MaintenanceSize,
    _ => lanes.ProbeSize,
  };

  /// <summary>A lane's application name.</summary>
  /// <param name="instanceId">The instance.</param>
  /// <param name="role">The lane's role; anything but signal, coordination or maintenance is the probe lane.</param>
  /// <returns>
  /// The application name its connections carry; for the maintenance lane, the name each slot suffixes with its number.
  /// </returns>
  internal static string ApplicationNameOf(Guid instanceId, ConnectionRole role) => role switch {
    ConnectionRole.Signal => ConnectionLaneNames.Signal(instanceId),
    ConnectionRole.Coordination => ConnectionLaneNames.Coordination(instanceId),
    ConnectionRole.Maintenance => ConnectionLaneNames.Maintenance(instanceId),
    _ => ConnectionLaneNames.Probe(instanceId),
  };

  private static string? _firstCredentialBearing(IConfiguration configuration) =>
    configuration.GetSection("ConnectionStrings").GetChildren()
      .Select(child => child.Value)
      .FirstOrDefault(value => !string.IsNullOrEmpty(value) && ConnectionStringCredentialMarkerSummary.Summarize(value).HasSecret);

  // The resolved search path (explicit option, else the registered fallback's schema), unless the string carries one.
  private static void _applySearchPath(NpgsqlDataSourceBuilder builder, WhizbangNotificationOptions options, IServiceProvider sp) {
    var searchPath = !string.IsNullOrWhiteSpace(options.SearchPath)
      ? options.SearchPath
      : sp.GetService<INotificationConnectionStringFallback>()?.GetSearchPath();
    if (!string.IsNullOrWhiteSpace(searchPath) && string.IsNullOrWhiteSpace(builder.ConnectionStringBuilder.SearchPath)) {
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
