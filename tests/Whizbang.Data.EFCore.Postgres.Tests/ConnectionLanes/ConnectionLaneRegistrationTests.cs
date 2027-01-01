// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2910: the single notification pool of eight is three small lanes, each its own data source with its own size and
/// application name: the reserved signal lane (<c>whizbang-&lt;instance&gt;</c>, unchanged), the coordination lane and
/// the probe lane. Each resolves its string through the one resolver with its own role (#2917).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/ConnectionLaneRegistration.cs</code-under-test>
[Category("Shard1")]
public class ConnectionLaneRegistrationTests {
  private const string DIRECT = "Host=direct-host;Username=tenant-user;Password=secret-value";
  private const string POOLED = "Host=pooled-host;Username=tenant-user;Password=secret-value";
  private const string SIGNAL = "Host=signal-host;Username=tenant-user;Password=secret-value";
  // Nothing listens on port 1, so an open fails at once with a connection error, never a disposal.
  private const string REFUSING = "Host=127.0.0.1;Port=1;Username=tenant-user;Password=secret-value;Timeout=2";

  private static ServiceCollection _host(Dictionary<string, string?>? settings = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(configuration));
    services.AddWhizbangPostgresNotifications();
    return services;
  }

  private static Dictionary<string, string?> _keyed(params (string Key, string? Value)[] extra) {
    var settings = new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db-direct"] = DIRECT,
      ["ConnectionStrings:db"] = POOLED,
    };
    foreach (var (key, value) in extra) {
      settings[key] = value;
    }
    return settings;
  }

  private static NpgsqlConnectionStringBuilder _settingsOf(NpgsqlDataSource? dataSource) => new(dataSource!.ConnectionString);

  /// <summary>
  /// #2910: the signal and stamper lanes are direct (<c>&lt;key&gt;-direct</c>); the coordination and probe lanes keep no
  /// session, so they go through the pooled <c>&lt;key&gt;</c> (a transaction-mode pooler in front of the server). The
  /// stamper's lane is one unpooled connection, held only while this instance holds the stamper's role.
  /// </summary>
  [Test]
  public async Task TheLanes_AreSeparateDataSources_SizedNamedAndRoutedPerLaneAsync() {
    await using var provider = _host(_keyed()).BuildServiceProvider();
    var instance = provider.GetRequiredService<IServiceInstanceProvider>().InstanceId;

    var signal = provider.GetRequiredService<INotificationDataSource>().DataSource;
    var coordination = provider.GetRequiredService<ICoordinationDataSource>().DataSource;
    var probe = provider.GetRequiredService<IProbeDataSource>().DataSource;
    var stamper = provider.GetRequiredService<IStamperDataSource>().DataSource;

    await Assert.That(new object?[] { signal, coordination, probe, stamper }.Distinct()).Count().IsEqualTo(4);

    await Assert.That(_settingsOf(signal).ApplicationName).IsEqualTo($"whizbang-{instance:D}")
      .Because("claim_work and wh_live_instances match the LISTEN connection's name by equality");
    await Assert.That(_settingsOf(coordination).ApplicationName).IsEqualTo($"whizbang-{instance:D}-coordination");
    await Assert.That(_settingsOf(probe).ApplicationName).IsEqualTo($"whizbang-{instance:D}-probe");
    await Assert.That(_settingsOf(stamper).ApplicationName).IsEqualTo($"whizbang-{instance:D}-stamper");

    await Assert.That(_settingsOf(signal).MaxPoolSize).IsEqualTo(3);
    await Assert.That(_settingsOf(coordination).MaxPoolSize).IsEqualTo(2);
    await Assert.That(_settingsOf(probe).MaxPoolSize).IsEqualTo(1);
    await Assert.That(_settingsOf(stamper).Pooling).IsFalse()
      .Because("the stamper's one connection lives for its tenure, and an idle pooled one would outlive the role");

    await Assert.That(_settingsOf(signal).Host).IsEqualTo("direct-host");
    await Assert.That(_settingsOf(stamper).Host).IsEqualTo("direct-host");
    await Assert.That(_settingsOf(coordination).Host).IsEqualTo("pooled-host");
    await Assert.That(_settingsOf(probe).Host).IsEqualTo("pooled-host");
  }

  /// <summary>With only <c>&lt;key&gt;-direct</c> configured (no pooler), every lane runs on it.</summary>
  [Test]
  public async Task WithOnlyADirectEntry_ThePooledLanesRunOnItAsync() {
    await using var provider = _host(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db-direct"] = DIRECT,
    }).BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).Host).IsEqualTo("direct-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource).Host).IsEqualTo("direct-host");
  }

  [Test]
  public async Task EachLane_TakesItsSizeFromConfigurationAsync() {
    await using var provider = _host(_keyed(
      ("Whizbang:ConnectionLanes:SignalSize", "2"),
      ("Whizbang:ConnectionLanes:CoordinationSize", "6"),
      ("Whizbang:ConnectionLanes:ProbeSize", "2"))).BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<INotificationDataSource>().DataSource).MaxPoolSize).IsEqualTo(2);
    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).MaxPoolSize).IsEqualTo(6);
    await Assert.That(_settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource).MaxPoolSize).IsEqualTo(2);
  }

  /// <summary>Only the signal lane reads <c>&lt;key&gt;-signal</c>; the stamper stays on <c>&lt;key&gt;-direct</c>.</summary>
  [Test]
  public async Task OnlyTheSignalLane_ReadsTheSignalSuffixAsync() {
    await using var provider = _host(_keyed(("ConnectionStrings:db-signal", SIGNAL))).BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<INotificationDataSource>().DataSource).Host).IsEqualTo("signal-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<IStamperDataSource>().DataSource).Host).IsEqualTo("direct-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).Host).IsEqualTo("pooled-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource).Host).IsEqualTo("pooled-host");
  }

  /// <summary>A lane takes the command timeout key of the entry its string came from.</summary>
  [Test]
  public async Task ALane_TakesTheTimeoutKeyOfItsEntryAsync() {
    await using var provider = _host(_keyed(
      ("ConnectionStrings:db-signal", SIGNAL),
      ("Whizbang:Postgres:db-signal:CommandTimeoutSeconds", "41"),
      ("Whizbang:Postgres:db-direct:CommandTimeoutSeconds", "42"),
      ("Whizbang:Postgres:db:CommandTimeoutSeconds", "43"))).BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<INotificationDataSource>().DataSource).CommandTimeout).IsEqualTo(41);
    await Assert.That(_settingsOf(provider.GetRequiredService<IStamperDataSource>().DataSource).CommandTimeout).IsEqualTo(42);
    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).CommandTimeout).IsEqualTo(43);
  }

  /// <summary>
  /// The notification data source's string, given in code, wins over configuration for the direct lanes; the pooled
  /// lanes keep the pooled <c>&lt;key&gt;</c> when one is configured, and take the string otherwise.
  /// </summary>
  [Test]
  public async Task AnExplicitNotificationDataSourceString_BuildsTheDirectLanes_AndThePooledOnesWithoutAPooledKeyAsync() {
    var services = _host(_keyed());
    services.AddWhizbangNotificationDataSource("Host=explicit-host;Username=tenant-user;Password=secret-value");
    await using var provider = services.BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<INotificationDataSource>().DataSource).Host).IsEqualTo("explicit-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<IStamperDataSource>().DataSource).Host).IsEqualTo("explicit-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).Host).IsEqualTo("pooled-host");
    await Assert.That(_settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource).Host).IsEqualTo("pooled-host");

    var withoutPooledKey = new ServiceCollection();
    withoutPooledKey.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(new ConfigurationBuilder().Build()));
    withoutPooledKey.AddWhizbangNotificationDataSource("Host=explicit-host;Username=tenant-user;Password=secret-value");
    await using var bare = withoutPooledKey.BuildServiceProvider();
    await Assert.That(_settingsOf(bare.GetRequiredService<ICoordinationDataSource>().DataSource).Host).IsEqualTo("explicit-host");
    await Assert.That(_settingsOf(bare.GetRequiredService<ICoordinationDataSource>().DataSource).MaxPoolSize).IsEqualTo(2);
  }

  /// <summary>Registered alone, with no configuration in the host, the explicit string still builds the lanes.</summary>
  [Test]
  public async Task AnExplicitString_WithNoConfigurationRegistered_BuildsTheLanesAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(new ConfigurationBuilder().Build()));
    services.AddWhizbangNotificationDataSource("Host=explicit-host;Username=tenant-user;Password=secret-value");
    await using var provider = services.BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource).Host).IsEqualTo("explicit-host");
  }

  /// <summary>With no credential in configuration every lane borrows the application's data source and owns none.</summary>
  [Test]
  public async Task WithNoCredential_EveryLaneBorrowsTheApplicationsDataSourceAsync() {
    var application = NpgsqlDataSource.Create(REFUSING);
    var services = _host();
    services.AddSingleton(application);
    var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ICoordinationDataSource>().DataSource).IsSameReferenceAs(application);
    await Assert.That(provider.GetRequiredService<IProbeDataSource>().DataSource).IsSameReferenceAs(application);
    await Assert.That(provider.GetRequiredService<IStamperDataSource>().DataSource).IsSameReferenceAs(application);
    await provider.DisposeAsync();

    await Assert.That(await _openFailureAsync(application)).IsNotTypeOf<ObjectDisposedException>()
      .Because("the lanes borrowed the application's data source; disposing the host must not dispose it");
    await application.DisposeAsync();
  }

  [Test]
  public async Task WithNothingAtAll_EveryLaneHasNoDataSourceAsync() {
    await using var provider = _host().BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<ICoordinationDataSource>().DataSource).IsNull();
    await Assert.That(provider.GetRequiredService<IProbeDataSource>().DataSource).IsNull();
    await Assert.That(provider.GetRequiredService<IStamperDataSource>().DataSource).IsNull();
  }

  /// <summary>
  /// The coordination and probe lanes on an entry marked as behind a transaction pooler need no session, so they do not
  /// warn; they skip the session reset on close (#2347) and stay open long and warm, as the pooled path does. The signal
  /// lane on it is left as it was, and warns once.
  /// </summary>
  [Test]
  public async Task ThePooledLanesOnAPoolerEntry_DoNotWarn_AndSkipTheSessionReset_WhileTheSignalLaneWarnsAsync() {
    var logged = new List<string>();
    var services = _host(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db"] = POOLED,
      ["Whizbang:Postgres:db:TransactionPooler"] = "true",
    });
    services.AddLogging(b => b.AddProvider(new ListLoggerProvider(logged)));
    await using var provider = services.BuildServiceProvider();

    var coordination = provider.GetRequiredService<ICoordinationDataSource>().DataSource;
    var probe = provider.GetRequiredService<IProbeDataSource>().DataSource;
    var quiet = logged.Count(m => m.Contains("TransactionPooler", StringComparison.Ordinal));
    var signal = provider.GetRequiredService<INotificationDataSource>().DataSource;

    await Assert.That(quiet).IsEqualTo(0).Because("the coordination stores and the probes keep no session");
    await Assert.That(_settingsOf(coordination).NoResetOnClose).IsTrue();
    await Assert.That(_settingsOf(probe).NoResetOnClose).IsTrue();
    // A pooler client connection holds no backend between transactions, but each new one costs the pooler a login.
    await Assert.That(_settingsOf(coordination).ConnectionIdleLifetime).IsEqualTo(1800);
    await Assert.That(_settingsOf(coordination).MinPoolSize).IsEqualTo(1);
    await Assert.That(_settingsOf(probe).ConnectionIdleLifetime).IsEqualTo(1800);
    await Assert.That(_settingsOf(probe).MinPoolSize).IsEqualTo(1);
    // The signal lane is a server backend: unchanged, whatever its entry says.
    await Assert.That(_settingsOf(signal).NoResetOnClose).IsFalse();
    await Assert.That(_settingsOf(signal).ConnectionIdleLifetime).IsEqualTo(300);
    await Assert.That(_settingsOf(signal).MinPoolSize).IsEqualTo(0);
    await Assert.That(logged.Count(m => m.Contains("TransactionPooler", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("LISTEN needs a session, which a transaction-mode pooler does not keep");
  }

  /// <summary>A lane on an entry not marked as behind a pooler keeps Npgsql's session reset and idle lifetime.</summary>
  [Test]
  public async Task ALaneOnAnUnmarkedEntry_KeepsTheSessionResetAndIdleLifetimeAsync() {
    await using var provider = _host(_keyed()).BuildServiceProvider();

    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).NoResetOnClose).IsFalse();
    await Assert.That(_settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource).ConnectionIdleLifetime).IsEqualTo(300);
  }

  /// <summary>A pooled lane on a marked entry keeps the lifetime and warmth its string sets, capped at the lane's size.</summary>
  [Test]
  public async Task APooledLane_KeepsWhatItsStringSets_AndWarmsNoMoreThanItsSizeAsync() {
    await using var provider = _host(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db"] = POOLED + ";Connection Idle Lifetime=90",
      ["Whizbang:Postgres:db:TransactionPooler"] = "true",
      ["Whizbang:ConnectionLanes:PooledMinPoolSize"] = "5",
    }).BuildServiceProvider();

    var coordination = _settingsOf(provider.GetRequiredService<ICoordinationDataSource>().DataSource);
    var probe = _settingsOf(provider.GetRequiredService<IProbeDataSource>().DataSource);

    await Assert.That(coordination.ConnectionIdleLifetime).IsEqualTo(90);
    await Assert.That(coordination.MinPoolSize).IsEqualTo(2).Because("the coordination lane holds two");
    await Assert.That(probe.MinPoolSize).IsEqualTo(1).Because("the probe lane holds one");
  }

  /// <summary>
  /// A lane disposes only a data source it built. Opening is the observable: a disposed data source refuses with
  /// <see cref="ObjectDisposedException"/>, a live one tries the (refusing) server and fails with something else.
  /// </summary>
  [Test]
  public async Task TheLaneDataSource_OwnsOnlyWhatItBuiltAsync() {
    var borrowed = NpgsqlDataSource.Create(REFUSING);
    await new ConnectionLaneDataSource(borrowed).DisposeAsync();
    await Assert.That(await _openFailureAsync(borrowed)).IsNotTypeOf<ObjectDisposedException>();

    var owned = NpgsqlDataSource.Create(REFUSING);
    await new ConnectionLaneDataSource(owned, ownsDataSource: true).DisposeAsync();
    await Assert.That(await _openFailureAsync(owned)).IsTypeOf<ObjectDisposedException>();

    await new ConnectionLaneDataSource(null, ownsDataSource: true).DisposeAsync();
    await Assert.That(() => new ConnectionLaneDataSource(null!)).Throws<ArgumentNullException>();
    await borrowed.DisposeAsync();
  }

  private static async Task<Exception?> _openFailureAsync(NpgsqlDataSource dataSource) {
    try {
      await using var connection = await dataSource.OpenConnectionAsync();
      return null;
    } catch (Exception ex) {
      return ex;
    }
  }

  [Test]
  [Arguments(ConnectionRole.Signal, "")]
  [Arguments(ConnectionRole.Coordination, "-coordination")]
  [Arguments(ConnectionRole.Probe, "-probe")]
  [Arguments(ConnectionRole.Maintenance, "-maintenance")]
  [Arguments(ConnectionRole.Stamper, "-stamper")]
  [Arguments(ConnectionRole.Pooled, "-probe")]
  [Arguments(ConnectionRole.ReadOnly, "-probe")]
  public async Task EachLane_HasItsApplicationNameAsync(ConnectionRole role, string suffix) {
    var instance = Guid.Parse("0193d4a4-0000-7000-8000-000000000001");

    await Assert.That(ConnectionLaneRegistration.ApplicationNameOf(instance, role)).IsEqualTo($"whizbang-{instance:D}{suffix}");
    await Assert.That(ConnectionLaneRegistration.ApplicationNameOf(instance, role).Length).IsLessThanOrEqualTo(63)
      .Because("Postgres truncates an application name past NAMEDATALEN - 1");
  }

  /// <summary>
  /// Hotfix: a service in the <c>public</c> schema (the EF model's default schema is <c>public</c>, or none is known)
  /// sends no <c>search_path</c> startup parameter on any lane. Azure's built-in PgBouncer (transaction mode) refuses a
  /// startup parameter it neither ignores nor tracks with FATAL 08P01, which crash-looped every pod; <c>public</c> is the
  /// server's default, so the parameter bought nothing.
  /// </summary>
  [Test]
  [Arguments(ConnectionRole.Coordination, "public")]
  [Arguments(ConnectionRole.Coordination, "\"public\"")]
  [Arguments(ConnectionRole.Coordination, null)]
  [Arguments(ConnectionRole.Probe, "public")]
  [Arguments(ConnectionRole.Probe, null)]
  [Arguments(ConnectionRole.Signal, "public")]
  [Arguments(ConnectionRole.Stamper, "public")]
  public async Task APublicSchemaService_SendsNoSearchPathOnTheLaneAsync(ConnectionRole role, string? schema) {
    var services = _host(_keyed());
    services.AddSingleton<INotificationConnectionStringFallback>(new SchemaFallback(schema));
    await using var provider = services.BuildServiceProvider();

    var (dataSource, _) = ConnectionLaneRegistration.Build(provider, role);

    await Assert.That(_settingsOf(dataSource).SearchPath).IsNull()
      .Because("a transaction-mode pooler that does not track search_path refuses it as a startup parameter");
  }

  /// <summary>A named schema keeps its search path on every lane: the lanes issue unqualified SQL that lives there.</summary>
  [Test]
  [Arguments(ConnectionRole.Coordination)]
  [Arguments(ConnectionRole.Probe)]
  [Arguments(ConnectionRole.Signal)]
  public async Task ANamedSchemaService_KeepsItsSearchPathOnTheLaneAsync(ConnectionRole role) {
    var services = _host(_keyed());
    services.AddSingleton<INotificationConnectionStringFallback>(new SchemaFallback("svc_schema"));
    await using var provider = services.BuildServiceProvider();

    var (dataSource, _) = ConnectionLaneRegistration.Build(provider, role);

    await Assert.That(_settingsOf(dataSource).SearchPath).IsEqualTo("svc_schema");
  }

  private sealed class SchemaFallback(string? schema) : INotificationConnectionStringFallback {
    public string? GetConnectionString() => null;
    public string? GetSearchPath() => schema;
  }

  /// <summary>
  /// A maintenance slot is named <c>whizbang-&lt;instance&gt;-maintenance-&lt;n&gt;</c>, numbered from 1, so a reader
  /// of <c>pg_stat_activity</c> (the heavy-work admission count, an operator) can count the lane's backends by prefix,
  /// and the largest slot number still fits the server's name length.
  /// </summary>
  [Test]
  public async Task EachMaintenanceSlot_IsNamedForItsNumber_UnderTheLanePrefixAsync() {
    var instance = Guid.Parse("0193d4a4-0000-7000-8000-000000000001");

    await Assert.That(ConnectionLaneNames.MaintenanceSlot(instance, 1)).IsEqualTo($"whizbang-{instance:D}-maintenance-1");
    await Assert.That(ConnectionLaneNames.MaintenanceSlot(instance, ConnectionLaneOptions.MAX_MAINTENANCE_SIZE))
      .IsEqualTo($"whizbang-{instance:D}-maintenance-{ConnectionLaneOptions.MAX_MAINTENANCE_SIZE}");
    await Assert.That(ConnectionLaneNames.MaintenanceSlot(instance, ConnectionLaneOptions.MAX_MAINTENANCE_SIZE).Length).IsLessThanOrEqualTo(63);
    await Assert.That(ConnectionLaneNames.MaintenanceSlot(instance, 2)).StartsWith(ConnectionLaneNames.MaintenanceSlotPrefix(instance));
    await Assert.That(ConnectionLaneNames.MaintenanceSlotPrefix(instance)).IsEqualTo($"whizbang-{instance:D}-maintenance-");
    await Assert.That(() => ConnectionLaneNames.MaintenanceSlot(instance, 0)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  [Arguments(ConnectionRole.Signal, 4)]
  [Arguments(ConnectionRole.Coordination, 5)]
  [Arguments(ConnectionRole.Probe, 6)]
  [Arguments(ConnectionRole.Maintenance, 7)]
  [Arguments(ConnectionRole.Stamper, 1)]
  [Arguments(ConnectionRole.Pooled, 6)]
  [Arguments(ConnectionRole.ReadOnly, 6)]
  public async Task EachLane_IsSizedByItsOwnOptionAsync(ConnectionRole role, int expected) {
    var lanes = new ConnectionLaneOptions { SignalSize = 4, CoordinationSize = 5, ProbeSize = 6, MaintenanceSize = 7 };

    await Assert.That(ConnectionLaneRegistration.SizeOf(lanes, role)).IsEqualTo(expected);
  }

  /// <summary>
  /// #2910: the maintenance lane resolves the maintenance role (<c>-maintenance</c>, then <c>-direct</c>, then the key),
  /// takes a credential-bearing entry when the role's own has no secret, and is absent (logged once) with none: a slot
  /// is unpooled and needs its own credentials, so the application's data source is never borrowed.
  /// </summary>
  [Test]
  [Arguments("own", "Host=maint;Username=u;Password=p", "maint")]
  [Arguments("secretless-then-other", "Host=nosecret;Username=u", "other")]
  [Arguments("none", "Host=nosecret;Username=u", null)]
  public async Task TheMaintenanceLane_ResolvesTheMaintenanceRole_AndNeedsACredentialAsync(string shape, string own, string? expectedHost) {
    var settings = new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db-maintenance"] = own,
      ["Whizbang:ConnectionLanes:MaintenanceSize"] = "3",
    };
    if (shape == "secretless-then-other") {
      settings["ConnectionStrings:other"] = "Host=other;Username=u;Password=p";
    }
    var logs = new List<string>();
    var services = _host(settings);
    services.AddSingleton<ILoggerProvider>(new ListLoggerProvider(logs));
    services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
    await using var provider = services.BuildServiceProvider();

    await using var lane = ConnectionLaneRegistration.BuildMaintenanceLane(provider, configure: null);

    if (expectedHost is null) {
      await Assert.That(lane).IsNull();
      await Assert.That(logs).Contains(m => m.Contains("No maintenance lane", StringComparison.Ordinal));
      return;
    }
    await Assert.That(lane!.Size).IsEqualTo(3);
    await using var lease = await lane.AcquireAsync(Whizbang.Core.Workers.MaintenanceLaneSlot.Light, CancellationToken.None);
    await Assert.That(MaintenanceLane.ApplicationNameOf(lease)).StartsWith("whizbang-");
    await Assert.That(MaintenanceLane.ConnectionStringOf(lease)).Contains($"Host={expectedHost}");
  }

  [Test]
  public async Task TheMaintenanceLane_TakesTheExplicitNotificationString_WithNoConfigurationLoggerOrClockAsync() {
    var services = new ServiceCollection();
    services.AddOptions<WhizbangNotificationOptions>();
    ConnectionLaneRegistration.AddLaneOptions(services);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(new ConfigurationBuilder().Build()));
    services.AddSingleton(new ExplicitNotificationConnectionString("Host=explicit;Username=u;Password=p"));
    await using var provider = services.BuildServiceProvider();

    await using var lane = ConnectionLaneRegistration.BuildMaintenanceLane(provider, configure: null);

    await using var lease = await lane!.AcquireAsync(Whizbang.Core.Workers.MaintenanceLaneSlot.Heavy, CancellationToken.None);
    await Assert.That(MaintenanceLane.ConnectionStringOf(lease)).Contains("Host=explicit");
  }

  private sealed class ListLoggerProvider(List<string> sink) : ILoggerProvider {
    public ILogger CreateLogger(string categoryName) => new ListLogger(sink);
    public void Dispose() { }

    private sealed class ListLogger(List<string> sink) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
        lock (sink) {
          sink.Add(formatter(state, exception));
        }
      }
    }
  }
}
