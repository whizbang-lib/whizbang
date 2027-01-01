// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2988: a busy service is not a disconnected one. Every connection of the pool is in use, as during a bulk import, and the
/// server is healthy: the instance must go on pulling messages and stay in its mode, however long that lasts.
/// </summary>
/// <docs>operations/operating-mode/disconnected#busy-is-not-disconnected</docs>
[Category("Integration")]
public class DatastoreUnderPressureTests : PostgresTestBase {
  private const int POOL_SIZE = 3;

  [Test]
  public async Task APoolWithEveryConnectionInUse_NeitherPausesPulling_NorDisconnectsAsync(CancellationToken cancellationToken) {
    var busy = new NpgsqlConnectionStringBuilder(ConnectionString) {
      MaxPoolSize = POOL_SIZE,
      ApplicationName = $"busy-{Guid.NewGuid():N}",
    }.ConnectionString;
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddWhizbangPostgres(busy, new JsonSerializerOptions(), initializeSchema: false, []);
    services.Configure<DatastoreConnectionOptions>(static options => {
      options.ProbeInterval = TimeSpan.FromMilliseconds(10);
      options.ProbeTimeout = TimeSpan.FromSeconds(1);
      options.MinProbeSpacing = TimeSpan.Zero;
      options.FaultWindow = TimeSpan.Zero;
    });
    await using var provider = services.BuildServiceProvider();
    var engine = provider.GetRequiredService<OperatingStateEngine>();
    _ = await engine.EnsureResolvedAsync(cancellationToken);
    var monitor = provider.GetRequiredService<DatastoreConnectionMonitor>();
    var probed = Channel.CreateUnbounded<DatastoreCondition>();
    monitor.Probed += condition => probed.Writer.TryWrite(condition);

    var held = new List<NpgsqlConnection>();
    try {
      for (var i = 0; i < POOL_SIZE; i++) {
        var connection = new NpgsqlConnection(busy);
        held.Add(connection);
        await connection.OpenAsync(cancellationToken);
      }
      await monitor.StartAsync(cancellationToken);
      var found = new List<DatastoreCondition>();
      for (var i = 0; i < 5; i++) {
        found.Add(await probed.Reader.ReadAsync(cancellationToken));
      }

      await Assert.That(found.Where(f => !f.Reachable)).IsEmpty().Because("the server is healthy; only the pool is at work");
      await Assert.That(engine.Mode).IsEqualTo(OperatingModes.NORMAL);
      await Assert.That(engine.Can(OperatingCapabilities.MESSAGING_CONSUME)).IsTrue();
    } finally {
      await monitor.StopAsync(CancellationToken.None);
      foreach (var connection in held) {
        await connection.DisposeAsync();
      }
    }
  }
}
