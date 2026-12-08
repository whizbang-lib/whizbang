// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Core.Tests.Notifications;

/// <summary>
/// #2909 and #2915 wired turn-key: the instance's one shared database-unavailable state is registered by the defaults
/// and bound from <c>Whizbang:DatabaseAvailability</c>, every wake probe and every startup work session gets it, with
/// nothing configured by the host, and no wake probe shares the LISTEN connection's pool.
/// </summary>
public class DatabaseAvailabilityWiringTests {
  private static ServiceProvider _build(Dictionary<string, string?>? settings = null) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build());
    services.AddLogging();
    services.AddSingleton<IServiceInstanceProvider, ServiceInstanceProvider>();
    services.AddSingleton<IWorkNotificationListener, NoOpWorkNotificationListener>();
    services.AddSingleton<ISchemaReadyGate>(SchemaReadyGate.AlreadyReady());
    services.AddWhizbangPostgresNotifications();
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task TheDefaults_RegisterOneSharedStatePerInstanceAsync() {
    await using var provider = _build();

    var availability = provider.GetRequiredService<IDatabaseAvailability>();

    await Assert.That(availability).IsTypeOf<DatabaseAvailability>();
    await Assert.That(ReferenceEquals(availability, provider.GetRequiredService<IDatabaseAvailability>())).IsTrue();
    await Assert.That(availability.IsAvailable).IsTrue();
  }

  [Test]
  public async Task TheOptions_BindFromConfiguration_AndAreValidatedAsync() {
    await using var bound = _build(new() { ["Whizbang:DatabaseAvailability:RefusalFloor"] = "00:00:09" });
    await using var invalid = _build(new() { ["Whizbang:DatabaseAvailability:InitialBackoff"] = "00:00:00" });

    await Assert.That(bound.GetRequiredService<IOptions<DatabaseAvailabilityOptions>>().Value.RefusalFloor)
      .IsEqualTo(TimeSpan.FromSeconds(9));
    await Assert.That(() => invalid.GetRequiredService<IOptions<DatabaseAvailabilityOptions>>().Value)
      .Throws<OptionsValidationException>();
  }

  [Test]
  public async Task WithoutConfiguration_TheDefaultsBindAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<DatabaseAvailabilityOptions>>().Value.RefusalFloor)
      .IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(provider.GetRequiredService<IDatabaseAvailability>().WaitBeforeAttempt).IsEqualTo(TimeSpan.Zero);
  }

  [Test]
  public async Task EveryWakeProbe_GetsTheSharedState_AndTheProbeLaneNeverTheListenConnectionsPoolAsync() {
    await using var provider = _build(new() { ["ConnectionStrings:app-db"] = "Host=h;Database=d;Username=u;Password=p" });
    var availability = provider.GetRequiredService<IDatabaseAvailability>();

    var probes = provider.GetServices<ISignalSource>().OfType<PgOutboxWorkAvailablePollSource>().Cast<object>()
      .Concat(provider.GetServices<ISignalSource>().OfType<PgInboxWorkAvailablePollSource>())
      .Concat(provider.GetServices<ISignalSource>().OfType<PgPerspectiveWorkAvailablePollSource>())
      .Concat(provider.GetServices<ISignalSource>().OfType<PgScheduleDuePollSource>())
      .ToList();

    await Assert.That(probes).Count().IsEqualTo(4);
    foreach (var probe in probes) {
      var (shared, lane) = probe switch {
        PgOutboxWorkAvailablePollSource p => (p.DatabaseAvailability, p.ProbeDataSource),
        PgInboxWorkAvailablePollSource p => (p.DatabaseAvailability, p.ProbeDataSource),
        PgPerspectiveWorkAvailablePollSource p => (p.DatabaseAvailability, p.ProbeDataSource),
        PgScheduleDuePollSource p => (p.DatabaseAvailability, p.ProbeDataSource),
        _ => throw new InvalidOperationException("unexpected probe"),
      };
      await Assert.That(ReferenceEquals(shared, availability)).IsTrue();
      // #2910: the probe lane, its own one-connection data source. The signal lane holds the LISTEN connection; a probe
      // drawing from it could make a LISTEN reconnect wait for a free connection.
      await Assert.That(ReferenceEquals(lane, provider.GetRequiredService<IProbeDataSource>())).IsTrue();
      await Assert.That(lane!.DataSource).IsNotSameReferenceAs(provider.GetRequiredService<INotificationDataSource>().DataSource);
    }
  }

  [Test]
  public async Task AStartupWorkSession_GetsTheSharedStateAsync() {
    await using var provider = _build();

    await using var session = StartupWorkSessions.Begin(null, "public", provider, passApplied: false);

    await Assert.That(ReferenceEquals(session.Availability, provider.GetRequiredService<IDatabaseAvailability>())).IsTrue();
  }

  [Test]
  public async Task SchemaInitializationOptions_ACeilingBelowTheDelay_IsRefusedAsync() {
    var validator = new SchemaInitializationOptionsValidator();

    var ok = validator.Validate(null, new SchemaInitializationOptions());
    var bad = validator.Validate(null, new SchemaInitializationOptions {
      InitRetryDelay = TimeSpan.FromSeconds(30),
      InitRetryMaxDelay = TimeSpan.FromSeconds(10),
    });
    var negative = validator.Validate(null, new SchemaInitializationOptions { InitRetryDelay = TimeSpan.FromSeconds(-1) });

    await Assert.That(ok.Succeeded).IsTrue();
    await Assert.That(bad.FailureMessage).Contains("Whizbang:SchemaInitialization:InitRetryMaxDelay");
    await Assert.That(negative.FailureMessage).Contains("Whizbang:SchemaInitialization:InitRetryDelay");
    await Assert.That(() => validator.Validate(null, null!)).Throws<ArgumentNullException>();
  }
}
