// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Testcontainers.MsSql;
using Testcontainers.ServiceBus;
using Whizbang.Testing.Containers;

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// The Service Bus emulator and the SQL Server it needs, on a network of their own, each started with no resource reaper
/// and removed when disposed (#3275). The SQL Server is started here rather than by the emulator's builder, whose own
/// inner SQL Server and network would be left behind with no reaper to remove them.
/// </summary>
internal sealed class ServiceBusEmulatorContainers : IAsyncDisposable {
  private const string SQL_ALIAS = "database-container";

  private ServiceBusEmulatorContainers(ReaperFreeNetwork network, MsSqlContainer sqlServer, ServiceBusContainer emulator) {
    Network = network;
    SqlServer = sqlServer;
    Emulator = emulator;
  }

  public ReaperFreeNetwork Network { get; }
  public MsSqlContainer SqlServer { get; }
  public ServiceBusContainer Emulator { get; }

  /// <summary>Starts the network, the SQL Server and the emulator, configured by <paramref name="configPath"/> when given.</summary>
  public static async Task<ServiceBusEmulatorContainers> StartAsync(string? configPath, CancellationToken cancellationToken) {
    var network = await ReaperFreeContainers.CreateNetworkAsync(new DotNet.Testcontainers.Builders.NetworkBuilder(), cancellationToken);
    MsSqlContainer? sqlServer = null;
    try {
      // SQL sidecar for the Service Bus emulator: the multi-arch Azure SQL Database image, so it runs natively
      // on ARM64 hosts instead of under x86 emulation. 6GB keeps the emulator workload from running out of memory.
      sqlServer = await ReaperFreeContainers.StartAsync(
        new MsSqlBuilder(ServiceBusEmulatorImages.SQL_SERVER)
          .WithNetwork(network.Network)
          .WithNetworkAliases(SQL_ALIAS)
          .WithCreateParameterModifier(x => x.HostConfig.Memory = 6L * 1024 * 1024 * 1024),
        "the Service Bus emulator's SQL Server",
        static async (sql, ready) => {
          var answer = await sql.ExecScriptAsync("SELECT 1", ready);
          if (answer.ExitCode != 0) {
            throw new InvalidOperationException($"SELECT 1 failed: {answer.Stderr}");
          }
        },
        cancellationToken);
      var emulator = new ServiceBusBuilder(ServiceBusEmulatorImages.EMULATOR)
        .WithAcceptLicenseAgreement(true)
        .WithMsSqlContainer(network.Network, sqlServer, SQL_ALIAS);
      if (configPath is not null) {
        emulator = emulator.WithConfig(configPath);
      }
      var started = await ReaperFreeContainers.StartAsync(
        emulator,
        "the Service Bus emulator",
        static async (bus, ready) => {
          using var http = new HttpClient();
          using var health = await http.GetAsync(new Uri($"http://localhost:{bus.GetMappedPublicPort(5300)}/health"), ready);
          _ = health.EnsureSuccessStatusCode();
        },
        cancellationToken);
      return new ServiceBusEmulatorContainers(network, sqlServer, started);
    } catch {
      if (sqlServer is not null) {
        await sqlServer.DisposeAsync();
      }
      await network.DisposeAsync();
      throw;
    }
  }

  public async ValueTask DisposeAsync() {
    await Emulator.DisposeAsync();
    await SqlServer.DisposeAsync();
    await Network.DisposeAsync();
  }
}
