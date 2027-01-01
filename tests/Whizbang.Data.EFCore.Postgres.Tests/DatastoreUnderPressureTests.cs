// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Health;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.RunControl;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2988: a busy service is not a disconnected one, and is not taken out of traffic either. Every connection of the pool is
/// in use and the server is healthy: the instance goes on pulling, stays in its mode, and its event store reads operational.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PostgresDriverExtensions.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#busy-is-not-disconnected</docs>
[Category("Integration")]
[Category("Shard4")]
public class DatastoreUnderPressureTests : EFCoreTestBase {
  private const int POOL_SIZE = 3;

  [Test]
  [Timeout(120_000)]
  public async Task APoolWithEveryConnectionInUse_ChangesNeitherPulling_NorTheMode_NorReadinessAsync(CancellationToken cancellationToken) {
    await using var source = NpgsqlDataSource.Create(
      new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = POOL_SIZE, Timeout = 1 }.ConnectionString);
    await using var provider = _driver(source);
    var engine = provider.GetRequiredService<OperatingStateEngine>();
    _ = await engine.EnsureResolvedAsync(cancellationToken);
    var monitor = provider.GetRequiredService<DatastoreConnectionMonitor>();
    var eventStore = provider.GetServices<IWhizbangHealthSource>().Single(s => s.Component == "event-store");
    var probed = Channel.CreateUnbounded<DatastoreCondition>();
    monitor.Probed += condition => probed.Writer.TryWrite(condition);

    var held = new List<NpgsqlConnection>();
    try {
      for (var i = 0; i < POOL_SIZE; i++) {
        held.Add(await source.OpenConnectionAsync(cancellationToken));
      }
      // Before the watch starts the probe itself is asked, which does not wait for the pool either.
      await Assert.That((await eventStore.ReportAsync(cancellationToken)).State).IsEqualTo(ComponentState.Operational);

      await monitor.StartAsync(cancellationToken);
      for (var i = 0; i < 5; i++) {
        await Assert.That((await probed.Reader.ReadAsync(cancellationToken)).Reachable).IsTrue();
      }

      await Assert.That(engine.Mode).IsEqualTo(OperatingModes.NORMAL);
      await Assert.That(engine.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsTrue();
      await Assert.That((await eventStore.ReportAsync(cancellationToken)).State).IsEqualTo(ComponentState.Operational);
    } finally {
      await monitor.StopAsync(CancellationToken.None);
      foreach (var connection in held) {
        await connection.DisposeAsync();
      }
    }
  }

  /// <summary>While the instance watches its datastore, readiness is what the watch found, so the two never disagree.</summary>
  [Test]
  [Timeout(120_000)]
  public async Task AWatchedDatastoreFoundUnreachable_IsWhatReadinessReadsAsync(CancellationToken cancellationToken) {
    await using var source = NpgsqlDataSource.Create(ConnectionString);
    await using var provider = _driver(source, new RefusingProbe());
    _ = await provider.GetRequiredService<OperatingStateEngine>().EnsureResolvedAsync(cancellationToken);
    var monitor = provider.GetRequiredService<DatastoreConnectionMonitor>();
    var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    monitor.Probed += _ => probed.TrySetResult();

    await monitor.StartAsync(cancellationToken);
    await probed.Task.WaitAsync(cancellationToken);
    var answers = await PostgresDriverExtensions.EventStoreAnswersAsync(provider, cancellationToken);
    await monitor.StopAsync(CancellationToken.None);

    await Assert.That(answers).IsFalse();
  }

  [Test]
  public async Task AHostWithNothingToProbe_PingsThroughItsDataSourceAsync(CancellationToken cancellationToken) {
    await using var source = NpgsqlDataSource.Create(ConnectionString);
    await using var provider = new ServiceCollection().AddSingleton(source).BuildServiceProvider();

    await Assert.That(await PostgresDriverExtensions.EventStoreAnswersAsync(provider, cancellationToken)).IsTrue();
  }

  private static ServiceProvider _driver(NpgsqlDataSource source, IDatastoreProbe? probe = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    if (probe is not null) {
      services.AddSingleton(probe);
    }
    services.AddSingleton(source);
    services.AddSingleton<IWhizbangLifecycleState>(new Running());
    _ = services.AddWhizbang().WithEFCore<WorkCoordinationDbContext>().WithDriver.Postgres;
    services.AddSingleton(source);
    services.Configure<DatastoreConnectionOptions>(static options => {
      options.ProbeInterval = TimeSpan.FromMilliseconds(10);
      options.ProbeTimeout = TimeSpan.FromSeconds(5);
      options.MinProbeSpacing = TimeSpan.Zero;
      options.FaultWindow = TimeSpan.Zero;
    });
    return services.BuildServiceProvider();
  }

  private sealed class RefusingProbe : IDatastoreProbe {
    public Task ProbeAsync(CancellationToken cancellationToken) =>
      Task.FromException(new SocketException((int)SocketError.ConnectionRefused));
  }

  private sealed class Running : IWhizbangLifecycleState {
    public LifecyclePhase Phase => LifecyclePhase.Running;
    public ValueTask AdvanceToAsync(LifecyclePhase phase, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    public ValueTask FaultAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }
}
