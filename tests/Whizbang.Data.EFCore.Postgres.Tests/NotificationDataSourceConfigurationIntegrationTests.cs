// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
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
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// End-to-end proof of a consumer's SCRAM-SHA-256 fix.
///
/// <para>A consumer configures its DbContext via <c>UseNpgsql(NpgsqlDataSource)</c>.
/// In that configuration Npgsql strips credentials from every public
/// ConnectionString surface (the connection's, the data source's, EF Core's
/// resolved string) — leaving no string-based recovery path. The notification
/// workers must hold a real <see cref="NpgsqlDataSource"/> and call
/// <see cref="NpgsqlDataSource.OpenConnectionAsync(CancellationToken)"/> on it,
/// because Npgsql keeps credentials internally for SCRAM auth.</para>
///
/// <para>This test reproduces the production wiring end-to-end:</para>
/// <list type="number">
///   <item><description>Build an <see cref="NpgsqlDataSource"/> and register
///   the DbContext via <c>UseNpgsql(dataSource)</c> (a consumer's failure-mode
///   configuration).</description></item>
///   <item><description>Force the DbContext to open against the live test
///   container — this is the precondition that strips credentials from every
///   public ConnectionString surface.</description></item>
///   <item><description>Call <see cref="PostgresNotificationsServiceCollectionExtensions.AddWhizbangNotificationDataSource"/>
///   — the single line of glue a consumer needs.</description></item>
///   <item><description>Resolve <see cref="PgCommitOrderStamperWorker"/>
///   through DI (so it picks up the registered
///   <see cref="INotificationDataSource"/> automatically — same path as
///   production) and start it.</description></item>
///   <item><description>Assert <c>OnBecameLeader</c> fires within ~5s. That
///   only happens if the worker successfully opened a credential-bearing
///   connection and acquired <c>pg_try_advisory_lock</c>. Pre-fix, the worker
///   would never become leader — it would emit
///   "PgCommitOrderStamperWorker iteration failed: No password has been
///   provided but the backend requires one (in SASL/SCRAM-SHA-256)" forever.</description></item>
/// </list>
///
/// <para>If this test ever regresses, a consumer will hit the same SCRAM failure in
/// production. The test container uses the same SCRAM-SHA-256 auth method
/// Azure Postgres does, so a green here means a green there.</para>
/// </summary>
/// <docs>fundamentals/work-coordinator/notifications-and-pgbouncer</docs>
[Category("Shard3")]
public class NotificationDataSourceConfigurationIntegrationTests : EFCoreTestBase {

  [Test]
  public async Task Stamper_AcquiresLeader_UnderUseNpgsqlDataSourceConfigurationAsync() {
    // 1. Build the EF Core-owned data source — exactly like a consumer does.
    var efDataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<WorkCoordinationDbContext>(o => o.UseNpgsql(efDataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    // 2. The fix: register a SEPARATE notification data source. A consumer wires this
    // by passing the same connection string — the helper builds its own pool
    // (MaxPoolSize=4) so notification workers don't compete with EF Core's pool.
    services.AddWhizbangNotificationDataSource(ConnectionString);

    // 3. Standard notification + worker plumbing as a consumer-style host would do.
    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
      new Whizbang.Core.Observability.ServiceInstanceProvider(
        new ConfigurationBuilder().Build()));
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddOptions<WhizbangNotificationOptions>().Configure(o => o.SignalingMode = WorkSignalingMode.ListenNotify);
    services.AddOptions<CommitOrderStamperOptions>().Configure(o => {
      o.PollingInterval = TimeSpan.FromMilliseconds(100);
      o.LeaderElectionRetry = TimeSpan.FromMilliseconds(100);
      o.BatchSize = 100;
    });

    services.AddSingleton<PgSharedNotifyConnection>();
    // #2046: the stamper hears its wakes on the signal bus; this test drives it by its poll.
    services.AddSingleton<Whizbang.Core.Signals.ISignalBus>(Whizbang.Core.Signals.NullSignalBus.Instance);
    services.AddSingleton<PgCommitOrderStamperWorker>();
    // #2044: the stamper leads only through a duty elector. The role elector votes through the same notification
    // data source, so it authenticates the same way the stamper does.
    services.AddSingleton<Whizbang.Core.Startup.IDutyElector>(sp => new PgRoleElector(
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<WhizbangNotificationOptions>>(),
      Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Startup.RoleAssignmentOptions()),
      sp.GetRequiredService<IConfiguration>(),
      sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>(),
      Microsoft.Extensions.Logging.Abstractions.NullLogger<PgRoleElector>.Instance,
      libraryVersion: null,
      notificationDataSource: sp.GetService<ICoordinationDataSource>()));

    await using var sp = services.BuildServiceProvider();

    // 4. Open the DbContext against the live server — this is the precondition
    // that strips credentials from the EF Core data source's public string
    // surfaces (the production failure mode happens after this point).
    await using (var probeScope = sp.CreateAsyncScope()) {
      var ctx = probeScope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
      await ctx.Database.OpenConnectionAsync();
      _ = await new NpgsqlCommand("SELECT 1", (NpgsqlConnection)ctx.Database.GetDbConnection()).ExecuteScalarAsync();
      // A vote is open only to a registered instance.
      await using var register = new NpgsqlCommand(
        "INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at) "
          + "VALUES (@id, 'datasource-svc', 'datasource-host', 1, now(), now())",
        (NpgsqlConnection)ctx.Database.GetDbConnection());
      register.Parameters.AddWithValue("id", sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>().InstanceId);
      _ = await register.ExecuteNonQueryAsync();
    }

    // Sanity check: the EF Core data source's ConnectionString IS stripped.
    // Anyone trying to recover credentials from it gets a passwordless string.
    await Assert.That(efDataSource.ConnectionString.Contains("Password=", StringComparison.OrdinalIgnoreCase))
      .IsFalse()
      .Because("Npgsql strips credentials from NpgsqlDataSource.ConnectionString eagerly — there's no string recovery path");

    // 5. Resolve PgSharedNotifyConnection + PgCommitOrderStamperWorker through DI.
    // Both should automatically pick up INotificationDataSource and use it for
    // OpenConnectionAsync — bypassing the credential-stripping problem.
    var shared = sp.GetRequiredService<PgSharedNotifyConnection>();
    var stamper = sp.GetRequiredService<PgCommitOrderStamperWorker>();

    var leaderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    stamper.OnBecameLeader += () => leaderTcs.TrySetResult();

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await shared.StartAsync(cts.Token);
    await stamper.StartAsync(cts.Token);

    try {
      // 6. The proof: leader is acquired within 5s. Pre-fix this hangs forever
      // because every OpenAsync throws "No password has been provided".
      await leaderTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
      await Assert.That(stamper.IsLeader).IsTrue()
        .Because("worker must authenticate via INotificationDataSource and be voted the stamper's role");
    } finally {
      await stamper.StopAsync(CancellationToken.None);
      await shared.StopAsync(CancellationToken.None);
    }

    await efDataSource.DisposeAsync();
  }

  /// <summary>
  /// **Zero-config proof**: with just <c>AddWhizbangPostgresNotifications()</c> and
  /// no manual <c>AddWhizbangNotificationDataSource</c> call — the platform auto-
  /// discovers a credential-bearing connection string from
  /// <c>IConfiguration:ConnectionStrings</c> and builds the notification data
  /// source itself. This is the "the consumer makes no Whizbang-specific code changes"
  /// path: products configure their connection string in appsettings.json like
  /// they always have, Whizbang figures the rest out.
  /// </summary>
  [Test]
  public async Task ZeroConfig_AutoDiscoversFromConnectionStrings_AcquiresLeaderAsync() {
    // Product-style config: a connection string with credentials registered
    // under any key in IConfiguration:ConnectionStrings — no Whizbang-specific
    // settings needed.
    var config = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> {
        ["ConnectionStrings:appservice-db"] = ConnectionString,
      })
      .Build();

    var efDataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(config);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    services.AddDbContext<WorkCoordinationDbContext>(o => o.UseNpgsql(efDataSource).ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

    // Notice: NO AddWhizbangNotificationDataSource call here. The platform
    // should figure it out from IConfiguration.
    services.AddWhizbangPostgresNotifications();

    services.AddSingleton<Whizbang.Core.Observability.IServiceInstanceProvider>(
      new Whizbang.Core.Observability.ServiceInstanceProvider(config));
    services.AddOptions<WhizbangNotificationOptions>().Configure(o => o.SignalingMode = WorkSignalingMode.ListenNotify);
    services.AddOptions<CommitOrderStamperOptions>().Configure(o => {
      o.PollingInterval = TimeSpan.FromMilliseconds(100);
      o.LeaderElectionRetry = TimeSpan.FromMilliseconds(100);
    });

    await using var sp = services.BuildServiceProvider();

    // Same pre-condition: open DbContext, strip credentials. The stamper leads on the role it is voted (#2044), and a
    // vote is open only to a registered instance, so this one joins the registry first.
    await using (var probeScope = sp.CreateAsyncScope()) {
      var ctx = probeScope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
      await ctx.Database.OpenConnectionAsync();
      await using var register = new NpgsqlCommand(
        "INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at) "
          + "VALUES (@id, 'discovery-svc', 'discovery-host', 1, now(), now())",
        (NpgsqlConnection)ctx.Database.GetDbConnection());
      register.Parameters.AddWithValue("id", sp.GetRequiredService<Whizbang.Core.Observability.IServiceInstanceProvider>().InstanceId);
      _ = await register.ExecuteNonQueryAsync();
    }

    // Auto-discovered INotificationDataSource should be available.
    var discovered = sp.GetRequiredService<INotificationDataSource>();
    await Assert.That(discovered.DataSource).IsNotNull()
      .Because("auto-discovery must find the credential-bearing string in ConnectionStrings:appservice-db");

    // And the stamper should acquire leader through it.
    var stamper = sp.GetRequiredService<PgCommitOrderStamperWorker>();
    var leaderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    stamper.OnBecameLeader += () => leaderTcs.TrySetResult();

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var shared = sp.GetRequiredService<PgSharedNotifyConnection>();
    await shared.StartAsync(cts.Token);
    await stamper.StartAsync(cts.Token);

    try {
      await leaderTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
      await Assert.That(stamper.IsLeader).IsTrue()
        .Because("auto-discovered notification data source must let the stamper authenticate");
    } finally {
      await stamper.StopAsync(CancellationToken.None);
      await shared.StopAsync(CancellationToken.None);
    }

    await efDataSource.DisposeAsync();
  }

  /// <summary>
  /// RED proof: WITHOUT
  /// <see cref="PostgresNotificationsServiceCollectionExtensions.AddWhizbangNotificationDataSource"/>,
  /// a consumer's configuration reproduces the exact production failure — opening
  /// a fresh <see cref="NpgsqlConnection"/> from either
  /// <see cref="NpgsqlConnection.ConnectionString"/> or
  /// <see cref="NpgsqlDataSource.ConnectionString"/> raises
  /// <code>"No password has been provided but the backend requires one
  /// (in SASL/SCRAM-SHA-256)"</code>. This locks the failure mode so anyone
  /// removing the fix sees the production error in CI before deploy.
  /// </summary>
  [Test]
  public async Task WithoutFix_OpeningFromStrippedConnectionString_ReproducesSCRAMFailureAsync() {
    // A consumer's data source: built with credentials, opens against SCRAM Postgres.
    var efDataSource = new NpgsqlDataSourceBuilder(ConnectionString).Build();

    // Force credential stripping the way EF Core does at startup (open + run a query).
    await using (var probe = await efDataSource.OpenConnectionAsync()) {
      await using var cmd = new NpgsqlCommand("SELECT 1", probe);
      _ = await cmd.ExecuteScalarAsync();
    }

    // The bug surface: NpgsqlDataSource.ConnectionString is now password-less.
    var strippedString = efDataSource.ConnectionString;
    await Assert.That(strippedString.Contains("Password=", StringComparison.OrdinalIgnoreCase))
      .IsFalse()
      .Because("Npgsql strips credentials from the data source's public ConnectionString surface");

    // The exact code path that produces the production error:
    //   PgCommitOrderStamperWorker.ExecuteAsync (pre-fix) →
    //     new NpgsqlConnection(resolution.ConnectionString) → OpenAsync()
    // The stripped string lacks Password=, so SCRAM-SHA-256 auth fails with the
    // same NpgsqlException a consumer has been emitting every iteration.
    var ex = await Assert.That(async () => {
      await using var brokenConn = new NpgsqlConnection(strippedString);
      await brokenConn.OpenAsync();
    }).Throws<NpgsqlException>();
    await Assert.That(ex!.Message).Contains("No password has been provided")
      .Because("This is the exact production error: [WRN] PgCommitOrderStamperWorker iteration failed: " +
               "No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)");
    await Assert.That(ex.Message).Contains("SASL/SCRAM-SHA-256");

    // The fix proof: opening through the data source directly DOES authenticate,
    // because Npgsql holds credentials internally. This is what the worker now
    // does when AddWhizbangNotificationDataSource has been registered.
    await using var fixedConn = await efDataSource.OpenConnectionAsync();
    await Assert.That(fixedConn.State).IsEqualTo(System.Data.ConnectionState.Open)
      .Because("dataSource.OpenConnectionAsync() is the only path that works post-stripping — which is what " +
               "INotificationDataSource enables the workers to take");

    await efDataSource.DisposeAsync();
  }
}
