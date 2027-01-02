// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Whizbang.Data.Postgres;

namespace ECommerce.BFF.API.Component.Tests;

/// <summary>
/// The settings the six services ship with let them run together, out of the box, on one default PostgreSQL server and
/// with no authentication. Each test reads the services' own appsettings.json files (copied beside the tests by the
/// project file), so what is checked is what a service reads when it starts.
/// </summary>
public class FleetSettingsTests {
  /// <summary>The six services the AppHost starts.</summary>
  private static readonly string[] _services = [
    "ECommerce.OrderService.API",
    "ECommerce.InventoryWorker",
    "ECommerce.PaymentWorker",
    "ECommerce.ShippingWorker",
    "ECommerce.NotificationWorker",
    "ECommerce.BFF.API",
  ];

  /// <summary>PostgreSQL's default max_connections.</summary>
  private const int POSTGRES_DEFAULT_MAX_CONNECTIONS = 100;

  /// <summary>PostgreSQL's default superuser_reserved_connections, which no ordinary role can use.</summary>
  private const int POSTGRES_DEFAULT_RESERVED_CONNECTIONS = 3;

  /// <summary>Left for pgAdmin, which the AppHost also starts, and for a developer's own psql session.</summary>
  private const int CONNECTIONS_LEFT_FOR_TOOLS = 7;

  [Test]
  public async Task EveryService_AcceptsMessagesWithoutASecurityContextAsync() {
    var refusing = _services
      .Where(static service => !_settingsOf(service).GetValue<bool>("Whizbang:MessageSecurity:AllowAnonymous"))
      .ToList();

    await Assert.That(refusing).IsEmpty()
      .Because("the sample has no authentication, so no message carries a security context, and a service that requires "
        + "one refuses every message it receives (SecurityContextRequiredException)");
  }

  [Test]
  public async Task TheSixServices_FitInADefaultPostgresServerAsync() {
    // What one service can hold beside its application pool, at the library's defaults: the signal lane and the
    // stamper's connection (direct), the coordination and probe lanes, and the maintenance lane. Each service has its
    // own database, so each one holds the stamper and maintainer roles for it.
    var lanes = new ConnectionLaneOptions();
    var lanePeak = lanes.MaxDirectConnectionsOnStamper + lanes.MaxPooledConnections + lanes.MaintenanceSize;
    await Assert.That(lanePeak).IsEqualTo(9)
      .Because("the pool sizes in the services' settings were chosen against this number; when the library's lanes "
        + "change, size the pools again");

    var total = 0;
    var unbounded = new List<string>();
    foreach (var service in _services) {
      var pool = _settingsOf(service).GetValue<int?>("ConnectionPool:MaxPoolSize");
      if (pool is null) {
        // Npgsql's default Maximum Pool Size is 100: one busy service alone can take the whole server.
        unbounded.Add(service);
        continue;
      }
      total += pool.Value + lanePeak;
    }

    await Assert.That(unbounded).IsEmpty()
      .Because("a service with no ConnectionPool:MaxPoolSize runs on Npgsql's default of 100 connections");
    await Assert.That(total).IsLessThanOrEqualTo(
      POSTGRES_DEFAULT_MAX_CONNECTIONS - POSTGRES_DEFAULT_RESERVED_CONNECTIONS - CONNECTIONS_LEFT_FOR_TOOLS);
  }

  [Test]
  public async Task EveryService_RunsNoMoreWorkAtOnceThanItsPoolCanServeAsync() {
    var oversubscribed = new List<string>();
    foreach (var service in _services) {
      var settings = _settingsOf(service);
      var pool = settings.GetValue<int?>("ConnectionPool:MaxPoolSize");
      var concurrent = settings.GetValue<int?>("Whizbang:WorkCoordinatorGate:MaxConcurrent");
      // A piece of gated work may hold more than one connection at once (its own and, for example, a read through a
      // second context), so the gate is sized at no more than half the pool.
      if (pool is null || concurrent is null || concurrent.Value * 2 > pool.Value) {
        oversubscribed.Add($"{service}: MaxPoolSize={pool?.ToString() ?? "unset"}, WorkCoordinatorGate:MaxConcurrent={concurrent?.ToString() ?? "unset (50)"}");
      }
    }

    await Assert.That(oversubscribed).IsEmpty()
      .Because("the gate's default admits 50 pieces of work at once, far more than a small pool can serve: the rest "
        + "wait for a connection until they time out");
  }

  private static IConfiguration _settingsOf(string service) =>
    new ConfigurationBuilder()
      .SetBasePath(Path.Combine(AppContext.BaseDirectory, "FleetSettings"))
      .AddJsonFile($"{service}.json", optional: false)
      .Build();
}
