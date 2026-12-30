// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3379: on the maintenance lane each call of the disposition ledger and of the archive store opened a session of its own.
/// While the ledger keeps its connection open they share one, under the slot's name, and it ends with the run.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresArchiveConnection.cs</code-under-test>
[NotInParallel("maintenance-lane")] // looks for its own lane's backends by name
public class LaneSessionReuseTests : PostgresTestBase {
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  private ServiceProvider _host(Action<IServiceCollection>? configure = null) {
    var services = new ServiceCollection();
    services.AddLogging();
    configure?.Invoke(services);
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "lane-svc", "lane-host", Environment.ProcessId));
    services.AddWhizbangPostgres(ConnectionString, JsonContextRegistry.CreateCombinedOptions(), false, _noEntries, configureOptions: null);
    return services.BuildServiceProvider();
  }

  // The backend one call ran on, and its session's name.
  private static async Task<(int Pid, string Name)> _callAsync(PostgresArchiveConnection database, CancellationToken cancellationToken) {
    await using var connection = await database.Open(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT pg_backend_pid(), current_setting('application_name')", connection);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    _ = await reader.ReadAsync(cancellationToken);
    return (reader.GetInt32(0), reader.GetString(1));
  }

  private async Task _waitUntilGoneAsync(int pid, CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(ConnectionString);
    await reporter.OpenAsync(cancellationToken);
    await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = $1)", reporter) { Parameters = { new() { Value = pid } } };
    while ((bool)(await command.ExecuteScalarAsync(cancellationToken))!) {
      cancellationToken.ThrowIfCancellationRequested();
    }
  }

  [Test]
  public async Task KeptOpen_TheLedgersCallsShareOneSession_AndItEndsWithTheRunAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);
    var slot = new NpgsqlConnectionStringBuilder(((NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!).ConnectionString).ApplicationName;

    (int Pid, string Name) first, second;
    await using (ledger.KeepConnectionOpen()) {
      first = await _callAsync(database, cancellationToken);
      _ = await ledger.GetCursorsAsync(Guid.CreateVersion7(), cancellationToken);
      second = await _callAsync(database, cancellationToken);
    }
    var (afterPid, _) = await _callAsync(database, cancellationToken);

    await Assert.That(second.Pid).IsEqualTo(first.Pid).Because("a session per call pays its handshake and compiles its functions again each time");
    await Assert.That(first.Name).IsEqualTo(slot);
    await Assert.That(afterPid).IsNotEqualTo(first.Pid);
    // Ends only when the kept session was closed: the wait is on the backend itself.
    await _waitUntilGoneAsync(first.Pid, cancellationToken);
  }

  [Test]
  public async Task KeptOpen_InAnotherKeepersFlow_TheOuterOneStaysInForce_AndOneThatOpenedNothingEndsAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);

    await using var outer = ledger.KeepConnectionOpen();
    var (beforePid, _) = await _callAsync(database, cancellationToken);
    await using (ledger.KeepConnectionOpen()) {
      // Opens nothing.
    }
    var (afterPid, _) = await _callAsync(database, cancellationToken);

    await Assert.That(afterPid).IsEqualTo(beforePid);
  }

  /// <summary>
  /// The first archive a process writes opens a second connection while its own is in a transaction. That one closes with its
  /// use: only one session is ever kept, so a run never holds more idle connections than before.
  /// </summary>
  [Test]
  public async Task KeptOpen_ASecondConnectionAtOnce_HasASessionOfItsOwn_WhichIsNotKeptAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);

    await using var kept = ledger.KeepConnectionOpen();
    int first;
    (int Pid, string Name) second;
    await using (var held = await database.Open(cancellationToken)) {
      first = held.ProcessID;
      second = await _callAsync(database, cancellationToken);
    }
    await _waitUntilGoneAsync(second.Pid, cancellationToken);
    var (afterPid, _) = await _callAsync(database, cancellationToken);

    await Assert.That(second.Pid).IsNotEqualTo(first);
    await Assert.That(afterPid).IsEqualTo(first);
  }

  [Test]
  public async Task KeptOpen_AnOpenThatFails_GivesTheSessionBackAsync(CancellationToken cancellationToken) {
    await using var provider = _host();
    var database = provider.GetRequiredService<PostgresArchiveConnection>();
    var ledger = provider.GetRequiredService<IStreamDispositionLedger>();
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);

    await using var kept = ledger.KeepConnectionOpen();
    await Assert.That(async () => await database.Open(new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
    var (firstPid, _) = await _callAsync(database, cancellationToken);
    var (secondPid, _) = await _callAsync(database, cancellationToken);

    await Assert.That(secondPid).IsEqualTo(firstPid);
  }

  /// <summary>
  /// The step itself, on the lane and against a live server: with four archives on their way to storage at once, it holds the
  /// slot's connection and the one it keeps, both idle and in no transaction, whatever the limit is.
  /// </summary>
  [Test]
  public async Task TheStep_WithFourUploadsUnderWay_HoldsTwoIdleConnectionsAsync(CancellationToken cancellationToken) {
    var now = new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    var streams = new List<Guid>();
    for (var i = 0; i < 6; i++) {
      streams.Add(await _sealedStreamAsync(now));
    }
    var objects = new GatedObjects(new InMemoryArchiveObjectStore(new FakeTimeProvider(now)), freePuts: 1);
    await using var provider = _host(s => {
      s.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
      s.AddSingleton<IArchiveStore>(sp => new PostgresObjectArchiveStore(sp.GetRequiredService<PostgresArchiveConnection>(), objects));
      s.Configure<StreamLifecycleOptions>(o => {
        o.FinalizeGrace = TimeSpan.Zero;
        o.MaxStreamsInFlight = 4;
      });
    });
    await using var heavy = await MaintenanceLaneScope.CreateAsync(provider.GetRequiredService<IServiceScopeFactory>(), MaintenanceLaneSlot.Heavy, cancellationToken);
    var slot = new NpgsqlConnectionStringBuilder(((NpgsqlConnection)heavy.ServiceProvider.GetRequiredService<MaintenanceLaneConnection>().Connection!).ConnectionString).ApplicationName!;
    var step = heavy.ServiceProvider.GetServices<IMaintenanceStep>().OfType<StreamDispositionStep>().Single();

    var run = step.RunAsync(heavy.ServiceProvider, cancellationToken);
    _ = await Task.WhenAny(objects.FourWaiting, run);
    var states = await _statesAsync(slot, cancellationToken);
    objects.Open();
    await run;

    await Assert.That(states).IsEquivalentTo(["idle", "idle"]);
    await using var check = new NpgsqlConnection(ConnectionString);
    await check.OpenAsync(cancellationToken);
    await Assert.That(await check.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = ANY(@streams) AND state = 'Archived' AND disposition_due_at IS NULL", new { streams = streams.ToArray() }))
      .IsEqualTo(6L);
    await Assert.That(await check.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archive_manifest WHERE stream_id = ANY(@streams)", new { streams = streams.ToArray() }))
      .IsEqualTo(6L);
  }

  private async Task<Guid> _sealedStreamAsync(DateTimeOffset sealedAt) {
    var stream = Guid.CreateVersion7();
    var id = Guid.CreateVersion7();
    var request = $$"""
      {
        "instance_id": "{{Guid.CreateVersion7()}}", "service_name": "test", "host_name": "h", "process_id": 1,
        "new_outbox_messages": [{
          "MessageId": "{{id}}", "Destination": "out", "MessageType": "Whizbang.Tests.LaneEntry", "EnvelopeType": null,
          "Envelope": {"Payload": {"OrderId": 42}, "MessageId": "{{id}}", "Hops": []},
          "Metadata": null, "Scope": null, "StreamId": "{{stream}}", "IsEvent": true, "Flags": 0
        }]
      }
      """;
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    _ = await connection.ExecuteAsync("SELECT commit_handler_result(@request::jsonb)", new { request });
    _ = await connection.ExecuteAsync("SELECT wh_finalize_stream(@stream, 'ended', @sealedAt)", new { stream, sealedAt });
    return stream;
  }

  private async Task<List<string>> _statesAsync(string applicationName, CancellationToken cancellationToken) {
    await using var reporter = new NpgsqlConnection(ConnectionString);
    await reporter.OpenAsync(cancellationToken);
    return [.. await reporter.QueryAsync<string>(
      "SELECT state FROM pg_stat_activity WHERE datname = current_database() AND application_name = @applicationName", new { applicationName })];
  }

  /// <summary>Storage whose puts of archived objects wait for the test, after the first <paramref name="freePuts"/>.</summary>
  private sealed class GatedObjects(InMemoryArchiveObjectStore inner, int freePuts) : IArchiveObjectStore {
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _fourWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _puts;

    public Task FourWaiting => _fourWaiting.Task;

    public void Open() => _open.SetResult();

    public ArchiveLocation Location => inner.Location;
    public ArchiveObjectStoreSettings Settings => inner.Settings;

    public async Task<bool> PutAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) {
      if (path.Contains('/', StringComparison.Ordinal)) {
        var put = Interlocked.Increment(ref _puts);
        if (put == freePuts + 4) {
          _fourWaiting.SetResult();
        }
        if (put > freePuts) {
          await _open.Task.WaitAsync(cancellationToken);
        }
      }
      return await inner.PutAsync(path, content, cancellationToken);
    }

    public Task PrepareAsync(CancellationToken cancellationToken = default) => inner.PrepareAsync(cancellationToken);
    public Task<byte[]> GetAsync(string path, CancellationToken cancellationToken = default) => inner.GetAsync(path, cancellationToken);
    public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
    public IAsyncEnumerable<ArchiveObjectInfo> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
  }
}
