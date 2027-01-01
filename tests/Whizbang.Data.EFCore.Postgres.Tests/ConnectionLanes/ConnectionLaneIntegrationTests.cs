// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Tests.PostgresNotifications;

namespace Whizbang.Data.EFCore.Postgres.Tests.ConnectionLanes;

/// <summary>
/// #2910 against a live server: each lane's connections carry its own application name in <c>pg_stat_activity</c>;
/// with the coordination and probe lanes held to their last connection, the signal lane still sends and the LISTEN
/// connection still receives, both a signal send and a doorbell rung on the caller's connection; and the LISTEN
/// connection reconnects without consulting the instance's database-unavailable state.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/ConnectionLaneRegistration.cs</code-under-test>
[Category("Shard1")]
[NotInParallel("connection-lanes")] // reads lane backends by name in pg_stat_activity and holds lanes at their size
public class ConnectionLaneIntegrationTests : EFCoreTestBase {
  private ServiceProvider _lanes(Guid instanceId) {
    var services = new ServiceCollection();
    services.AddLogging();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["ConnectionStrings:db-direct"] = ConnectionString,
    }).Build();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgresNotifications();
    return services.BuildServiceProvider();
  }

  private async Task<List<string>> _applicationNamesAsync(Guid instanceId, CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(ConnectionString);
    await reporter.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand(
      "SELECT application_name FROM pg_stat_activity WHERE application_name LIKE @prefix ORDER BY application_name", reporter);
    cmd.Parameters.AddWithValue("prefix", $"whizbang-{instanceId:D}%");
    var names = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken)) {
      names.Add(reader.GetString(0));
    }
    return names;
  }

  [Test]
  public async Task EachLane_ShowsItsApplicationNameInPgStatActivityAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _lanes(instanceId);

    await using var signal = await provider.GetRequiredService<INotificationDataSource>().DataSource!.OpenConnectionAsync(cancellationToken);
    await using var coordination = await provider.GetRequiredService<ICoordinationDataSource>().DataSource!.OpenConnectionAsync(cancellationToken);
    await using var probe = await provider.GetRequiredService<IProbeDataSource>().DataSource!.OpenConnectionAsync(cancellationToken);
    await using var stamper = await provider.GetRequiredService<IStamperDataSource>().DataSource!.OpenConnectionAsync(cancellationToken);

    var names = await _applicationNamesAsync(instanceId, cancellationToken);

    string[] expected = [
      $"whizbang-{instanceId:D}",
      $"whizbang-{instanceId:D}-coordination",
      $"whizbang-{instanceId:D}-probe",
      $"whizbang-{instanceId:D}-stamper",
    ];
    await Assert.That(names).IsEquivalentTo(expected);
  }

  /// <summary>
  /// The coordination and probe lanes are held at their size, so neither can hand out another connection; the signal
  /// lane is untouched by them, so its LISTEN connection hears a signal send made on the lane and a doorbell rung on
  /// the caller's own connection.
  /// </summary>
  [Test]
  public async Task WithTheOtherLanesSaturated_ASignalSendAndADoorbellReachTheListenConnectionAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    await using var provider = _lanes(instanceId);
    var lanes = provider.GetRequiredService<IOptions<Whizbang.Data.Postgres.ConnectionLaneOptions>>().Value;
    var coordinationLane = provider.GetRequiredService<ICoordinationDataSource>().DataSource!;
    var probeLane = provider.GetRequiredService<IProbeDataSource>().DataSource!;
    var holding = new List<NpgsqlConnection>();
    try {
      for (var i = 0; i < lanes.CoordinationSize; i++) {
        holding.Add(await coordinationLane.OpenConnectionAsync(cancellationToken));
      }
      for (var i = 0; i < lanes.ProbeSize; i++) {
        holding.Add(await probeLane.OpenConnectionAsync(cancellationToken));
      }
      var held = await _applicationNamesAsync(instanceId, cancellationToken);
      await Assert.That(held.Count(n => n.EndsWith("-coordination", StringComparison.Ordinal))).IsEqualTo(lanes.CoordinationSize)
        .Because("every coordination connection is held: the lane can hand out no more");
      await Assert.That(held.Count(n => n.EndsWith("-probe", StringComparison.Ordinal))).IsEqualTo(lanes.ProbeSize);

      var signalLane = provider.GetRequiredService<INotificationDataSource>().DataSource!;
      var channel = $"lane_{instanceId:N}";
      await using var listen = await signalLane.OpenConnectionAsync(cancellationToken);
      var heard = new List<string>();
      listen.Notification += (_, e) => heard.Add(e.Payload);
      await using (var cmd = new NpgsqlCommand($"LISTEN \"{channel}\"", listen)) {
        await cmd.ExecuteNonQueryAsync(cancellationToken);
      }

      await using (var send = await signalLane.OpenConnectionAsync(cancellationToken)) {
        await _notifyAsync(send, channel, "signal-send", cancellationToken);
      }
      _ = await PgNotificationWait.ExpectAsync(listen, TimeSpan.FromSeconds(15), "the signal lane's send", cancellationToken);

      // A doorbell rides the caller's own connection (DoorbellRinger), never a lane.
      await using (var caller = new NpgsqlConnection(ConnectionString)) {
        await caller.OpenAsync(cancellationToken);
        await _notifyAsync(caller, channel, "doorbell", cancellationToken);
      }
      _ = await PgNotificationWait.ExpectAsync(listen, TimeSpan.FromSeconds(15), "the doorbell", cancellationToken);

      await Assert.That(heard).Count().IsEqualTo(2);
      await Assert.That(heard).Contains("signal-send");
      await Assert.That(heard).Contains("doorbell");
    } finally {
      foreach (var connection in holding) {
        await connection.DisposeAsync();
      }
    }
  }

  /// <summary>
  /// The LISTEN connection's reconnect keeps its own jittered policy and never waits on the instance's
  /// database-unavailable state: with that state saying "wait a day" and throwing if asked, a killed LISTEN backend is
  /// replaced and the connection reports available again.
  /// </summary>
  [Test]
  public async Task AListenReconnect_NeverConsultsTheDatabaseUnavailableStateAsync(CancellationToken cancellationToken) {
    var instanceId = Guid.CreateVersion7();
    var services = new ServiceCollection();
    services.AddLogging();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Database:ConnectionStringKey"] = "db",
      ["Whizbang:Database:SignalingMode"] = "ListenNotify",
      ["ConnectionStrings:db-direct"] = ConnectionString,
    }).Build();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(instanceId, "lane-svc", "lane-host", Environment.ProcessId));
    var availability = new RefusingAvailability();
    services.AddSingleton<IDatabaseAvailability>(availability);
    services.AddWhizbangPostgresNotifications();
    await using var provider = services.BuildServiceProvider();
    var gate = provider.GetRequiredService<PgSharedNotifyConnection>();
    gate.ReconnectJitter = () => 0d;

    await gate.StartAsync(cancellationToken);
    try {
      await _availabilityAsync(gate, expected: true, cancellationToken);
      var lost = _availabilityAsync(gate, expected: false, cancellationToken);
      await _terminateAsync(PgSharedNotifyConnection.ComputeApplicationName(instanceId), cancellationToken);
      await lost;
      await _availabilityAsync(gate, expected: true, cancellationToken);

      await Assert.That(availability.Consulted).IsEqualTo(0);
    } finally {
      await gate.StopAsync(CancellationToken.None);
    }
  }

  private static async Task _notifyAsync(NpgsqlConnection connection, string channel, string payload, CancellationToken cancellationToken) {
    await using var cmd = new NpgsqlCommand("SELECT pg_notify(@channel, @payload)", connection);
    cmd.Parameters.AddWithValue(nameof(channel), channel);
    cmd.Parameters.AddWithValue(nameof(payload), payload);
    await cmd.ExecuteScalarAsync(cancellationToken);
  }

  private async Task _terminateAsync(string applicationName, CancellationToken cancellationToken) {
    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var cmd = new NpgsqlCommand(
      "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND application_name = @name", admin);
    cmd.Parameters.AddWithValue("name", applicationName);
    await cmd.ExecuteScalarAsync(cancellationToken);
  }

  // Waits on the availability transition itself, never a poll or a delay.
  private static async Task _availabilityAsync(PgSharedNotifyConnection gate, bool expected, CancellationToken cancellationToken) {
    var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    void OnChanged(bool available) {
      if (available == expected) {
        reached.TrySetResult();
      }
    }
    gate.OnAvailabilityChanged += OnChanged;
    try {
      if (gate.IsAvailable == expected && expected) {
        return;
      }
      await reached.Task.WaitAsync(cancellationToken);
    } finally {
      gate.OnAvailabilityChanged -= OnChanged;
    }
  }

  /// <summary>Says the database is unavailable for a day, and counts every time anything asks.</summary>
  private sealed class RefusingAvailability : IDatabaseAvailability {
    private int _consulted;
    public int Consulted => Volatile.Read(ref _consulted);
    public bool IsAvailable => _ask(false);
    public TimeSpan WaitBeforeAttempt => _ask(TimeSpan.FromDays(1));
    public TimeSpan ReportFailure(Exception exception) => _ask(TimeSpan.FromDays(1));
    public void ReportSuccess() => _ask(0);

    public event Action<bool>? AvailabilityChanged {
      add => _ask(value);
      remove => _ask(value);
    }

    private T _ask<T>(T answer) {
      Interlocked.Increment(ref _consulted);
      return answer;
    }
  }
}
