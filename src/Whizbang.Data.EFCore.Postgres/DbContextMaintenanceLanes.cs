// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>A DbContext the Postgres driver registered, and the name its connection string is found under (#2939).</summary>
/// <param name="DbContextType">The context.</param>
/// <param name="ConnectionStringName">The name passed to <c>WithEFCore&lt;T&gt;(...)</c>, else <c>db</c>.</param>
/// <param name="LegacyConnectionStringName">The name an earlier release derived for an unnamed context, or null.</param>
internal sealed record MaintenanceLaneContext(Type DbContextType, string ConnectionStringName, string? LegacyConnectionStringName);

/// <summary>
/// The maintenance lanes of a host's DbContexts (#2939): one lane per database they reach, so each context's maintenance
/// and integrity work runs on a slot of its own database's lane and never on a connection to another database.
/// </summary>
/// <remarks>
/// <para>
/// The host lane is the one the service has always had (#2910): built from the maintenance role's string for the
/// notification key, and the first registered context's. Another context on the same server and database as the first
/// shares it. A context on another database gets a lane of its own, built from the maintenance role's string under its
/// own name (<c>&lt;name&gt;-maintenance</c>, <c>&lt;name&gt;-direct</c>, <c>&lt;name&gt;</c>), but only when its own
/// <c>ConnectionStrings:&lt;name&gt;</c> entry reaches the server and database the context does and the maintenance string
/// names that database: a context is never bound to a lane on another database. Contexts whose maintenance strings
/// reach the same server and database share one lane. A context with no such string stays on the pooled path, and the
/// log names it once.
/// </para>
/// <para>
/// Every lane is the maintainer-role holder's alone: a scope borrows from them only on the instance whose turn it is,
/// and <see cref="ReleaseOnRoleLoss"/> lets every lane's connections go. Registered as the host's
/// <see cref="IMaintenanceLane"/> only when there is more than one lane; with one, the host lane itself is.
/// </para>
/// </remarks>
/// <docs>operations/configuration/configuration-reference#the-maintenance-lane</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ConnectionLanes/MultiDatabaseMaintenanceLaneTests.cs</tests>
internal sealed partial class DbContextMaintenanceLanes : IMaintenanceLane, IAsyncDisposable {
  private readonly IMaintenanceLane _host;
  private readonly Dictionary<Type, IMaintenanceLane?> _byContext;
  private readonly List<MaintenanceLane> _others;

  private DbContextMaintenanceLanes(IMaintenanceLane host, Dictionary<Type, IMaintenanceLane?> byContext, List<MaintenanceLane> others) {
    _host = host;
    _byContext = byContext;
    _others = others;
  }

  /// <summary>What the host registers as its <see cref="IMaintenanceLane"/>: the host lane alone, or all of them.</summary>
  internal IMaintenanceLane Registered => _others.Count == 0 ? _host : this;

  /// <inheritdoc />
  public bool IsAvailable => _host.IsAvailable;

  /// <inheritdoc />
  public ValueTask<IMaintenanceLaneLease> AcquireAsync(MaintenanceLaneSlot slot, CancellationToken cancellationToken) =>
    _host.AcquireAsync(slot, cancellationToken);

  /// <inheritdoc />
  public void ReleaseOnRoleLoss() {
    _host.ReleaseOnRoleLoss();
    foreach (var lane in _others) {
      lane.ReleaseOnRoleLoss();
    }
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    if (_host is IAsyncDisposable host) {
      await host.DisposeAsync().ConfigureAwait(false);
    }
    foreach (var lane in _others) {
      await lane.DisposeAsync().ConfigureAwait(false);
    }
  }

  /// <summary>The lane a context's data access runs on, given the registered lane, or null when it has none.</summary>
  /// <param name="dbContextType">A context the driver registered.</param>
  /// <param name="hostLane">The registered <see cref="IMaintenanceLane"/>.</param>
  /// <returns>The registered lane for a context on the host lane's database, its own database's lane, or null.</returns>
  internal IMaintenanceLane? LaneOf(Type dbContextType, IMaintenanceLane hostLane) {
    var lane = _byContext[dbContextType];
    return ReferenceEquals(lane, _host) ? hostLane : lane;
  }

  /// <summary>Builds the lanes for every registered context. Opens no connection.</summary>
  /// <param name="sp">The root service provider.</param>
  /// <param name="configure">Configures each slot's data source as the service's own is, or null.</param>
  /// <returns>The lanes.</returns>
  internal static DbContextMaintenanceLanes Build(IServiceProvider sp, Action<NpgsqlDataSourceBuilder>? configure) {
    var contexts = sp.GetServices<MaintenanceLaneContext>().ToList();
    var host = (IMaintenanceLane?)ConnectionLaneRegistration.BuildMaintenanceLane(sp, configure) ?? UnavailableMaintenanceLane.Instance;
    var byContext = contexts.ToDictionary(c => c.DbContextType, IMaintenanceLane? (_) => host);
    List<MaintenanceLane> others = [];
    if (contexts.Count < 2 || host is not MaintenanceLane hostLane) {
      // One context, or no lane to share: everything is as it was before there could be more than one lane.
      return new DbContextMaintenanceLanes(host, byContext, others);
    }

    var logger = ConnectionLaneRegistration.MaintenanceLaneLogger(sp);
    var builder = new OtherLanes(sp, logger, configure, others) { [DatabaseTarget.Of(hostLane.ConnectionString!)] = host };
    using var scope = sp.CreateScope();
    var hostTarget = _targetOf(scope.ServiceProvider, contexts[0].DbContextType);
    foreach (var context in contexts.Skip(1)) {
      var target = _targetOf(scope.ServiceProvider, context.DbContextType);
      if (target == hostTarget) {
        continue;
      }
      var lane = builder.LaneOf(context, target);
      byContext[context.DbContextType] = lane;
      if (lane is null) {
        _logNoLane(logger, context, target);
      }
    }
    return new DbContextMaintenanceLanes(host, byContext, others);
  }

  /// <summary>The lanes of the databases other than the host lane's, one per server and database, built as named.</summary>
  private sealed class OtherLanes(IServiceProvider sp, ILogger logger, Action<NpgsqlDataSourceBuilder>? configure, List<MaintenanceLane> built)
      : Dictionary<DatabaseTarget, IMaintenanceLane> {
    private readonly IConfiguration? _configuration = sp.GetService<IConfiguration>();

    // The context's own database's lane: from the maintenance role's string under its own name, when its own entry
    // reaches the database the context does and the maintenance string names that database.
    public IMaintenanceLane? LaneOf(MaintenanceLaneContext context, DatabaseTarget target) {
      var own = _resolve(ConnectionRole.Pooled, context);
      var maintenance = _resolve(ConnectionRole.Maintenance, context);
      // Read only once the context's own entry exists, which the maintenance role then always resolves to at least.
      string maintenanceString = maintenance.ConnectionString!;
      if (own.ConnectionString is not { } ownString || DatabaseTarget.Of(ownString) != target
          || !ConnectionStringCredentialMarkerSummary.Summarize(maintenanceString).HasSecret
          || !string.Equals(DatabaseTarget.Of(maintenanceString).Database, target.Database, StringComparison.Ordinal)) {
        return null;
      }
      var key = DatabaseTarget.Of(maintenanceString);
      if (!TryGetValue(key, out var lane)) {
        var created = ConnectionLaneRegistration.CreateMaintenanceLane(sp, maintenanceString, maintenance.Name, configure);
        built.Add(created);
        this[key] = lane = created;
      }
      return lane;
    }

    // The pooled role reads <name> alone; the maintenance role reads <name>-maintenance, <name>-direct, then <name>.
    private ConnectionStringResolution _resolve(ConnectionRole role, MaintenanceLaneContext context) =>
      WhizbangConnectionStrings.Resolve(_configuration,
        new ConnectionStringRequest(role, context.ConnectionStringName) { LegacyKey = context.LegacyConnectionStringName }, logger);
  }

  // Where a context's connection reaches. Read from the connection it would open, which is never opened here.
  private static DatabaseTarget _targetOf(IServiceProvider scope, Type dbContextType) =>
    DatabaseTarget.Of(((DbContext)scope.GetRequiredService(dbContextType)).Database.GetDbConnection().ConnectionString);

  // Once per context, at build: the type name is read only when the line is written.
  private static void _logNoLane(ILogger logger, MaintenanceLaneContext context, DatabaseTarget target) {
    if (logger.IsEnabled(LogLevel.Information)) {
      var contextName = TypeNameFormatter.SimpleName(context.DbContextType);
      LogNoLane(logger, contextName, context.ConnectionStringName, target.Database);
    }
  }

  [LoggerMessage(Level = LogLevel.Information,
    Message = "The {Context} context has no maintenance lane: no credential-bearing ConnectionStrings:{Name}-maintenance, {Name}-direct or {Name} reaches its database ({Database}), so its maintenance and integrity work run on the pooled connections")]
  private static partial void LogNoLane(ILogger logger, string context, string name, string? database);

  /// <summary>A server and database, as a connection string names them.</summary>
  private readonly record struct DatabaseTarget(string? Host, int Port, string? Database) {
    public static DatabaseTarget Of(string connectionString) {
      var builder = new NpgsqlConnectionStringBuilder(connectionString);
      // Compared as written: a host spelled two ways reads as two servers, which leaves a context pooled, never bound
      // to another database.
      return new DatabaseTarget(builder.Host, builder.Port, builder.Database);
    }
  }
}
