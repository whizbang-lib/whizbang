// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census CPU finding (connection churn, its framework part): the work-available poll sources never take the registered
/// <see cref="INotificationDataSource"/>. Their base class accepts one, but neither the concrete sources' constructors nor
/// the turnkey registration (<c>AddWhizbangPostgresNotifications</c>) pass it, so every poll opens
/// <c>new NpgsqlConnection(&lt;direct string&gt;)</c>: a separate, unnamed pool with Npgsql's defaults, pruned when idle
/// and opened again. On the census those unnamed direct connections were about 11 logins a minute per environment (10 on
/// an idle one), each paying the managed pooler's directory authentication.
/// </summary>
/// <remarks>
/// The poll source is built by the turnkey registration's own factory, beside a registered notification data source, and
/// ticked once. Its connection is identified by <c>application_name</c> in <c>pg_stat_activity</c> (pooled connections stay
/// open after the tick): the data source names its connections after the instance, the direct string is given a name of
/// its own. Passes only when the poll ran on the data source and opened nothing on the direct string.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgWorkAvailablePollSources.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PostgresNotificationsServiceCollectionExtensions.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class PgWorkAvailablePollSourceDataSourceTests : EFCoreTestBase {
  private sealed class NullSink : ISignalSink {
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default) where TSignal : ISignal =>
      ValueTask.CompletedTask;
  }

  [Test]
  public async Task TheTurnkeyOutboxPollSource_PollsOnTheRegisteredNotificationDataSourceAsync() {
    var instanceId = Guid.NewGuid();
    var directName = $"direct-poll-{Guid.NewGuid():N}"[..40];
    var direct = new NpgsqlConnectionStringBuilder(ConnectionString) { ApplicationName = directName }.ConnectionString;
    var services = new ServiceCollection();
    services.AddLogging();
    // A clock that never moves: the source's own timer never fires, so the one tick is the test's.
    services.AddSingleton<TimeProvider>(new FakeTimeProvider());
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection([]).Build());
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "poll-svc", "poll-host", processId: 1));
    services.AddSingleton(Options.Create(new WhizbangNotificationOptions { DirectConnectionString = direct }));
    services.AddWhizbangNotificationDataSource(ConnectionString);
    services.AddWhizbangPostgresNotifications();
    var factory = services
      .Single(d => d.ServiceType == typeof(ISignalSource)
        && d.ImplementationFactory?.Method.ReturnType == typeof(PgOutboxWorkAvailablePollSource))
      .ImplementationFactory!;
    await using var provider = services.BuildServiceProvider();
    var source = (PgOutboxWorkAvailablePollSource)factory(provider);
    await source.StartAsync(new NullSink(), CancellationToken.None);

    await source.TickForTestsAsync(CancellationToken.None);

    // The instance's own lanes are named for it (whizbang-<instance>, and -probe for the probe lane the poll runs on).
    var named = await _connectionsNamedAsync($"whizbang-{instanceId:D}%");
    var unnamedDirect = await _connectionsNamedAsync(directName);
    await Assert.That(named + unnamedDirect).IsEqualTo(1L).Because("precondition: the tick polled, on one connection");
    await Assert.That((named, unnamedDirect)).IsEqualTo((1L, 0L))
      .Because($"the poll should run on a registered data source of the instance (connections named for it: {named}), "
        + $"not open its own pool on the direct string (connections on it: {unnamedDirect})");
  }

  private async Task<long> _connectionsNamedAsync(string applicationName) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM pg_stat_activity WHERE application_name LIKE @n AND datname = current_database()";
    cmd.Parameters.AddWithValue("n", applicationName);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }
}
