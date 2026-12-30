// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;

using Whizbang.Data.Postgres.MultiStream;

namespace Whizbang.Data.Postgres.Notifications;

/// <summary>
/// DI registration for the Postgres LISTEN/NOTIFY work-signal listener.
/// </summary>
/// <remarks>
/// <para>
/// Auto-invoked by <c>.WithDriver.Postgres</c> and by the Dapper driver's <c>AddWhizbangPostgres</c> (#3399);
/// consumers don't need to call this directly.
/// Idempotent — calling multiple times has no additional effect.
/// </para>
/// <para>
/// Configuration is bound from the <c>Whizbang:Database</c> section so consumers can
/// bake the convention into appsettings + environment variables and never have to think
/// about wiring:
/// </para>
///
/// <code>
/// {
///   "Whizbang": {
///     "Database": {
///       "ConnectionStringKey": "app-db",
///       "SignalingMode": "Auto"
///     }
///   }
/// }
/// </code>
///
/// At startup, <see cref="PgWorkNotificationListener"/> resolves the connection string per
/// the precedence in <see cref="NotificationConnectionStringResolver"/>:
/// <list type="number">
///   <item><description>Explicit <see cref="WhizbangNotificationOptions.DirectConnectionString"/></description></item>
///   <item><description><c>ConnectionStrings:{ConnectionStringKey}-direct</c></description></item>
///   <item><description><c>ConnectionStrings:{ConnectionStringKey}</c> (pooled fallback)</description></item>
/// </list>
/// </remarks>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
public static class PostgresNotificationsServiceCollectionExtensions {
  /// <summary>Configuration section the listener binds <see cref="WhizbangNotificationOptions"/> from.</summary>
  public const string CONFIGURATION_SECTION = "Whizbang:Database";

  /// <summary>
  /// Registers the Postgres LISTEN/NOTIFY listener and binds
  /// <see cref="WhizbangNotificationOptions"/> from the <c>Whizbang:Database</c>
  /// configuration section. Replaces the default <see cref="NoOpWorkNotificationListener"/>
  /// from <c>AddWhizbangWorkers</c>.
  /// </summary>
  /// <remarks>
  /// Notification data source auto-discovery, first hit wins: explicit <c>Whizbang:Database</c>
  /// options; a credential-bearing <c>ConnectionStrings</c> entry; the application's own data source
  /// via <see cref="INotificationDataSourceFallback"/> (borrowed); an <see cref="NpgsqlDataSource"/>
  /// registered in DI (borrowed); otherwise the string path with its startup diagnostic.
  /// </remarks>
  /// <docs>data/drivers#bring-your-own-dbcontext</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/NotificationDataSourceAutoDiscoveryTests.cs</tests>
  /// <tests>tests/Whizbang.Core.Tests/Notifications/AddWhizbangPostgresNotificationsTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTemporalEngineRegistrationTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DriverCoordinationParityTests.cs:EveryPieceOfThePostgresNotifications_IsRegisteredByTheDapperDriverAsync</tests>
  public static IServiceCollection AddWhizbangPostgresNotifications(this IServiceCollection services) {
    ArgumentNullException.ThrowIfNull(services);

    services.TryAddWhizbangDefaults();
    // AOT-safe options binding: register an IConfigureOptions impl that reads IConfiguration
    // values manually instead of using the reflection-based BindConfiguration<TOptions>.
    services.AddOptions<WhizbangNotificationOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IConfigureOptions<WhizbangNotificationOptions>,
      ConfigureWhizbangNotificationOptionsFromConfiguration>());
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IValidateOptions<WhizbangNotificationOptions>,
      WhizbangNotificationOptionsValidator>());

    // NotifyMetrics: counters + UpDownCounter for the LISTEN/NOTIFY work-signaling path.
    // Registered as singleton so the same instances are observed across the connection
    // singleton + every per-channel listener.
    // NotifyMetrics depends on WhizbangMetrics. TryAddSingleton it here so callers that
    // AddWhizbangPostgresNotifications without first calling AddWhizbangCore (e.g. some
    // narrow unit-tests) still resolve cleanly. No-op when AddWhizbangCore ran first.
    services.TryAddSingleton<Whizbang.Core.Observability.WhizbangMetrics>();
    services.TryAddSingleton<NotifyMetrics>();

    // Slice 33 — shared direct connection: ONE NpgsqlConnection per pod multiplexes
    // every per-channel subscription. PgSharedNotifyConnection is the singleton that
    // implements both INotifySignalingGate (killswitch + functionality probe) and
    // ISharedNotifyConnection (subscription registry + dispatch).
    services.TryAddSingleton<PgSharedNotifyConnection>();
    services.AddSingleton<INotifySignalingGate>(sp => sp.GetRequiredService<PgSharedNotifyConnection>());
    services.AddSingleton<ISharedNotifyConnection>(sp => sp.GetRequiredService<PgSharedNotifyConnection>());
    // #1636: the connection, its LISTENs and the instance's alive-lock come up as Preflight ends, not as the host
    // starts: nothing of this instance touches the database during Preflight, and the alive-lock is what the election
    // that follows reads.
    services.AddHostedServiceAtStage(StartupStage.Elect, sp => sp.GetRequiredService<PgSharedNotifyConnection>());
    // #1286: the shared connection takes the instance's alive-lock, so it is the source the heartbeat's cadence and
    // the claim read. It reports the lock held only on a connection of its own; behind the pooled fallback it reports
    // none, and a pooled deployment keeps the fast cadence. Displaces the core's null default in either order; a
    // host's own source is left in place.
    services.TryAddSingletonOverNullDefault<Whizbang.Core.Workers.IInstanceAliveLockSource>(
      sp => sp.GetRequiredService<PgSharedNotifyConnection>());

    // Displace the placeholder listener the core registers; a host's own listener, if it registered
    // one, is left in place. The listener is a thin subscriber: it subscribes via the shared
    // connection in its IHostedService.StartAsync.
    services.TryAddSingleton<PgWorkNotificationListener>();
    services.TryAddSingletonOverNullDefault<IWorkNotificationListener>(sp => sp.GetRequiredService<PgWorkNotificationListener>());
    services.AddHostedService(sp => sp.GetRequiredService<PgWorkNotificationListener>());

    // Slice 26.12: register the commit-order stamper worker. Every instance hosts it; only the
    // holder of the stamper's role (a role assignment, #2044) actively stamps.
    // Bound to CommitOrderStamperOptions via the same Whizbang:Database section.
    services.AddOptions<CommitOrderStamperOptions>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IConfigureOptions<CommitOrderStamperOptions>,
      ConfigureCommitOrderStamperOptionsFromConfiguration>());
    // Register as singleton AND as a hosted service so the worker is also
    // resolvable directly (tests and diagnostics rely on this).
    services.TryAddSingleton<PgCommitOrderStamperWorker>();
    // Hosted to start at Accept commands (#1636): it stamps the message tables the data plane fills.
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PgCommitOrderStamperWorker>());

    // App signals ride the signal bus (#2046), whose Postgres transport carries each topic on wh_app_<topic>. The channel
    // is resolved per scope over the bus (#2076), so a publish inside the scope's transaction is delivered on its commit.
    services.AddWhizbangAppSignalChannel();

    // System Signal Bus — ensure the bus itself is registered before we add the Postgres transport
    // and the hosted services that DEPEND on it (PgDurableSignalTailWorker needs ISignalSink —
    // PgInstanceLifecycleMonitor and ScheduleWorker need ISignalBus). AddWhizbang wires the bus for
    // full hosts, but this extension is also used standalone — without this call those hosted
    // services can't be constructed and GetServices<IHostedService>() throws. AddWhizbangSignalBus
    // is fully idempotent (TryAdd throughout), so calling it here is safe when the bus is already
    // registered.
    services.AddWhizbangSignalBus();

    // The Postgres NOTIFY push transport, registered alongside the in-memory transport that
    // AddWhizbangSignalBus registers by default. Both transports fan out from the same SignalBus so
    // callers get NOTIFY-backed cross-process delivery plus in-process loopback for tests.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      Whizbang.Core.Signals.ISignalTransport, PostgresSignalTransport>());

    // Signal-bus pull sources — periodic reconciliation backstops for the three work-available
    // signal types. They run alongside NOTIFY: when the push transport is healthy the poll adds
    // latency-relaxed correctness checks; when NOTIFY is unavailable they carry the wake load.
    // TimeProvider is resolved from DI so tests can inject a FakeTimeProvider.
    services.TryAddSingleton<TimeProvider>(_ => TimeProvider.System);
    // #1636: each reads the schema-ready gate and sends nothing while it is closed, because the tables it reads may
    // not exist yet. Constructed by a factory naming the constructor, so the gate is handed to it. #2909: each reports
    // to the instance's shared database-unavailable state, so a probe never storms a server that is down. #2910: a probe
    // opens on the probe lane, never the signal lane that holds the LISTEN connection, so a probe can never make a
    // LISTEN reconnect wait for a connection, and its connections are bounded and named whizbang-<instance>-probe.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Signals.ISignalSource, PgOutboxWorkAvailablePollSource>(sp =>
      new PgOutboxWorkAvailablePollSource(
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<ILogger<PgOutboxWorkAvailablePollSource>>(),
        sp.GetService<INotificationConnectionStringFallback>(), sp.GetService<INotifySignalingGate>(), sp.GetService<IProbeDataSource>()) {
        SchemaReadyGate = sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>(),
        DatabaseAvailability = sp.GetService<Whizbang.Core.Workers.IDatabaseAvailability>(),
      }));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Signals.ISignalSource, PgInboxWorkAvailablePollSource>(sp =>
      new PgInboxWorkAvailablePollSource(
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<ILogger<PgInboxWorkAvailablePollSource>>(),
        sp.GetService<INotificationConnectionStringFallback>(), sp.GetService<INotifySignalingGate>(), sp.GetService<IProbeDataSource>()) {
        SchemaReadyGate = sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>(),
        DatabaseAvailability = sp.GetService<Whizbang.Core.Workers.IDatabaseAvailability>(),
      }));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Signals.ISignalSource, PgPerspectiveWorkAvailablePollSource>(sp =>
      new PgPerspectiveWorkAvailablePollSource(
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<ILogger<PgPerspectiveWorkAvailablePollSource>>(),
        sp.GetService<INotificationConnectionStringFallback>(), sp.GetService<INotifySignalingGate>(), sp.GetService<IProbeDataSource>()) {
        SchemaReadyGate = sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>(),
        DatabaseAvailability = sp.GetService<Whizbang.Core.Workers.IDatabaseAvailability>(),
      }));
    // Temporal engine (F2): backstop pull source for due schedules.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.Signals.ISignalSource, PgScheduleDuePollSource>(sp =>
      new PgScheduleDuePollSource(
        sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
        sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
        sp.GetRequiredService<ILogger<PgScheduleDuePollSource>>(),
        sp.GetService<INotificationConnectionStringFallback>(), sp.GetService<INotifySignalingGate>(), sp.GetService<IProbeDataSource>()) {
        SchemaReadyGate = sp.GetService<Whizbang.Core.Workers.ISchemaReadyGate>(),
        DatabaseAvailability = sp.GetService<Whizbang.Core.Workers.IDatabaseAvailability>(),
      }));
    // Temporal engine (F2): the authoritative claimer (wh_claim_due_schedules) + the firing worker.
    // ScheduleWorker wakes on the ScheduleDueSignal doorbell (poll source / arm-on-mutation NOTIFY)
    // and reconciles on its backstop interval, draining due schedules through the claimer.
    services.TryAddSingleton<Whizbang.Core.Temporal.IScheduleClaimer, PgScheduleClaimer>();
    // #2575: the overdue gauges the worker publishes a stuck schedule on (its optional dependency, so registered here).
    services.AddMetrics();
    services.TryAddSingleton<Whizbang.Core.Observability.WhizbangMetrics>();
    services.TryAddSingleton<Whizbang.Core.Temporal.TemporalMetrics>();
    // Hosted to start at Accept commands (#1636): firing a schedule publishes into the message tables.
    services.AddWhizbangWorker<Whizbang.Core.Temporal.ScheduleWorker>();
    // #2712: the schedule worker is an operating-mode gate: a transition that allows schedules wakes it at once.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<Whizbang.Core.OperatingMode.IOperatingModeGate, ScheduleWorkerGate>(
      static sp => new ScheduleWorkerGate(sp)));
    // Temporal engine (F2): the schedule management API (create / pause / resume / cancel / trigger / update).
    services.TryAddSingleton<Whizbang.Core.Temporal.IScheduleManager, PgScheduleManager>();
    // Saga deadlines ride the same engine — a deadline is a keyed one-shot schedule.
    services.TryAddSingleton<Whizbang.Core.Temporal.ISagaDeadlineScheduler, Whizbang.Core.Temporal.SagaDeadlineScheduler>();
    // Pre-fire gate (F2 increment 6b): runs the developer's IScheduleFireHook right before a scheduled
    // occurrence executes. Inert unless the developer registers an IScheduleFireHook — with none, the gate
    // proceeds for everything and publishing is byte-for-byte unchanged.
    services.TryAddSingleton<Whizbang.Core.Temporal.IScheduleOccurrenceStore, PgScheduleOccurrenceStore>();
    // #3406: what this instance knows of the occurrences it is delivering; the gate writes it and the completion and
    // failure flushes read it to record each occurrence's outcome in the statement that completes or fails its row.
    services.TryAddSingleton(static sp => new Whizbang.Core.Temporal.OccurrenceRunLedger(sp.GetService<TimeProvider>()));
    services.TryAddSingletonOverNullDefault<Whizbang.Core.Workers.IOccurrencePublishGate,
      Whizbang.Core.Temporal.ScheduleOccurrencePublishGate>();

    // Durable-signal tail worker — delivers Delivery=Durable signals persisted to wh_signals
    // on a per-instance cursor. Must-not-miss signals (e.g. InstanceDied → orphan takeover)
    // ride this tail as insurance against NOTIFY drops.
    services.TryAddSingleton<PgDurableSignalTailWorker>();
    // Hosted to start at Accept commands (#1636).
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PgDurableSignalTailWorker>());

    // Instance lifecycle monitor — scans wh_service_instances for stale heartbeats and
    // publishes the durable InstanceDiedSignal so live pods drive orphan takeover.
    services.TryAddSingleton<PgInstanceLifecycleMonitor>();
    // Hosted to start when the schema-ready gate opens (#1636): death detection is coordination, not work, and runs
    // while this instance is alive but not yet eligible for work.
    services.AddWhizbangWorkerAtSchemaReady(sp => sp.GetRequiredService<PgInstanceLifecycleMonitor>());

    // Retention sweep for wh_signals — deletes rows older than the retention window that every
    // pod's tail has already consumed. Runs hourly; a stalled tail keeps its rows alive because
    // the delete is gated by MIN(last_delivered_signal_id) across all cursors.
    services.TryAddSingleton<PgDurableSignalRetentionWorker>();
    // Hosted to start at Accept commands (#1636).
    services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp => sp.GetRequiredService<PgDurableSignalRetentionWorker>());
    // #3290: one retention sweep on demand, by name.
    Whizbang.Core.RunRequests.RunRequestServiceCollectionExtensions.AddRunNowAction(services,
      Whizbang.Core.RunRequests.RunRequestKinds.WORKER, Whizbang.Core.RunRequests.RunNowActionNames.DURABLE_SIGNAL_RETENTION, static async c => {
        var deleted = await c.Services.GetRequiredService<PgDurableSignalRetentionWorker>().SweepOnceAsync(c.CancellationToken)
          .ConfigureAwait(false);
        return Whizbang.Core.RunRequests.RunNowActionResult.Ran($"{deleted} signals removed");
      });

    // Duty election (#966 phase 3, #2044): every duty is held by role assignment; a vote decides,
    // the row is the role, with an epoch that fences exclusive work. A host's own elector is left alone.
    // The commit-order stamper's leadership is one of the roles while the stamper is enabled.
    services.TryAddEnumerable(ServiceDescriptor.Singleton<
      IPostConfigureOptions<Whizbang.Core.Startup.RoleAssignmentOptions>, CommitOrderStamperRoleOptions>());
    // The registration records how this instance reaches the database (direct when its shared notify connection
    // resolved a connection of its own), without changing the heartbeat's cadence.
    services.TryAddSingletonOverNullDefault<Whizbang.Core.Workers.IInstanceConnectionModeSource>(
      sp => sp.GetRequiredService<PgSharedNotifyConnection>());
    // #1254, #2559: role assignment and the elected partition assigner, registered by every Postgres driver through
    // one method so no driver can drift from another.
    services.AddWhizbangPostgresCoordination();

    // #1358: multi-stream commands. Each instance claims the streams it owns, ranked from the assignment above.
    services.AddWhizbangMultiStreamCommands();

    // #2910: the instance's direct connection lanes, each a small data source of its own: the reserved signal lane
    // (the LISTEN connection, its self-test and the signal sends), the coordination lane (the coordination stores and
    // the stamper's held connection) and the probe lane (the wake probes). Each resolves its string through the one
    // resolver with its own role (#2917); with no credential-bearing string in configuration, the first credential-
    // bearing ConnectionStrings entry, then the application's own data source (the UseNpgsql(NpgsqlDataSource) case).
    ConnectionLaneRegistration.AddConnectionLanes(services);

    return services;
  }

  /// <summary>
  /// Applies the per-options TCP keepalive settings to an
  /// <see cref="NpgsqlConnectionStringBuilder"/>. Pure mutation — no DI, no side effects
  /// beyond the builder. Slice 3 of zero-idle-polling.
  /// </summary>
  /// <remarks>
  /// Called from both the auto-discovery data-source factory and the explicit
  /// <see cref="AddWhizbangNotificationDataSource"/> path so notification connections
  /// detect silent NAT-style death within
  /// <c>TcpKeepAliveTime + N × TcpKeepAliveInterval</c> seconds instead of the OS default
  /// (typically ~2 hours). The gate's reprobe loop then notices the failure and flips
  /// <c>IsAvailable</c> to false, which in turn triggers the backstop poll path on
  /// dependent workers.
  /// </remarks>
  internal static void ApplyTcpKeepAlive(
      NpgsqlConnectionStringBuilder builder,
      WhizbangNotificationOptions options) {
    ArgumentNullException.ThrowIfNull(builder);
    ArgumentNullException.ThrowIfNull(options);
    builder.TcpKeepAlive = true;
    builder.TcpKeepAliveTime = options.TcpKeepAliveTime;
    builder.TcpKeepAliveInterval = options.TcpKeepAliveInterval;
  }

  /// <summary>
  /// Registers a dedicated <see cref="NpgsqlDataSource"/> for the notification
  /// workers and wires it through <see cref="INotificationDataSource"/>.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Some production deployments configure their EF Core DbContext via
  /// <c>UseNpgsql(NpgsqlDataSource)</c>. In that configuration Npgsql strips
  /// credentials from every public ConnectionString surface — including
  /// <c>NpgsqlDataSource.ConnectionString</c> — and there is no string-based
  /// recovery path. The notification workers <em>must</em> hold a real
  /// data source they can ask to open authenticated connections.
  /// </para>
  /// <para>
  /// This helper builds an <strong>independent</strong> data source for
  /// notifications (small pool, sized for the LISTEN/NOTIFY + leader-lock
  /// workload) so the notification workers don't compete with EF Core's
  /// connection pool. Calling this is the single line of glue a consumer needs:
  /// </para>
  /// <code>
  /// services.AddWhizbangPostgresNotifications();
  /// services.AddWhizbangNotificationDataSource(connectionString);
  /// </code>
  /// </remarks>
  /// <param name="services">The service collection.</param>
  /// <param name="connectionString">
  /// The credential-bearing connection string the data source should use.
  /// Typically read from <c>IConfiguration.GetConnectionString(...)</c>.
  /// </param>
  /// <returns>The service collection for chaining.</returns>
  /// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
  public static IServiceCollection AddWhizbangNotificationDataSource(
      this IServiceCollection services,
      string connectionString) {
    ArgumentNullException.ThrowIfNull(services);
    if (string.IsNullOrWhiteSpace(connectionString)) {
      throw new ArgumentException("connectionString must be non-empty", nameof(connectionString));
    }

    // #2910: every lane builds its own small data source from this string, ahead of configuration. Replaces lanes
    // registered before, as the single notification data source this registered used to.
    services.Replace(ServiceDescriptor.Singleton(new ExplicitNotificationConnectionString(connectionString)));
    services.RemoveAll<INotificationDataSource>();
    services.RemoveAll<ICoordinationDataSource>();
    services.RemoveAll<IProbeDataSource>();
    services.RemoveAll<IStamperDataSource>();
    ConnectionLaneRegistration.AddConnectionLanes(services);

    return services;
  }
}

/// <summary>
/// AOT-safe <see cref="IConfigureOptions{TOptions}"/> for <see cref="CommitOrderStamperOptions"/>.
/// Reads <c>Whizbang:Database:Stamper</c> sub-section so operators can override defaults
/// without touching the rest of the notification settings.
/// </summary>
internal sealed class ConfigureCommitOrderStamperOptionsFromConfiguration(IConfiguration configuration)
  : IConfigureOptions<CommitOrderStamperOptions> {

  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

  public void Configure(CommitOrderStamperOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var section = _configuration.GetSection(PostgresNotificationsServiceCollectionExtensions.CONFIGURATION_SECTION + ":Stamper");
    if (!section.Exists()) {
      return;
    }

    if (TimeSpan.TryParse(section["PollingInterval"], System.Globalization.CultureInfo.InvariantCulture, out var poll)) {
      options.PollingInterval = poll;
    }

    if (TimeSpan.TryParse(section["LeaderElectionRetry"], System.Globalization.CultureInfo.InvariantCulture, out var retry)) {
      options.LeaderElectionRetry = retry;
    }

    if (int.TryParse(section["BatchSize"], System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var batch)) {
      options.BatchSize = batch;
    }

    if (int.TryParse(section["DrainBatchSize"], System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var drain)) {
      options.DrainBatchSize = drain;
    }

    if (bool.TryParse(section["DisableStamper"], out var disable)) {
      options.DisableStamper = disable;
    }

    if (TimeSpan.TryParse(section["FencedRetryInterval"], System.Globalization.CultureInfo.InvariantCulture, out var fencedRetry)) {
      options.FencedRetryInterval = fencedRetry;
    }

    if (TimeSpan.TryParse(section["NotifyHealthyPollingInterval"], System.Globalization.CultureInfo.InvariantCulture, out var notifyHealthy)) {
#pragma warning disable CS0618 // obsolete but still honored, so still settable until it is removed
      options.NotifyHealthyPollingInterval = notifyHealthy;
#pragma warning restore CS0618
    }
  }
}

/// <summary>
/// AOT-safe <see cref="IConfigureOptions{TOptions}"/> for <see cref="WhizbangNotificationOptions"/>.
/// Reads <c>Whizbang:Database</c> values from <see cref="IConfiguration"/> manually so we
/// don't take a dependency on the reflection-based options binder (avoids IL2026 / IL3050).
/// </summary>
internal sealed class ConfigureWhizbangNotificationOptionsFromConfiguration(IConfiguration configuration)
  : IConfigureOptions<WhizbangNotificationOptions> {

  private readonly IConfiguration _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));

  public void Configure(WhizbangNotificationOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var section = _configuration.GetSection(PostgresNotificationsServiceCollectionExtensions.CONFIGURATION_SECTION);
    if (!section.Exists()) {
      return;
    }

    var modeRaw = section["SignalingMode"];
    if (!string.IsNullOrWhiteSpace(modeRaw)
        && Enum.TryParse<WorkSignalingMode>(modeRaw, ignoreCase: true, out var mode)) {
      options.SignalingMode = mode;
    }

    var key = section["ConnectionStringKey"];
    if (!string.IsNullOrWhiteSpace(key)) {
      options.ConnectionStringKey = key;
    }

    Whizbang.Core.Configuration.ConfigurationValueBinder.BindSensitive(section, "DirectConnectionString", value => options.DirectConnectionString = value);

    if (bool.TryParse(section["DisableNotifications"], out var disable)) {
      options.DisableNotifications = disable;
    }

    if (TimeSpan.TryParse(section["PollingFallbackInterval"], CultureInfo.InvariantCulture, out var pollFallback)) {
      options.PollingFallbackInterval = pollFallback;
    }
    if (TimeSpan.TryParse(section["SignalRetention"], CultureInfo.InvariantCulture, out var signalRetention)) {
      options.SignalRetention = signalRetention;
    }

    if (TimeSpan.TryParse(section["ListenKeepaliveInterval"], CultureInfo.InvariantCulture, out var keepalive)) {
      options.ListenKeepaliveInterval = keepalive;
    }

    if (TimeSpan.TryParse(section["ListenReconnectInitialDelay"], CultureInfo.InvariantCulture, out var initialDelay)) {
      options.ListenReconnectInitialDelay = initialDelay;
    }

    if (TimeSpan.TryParse(section["ListenReconnectMaxDelay"], CultureInfo.InvariantCulture, out var maxDelay)) {
      options.ListenReconnectMaxDelay = maxDelay;
    }

    if (double.TryParse(section["ListenReconnectBackoffMultiplier"],
        System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture,
        out var multiplier)) {
      options.ListenReconnectBackoffMultiplier = multiplier;
    }

    if (int.TryParse(section["TcpKeepAliveTime"], System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var kaTime)) {
      options.TcpKeepAliveTime = kaTime;
    }

    if (int.TryParse(section["TcpKeepAliveInterval"], System.Globalization.NumberStyles.Integer,
        System.Globalization.CultureInfo.InvariantCulture, out var kaInterval)) {
      options.TcpKeepAliveInterval = kaInterval;
    }
  }

}

/// <summary>
/// The schedule worker as an operating-mode gate (#2712), resolved when a transition is applied, so registering the
/// gate never builds the worker early.
/// </summary>
/// <param name="services">Where the worker is resolved.</param>
/// <docs>operations/operating-mode/framework-behavior#schedules</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeGateRegistrationTests.cs</tests>
internal sealed class ScheduleWorkerGate(IServiceProvider services) : Whizbang.Core.OperatingMode.IOperatingModeGate {
  /// <inheritdoc />
  public Task ApplyAsync(Whizbang.Core.OperatingMode.OperatingStateSnapshot state, CancellationToken cancellationToken) =>
    services.GetService<Whizbang.Core.Temporal.ScheduleWorker>() is { } worker ? worker.ApplyAsync(state, cancellationToken) : Task.CompletedTask;
}
