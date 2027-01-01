// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// A version cap on a stream whose newest snapshot lies below the cut (#3357), end to end: the disposition step, the
/// truncator, the archive store, a generated perspective runner and the snapshot store, on a database the EF Core driver
/// migrated. An archiving cut refuses a prefix that holds the newest snapshot, and nothing took a newer one of a stream
/// that is no longer written to, so the cut was refused on every cycle for good. The step takes the snapshot first.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#a-version-cap-takes-the-snapshots-it-needs</docs>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1770_AVersionCapTakesTheSnapshotsItNeeds.sql</code-under-test>
[Category("Integration")]
[Category("Shard1")]
public class VersionCapSnapshotIntegrationTests : EFCoreTestBase {
  private const string PERSPECTIVE = "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.RebuildBalancePerspective";
  private const int TAIL = 2;
  private static readonly DateTimeOffset _now = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

  [Test]
  [Arguments(StreamLifecycleAction.Archive)]
  [Arguments(StreamLifecycleAction.Purge)]
  public async Task AnIdleStreamOverItsCap_WhoseNewestSnapshotIsBelowTheCut_IsTrimmedOnOneCycleAsync(StreamLifecycleAction action) {
    await using var sp = _services();
    var stream = await _cappedStreamAsync(sp);

    await _runStepAsync(sp, stream, action);

    await Assert.That(await _hotVersionsAsync(stream)).IsEquivalentTo([4L, 5L])
      .Because("the step takes a current snapshot first, so the prefix no longer holds the newest one");
    await Assert.That(await _newestSnapshotAsync(stream)).IsEqualTo(5L);
    await Assert.That(await _dueAsync(stream)).IsNull().Because("a cut that happened leaves nothing to ask again later");
  }

  /// <summary>
  /// The archive is deleted after the cut, so a rewind that needed anything in it would be refused or fold part of the
  /// stream. Placing the snapshot in the replay's order (#2379) still looks at the archive; the replay does not.
  /// </summary>
  [Test]
  public async Task ARewindAfterTheCut_RestoresFromTheNewSnapshot_AndNeedsNothingArchivedAsync() {
    await using var sp = _services();
    var stream = await _cappedStreamAsync(sp);
    await _runStepAsync(sp, stream, StreamLifecycleAction.Archive);
    await Assert.That(await _hotVersionsAsync(stream)).IsEquivalentTo([4L, 5L]).Because("the control: the prefix was archived");
    await Assert.That(await _archive().DeleteAsync(stream)).IsEqualTo(3L);
    await _appendAsync(sp, stream, [new RebuildCreditedEvent { StreamId = stream, Amount = 7m }]);
    var late = (await _eventIdsAsync(stream))[^1];
    var creditsBefore = RebuildBalancePerspective.CreditsAppliedTo(stream);

    PerspectiveCursorCompletion rewound;
    await using (var scope = sp.CreateAsyncScope()) {
      var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>().GetRunner(PERSPECTIVE, scope.ServiceProvider)!;
      rewound = await runner.RewindAndRunAsync(stream, PERSPECTIVE, late, CancellationToken.None);
    }

    await Assert.That(rewound.DroppedStragglers).IsEmpty();
    await Assert.That(await _balanceAsync(stream)).IsEqualTo(62m)
      .Because("the row at the cut held 55 (set to 50, then a credit of 5), and the rewind folds the late credit of 7 onto it");
    await Assert.That(RebuildBalancePerspective.CreditsAppliedTo(stream) - creditsBefore).IsEqualTo(1)
      .Because("it started from the snapshot the cut took, at the stream's then newest event, so only the late credit was folded");
  }

  /// <summary>The last events of the stream are of a type the perspective does not read, so its cursor stays below the cut.</summary>
  [Test]
  public async Task APerspectiveThatReadsNoneOfTheTail_IsCurrentThere_AndDoesNotHoldTheCutAsync() {
    await using var sp = _services();
    var stream = await _cappedStreamAsync(sp);
    await _appendAsync(sp, stream, [
      new RebuildStockAdjustedEvent { StreamId = stream, Delta = 1 },
      new RebuildStockAdjustedEvent { StreamId = stream, Delta = 2 },
    ]);

    await _runStepAsync(sp, stream, StreamLifecycleAction.Archive);

    await Assert.That(await _hotVersionsAsync(stream)).IsEquivalentTo([6L, 7L]);
    await Assert.That(await _newestSnapshotAsync(stream)).IsEqualTo(7L)
      .Because("it owes none of the events after its cursor, so its row is the row as of the stream's last event");
  }

  [Test]
  [Arguments(true, StreamLifecycleAction.Archive)]
  [Arguments(false, StreamLifecycleAction.Archive)]
  [Arguments(true, StreamLifecycleAction.Purge)]
  [Arguments(false, StreamLifecycleAction.Purge)]
  public async Task APerspectiveBehindTheStreamsTip_StillDefersTheCut_AndNothingIsRemovedAsync(bool hasOwedWork, StreamLifecycleAction action) {
    await using var sp = _services();
    var stream = await _cappedStreamAsync(sp);
    var ids = await _eventIdsAsync(stream);
    if (hasOwedWork) {
      await _executeAsync(
        "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at) " +
        "VALUES (gen_random_uuid(), @s, @p, @e, 0, 0, NOW())", ("s", stream), ("p", PERSPECTIVE), ("e", ids[^1]));
    } else {
      await _executeAsync("UPDATE wh_perspective_cursors SET last_event_id = @e WHERE stream_id = @s AND perspective_name = @p",
        ("s", stream), ("p", PERSPECTIVE), ("e", ids[3]));
    }

    await _runStepAsync(sp, stream, action);

    await Assert.That(await _hotVersionsAsync(stream)).IsEquivalentTo([1L, 2L, 3L, 4L, 5L]);
    await Assert.That(await _newestSnapshotAsync(stream)).IsEqualTo(1L)
      .Because("a row that does not hold every event of the stream is no snapshot of it");
    await Assert.That(await _dueAsync(stream)).IsEqualTo(_now.AddSeconds(new MaintenanceWorkerOptions().DestructionRetryBackoffSeconds));
  }

  // =================================================================================================

  private PostgresTableArchiveStore _archive() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  // Five events (credit 10, debit 3, set 50, label, credit 5) the perspective has applied, its row and its cursor at the
  // last one, and its only snapshot at the first. That snapshot's model says 1000, so a row folded from it shows it.
  private async Task<Guid> _cappedStreamAsync(ServiceProvider sp) {
    var stream = Guid.CreateVersion7();
    await _appendAsync(sp, stream, [
      new RebuildCreditedEvent { StreamId = stream, Amount = 10m },
      new RebuildDebitedEvent { StreamId = stream, Amount = 3m },
      new RebuildBalanceSetEvent { StreamId = stream, Balance = 50m },
      new RebuildLabelSetEvent { StreamId = stream, Label = "settled" },
      new RebuildCreditedEvent { StreamId = stream, Amount = 5m },
    ]);
    await using (var scope = sp.CreateAsyncScope()) {
      var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>().GetRunner(PERSPECTIVE, scope.ServiceProvider)!;
      _ = await runner.RunAsync(stream, PERSPECTIVE, null, CancellationToken.None);
    }
    await Assert.That(await _balanceAsync(stream)).IsEqualTo(55m).Because("the control: the perspective applied the stream");
    var ids = await _eventIdsAsync(stream);
    await _executeAsync("DELETE FROM wh_perspective_snapshots WHERE stream_id = @s", ("s", stream));
    await _snapshotAsync(stream, ids[0], new RebuildBalanceModel { Id = stream, Balance = 1000m });
    await _executeAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at) VALUES (@s, @p, @e, 0, NOW()) " +
      "ON CONFLICT (stream_id, perspective_name) DO UPDATE SET last_event_id = EXCLUDED.last_event_id",
      ("s", stream), ("p", PERSPECTIVE), ("e", ids[^1]));
    foreach (var type in new[] {
        typeof(RebuildCreditedEvent), typeof(RebuildDebitedEvent), typeof(RebuildBalanceSetEvent), typeof(RebuildLabelSetEvent) }) {
      await _executeAsync(
        "INSERT INTO wh_message_associations (id, message_type, association_type, target_name, service_name, normalized_message_type, created_at, updated_at) " +
        "VALUES (gen_random_uuid(), @t, 'perspective', @p, 'version-cap', @t, NOW(), NOW()) ON CONFLICT DO NOTHING",
        ("t", TypeNameFormatter.Format(type)), ("p", PERSPECTIVE));
    }
    return stream;
  }

  private async Task _runStepAsync(ServiceProvider sp, Guid stream, StreamLifecycleAction action) {
    var type = await _scalarAsync<string>("SELECT stream_type FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream));
    var lifecycle = sp.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;
    lifecycle.Enabled = true;
    lifecycle.Types[type] = new StreamTypeLifecycleOptions { KeepTailVersions = TAIL, Action = action };
    await using var scope = sp.CreateAsyncScope();
    await new StreamDispositionStep(new FakeTimeProvider(_now), NullLogger<StreamDispositionStep>.Instance)
      .RunAsync(scope.ServiceProvider, CancellationToken.None);
  }

  private ServiceProvider _services() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped<WorkCoordinationDbContext>(_ => new WorkCoordinationDbContext(DbContextOptions));
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());
    IArchiveStore archive = _archive();
    var connection = new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);
    services.AddSingleton(archive);
    services.AddSingleton<IArchivedStreamExtents>(new PostgresArchivedStreamExtents(connection));
    services.AddSingleton<IStreamDispositionLedger>(new PostgresStreamDispositionLedger(connection));
    services.AddSingleton(Options.Create(new StreamLifecycleOptions()));
    services.AddSingleton(Options.Create(new MaintenanceWorkerOptions()));
    services.AddSingleton(Options.Create(new PerspectiveSnapshotOptions()));
    services.AddSingleton<IPerspectiveSnapshotStore>(new EFCorePerspectiveSnapshotStore(NpgsqlDataSource.Create(ConnectionString)));
    services.AddScoped<IWorkCoordinator>(sp => new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      sp.GetRequiredService<WorkCoordinationDbContext>(), JsonContextRegistry.CreateCombinedOptions()));
    services.AddScoped<IStreamPrefixTruncator>(sp => new StreamPrefixTruncator(
      sp.GetRequiredService<IWorkCoordinator>(), NullLogger<StreamPrefixTruncator>.Instance, new NoOpDestructionHook(),
      sp.GetRequiredService<IServiceScopeFactory>(), archive));
    services.AddScoped<IEventStore>(sp => new ArchiveAwareEventStoreDecorator(
      new EFCoreEventStore<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>()), archive, readThrough: true));
    services.AddScoped<IEventStoreQuery>(sp => new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddScoped<IPerspectiveStore<RebuildBalanceModel>>(sp =>
      new EFCorePostgresPerspectiveStore<RebuildBalanceModel>(sp.GetRequiredService<WorkCoordinationDbContext>(), "wh_per_rebuild_balance__store"));
    services.AddScoped<RebuildBalancePerspective>();
    var asm = typeof(VersionCapSnapshotIntegrationTests).Assembly;
    services.AddScoped(asm.GetTypes().Single(t => t.Name == "RebuildBalancePerspectiveRunner"));
    services.AddSingleton(typeof(IPerspectiveRunnerRegistry), asm.GetTypes().Single(t =>
      t.Name == "PerspectiveRunnerRegistry" && t.Namespace == "Whizbang.Data.EFCore.Postgres.Tests.Generated"));
    services.AddScoped<IReceptorInvoker, NoReceptorInvoker>();
    services.AddScoped<IPerspectiveCheckpointCompleter>(sp =>
      new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()));
    return services.BuildServiceProvider();
  }

  private async Task _snapshotAsync(Guid stream, Guid atEvent, RebuildBalanceModel model) {
    var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<RebuildBalanceModel>)
      JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RebuildBalanceModel));
    using var modelData = System.Text.Json.JsonSerializer.SerializeToDocument(model, typeInfo);
    using var data = SnapshotEnvelope.Wrap(modelData.RootElement, SerializationVersion.CURRENT);
    await new EFCorePerspectiveSnapshotStore(NpgsqlDataSource.Create(ConnectionString)).CreateSnapshotAsync(stream, PERSPECTIVE, atEvent, data);
  }

  private static async Task _appendAsync(ServiceProvider sp, Guid stream, IEvent[] events) {
    await using var scope = sp.CreateAsyncScope();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>());
    foreach (var e in events) {
      await (e switch {
        RebuildCreditedEvent c => store.AppendAsync(stream, _envelope(c)),
        RebuildDebitedEvent d => store.AppendAsync(stream, _envelope(d)),
        RebuildBalanceSetEvent b => store.AppendAsync(stream, _envelope(b)),
        RebuildLabelSetEvent l => store.AppendAsync(stream, _envelope(l)),
        RebuildStockAdjustedEvent s => store.AppendAsync(stream, _envelope(s)),
        _ => throw new ArgumentException($"no append for {e.GetType().Name}", nameof(events)),
      });
    }
  }

  private static MessageEnvelope<T> _envelope<T>(T payload) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  private async Task<decimal> _balanceAsync(Guid stream) {
    await using var ctx = CreateDbContext();
    return (await ctx.Set<PerspectiveRow<RebuildBalanceModel>>().AsNoTracking().FirstAsync(r => r.Id == stream)).Data.Balance;
  }

  private Task<List<Guid>> _eventIdsAsync(Guid stream) =>
    _listAsync<Guid>("SELECT event_id FROM wh_event_store WHERE stream_id = @s ORDER BY version", stream);

  private Task<List<long>> _hotVersionsAsync(Guid stream) =>
    _listAsync<long>("SELECT version::bigint FROM wh_event_store WHERE stream_id = @s ORDER BY version", stream);

  private Task<long> _newestSnapshotAsync(Guid stream) =>
    _scalarAsync<long>("SELECT MAX(snapshot_version)::bigint FROM wh_perspective_snapshots WHERE stream_id = @s", ("s", stream));

  private async Task<DateTimeOffset?> _dueAsync(Guid stream) =>
    await _scalarAsync<object>("SELECT disposition_due_at FROM wh_stream_lifecycle WHERE stream_id = @s", ("s", stream)) is DateTime due
      ? new DateTimeOffset(due, TimeSpan.Zero) : null;

  private async Task<List<T>> _listAsync<T>(string sql, Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    cmd.Parameters.AddWithValue("s", stream);
    var list = new List<T>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      list.Add(reader.GetFieldValue<T>(0));
    }
    return list;
  }

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  /// <summary>Lifecycle receptors are not under test here.</summary>
  private sealed class NoReceptorInvoker : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
  }
}
