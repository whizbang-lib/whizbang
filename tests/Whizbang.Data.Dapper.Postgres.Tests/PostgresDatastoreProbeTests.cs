// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;
using Whizbang.Data.Postgres.OperatingMode;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2988: the probe asks the service's own PostgreSQL database on one kept session outside the pool its work uses, and what PostgreSQL and
/// Npgsql really throw reads as the reason it stands for.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/OperatingMode/PostgresDatastoreProbe.cs</code-under-test>
/// <docs>operations/operating-mode/disconnected#probing</docs>
[Category("Integration")]
public class PostgresDatastoreProbeTests : PostgresTestBase {
  private static async Task<string> _reasonAsync(PostgresDatastoreProbe probe, CancellationToken cancellationToken) {
    var failure = await Assert.That(async () => await probe.ProbeAsync(cancellationToken)).ThrowsException();
    return DatastoreFailureReasons.Of(failure!);
  }

  [Test]
  public async Task AReachableDatabase_AnswersAsync(CancellationToken cancellationToken) {
    await using var probe = _over(ConnectionString);
    await Assert.That(probe.AnswersSeen).IsEqualTo(0);

    await probe.ProbeAsync(cancellationToken);

    await Assert.That(probe.AnswersSeen).IsGreaterThan(0);
  }

  [Test]
  public async Task APortNobodyListensOn_IsConnectionRefusedAsync(CancellationToken cancellationToken) {
    int port;
    using (var listener = new TcpListener(IPAddress.Loopback, 0)) {
      listener.Start();
      port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    var nowhere = new NpgsqlConnectionStringBuilder(ConnectionString) { Host = "127.0.0.1", Port = port }.ConnectionString;

    await Assert.That(await _reasonAsync(_over(nowhere), cancellationToken)).IsEqualTo(DatastoreFailureReasons.CONNECTION_REFUSED);
  }

  [Test]
  public async Task AWrongPassword_IsAuthenticationFailedAsync(CancellationToken cancellationToken) {
    var wrong = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = "nobody_here", Password = "wrong" }.ConnectionString;

    await Assert.That(await _reasonAsync(_over(wrong), cancellationToken)).IsEqualTo(DatastoreFailureReasons.AUTHENTICATION_FAILED);
  }

  /// <summary>Npgsql's own words for a pool with nothing to give: the message the reason is read from.</summary>
  [Test]
  public async Task AnExhaustedPool_IsPoolExhausted_AndTheProbeDoesNotMeetItAsync(CancellationToken cancellationToken) {
    await using var source = NpgsqlDataSource.Create(
      new NpgsqlConnectionStringBuilder(ConnectionString) { MaxPoolSize = 1, Timeout = 1 }.ConnectionString);
    await using var held = await source.OpenConnectionAsync(cancellationToken);
    await using var probe = new PostgresDatastoreProbe(source.CreateConnection, null, NullLogger.Instance);

    await probe.ProbeAsync(cancellationToken);
    var failure = await Assert.That(async () => await source.OpenConnectionAsync(cancellationToken)).ThrowsException();

    await Assert.That(DatastoreFailureReasons.Of(failure!)).IsEqualTo(DatastoreFailureReasons.POOL_EXHAUSTED);
  }

  /// <summary>One connection per instance, whatever the number of probes, under a name an operator recognizes.</summary>
  [Test]
  public async Task EveryProbe_UsesTheOneKeptSession_UntilItIsLost_ThenOpensAnotherAsync(CancellationToken cancellationToken) {
    var name = ConnectionLaneNames.Datastore(Guid.NewGuid());
    await using var probe = new PostgresDatastoreProbe(() => new NpgsqlConnection(ConnectionString), name, NullLogger.Instance);
    await probe.ProbeAsync(cancellationToken);
    var first = await _sessionsAsync(name, cancellationToken);
    await probe.ProbeAsync(cancellationToken);
    var second = await _sessionsAsync(name, cancellationToken);

    await using (var admin = new NpgsqlConnection(ConnectionString)) {
      await admin.OpenAsync(cancellationToken);
      await using var end = admin.CreateWhizbangCommand();
      end.CommandText = $"SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE pid = {first[0]} AND datname = current_database()";
      _ = await end.ExecuteScalarAsync(cancellationToken);
    }
    await probe.ProbeAsync(cancellationToken);
    var third = await _sessionsAsync(name, cancellationToken);

    await Assert.That(first).Count().IsEqualTo(1);
    await Assert.That(second).IsEquivalentTo(first);
    await Assert.That(third).Count().IsEqualTo(1);
    await Assert.That(third[0]).IsNotEqualTo(first[0]).Because("a session the server ended says nothing about the server");
  }

  /// <summary>A host that registers neither an instance identity nor logging is still watched, under the driver's own name.</summary>
  [Test]
  public async Task TheRegistration_NeedsNothingButAConnectionAsync(CancellationToken cancellationToken) {
    var services = new ServiceCollection();
    services.AddWhizbangDatastoreProbe(_ => () => new NpgsqlConnection(ConnectionString));
    await using var provider = services.BuildServiceProvider();

    await provider.GetRequiredService<IDatastoreProbe>().ProbeAsync(cancellationToken);
  }

  /// <summary>A probe that could not open leaves nothing behind that the next one would trip over.</summary>
  [Test]
  public async Task AfterAFailedOpen_TheNextProbeOpensAnewAsync(CancellationToken cancellationToken) {
    var target = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = "nobody_here", Password = "wrong" }.ConnectionString;
    await using var probe = new PostgresDatastoreProbe(() => new NpgsqlConnection(target), null, NullLogger.Instance);
    _ = await Assert.That(async () => await probe.ProbeAsync(cancellationToken)).ThrowsException();
    target = ConnectionString;

    await probe.ProbeAsync(cancellationToken);
  }

  /// <summary>A rotating password is read when the session is opened, as the service's own pool reads it.</summary>
  [Test]
  public async Task ADataSourceWithAPasswordProvider_GivesTheProbeItsCredentialsAsync(CancellationToken cancellationToken) {
    var settings = new NpgsqlConnectionStringBuilder(ConnectionString);
    var password = settings.Password!;
    settings.Password = null;
    var builder = new NpgsqlDataSourceBuilder(settings.ConnectionString);
    builder.UsePasswordProvider(_ => password, (_, _) => ValueTask.FromResult(password));
    await using var source = builder.Build();
    await using var probe = new PostgresDatastoreProbe(source.CreateConnection, null, NullLogger.Instance);

    await probe.ProbeAsync(cancellationToken);
  }

  [Test]
  public async Task AProbeCutShortOnItsKeptSession_IsCanceled_AndTheNextOneAnswersAsync(CancellationToken cancellationToken) {
    await using var probe = _over(ConnectionString);
    await probe.ProbeAsync(cancellationToken);
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    await Assert.That(async () => await probe.ProbeAsync(canceled.Token)).Throws<OperationCanceledException>();
    await probe.ProbeAsync(cancellationToken);
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Disposing_EndsTheKeptSession_AndOneThatNeverProbedHasNoneAsync(bool asynchronously, CancellationToken cancellationToken) {
    var name = ConnectionLaneNames.Datastore(Guid.NewGuid());
    var probe = new PostgresDatastoreProbe(() => new NpgsqlConnection(ConnectionString), name, NullLogger.Instance);
    await probe.ProbeAsync(cancellationToken);
    var backend = (await _sessionsAsync(name, cancellationToken))[0];

    for (var i = 0; i < 2; i++) {
      if (asynchronously) {
        await probe.DisposeAsync();
      } else {
        _disposeAtOnce(probe);
      }
    }

    // The server notices the closed socket on its own time; waiting for the backend's exit is its signal.
    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var gone = admin.CreateWhizbangCommand();
    gone.CommandText = $"SELECT pg_terminate_backend(pid, 10000) FROM pg_stat_activity WHERE pid = {backend} AND datname = current_database()";
    _ = await gone.ExecuteScalarAsync(cancellationToken);
    await Assert.That(await _sessionsAsync(name, cancellationToken)).IsEmpty();
  }

  /// <summary>
  /// A host disposes the probe while one may still be running: the monitor stops without waiting for it. Npgsql does not
  /// allow a connection to be closed while it is used: closed under a statement it can wait for ever (one try in six,
  /// measured), which hung the host's shutdown, and closed under a login it throws.
  /// </summary>
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task DisposingWhileAProbeRuns_NeitherWaitsForItNorThrowsAsync(bool duringAStatement, CancellationToken cancellationToken) {
    // Each round meets the probe at another moment; sixty rounds without the hang are one in a hundred thousand if it can happen.
    for (var round = 0; round < 60; round++) {
      var probe = _over(ConnectionString);
      if (duringAStatement) {
        await probe.ProbeAsync(cancellationToken);
      }
      var running = Task.Run(() => probe.ProbeAsync(cancellationToken), CancellationToken.None);
      Thread.SpinWait(500 * round);

      // A hang guard, far past what closing a connection takes.
      await Task.Run(() => _disposeAtOnce(probe), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

      await running.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
  }

  /// <summary>The probe that was running closes its session when it ends, so disposing under it leaves none on the server.</summary>
  [Test]
  public async Task AProbeThatOutlivesItsDisposal_ClosesItsSession_AndNoneStartsAfterAsync(CancellationToken cancellationToken) {
    NpgsqlConnection? handed = null;
    var opening = new TaskCompletionSource();
    var proceed = new TaskCompletionSource();
    var probe = new PostgresDatastoreProbe(() => {
      opening.SetResult();
      proceed.Task.GetAwaiter().GetResult();
      return handed = new NpgsqlConnection(ConnectionString);
    }, ConnectionLaneNames.Datastore(Guid.NewGuid()), NullLogger.Instance);
    var running = Task.Run(() => probe.ProbeAsync(cancellationToken), CancellationToken.None);
    await opening.Task.WaitAsync(cancellationToken);

    await probe.DisposeAsync();
    proceed.SetResult();
    await running;

    await Assert.That(handed).IsNotNull();
    await Assert.That(probe.HoldsASession).IsFalse().Because("the probe that was running closed the session it had opened");
    await Assert.That(async () => await probe.ProbeAsync(cancellationToken)).Throws<ObjectDisposedException>();
  }

  /// <summary>
  /// What a server answered is counted for that server alone (a server is a host name and a port), and a connection that
  /// is not open is on none.
  /// </summary>
  [Test]
  public async Task Answers_AreCountedPerServerAsync(CancellationToken cancellationToken) {
    await using var here = await _openOnAsync("127.0.0.1", cancellationToken);
    await using var there = await _openOnAsync("localhost", cancellationToken);
    await using var nowhere = new NpgsqlConnection(ConnectionString);
    var server = PostgresAnswers.Of(here)!;
    var before = server.Seen;

    PostgresAnswers.Count(here);
    PostgresAnswers.Count(nowhere);

    await Assert.That(server.Seen).IsGreaterThan(before);
    await Assert.That(PostgresAnswers.Of(here)).IsSameReferenceAs(server);
    await Assert.That(PostgresAnswers.Of(there)).IsNotSameReferenceAs(server);
    await Assert.That(PostgresAnswers.Of(nowhere)).IsNull();
  }

  private async Task<NpgsqlConnection> _openOnAsync(string host, CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Host = host }.ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }

  /// <summary>As a container disposed synchronously does.</summary>
  private static void _disposeAtOnce(PostgresDatastoreProbe probe) => probe.Dispose();

  private static PostgresDatastoreProbe _over(string connectionString) =>
    new(() => new NpgsqlConnection(connectionString), null, NullLogger.Instance);

  private async Task<List<int>> _sessionsAsync(string applicationName, CancellationToken cancellationToken) {
    await using var admin = new NpgsqlConnection(ConnectionString);
    await admin.OpenAsync(cancellationToken);
    await using var command = admin.CreateWhizbangCommand();
    command.CommandText = "SELECT pid FROM pg_stat_activity WHERE application_name = $1";
    command.Parameters.AddWithValue(applicationName);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    var pids = new List<int>();
    while (await reader.ReadAsync(cancellationToken)) {
      pids.Add(reader.GetInt32(0));
    }
    return pids;
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task TheDriver_RegistersTheProbe_AndTheMonitorThatUsesItAsync(bool schemaSqlOverload, CancellationToken cancellationToken) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    if (schemaSqlOverload) {
      services.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, perspectiveSchemaSql: null, configureOptions: null);
    } else {
      services.AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), initializeSchema: false, []);
    }
    await using var provider = services.BuildServiceProvider();

    await provider.GetRequiredService<IDatastoreProbe>().ProbeAsync(cancellationToken);

    await Assert.That(provider.GetRequiredService<DatastoreConnectionMonitor>().Condition).IsEqualTo(DatastoreCondition.Connected);
  }
}
