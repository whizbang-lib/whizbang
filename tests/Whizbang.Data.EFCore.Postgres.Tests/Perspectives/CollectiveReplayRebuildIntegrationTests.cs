// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// End-to-end proof that a collective mutation survives a perspective rebuild. A collective event is applied
/// live as a set-based SQL UPDATE which the rebuilder never replays; the replay applier folds it back into each
/// stream's per-row rebuild instead. This test seeds two streams + one collective event, rebuilds the
/// perspective from the event store, and asserts the collective effect is reproduced on exactly the target row.
/// </summary>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</tests>
/// <tests>src/Whizbang.Data.Postgres/Collective/CollectiveInMemoryEvaluator.cs</tests>
[Category("Integration")]
[Category("Shard3")]
public class CollectiveReplayRebuildIntegrationTests : EFCoreTestBase {

  private const string RebuildBalancePerspectiveName =
      "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.RebuildBalancePerspective";

  private sealed class NoOpReceptorInvoker : IReceptorInvoker {
    public ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage,
        ILifecycleContext? context = null, CancellationToken cancellationToken = default) =>
      ValueTask.CompletedTask;
  }

  private PostgresTableArchiveStore _archive() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  // withArchive: the event store reads through the table archive, as the driver's registration chains it, and the
  // database is reachable the way the driver registers it for archive work.
  // withFence: the collective snapshot fence the drivers register (#1963), and live snapshots on every event.
  private ServiceProvider _buildServices(bool withArchive = false, bool withSnapshots = false, bool withFence = false) {
    var services = new ServiceCollection();
    services.AddLogging();

    services.AddScoped<WorkCoordinationDbContext>(_ => new WorkCoordinationDbContext(DbContextOptions));
    services.AddScoped<DbContext>(sp => sp.GetRequiredService<WorkCoordinationDbContext>());

    services.AddScoped<IEventStore>(sp => {
      var driver = new EFCoreEventStore<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>());
      return withArchive ? new ArchiveAwareEventStoreDecorator(driver, _archive(), readThrough: true) : driver;
    });
    if (withArchive) {
      var database = new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);
      services.AddSingleton(database);
      services.AddSingleton<IArchivedStreamExtents>(new PostgresArchivedStreamExtents(database));
    }
    services.AddScoped<IEventStoreQuery>(sp =>
        new EFCoreFilterableEventStoreQuery(sp.GetRequiredService<WorkCoordinationDbContext>()));
    if (withSnapshots) {
      services.AddSingleton<IPerspectiveSnapshotStore>(new EFCorePerspectiveSnapshotStore(NpgsqlDataSource.Create(ConnectionString)));
    }
    if (withFence) {
      services.AddSingleton<ICollectiveSnapshotFence>(new PostgresCollectiveSnapshotFence(
        new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null)));
      services.AddSingleton(Microsoft.Extensions.Options.Options.Create(
        new PerspectiveSnapshotOptions { Enabled = true, SnapshotEveryNEvents = 1 }));
    }

    services.AddScoped<IPerspectiveStore<RebuildBalanceModel>>(sp =>
        new EFCorePostgresPerspectiveStore<RebuildBalanceModel>(
            sp.GetRequiredService<WorkCoordinationDbContext>(), "wh_per_rebuild_balance__store"));

    services.AddScoped<RebuildBalancePerspective>();
    services.AddScoped<RebuildBalanceCollectiveHandler>();
    services.AddScoped<RebuildBonusCollectiveHandler>();

    var asm = typeof(CollectiveReplayRebuildIntegrationTests).Assembly;
    services.AddScoped(asm.GetTypes().Single(t => t.Name == "RebuildBalancePerspectiveRunner"));
    services.AddSingleton(typeof(IPerspectiveRunnerRegistry),
        asm.GetTypes().Single(t => t.Name == "PerspectiveRunnerRegistry" &&
            t.Namespace == "Whizbang.Data.EFCore.Postgres.Tests.Generated"));

    services.AddScoped<IReceptorInvoker>(_ => new NoOpReceptorInvoker());
    services.AddScoped<IPerspectiveCheckpointCompleter>(sp =>
        new EFCorePostgresPerspectiveCheckpointCompleter(sp.GetRequiredService<WorkCoordinationDbContext>()));
    services.AddSingleton<IPerspectiveRebuilder, PerspectiveRebuilder>();

    // Collective consume + replay wiring. This assembly's generated handler table is its contribution (#2238).
    Generated.CollectiveApplyRegistryExtensions.AddCollectiveApplyRegistry(services);
    services.AddCollectiveEventsEFCore<WorkCoordinationDbContext>();
    services.AddCollectiveExecutorEFCore<RebuildBalanceModel>();

    return services.BuildServiceProvider();
  }

  private static async Task _appendAsync<TEvent>(IEventStore eventStore, Guid streamId, TEvent payload, Guid? eventId = null)
      where TEvent : IEvent {
    var envelope = new MessageEnvelope<TEvent> {
      MessageId = eventId is { } id ? new MessageId(id) : MessageId.New(),
      Payload = payload,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = []
    };
    await eventStore.AppendAsync(streamId, envelope);
  }

  [Test]
  public async Task Rebuild_FoldsCollectiveEvent_OnlyIntoTheTargetRowAsync() {
    var streamA = Guid.NewGuid();
    var streamB = Guid.NewGuid();
    var collectiveStream = Guid.NewGuid();

    await using var sp = _buildServices();

    // Seed: A credited 100, B credited 500, then a collective event that resets A's balance to 0.
    // The collective event is appended LAST so its message id sorts after the credits — it must interleave
    // chronologically and win on stream A.
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      await _appendAsync(eventStore, streamB, new RebuildCreditedEvent { StreamId = streamB, Amount = 500m });
      await _appendAsync(eventStore, collectiveStream, new RebuildResetBalanceCollectiveEvent {
        StreamId = collectiveStream,
        Scope = new TenantCollectiveScope(string.Empty),
        TargetId = streamA,
        ResetTo = 0m,
      });
    }

    // Act: rebuild the perspective from the event store.
    var rebuilder = sp.GetRequiredService<IPerspectiveRebuilder>();
    var result = await rebuilder.RebuildInPlaceAsync(RebuildBalancePerspectiveName, CancellationToken.None);
    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");

    // Assert: the collective reset was folded into stream A (0), stream B untouched (500).
    await using (var scope = sp.CreateAsyncScope()) {
      var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RebuildBalanceModel>>();
      var a = await store.GetByStreamIdAsync(streamA, CancellationToken.None);
      var b = await store.GetByStreamIdAsync(streamB, CancellationToken.None);

      await Assert.That(a).IsNotNull();
      await Assert.That(a!.Balance).IsEqualTo(0m)
        .Because("the collective reset event was interleaved after the credit and folded into stream A on rebuild");
      await Assert.That(b).IsNotNull();
      await Assert.That(b!.Balance).IsEqualTo(500m)
        .Because("the collective event's Where targets only stream A — stream B must be unaffected");
    }
  }

  // #1932 and #1931: a collective is its own stream, and once that stream is archived whole the hot store holds none of
  // it. The collective is the newest event of the tenant here, so it is the last event folded into stream A's row.
  [Test]
  public async Task Rebuild_IncludeAll_FoldsACollectiveArchivedWhole_ThatIsTheRowsLastEvent_AndCheckpointsOnTheRowsOwnEventAsync() {
    var (sp, streamA, streamB, creditA) = await _archivedCollectiveIsTheLastEventAsync();
    await using var _ = sp;

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildInPlaceAsync(
      RebuildBalancePerspectiveName, new RebuildOrigin { ArchivedData = RebuildArchivedData.IncludeAll }, CancellationToken.None);

    await Assert.That(result.Error).IsNull()
      .Because("the cursor of a row must name an event of its own stream the hot store holds, never the archived collective");
    await Assert.That(result.Success).IsTrue();
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(0m)
      .Because("the archived collective is listed from the lifecycle ledger and read back through the archive");
    await Assert.That(await _balanceAsync(sp, streamB)).IsEqualTo(500m).Because("the collective targets stream A only");
    await Assert.That(await _cursorAsync(streamA)).IsEqualTo(creditA)
      .Because("a collective folds into the row but does not move its checkpoint, as on the live path");
  }

  // #3028 D12: a rebuild that reads no archived data by default still reads the collective streams archived whole: they
  // are small, and leaving one out dropped its collective and reported success (#3031).
  [Test]
  public async Task Rebuild_ByDefault_StillFoldsACollectiveArchivedWhole_AndSucceedsAsync() {
    var (sp, streamA, streamB, creditA) = await _archivedCollectiveIsTheLastEventAsync();
    await using var _ = sp;

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildInPlaceAsync(
      RebuildBalancePerspectiveName, CancellationToken.None);

    await Assert.That(result.Error).IsNull();
    await Assert.That(result.Success).IsTrue();
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(0m)
      .Because("the collective's stream is archived whole, and every rebuild reads collective streams through the archive");
    await Assert.That(await _balanceAsync(sp, streamB)).IsEqualTo(500m);
    await Assert.That(await _cursorAsync(streamA)).IsEqualTo(creditA);
  }

  // Streams A and B credited, then a collective that resets A, archived whole: the tenant's newest event.
  private async Task<(ServiceProvider Services, Guid StreamA, Guid StreamB, Guid CreditA)> _archivedCollectiveIsTheLastEventAsync() {
    var streamA = Guid.NewGuid();
    var streamB = Guid.NewGuid();
    var collectiveStream = Guid.NewGuid();
    var creditA = Guid.CreateVersion7();
    var sp = _buildServices(withArchive: true);
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m }, creditA);
      await _appendAsync(eventStore, streamB, new RebuildCreditedEvent { StreamId = streamB, Amount = 500m });
      await _appendAsync(eventStore, collectiveStream, new RebuildResetBalanceCollectiveEvent {
        StreamId = collectiveStream,
        Scope = new TenantCollectiveScope(string.Empty),
        TargetId = streamA,
        ResetTo = 0m,
      });
    }
    var archived = await _archive().WriteAsync(ArchiveBatch.WholeStream(collectiveStream));
    await Assert.That(archived.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM wh_event_store WHERE stream_id = $1", conn);
    cmd.Parameters.AddWithValue(collectiveStream);
    await Assert.That((long)(await cmd.ExecuteScalarAsync())!).IsEqualTo(0L)
      .Because("the control: the collective's stream is archived whole, so the hot store holds none of it");
    return (sp, streamA, streamB, creditA);
  }

  private static async Task<decimal?> _balanceAsync(ServiceProvider sp, Guid stream) {
    await using var scope = sp.CreateAsyncScope();
    var row = await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RebuildBalanceModel>>()
      .GetByStreamIdAsync(stream, CancellationToken.None);
    return row?.Balance;
  }

  private async Task<Guid?> _cursorAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT last_event_id FROM wh_perspective_cursors WHERE stream_id = $1 AND perspective_name = $2", conn);
    cmd.Parameters.AddWithValue(stream);
    cmd.Parameters.AddWithValue(RebuildBalancePerspectiveName);
    return await cmd.ExecuteScalarAsync() as Guid?;
  }

  // ===== #1956: a replay that starts after a stream's first event folds the collectives committed after its start =====

  [Test]
  public async Task Rewind_WithoutASnapshot_FoldsTheCollectives_AndCheckpointsOnTheRowsOwnEventAsync() {
    await using var sp = _buildServices();
    var streamA = Guid.NewGuid();
    Guid lastCredit;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      await _appendCollectiveAsync(eventStore, _reset(streamA, 0m));
      lastCredit = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 5m });
    }
    // #3192: a replay places a collective by commit sequences alone, so the store numbers its events as a deployed store's
    // stamper does; unstamped, the reset would fold after every credit.
    await _stampAsync();

    var completion = await _rewindAsync(sp, streamA, lastCredit);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(5m)
      .Because("the reset committed between the credits folds where it was committed, as a full rebuild folds it");
    await Assert.That(completion.LastEventId).IsEqualTo(lastCredit)
      .Because("a collective folds into the row without moving its checkpoint");
  }

  [Test]
  public async Task Rewind_FromASnapshot_FoldsTheCollectivesCommittedAfterItAsync() {
    await using var sp = _buildServices(withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    Guid trigger;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      trigger = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 7m });
      await _appendCollectiveAsync(eventStore, _reset(streamA, 1m));
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 2m });
    }
    // #3192: a replay places a collective by commit sequences alone, so the store numbers its events as a deployed store's
    // stamper does; unstamped, the reset would fold after every credit.
    await _stampAsync();
    // The snapshot says 1000 where the events say 100, so the row shows the rewind started from it.
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m });

    _ = await _rewindAsync(sp, streamA, trigger);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(3m)
      .Because("the rewind restores 1000, folds the credit of 7, then the reset to 1 committed after the snapshot, then the credit of 2");
  }

  // The snapshot holds every collective committed before the event it was taken at: folding one of those again would
  // apply it twice.
  [Test]
  public async Task Rewind_FromASnapshot_DoesNotFoldAgainACollectiveCommittedBeforeItAsync() {
    await using var sp = _buildServices(withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    Guid trigger;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      await _appendCollectiveAsync(eventStore, _reset(streamA, 0m));
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 5m });
      trigger = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 7m });
    }
    // #3154: "committed before" is the commit sequences' order alone, so the store numbers its events as a deployed store's
    // stamper does. An id is never compared: unstamped, the reset would count as committed after the snapshot's event.
    await _stampAsync();
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m });

    _ = await _rewindAsync(sp, streamA, trigger);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(1007m)
      .Because("the reset was committed before the snapshot's event, so the snapshot already holds it");
  }

  // The issue's case: a default rebuild of a stream archived through a prefix starts from its newest live snapshot.
  [Test]
  public async Task Rebuild_ByDefault_FromTheNewestLiveSnapshot_FoldsACollectiveCommittedAfterItAsync() {
    await using var sp = _buildServices(withArchive: true, withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 30m });
      await _appendCollectiveAsync(eventStore, _reset(streamA, 0m));
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 2m });
    }
    // #3192: a replay places a collective by commit sequences alone, so the store numbers its events as a deployed store's
    // stamper does; unstamped, the reset would fold after every credit.
    await _stampAsync();
    await Assert.That((await _archive().WriteAsync(ArchiveBatch.Prefix(streamA, 1))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m });

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      RebuildBalancePerspectiveName, [streamA], CancellationToken.None);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");
    await Assert.That(result.StreamsSkipped).IsEqualTo(0).Because("the control: the stream started from its snapshot");
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(2m)
      .Because("the reset committed after the snapshot folds before the credit of 2 committed after it");
  }

  /// <summary>
  /// #3193: the same, every event stamped. The snapshot records no collectives mark and its event is archived, so the
  /// replay reads where it starts from the archive: read as unstamped, it would leave out the stamped reset committed after
  /// it (#3154 decides "after" by commit sequences alone).
  /// </summary>
  [Test]
  public async Task Rebuild_FromASnapshotWithNoMark_WhoseEventIsArchived_FoldsAStampedCollectiveCommittedAfterItAsync() {
    await using var sp = _buildServices(withArchive: true, withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 30m });
      await _appendCollectiveAsync(eventStore, _reset(streamA, 0m));
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 2m });
    }
    await _stampAsync();
    // Through the snapshot's event, the stream's second.
    await Assert.That((await _archive().WriteAsync(ArchiveBatch.Prefix(streamA, 2))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m });
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM wh_event_store WHERE event_id = '{atSnapshot}'")).IsEqualTo(0L)
      .Because("the control: the snapshot's event is archived");

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      RebuildBalancePerspectiveName, [streamA], CancellationToken.None);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(2m)
      .Because("the stamped reset committed after the archived snapshot event folds before the credit of 2 committed after it");
  }

  [Test]
  public async Task Rebuild_ByDefault_FromASnapshotAtTheStreamsLastEvent_StillFoldsTheCollectivesCommittedAfterItAsync() {
    await using var sp = _buildServices(withArchive: true, withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 30m });
    }
    // The row the live path keeps, before anything is archived.
    var first = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      RebuildBalancePerspectiveName, [streamA], CancellationToken.None);
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(40m).Because(first.Error ?? "the control: the row exists");
    await Assert.That((await _archive().WriteAsync(ArchiveBatch.Prefix(streamA, 1))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m });
    await using (var scope = sp.CreateAsyncScope()) {
      await _appendCollectiveAsync(scope.ServiceProvider.GetRequiredService<IEventStore>(), _reset(streamA, 0m));
    }

    var result = await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildStreamsAsync(
      RebuildBalancePerspectiveName, [streamA], CancellationToken.None);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");
    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(0m)
      .Because("no event of the stream follows the snapshot, but the reset committed after it still folds into the row");
    await Assert.That(await _cursorAsync(streamA)).IsEqualTo(atSnapshot)
      .Because("the collective moves no checkpoint, so the row stays on the snapshot's event");
  }

  // ===== #1963: a snapshot records how far its row's collectives were complete, and a replay starts from that mark =====

  // The issue's first case: a collective committed before the snapshot's event was still in flight when the snapshot was
  // taken, so the snapshot does not hold it. The snapshot-event rule skipped it for good; the mark folds it.
  [Test]
  public async Task Rewind_FromASnapshotThatRecordsItsCollectives_FoldsACollectiveCommittedBeforeItsEvent_ThatWasInFlightAsync() {
    await using var sp = _buildServices(withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    Guid trigger;
    var inFlight = _reset(streamA, 5m);
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendCollectiveAsync(eventStore, inFlight);
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      trigger = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 7m });
    }
    await _stampAsync();
    var collectiveSequence = await _commitSequenceOfStreamAsync(inFlight.StreamId);
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m }, collectivesThrough: collectiveSequence - 1);

    _ = await _rewindAsync(sp, streamA, trigger);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(12m)
      .Because("the reset was not complete when the snapshot was taken, so the rewind folds it in commit order: 1000, reset to 5, credit 7");
  }

  // The issue's second case: a collective committed after the snapshot's event was already complete when the snapshot was
  // taken, so the snapshot holds it. The snapshot-event rule folded it a second time; the mark does not.
  [Test]
  public async Task Rewind_FromASnapshotThatRecordsItsCollectives_DoesNotFoldAgainACollectiveCommittedAfterItsEvent_ThatItHoldsAsync() {
    await using var sp = _buildServices(withSnapshots: true);
    var streamA = Guid.NewGuid();
    Guid atSnapshot;
    Guid trigger;
    var held = _reset(streamA, 0m);
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      atSnapshot = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m });
      await _appendCollectiveAsync(eventStore, held);
      trigger = await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 7m });
    }
    await _stampAsync();
    var collectiveSequence = await _commitSequenceOfStreamAsync(held.StreamId);
    await _snapshotAsync(streamA, atSnapshot, new RebuildBalanceModel { Id = streamA, Balance = 1000m }, collectivesThrough: collectiveSequence);

    _ = await _rewindAsync(sp, streamA, trigger);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(1007m)
      .Because("the snapshot holds the reset it was taken after, so the rewind folds only the credit of 7");
  }

  [Test]
  public async Task LiveApply_WithTheDriversFence_TakesASnapshotThatRecordsTheStoresMark_WhenNoCollectiveIsInFlightAsync() {
    await using var sp = _buildServices(withSnapshots: true, withFence: true);
    var streamA = Guid.NewGuid();
    await using (var scope = sp.CreateAsyncScope()) {
      await _appendMintedAsync(scope.ServiceProvider.GetRequiredService<IEventStore>(), streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
    }
    await _stampAsync();

    await _applyLiveAsync(sp, streamA);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(10m).Because("the control: the live apply wrote the row");
    await Assert.That(await _snapshotMarkAsync(streamA)).IsEqualTo(await _scalarAsync<long>("SELECT max(commit_sequence) FROM wh_event_store"))
      .Because("no collective of the row was in flight, so every one stamped at or below the store's mark is complete");
  }

  // The fence's rule for a collective applied before stamping (#1963): a database an earlier release upgraded, with
  // stamping not in force yet.
  [Test]
  public async Task LiveApply_WithTheDriversFence_DefersTheSnapshot_WhileACollectiveOfTheRowIsQueuedAsync() {
    await using var sp = _buildServices(withSnapshots: true, withFence: true);
    _ = await _scalarAsync<long>("WITH d AS (DELETE FROM wh_settings WHERE setting_key = 'collective_stamping' RETURNING 1) SELECT count(*) FROM d");
    var streamA = Guid.NewGuid();
    var queued = _reset(streamA, 0m);
    var queuedId = Guid.CreateVersion7();
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, queued.StreamId, queued, queuedId);
      await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
    }
    await _stampAsync();
    await _executeAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
      + "VALUES (gen_random_uuid(), @s, '__collective__', @e, 0, 1, 0, now())", queued.StreamId, queuedId);

    await _applyLiveAsync(sp, streamA);

    await Assert.That(await _balanceAsync(sp, streamA)).IsEqualTo(10m).Because("the control: the live apply wrote the row");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots")).IsEqualTo(0L)
      .Because("the queued reset may have reached the row in part, so no snapshot is taken until it completes");
  }

  // #3028: once stamping is in force the queued reset stamps whatever row it reaches, and the snapshot's stamp mark says
  // which of its stamps the snapshot holds, so the fence no longer defers the snapshot for it.
  [Test]
  public async Task LiveApply_WithStampingInForce_TakesTheSnapshot_WhileACollectiveTheSinkStampsIsQueuedAsync() {
    await using var sp = _buildServices(withArchive: true, withSnapshots: true, withFence: true);
    var streamA = Guid.NewGuid();
    var queued = _reset(streamA, 0m);
    var queuedId = Guid.CreateVersion7();
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      await _appendAsync(eventStore, queued.StreamId, queued, queuedId);
      await _appendMintedAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 10m });
    }
    await _stampAsync();
    await _executeAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
      + "VALUES (gen_random_uuid(), @s, '__collective__', @e, 0, 1, 0, now())", queued.StreamId, queuedId);

    await _applyLiveAsync(sp, streamA);

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots WHERE stamp_mark IS NOT NULL")).IsEqualTo(1L)
      .Because("the snapshot records the highest stamp it holds, so the queued reset folds above it wherever it reaches the row");
  }

  private static async Task _applyLiveAsync(ServiceProvider sp, Guid stream) {
    await using var scope = sp.CreateAsyncScope();
    var events = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in scope.ServiceProvider.GetRequiredService<IEventStore>().ReadPolymorphicAsync(
        stream, null, [typeof(RebuildCreditedEvent), typeof(RebuildDebitedEvent), typeof(RebuildBalanceSetEvent), typeof(RebuildLabelSetEvent)])) {
      events.Add(envelope);
    }
    var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>()
      .GetRunner(RebuildBalancePerspectiveName, scope.ServiceProvider)!;
    _ = await runner.RunWithEventsAsync(stream, RebuildBalancePerspectiveName, null, events, CancellationToken.None);
  }

  private Task _stampAsync() => _executeAsync("SELECT stamp_pending_commit_sequences()");

  private async Task<long> _commitSequenceOfStreamAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT commit_sequence FROM wh_event_store WHERE stream_id = $1", conn);
    cmd.Parameters.AddWithValue(stream);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task<long?> _snapshotMarkAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand("SELECT collectives_through_sequence FROM wh_perspective_snapshots WHERE stream_id = $1", conn);
    cmd.Parameters.AddWithValue(stream);
    return await cmd.ExecuteScalarAsync() as long?;
  }

  private async Task<T> _scalarAsync<T>(string sql) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql, params Guid[] values) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(sql, conn);
    if (values.Length > 0) {
      cmd.Parameters.AddWithValue("s", values[0]);
      cmd.Parameters.AddWithValue("e", values[1]);
    }
    await cmd.ExecuteNonQueryAsync();
  }

  // Appends with an id minted at append time, so the stream's ids run in the order its events were appended.
  private static async Task<Guid> _appendMintedAsync(IEventStore eventStore, Guid streamId, RebuildCreditedEvent payload) {
    var id = Guid.CreateVersion7();
    await _appendAsync(eventStore, streamId, payload, id);
    return id;
  }

  // A collective is its own single-event stream.
  private static Task _appendCollectiveAsync(IEventStore eventStore, RebuildResetBalanceCollectiveEvent collective) =>
    _appendAsync(eventStore, collective.StreamId, collective);

  private static RebuildResetBalanceCollectiveEvent _reset(Guid target, decimal to) => new() {
    StreamId = Guid.NewGuid(),
    Scope = new TenantCollectiveScope(string.Empty),
    TargetId = target,
    ResetTo = to,
  };

  private static async Task<PerspectiveCursorCompletion> _rewindAsync(ServiceProvider sp, Guid stream, Guid trigger) {
    await using var scope = sp.CreateAsyncScope();
    var runner = scope.ServiceProvider.GetRequiredService<IPerspectiveRunnerRegistry>()
      .GetRunner(RebuildBalancePerspectiveName, scope.ServiceProvider)!;
    return await runner.RewindAndRunAsync(stream, RebuildBalancePerspectiveName, trigger, CancellationToken.None);
  }

  private async Task _snapshotAsync(Guid stream, Guid atEvent, RebuildBalanceModel model, long? collectivesThrough = null) {
    var typeInfo = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<RebuildBalanceModel>)
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(RebuildBalanceModel));
    // Stamped with the serialization version as the runner writes a snapshot, so the runner reads it back.
    using var modelData = System.Text.Json.JsonSerializer.SerializeToDocument(model, typeInfo);
    using var data = SnapshotEnvelope.Wrap(modelData.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
    await new EFCorePerspectiveSnapshotStore(NpgsqlDataSource.Create(ConnectionString))
      .CreateSnapshotAsync(stream, RebuildBalancePerspectiveName, atEvent, null, data, collectivesThrough);
  }

  [Test]
  public async Task Rebuild_WithCollectivesInTheTenant_FoldsTheStreamInCommitOrderAsync() {
    // The stream's first committed event carries its higher id. With a collective in the tenant, the interleave used
    // to re-sort the whole list by id, fold the first commit last, and write the row at a stale position (#1346).
    var streamA = Guid.NewGuid();
    var streamB = Guid.NewGuid();
    var collectiveStream = Guid.NewGuid();
    var lowerId = Guid.CreateVersion7();
    var higherId = Guid.CreateVersion7();

    await using var sp = _buildServices();

    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      var collectiveId = Guid.CreateVersion7();
      await _appendAsync(eventStore, collectiveStream, new RebuildResetBalanceCollectiveEvent {
        StreamId = collectiveStream,
        Scope = new TenantCollectiveScope(string.Empty),
        TargetId = streamB,
        ResetTo = 0m,
      }, collectiveId);
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 100m }, higherId);
      await _appendAsync(eventStore, streamA, new RebuildCreditedEvent { StreamId = streamA, Amount = 5m }, lowerId);

      // Commit order: the collective, then the higher id, then the lower id.
      var db = scope.ServiceProvider.GetRequiredService<WorkCoordinationDbContext>();
      await db.Database.ExecuteSqlRawAsync(
        "UPDATE wh_event_store SET commit_sequence = CASE event_id WHEN {0} THEN 1 WHEN {1} THEN 2 WHEN {2} THEN 3 END " +
        "WHERE event_id IN ({0}, {1}, {2})", collectiveId, higherId, lowerId);
    }

    var rebuilder = sp.GetRequiredService<IPerspectiveRebuilder>();
    var result = await rebuilder.RebuildInPlaceAsync(RebuildBalancePerspectiveName, CancellationToken.None);
    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");

    await using (var scope = sp.CreateAsyncScope()) {
      var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<RebuildBalanceModel>>();
      var metadata = await store.GetMetadataByStreamIdAsync(streamA, CancellationToken.None);

      await Assert.That(metadata).IsNotNull();
      await Assert.That(metadata!.EventId).IsEqualTo(lowerId.ToString("D"))
        .Because("the stream's last committed event folds last, though its id is the lower one");
      await Assert.That(metadata.CommitSequence).IsEqualTo(3L)
        .Because("the row is written at the stream's head position, which the ordering guard admits next time");
    }
  }
  // ===== #1969, #1970: a replay folds a collective into a row only as far as the live sink applied it, or will not =====

  private const string BonusEntryKey =
    "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.RebuildBonusCollectiveHandler.Bonus:"
    + "Whizbang.Data.EFCore.Postgres.Tests.Perspectives.RebuildBalanceModel";

  // Two rows credited 100, in the order the sink's batches take them (the order of their ids' text), and a bonus of 10.
  private async Task<(ServiceProvider Services, Guid First, Guid Second, Guid Bonus, Guid BonusStream)> _twoRowsAndABonusAsync(
      bool withSnapshots = false) {
    var sp = _buildServices(withArchive: true, withSnapshots: withSnapshots, withFence: withSnapshots);
    var rows = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToArray();
    var bonus = Guid.CreateVersion7();
    var bonusStream = Guid.NewGuid();
    await using (var scope = sp.CreateAsyncScope()) {
      var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
      foreach (var row in rows) {
        await _appendMintedAsync(eventStore, row, new RebuildCreditedEvent { StreamId = row, Amount = 100m });
      }
      await _appendAsync(eventStore, bonusStream,
        new RebuildBonusCollectiveEvent { StreamId = bonusStream, Scope = new TenantCollectiveScope(string.Empty), Amount = 10m },
        bonus);
    }
    await _stampAsync();
    return (sp, rows[0], rows[1], bonus, bonusStream);
  }

  private async Task _bonusRecordAsync(Guid bonus, Guid? through, bool completed) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at) VALUES ($1, $2, $3, $4, now())", conn);
    cmd.Parameters.AddWithValue(bonus);
    cmd.Parameters.AddWithValue(BonusEntryKey);
    cmd.Parameters.AddWithValue((object?)through ?? DBNull.Value);
    cmd.Parameters.AddWithValue(completed);
    await cmd.ExecuteNonQueryAsync();
  }

  private Task<Guid> _queueBonusAsync(Guid bonus, Guid bonusStream) => _queueCollectiveAsync(bonus, bonusStream);

  private async Task<Guid> _queueCollectiveAsync(Guid eventId, Guid stream) {
    var workId = Guid.NewGuid();
    await _executeAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
      + "VALUES ('" + workId + "', @s, '__collective__', @e, 0, 1, 0, now())", stream, eventId);
    return workId;
  }

  private Task _deadLetterAsync(Guid workId) =>
    _executeAsync(
      "SELECT move_to_dead_letters(@s, 'wh_perspective_events', @e, 1, 'failed', gen_random_uuid(), 'test')",
      Guid.NewGuid(), workId);

  private static async Task<RebuildResult> _rebuildAsync(ServiceProvider sp) =>
    await sp.GetRequiredService<IPerspectiveRebuilder>().RebuildInPlaceAsync(RebuildBalancePerspectiveName, CancellationToken.None);

  [Test]
  public async Task Rebuild_ACollectiveDeadLetteredPartway_FoldsOnlyIntoTheRowsItReachedAsync() {
    var (sp, first, second, bonus, bonusStream) = await _twoRowsAndABonusAsync();
    await using var _ = sp;
    await _bonusRecordAsync(bonus, through: first, completed: false);
    await _deadLetterAsync(await _queueBonusAsync(bonus, bonusStream));

    var result = await _rebuildAsync(sp);

    await Assert.That(result.Success).IsTrue().Because(result.Error ?? "rebuild should succeed");
    await Assert.That(await _balanceAsync(sp, first)).IsEqualTo(110m)
      .Because("the dead-lettered apply had reached the first row, which holds the bonus live");
    await Assert.That(await _balanceAsync(sp, second)).IsEqualTo(100m)
      .Because("the apply never reached the second row, which does not hold it live");
  }

  [Test]
  public async Task Rebuild_ACollectiveDeadLetteredBeforeItsFirstBatch_FoldsIntoNoRowAsync() {
    var (sp, first, second, bonus, bonusStream) = await _twoRowsAndABonusAsync();
    await using var _ = sp;
    await _deadLetterAsync(await _queueBonusAsync(bonus, bonusStream));

    await _rebuildAsync(sp);

    await Assert.That((await _balanceAsync(sp, first), await _balanceAsync(sp, second))).IsEqualTo(((decimal?)100m, (decimal?)100m))
      .Because("nothing was applied live before the dead letter");
  }

  [Test]
  public async Task Rebuild_ACompletedCollective_AndOneWithNoRecord_FoldIntoEveryRowAsync() {
    var (sp, first, second, bonus, _) = await _twoRowsAndABonusAsync();
    await using var services = sp;
    await _bonusRecordAsync(bonus, through: second, completed: true);

    await _rebuildAsync(sp);

    await Assert.That((await _balanceAsync(sp, first), await _balanceAsync(sp, second))).IsEqualTo(((decimal?)110m, (decimal?)110m))
      .Because("a completed apply reached every row; a collective with no record (applied before records, or swept) too");
  }

  // #1981: a rewind run while a collective is still queued folded it in full, so the rewound row held a
  // collective the live row did not, and the live sink then applied it to the row a second time. A collective the sink
  // has not started is not folded: the rewound row is the live row, and the sink applies the collective to it once.
  [Test]
  public async Task Rewind_WhileACollectiveIsQueuedAndNotStarted_DoesNotFoldIt_AsTheLiveRowDoesNotHoldItYetAsync() {
    var (sp, first, _, bonus, bonusStream) = await _twoRowsAndABonusAsync();
    await using var services = sp;
    await _applyLiveAsync(sp, first);
    await _queueBonusAsync(bonus, bonusStream);
    Guid trigger;
    await using (var scope = sp.CreateAsyncScope()) {
      trigger = await _appendMintedAsync(
        scope.ServiceProvider.GetRequiredService<IEventStore>(), first, new RebuildCreditedEvent { StreamId = first, Amount = 5m });
    }

    _ = await _rewindAsync(sp, first, trigger);

    await Assert.That(await _balanceAsync(sp, first)).IsEqualTo(105m)
      .Because("the queued bonus has not reached the row live; folded here, the live sink would add it a second time");
  }

  [Test]
  public async Task Rewind_WhileACollectiveIsMidApply_FoldsItOnlyIntoTheRowsItReachedAsync() {
    var (sp, first, second, bonus, bonusStream) = await _twoRowsAndABonusAsync();
    await using var services = sp;
    await _applyLiveAsync(sp, first);
    await _applyLiveAsync(sp, second);
    await _queueBonusAsync(bonus, bonusStream);
    await _bonusRecordAsync(bonus, through: first, completed: false);

    _ = await _rewindAsync(sp, first, await _lastEventIdAsync(first));
    _ = await _rewindAsync(sp, second, await _lastEventIdAsync(second));

    await Assert.That(await _balanceAsync(sp, first)).IsEqualTo(110m).Because("the apply's committed batches reached the first row");
    await Assert.That(await _balanceAsync(sp, second)).IsEqualTo(100m).Because("the sink applies the bonus to the second row later");
  }

  [Test]
  public async Task Rewind_ThatMeetsACollectiveStillInFlight_TakesNoSnapshotAsync() {
    var (sp, first, _, bonus, bonusStream) = await _twoRowsAndABonusAsync(withSnapshots: true);
    await using var services = sp;
    await _queueBonusAsync(bonus, bonusStream);
    await _bonusRecordAsync(bonus, through: first, completed: false);

    _ = await _rewindAsync(sp, first, await _lastEventIdAsync(first));

    await Assert.That(await _balanceAsync(sp, first)).IsEqualTo(110m).Because("the control: the rewind wrote the row");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots")).IsEqualTo(0L)
      .Because("a collective still in flight may yet reach the row, and no mark says which of its rows a snapshot holds");
  }

  [Test]
  public async Task Rewind_ThatMeetsNoCollectiveInFlight_TakesItsSnapshotAsync() {
    var (sp, first, _, bonus, _) = await _twoRowsAndABonusAsync(withSnapshots: true);
    await using var services = sp;
    await _bonusRecordAsync(bonus, through: first, completed: true);

    _ = await _rewindAsync(sp, first, await _lastEventIdAsync(first));

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots")).IsGreaterThan(0L)
      .Because("the control for the deferral: a rewind with nothing in flight ends with its snapshot");
  }

  [Test]
  public async Task Rebuild_ThatFoldsACollectiveStillInFlight_TakesNoSnapshotOfTheRowsItFoldsItIntoAsync() {
    var (sp, first, second, bonus, bonusStream) = await _twoRowsAndABonusAsync(withSnapshots: true);
    await using var services = sp;
    await _queueBonusAsync(bonus, bonusStream);
    await _bonusRecordAsync(bonus, through: first, completed: false);

    await _rebuildAsync(sp);

    await Assert.That((await _balanceAsync(sp, first), await _balanceAsync(sp, second))).IsEqualTo(((decimal?)110m, (decimal?)100m))
      .Because("the control: the rebuild folded the bonus into the row the apply reached, and not into the other");
    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots")).IsEqualTo(0L)
      .Because("a rebuild snapshot records no collective mark, and the bonus may yet reach the second row live");
  }

  [Test]
  public async Task Rebuild_ThatMeetsNoCollectiveInFlight_TakesItsSnapshotsAsync() {
    var (sp, _, _, bonus, _) = await _twoRowsAndABonusAsync(withSnapshots: true);
    await using var services = sp;
    await _bonusRecordAsync(bonus, through: null, completed: true);

    await _rebuildAsync(sp);

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_snapshots")).IsGreaterThan(0L)
      .Because("the control for the deferral: with nothing in flight the rebuild snapshots every event");
  }

  // Owner decision (2026-11-01): a collective dead-lettered partway counts as in flight for the snapshot fence. A snapshot
  // taken then would record it as held by the rows its batches never reached; once recovery completes those rows live, a
  // rewind from that snapshot would never fold it into them.
  [Test]
  public async Task Rewind_AfterRecoveryCompletedACollectiveDeadLetteredPartway_FoldsItIntoTheRowsTheRecoveryReachedAsync() {
    var (sp, first, second, bonus, bonusStream) = await _twoRowsAndABonusAsync(withSnapshots: true);
    await using var services = sp;
    await _bonusRecordAsync(bonus, through: first, completed: false);
    var deadLetter = Guid.NewGuid();
    await _executeAsync(
      "SELECT move_to_dead_letters(@s, 'wh_perspective_events', @e, 1, 'failed', gen_random_uuid(), 'test')",
      deadLetter, await _queueBonusAsync(bonus, bonusStream));

    // While the bonus is dead-lettered, the second row (which it never reached) is applied live.
    await _applyLiveAsync(sp, second);

    // Recovery resumes the apply, reaches the second row, completes, and settles the dead letter Recovered.
    await _executeAsync(
      "UPDATE wh_collective_apply_progress SET through_id = @s, completed = true, abandoned = false WHERE event_id = @e AND entry_key <> '*'",
      second, bonus);
    await _executeAsync(
      "UPDATE wh_dead_letters SET recovery_status = 3, recovered_at = now() WHERE dead_letter_id = @s AND @e IS NOT NULL",
      deadLetter, bonus);
    Guid trigger;
    await using (var scope = sp.CreateAsyncScope()) {
      trigger = await _appendMintedAsync(
        scope.ServiceProvider.GetRequiredService<IEventStore>(), second, new RebuildCreditedEvent { StreamId = second, Amount = 2m });
    }
    await _stampAsync();

    _ = await _rewindAsync(sp, second, trigger);

    await Assert.That(await _balanceAsync(sp, second)).IsEqualTo(112m)
      .Because("the recovery applied the bonus to the second row live, so its rewind folds it: 100 + 10 + 2");
  }

  private async Task<Guid> _lastEventIdAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      "SELECT event_id FROM wh_event_store WHERE stream_id = $1 ORDER BY commit_sequence DESC NULLS FIRST LIMIT 1", conn);
    cmd.Parameters.AddWithValue(stream);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }
}
