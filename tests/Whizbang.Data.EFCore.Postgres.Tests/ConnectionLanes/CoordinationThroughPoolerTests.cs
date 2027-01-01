// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Tests.Pooler;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2910: the coordination stores and the wake probes keep no session, so they run through a transaction-mode pooler.
/// With <c>ConnectionStrings:db</c> pointing at a pgbouncer in transaction mode (marked
/// <c>Whizbang:Postgres:db:TransactionPooler</c>) and <c>db-direct</c> at the server, the coordination and probe lanes
/// open through the pooler and the stores work there: a role vote under its transaction-scoped lock, a second
/// instance refused while the first holds the role, pending duty work owed and listed, the operating state and the
/// partition candidates read, and each wake probe's tick answers. The signal and stamper lanes stay direct.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/ConnectionLaneRegistration.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
[NotInParallel("connection-lanes")] // votes for a role in the shared role table and runs a pooler beside the lane cases
public class CoordinationThroughPoolerTests : EFCoreTestBase {
  private const string ALIAS = "coordination_alias";
  private const string ROLE = "pooler-role";

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task TheCoordinationStoresAndProbes_WorkThroughATransactionModePoolerAsync(CancellationToken cancellationToken) =>
    await _theStoresAndProbesWorkThroughAsync(PgBouncerPooler.IMAGE, PgBouncerPooler.LENIENT_IGNORED_PARAMETERS, schema: null,
      cancellationToken);

  /// <summary>
  /// Hotfix: Azure Database for PostgreSQL's built-in PgBouncer runs in transaction mode, ignores only
  /// <c>extra_float_digits</c> and tracks no <c>search_path</c> (a PgBouncer before 1.26), so it refuses a <c>search_path</c> startup parameter with
  /// FATAL 08P01. A service in the <c>public</c> schema (the EF model's default schema, reported by the storage driver's
  /// fallback) sends none, so its coordination stores and wake probes work through that pooler; sending
  /// <c>search_path=public</c> crash-looped every pod at startup.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  [Arguments("public")]
  [Arguments(null)]
  public async Task APublicSchemaService_WorksThroughAnAzureLikePooler_ThatRefusesSearchPathAsync(string? schema, CancellationToken cancellationToken) =>
    await _theStoresAndProbesWorkThroughAsync(PgBouncerPooler.AZURE_IMAGE, PgBouncerPooler.AZURE_IGNORED_PARAMETERS, schema,
      cancellationToken);

  /// <summary>
  /// Hotfix: a named schema still sends its <c>search_path</c>, and a pooler that refuses it fails the connection with an
  /// error that names the remedy (<c>track_extra_parameters</c>, or <c>ignore_startup_parameters</c> with the role's
  /// default <c>search_path</c>) rather than the bare 08P01, on the lane and on the connection string alike. The
  /// failure still classifies as the database being unreachable, so the workers back off as before.
  /// </summary>
  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task ANamedSchemaService_ThroughAPoolerThatRefusesSearchPath_FailsNamingTheRemedyAsync(CancellationToken cancellationToken) {
    await using var pooler = await PgBouncerPooler.StartAsync(ConnectionString, ALIAS, cancellationToken,
      ignoreStartupParameters: PgBouncerPooler.AZURE_IGNORED_PARAMETERS, image: PgBouncerPooler.AZURE_IMAGE);
    var pooled = PgBouncerPooler.AliasedConnectionString(ConnectionString, pooler, ALIAS);
    await using var provider = _host(new Pod(), pooled, schema: "named_svc");
    var lane = provider.GetRequiredService<ICoordinationDataSource>();
    var resolution = new NotificationConnectionStringResolver.Resolution(
      PgSearchPath.Apply(pooled, "named_svc"), NotificationConnectionStringResolver.ResolutionSource.PooledKeyFallback);

    var onTheLane = await _failureOfAsync(NotificationConnectionPlan.ForCoordination(lane, resolution), cancellationToken);
    var onTheString = await _failureOfAsync(NotificationConnectionPlan.ForCoordination(null, resolution), cancellationToken);

    foreach (var failure in new[] { onTheLane, onTheString }) {
      await Assert.That(failure).IsTypeOf<NpgsqlException>();
      await Assert.That(failure!.Message).Contains("track_extra_parameters").And.Contains("search_path");
      await Assert.That(failure.InnerException).IsTypeOf<PostgresException>();
      await Assert.That(((PostgresException)failure.InnerException!).SqlState).IsEqualTo("08P01");
      await Assert.That(TransientDatabaseFailure.TryClassify(failure, out var transient) && transient.MeansDatabaseUnavailable).IsTrue()
        .Because("the workers keep backing off on it as they did on the bare 08P01");
    }
  }

  private static async Task<Exception?> _failureOfAsync(NotificationConnectionPlan plan, CancellationToken cancellationToken) {
    try {
      await using var connection = await plan.OpenAsync(cancellationToken);
      return null;
    } catch (NpgsqlException e) {
      return e;
    }
  }

  private async Task _theStoresAndProbesWorkThroughAsync(
      string image, string ignoreStartupParameters, string? schema, CancellationToken cancellationToken) {
    await using var pooler = await PgBouncerPooler.StartAsync(ConnectionString, ALIAS, cancellationToken,
      ignoreStartupParameters: ignoreStartupParameters, image: image);
    var pooled = PgBouncerPooler.AliasedConnectionString(ConnectionString, pooler, ALIAS);
    var a = await _joinAsync(cancellationToken);
    var b = await _joinAsync(cancellationToken);
    await using var provider = _host(a, pooled, schema);
    var lane = provider.GetRequiredService<ICoordinationDataSource>();
    var probeLane = provider.GetRequiredService<IProbeDataSource>();

    var coordinationPort = new NpgsqlConnectionStringBuilder(lane.DataSource!.ConnectionString).Port;
    var probePort = new NpgsqlConnectionStringBuilder(probeLane.DataSource!.ConnectionString).Port;
    var stamperPort = new NpgsqlConnectionStringBuilder(provider.GetRequiredService<IStamperDataSource>().DataSource!.ConnectionString).Port;
    var signalPort = new NpgsqlConnectionStringBuilder(provider.GetRequiredService<INotificationDataSource>().DataSource!.ConnectionString).Port;

    // A role vote takes its transaction-scoped lock through the pooler; while it is held a second instance is refused.
    var first = await _elector(provider, a, lane).TryAcquireAsync(ROLE, cancellationToken);
    var held = await first.Grant!.VerifyStillHeldAsync(cancellationToken);
    var refused = await _elector(provider, b, lane).TryAcquireAsync(ROLE, cancellationToken);

    var duties = new PgPendingDutyWorkStore(provider.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
      Options.Create(_roles()), provider.GetRequiredService<IConfiguration>(), a, notificationDataSource: lane);
    await duties.OweAsync(ROLE, "pooled-work", cancellationToken);
    var owed = await duties.ListOwedAsync(ROLE, cancellationToken);
    await first.Grant.DisposeAsync();

    // The driver's own store: its state goes through the pooler, its place is read on the direct lane.
    var state = provider.GetRequiredService<PgOperatingStateStore>();
    var (_, database) = await state.CurrentDatabaseAsync(cancellationToken);
    _ = await state.ReadAsync(cancellationToken);
    var partitions = new PgPartitionAssignmentStore(provider.GetRequiredService<IOptions<WhizbangNotificationOptions>>(),
      provider.GetRequiredService<IConfiguration>(), notificationDataSource: lane);
    _ = await partitions.ReadCandidatesAsync(cancellationToken);

    var answered = new List<string>();
    foreach (var (start, tick) in _probes(provider, a, probeLane, answered)) {
      await start(new NoSink(), cancellationToken);
      await tick(cancellationToken);
    }

    await Assert.That(coordinationPort).IsEqualTo(pooler.GetMappedPublicPort(PgBouncerPooler.PORT));
    await Assert.That(probePort).IsEqualTo(pooler.GetMappedPublicPort(PgBouncerPooler.PORT));
    await Assert.That(stamperPort).IsNotEqualTo(coordinationPort).Because("the stamper stays direct");
    await Assert.That(signalPort).IsNotEqualTo(coordinationPort).Because("LISTEN needs a session");
    await Assert.That(new NpgsqlConnectionStringBuilder(lane.DataSource.ConnectionString).NoResetOnClose).IsTrue();
    await Assert.That(first.Grant).IsNotNull();
    await Assert.That(held).IsTrue();
    await Assert.That(refused.Grant).IsNull().Because("the first instance holds the role");
    await Assert.That(owed.Select(w => w.WorkKey)).Contains("pooled-work");
    await Assert.That(database).IsEqualTo(new NpgsqlConnectionStringBuilder(ConnectionString).Database)
      .Because("the database's place is the direct connection's, never the pooler's alias, so a binding recorded "
        + "before the coordination lane moved to the pooler still matches");
    await Assert.That(answered).IsEquivalentTo(["outbox", "inbox", "perspective", "schedule"])
      .Because($"every wake probe answers through the pooler: {string.Join(", ", answered)}");
  }

  private static RoleAssignmentOptions _roles() {
    var options = new RoleAssignmentOptions { ProgressWindow = TimeSpan.Zero };
    options.Roles.Add(ROLE);
    return options;
  }

  private static PgRoleElector _elector(IServiceProvider provider, Pod pod, ICoordinationDataSource lane) => new(
    provider.GetRequiredService<IOptions<WhizbangNotificationOptions>>(), Options.Create(_roles()),
    provider.GetRequiredService<IConfiguration>(), pod, NullLogger<PgRoleElector>.Instance, libraryVersion: null,
    notificationDataSource: lane);

  // The four wake probes, each on the probe lane, reporting what it answered; a fake clock never fires their timers, so
  // each runs only the tick the test asks for.
  private static List<(Func<ISignalSink, CancellationToken, Task> Start, Func<CancellationToken, ValueTask> Tick)> _probes(
      IServiceProvider provider, Pod pod, IProbeDataSource lane, List<string> answered) {
    var clock = new FakeTimeProvider();
    var options = provider.GetRequiredService<IOptions<WhizbangNotificationOptions>>();
    var configuration = provider.GetRequiredService<IConfiguration>();
    var logs = provider.GetRequiredService<ILoggerFactory>();
    var outbox = new PgOutboxWorkAvailablePollSource(clock, options, configuration, pod, logs.CreateLogger<PgOutboxWorkAvailablePollSource>(),
      notificationDataSource: lane) { DatabaseAvailability = new Answers(answered, "outbox") };
    var inbox = new PgInboxWorkAvailablePollSource(clock, options, configuration, pod, logs.CreateLogger<PgInboxWorkAvailablePollSource>(),
      notificationDataSource: lane) { DatabaseAvailability = new Answers(answered, "inbox") };
    var perspective = new PgPerspectiveWorkAvailablePollSource(clock, options, configuration, pod, logs.CreateLogger<PgPerspectiveWorkAvailablePollSource>(),
      notificationDataSource: lane) { DatabaseAvailability = new Answers(answered, "perspective") };
    var schedule = new PgScheduleDuePollSource(clock, options, configuration, pod, logs.CreateLogger<PgScheduleDuePollSource>(),
      notificationDataSource: lane) { DatabaseAvailability = new Answers(answered, "schedule") };
    return [
      (outbox.StartAsync, outbox.TickForTestsAsync),
      (inbox.StartAsync, inbox.TickForTestsAsync),
      (perspective.StartAsync, perspective.TickForTestsAsync),
      (schedule.StartAsync, schedule.TickForTestsAsync),
    ];
  }

  private ServiceProvider _host(Pod pod, string pooled, string? schema = null) {
    var services = new ServiceCollection();
    // The storage driver's fallback reports the EF model's default schema: "public" for a single-schema service.
    if (schema is not null) {
      services.AddSingleton<INotificationConnectionStringFallback>(new SchemaFallback(schema));
    }
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db"] = pooled,
      ["ConnectionStrings:db-direct"] = ConnectionString,
      ["Whizbang:Postgres:db:TransactionPooler"] = "true",
    }).Build());
    services.AddSingleton<IServiceInstanceProvider>(pod);
    services.AddWhizbangPostgresNotifications();
    return services.BuildServiceProvider();
  }

  private async Task<Pod> _joinAsync(CancellationToken cancellationToken) {
    var pod = new Pod();
    await using var context = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions());
    await coordinator.RecordHeartbeatAsync(new HeartbeatRequest(pod.InstanceId, pod.ServiceName, pod.HostName, 1), cancellationToken);
    return pod;
  }

  private sealed class Pod : IServiceInstanceProvider {
    public Guid InstanceId { get; } = (Guid)TrackedGuid.New();
    public string ServiceName => "pooler-svc";
    public string HostName => "pooler-host";
    public int ProcessId => 1;
    public ServiceInstanceInfo ToInfo() => new() { InstanceId = InstanceId, ServiceName = ServiceName, HostName = HostName, ProcessId = ProcessId };
  }

  /// <summary>Records each probe that reached the database and answered; a failed tick reports a failure instead.</summary>
  private sealed class Answers(List<string> answered, string name) : IDatabaseAvailability {
    public bool IsAvailable => true;
    public TimeSpan WaitBeforeAttempt => TimeSpan.Zero;
    public TimeSpan ReportFailure(Exception exception) {
      lock (answered) {
        answered.Add($"{name} failed: {exception.Message}");
      }
      return TimeSpan.Zero;
    }
    public void ReportSuccess() {
      lock (answered) {
        answered.Add(name);
      }
    }
#pragma warning disable CS0067 // never raised: the probes only report to this fake
    public event Action<bool>? AvailabilityChanged;
#pragma warning restore CS0067
  }

  private sealed class SchemaFallback(string schema) : INotificationConnectionStringFallback {
    public string? GetConnectionString() => null;
    public string? GetSearchPath() => schema;
  }

  private sealed class NoSink : ISignalSink {
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default) where TSignal : ISignal =>
      ValueTask.CompletedTask;
  }
}
