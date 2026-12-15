// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The Entity Framework store's reads and writes of deleted records archived apart from their stream (#3063): the archive
/// read returns them, a lens's IncludeDeleted and OnlyDeleted no longer read them, a stream whose deleted records are all
/// archived is still a deleted stream for its batches, an undelete puts its record back, and every purge path removes
/// them.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
[Category("Integration")]
[Category("Shard3")]
public class ArchivedLivesStoreTests {
  private const string PERSPECTIVE = "archived_lives_probe";
  private static readonly Guid _live = PerspectiveLives.LiveKey;
  private static readonly DateTimeOffset _first = DateTimeOffset.UnixEpoch.AddDays(1);
  private static readonly DateTimeOffset _second = DateTimeOffset.UnixEpoch.AddDays(2);

  [Test]
  public async Task ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_read");
    var stream = Guid.CreateVersion7();
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, first, _first, "first");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, second, _second, "second");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");
    // A minute before the archive, by the database's clock, which stamps archived_at.
    var before = new DateTimeOffset(DateTime.SpecifyKind(
      (await db.ScalarAsync<DateTime>("SELECT (now() - interval '1 minute') AT TIME ZONE 'UTC'")), DateTimeKind.Utc));
    await _archiveAsync(db);

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    var archived = await store.ReadArchivedLivesAsync(stream);
    var none = await store.ReadArchivedLivesAsync(Guid.CreateVersion7());

    List<Guid> expected = [second, first];
    await Assert.That(archived.Select(a => a.DeletedId).ToList()).IsEquivalentTo(expected,
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(archived[0].Model.Name).IsEqualTo("second");
    await Assert.That(archived[0].DeletedAt).IsEqualTo(_second);
    await Assert.That(archived[1].Model.Name).IsEqualTo("first");
    await Assert.That(archived[0].ArchivedAt).IsGreaterThan(before);
    await Assert.That(none).IsEmpty();
    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("live");
  }

  [Test]
  public async Task ALensWithIncludeDeleted_DoesNotReadAnArchivedRecordAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_lens");
    var stream = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _first, "archived");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");
    await _archiveAsync(db);

    await using var context = db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);
    var included = await lens.DefaultScope.IncludeDeleted().Query.ToListAsync();
    var onlyDeleted = await lens.DefaultScope.OnlyDeleted().Query.ToListAsync();

    List<string> expected = ["live"];
    await Assert.That(included.ConvertAll(r => r.Data.Name)).IsEquivalentTo(expected)
      .Because("an archived record is no longer in the table a lens reads; the archive read returns it");
    await Assert.That(onlyDeleted).IsEmpty();
  }

  [Test]
  public async Task AStreamWhoseDeletedRecordsAreArchived_IsStillADeletedStream_ForItsBatchesAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_del_stream");
    var archivedOnly = Guid.CreateVersion7();
    var both = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    var inTable = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, archivedOnly, deleting, _first, "archived");
    await db.ExecuteAsync($"""
      UPDATE {LivesDatabase.ORDER_TABLE}
      SET metadata = jsonb_build_object('EventId', @d::text, 'EventType', 'LivesOrderCanceled', 'CommitSequence', 7),
          scope = jsonb_build_object('t', 'tenant-a')
      WHERE id = @id
      """, ("d", deleting), ("id", archivedOnly));
    await SoftDeleteStoreSqlTests._insertAsync(db, both, Guid.CreateVersion7(), _first, "older, archived");
    await _archiveAsync(db);
    await SoftDeleteStoreSqlTests._insertAsync(db, both, inTable, _second, "newer, in the table");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    var among = await store.DeletedAmongAsync([archivedOnly, both, Guid.CreateVersion7()]);
    var latest = await store.ReadLatestDeletedLifeAsync(archivedOnly);
    var latestOfBoth = await store.ReadLatestDeletedLifeAsync(both);

    List<Guid> deletedStreams = [archivedOnly, both];
    await Assert.That(among).IsEquivalentTo(deletedStreams);
    await Assert.That(latest!.DeletedId).IsEqualTo(deleting);
    await Assert.That(latest.DeletedAt).IsEqualTo(_first);
    await Assert.That(latest.Model.Name).IsEqualTo("archived");
    await Assert.That(latest.Read.Version.State).IsEqualTo(PerspectiveRowVersionState.Unchecked)
      .Because("an archived record has no row version; an undelete puts it back and writes it unconditionally");
    await Assert.That(latest.Read.Metadata!.EventId).IsEqualTo(deleting.ToString("D"));
    await Assert.That(latest.Read.Metadata.CommitSequence).IsEqualTo(7L);
    await Assert.That(latest.Read.Scope!.TenantId).IsEqualTo("tenant-a");
    await Assert.That(latestOfBoth!.DeletedId).IsEqualTo(inTable).Because("a deleted record in the table is read first");
  }

  [Test]
  public async Task ArchivedLivesAmong_NamesTheStreamsArchivedDeletingEvents_AndRemoveTakesThemAllAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_among");
    var stream = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var (archived, kept, otherArchived) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, archived, _first, "archived");
    await SoftDeleteStoreSqlTests._insertAsync(db, other, otherArchived, _first, "other");
    await _archiveAsync(db);
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, kept, _second, "kept");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    var among = await store.ArchivedLivesAmongAsync(stream, [archived, kept, otherArchived]);
    var noneAsked = await store.ArchivedLivesAmongAsync(stream, []);
    await store.RemoveArchivedLivesAsync(stream);

    List<Guid> archivedIds = [archived];
    await Assert.That(among).IsEquivalentTo(archivedIds).Because("a deleted record in the table, or another stream's, is not this stream's archive");
    await Assert.That(noneAsked).IsEmpty();
    await Assert.That(await store.ReadArchivedLivesAsync(stream)).IsEmpty();
    await Assert.That((await store.ReadArchivedLivesAsync(other)).Count).IsEqualTo(1).Because("only the named stream's archive goes");
    await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).Single().DeletedId).IsEqualTo(kept);
  }

  [Test]
  public async Task AMoveFromAnArchivedRecord_PutsItBackFirst_AsAnUndeleteDoesAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_undelete");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, deleting, _first, "archived");
    await _archiveAsync(db);

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    using (PerspectiveRowLife.Begin(stream, new PerspectiveLifeWrite(deleting, _live, null))) {
      await store.UpsertAsync(stream, new LivesOrder { OrderId = stream, Name = "restored", Changes = 2 });
    }

    await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("restored");
    await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).Single().DeletedId).IsEqualTo(_live);
    await Assert.That(await store.ReadArchivedLivesAsync(stream)).IsEmpty().Because("the undeleted record left the archive");
  }

  [Test]
  public async Task APurge_RemovesTheStreamsArchivedRecordsTooAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_purge");
    var stream = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _first, "archived");
    await SoftDeleteStoreSqlTests._insertAsync(db, other, Guid.CreateVersion7(), _first, "other");
    await _archiveAsync(db);
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    await store.PurgeAsync(stream);

    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).IsEmpty();
    await Assert.That(await store.ReadArchivedLivesAsync(stream)).IsEmpty();
    await Assert.That((await store.ReadArchivedLivesAsync(other)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task APurge_UnderACursorFence_RemovesTheArchivedRecordsInItsTransaction_AndAStaleOneRemovesNothingAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_purge_fnc");
    var (stale, current) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { stale, current }) {
      await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _first, "archived");
      await _cursorAsync(db, stream, generation: 2);
    }
    await _archiveAsync(db);

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      await Assert.ThrowsAsync<PerspectiveCursorMovedException>(() => store.PurgeAsync(stale));
    }
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(current, PERSPECTIVE, 2))) {
      await store.PurgeAsync(current);
    }

    await Assert.That((await store.ReadArchivedLivesAsync(stale)).Count).IsEqualTo(1)
      .Because("a purge whose cursor moved on removes nothing");
    await Assert.That(await store.ReadArchivedLivesAsync(current)).IsEmpty();
  }

  [Test]
  public async Task APurge_InABlueGreenRebuildsFlow_RemovesTheArchivedRecordsTooAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_purge_bg");
    const string shadow = LivesDatabase.ORDER_TABLE + "_bg";
    await db.ExecuteAsync($"CREATE TABLE {shadow} (LIKE {LivesDatabase.ORDER_TABLE} INCLUDING ALL)");
    var stream = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _first, "archived");
    await _archiveAsync(db);

    await using var services = db.Services();
    using (PerspectiveTableRedirect.Begin(LivesDatabase.ORDER_TABLE, shadow)) {
      await using var scope = services.CreateAsyncScope();
      await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>().PurgeAsync(stream);
    }

    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE stream_id = @s",
      ("s", stream))).IsEqualTo(0L).Because("the archive is the store's, whichever table the rebuild writes");
  }

  // A blue-green rebuild's staging load (#2248) sends no statement for a row it holds or never wrote, a purge included, so
  // the purge's removal of the archived records waits for the load's next flush, which runs it once for every row purged.
  [Test]
  public async Task APurge_InAStagingLoad_SendsNothing_AndRemovesTheArchivedRecordsWhenTheLoadFlushesAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_purge_stg");
    const string shadow = LivesDatabase.ORDER_TABLE + "_bg";
    await db.ExecuteAsync($"CREATE TABLE {shadow} (LIKE {LivesDatabase.ORDER_TABLE} INCLUDING ALL)");
    var (never, held) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await SoftDeleteStoreSqlTests._insertAsync(db, never, Guid.CreateVersion7(), _first, "archived");
    await SoftDeleteStoreSqlTests._insertAsync(db, held, Guid.CreateVersion7(), _first, "archived");
    await _archiveAsync(db);
    var load = new PerspectiveStagingLoad(shadow, 100);

    await using var services = db.Services();
    long beforeFlush;
    using (PerspectiveTableRedirect.Begin(LivesDatabase.ORDER_TABLE, shadow))
    using (PerspectiveStagingLoad.Begin(load)) {
      await using var scope = services.CreateAsyncScope();
      var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
      await store.UpsertAsync(held, new LivesOrder { Name = "held" });
      await store.PurgeAsync(never);
      await store.PurgeAsync(held);
      beforeFlush = await _archivedCountAsync(db, never, held);
      await load.FlushAsync(CancellationToken.None);
    }

    await Assert.That(beforeFlush).IsEqualTo(2L).Because("a purge in the load sends nothing of its own");
    await Assert.That(await _archivedCountAsync(db, never, held)).IsEqualTo(0L)
      .Because("the flush removes the archived records of every row purged in the load");
    await Assert.That(load.RowsLoaded).IsEqualTo(0L).Because("the held row was purged before it was loaded");
  }

  private static Task<long> _archivedCountAsync(LivesDatabase db, Guid first, Guid second) =>
    db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE stream_id IN (@a, @b)",
      ("a", first), ("b", second));

  [Test]
  public async Task ASetBasedPurge_RemovesTheArchivedRecordsToo_FencedOrNotAsync() {
    await using var db = await LivesDatabase.CreateAsync("arch_purge_sink");
    var (plain, fenced, stale) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { plain, fenced, stale }) {
      await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _first, "archived");
    }
    await _cursorAsync(db, fenced, generation: 3);
    await _cursorAsync(db, stale, generation: 3);
    await _archiveAsync(db);

    await using var context = db.Context();
    IPerspectiveStore<LivesOrder> store = new EFCorePostgresPerspectiveStore<LivesOrder>(context, LivesDatabase.ORDER_TABLE);
    var sink = new EFCorePostgresPerspectiveWriteSink(context);
    var plainPurge = store.PreparePurge(plain)!;
    PendingPerspectiveWrite fencedPurge;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(fenced, PERSPECTIVE, 3))) {
      fencedPurge = store.PreparePurge(fenced)!;
    }
    PendingPerspectiveWrite stalePurge;
    using (PerspectiveCursorFences.Enter(new PerspectiveCursorFence(stale, PERSPECTIVE, 1))) {
      stalePurge = store.PreparePurge(stale)!;
    }
    await sink.WriteAsync([plainPurge]);
    await sink.WriteAsync([fencedPurge]);
    _ = await sink.WriteAsync([stalePurge]);

    await Assert.That(await store.ReadArchivedLivesAsync(plain)).IsEmpty();
    await Assert.That(await store.ReadArchivedLivesAsync(fenced)).IsEmpty();
    await Assert.That((await store.ReadArchivedLivesAsync(stale)).Count).IsEqualTo(1)
      .Because("a purge whose cursor moved on removes nothing");
  }

  [Test]
  public async Task AStoreThatKeepsNoLives_ArchivesNothing_AndAsksNothingAsync() {
    foreach (var mapsLives in new[] { false, true }) {
      var options = new DbContextOptionsBuilder<NoArchiveContext>()
        .UseInMemoryDatabase($"no-archive-{Guid.NewGuid()}")
        .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      await using var context = new NoArchiveContext(options, mapsLives);
      IPerspectiveStore<NoArchiveModel> store = new EFCorePostgresPerspectiveStore<NoArchiveModel>(context, "wh_per_no_archive__store");
      var stream = Guid.CreateVersion7();

      var archived = await store.ReadArchivedLivesAsync(stream);
      var among = await store.ArchivedLivesAmongAsync(stream, [Guid.CreateVersion7()]);
      await store.RemoveArchivedLivesAsync(stream);

      await Assert.That(archived).IsEmpty().Because("a store that is not PostgreSQL, or keeps no lives, archives nothing");
      await Assert.That(among).IsEmpty();
    }
  }

  // -------------------------------------------------------------------------------------------

  private static Task _archiveAsync(LivesDatabase db) =>
    db.ExecuteAsync("SELECT wh_archive_deleted_lives(@t, interval '1 day', 1000)", ("t", LivesDatabase.ORDER_TABLE));

  private static async Task _cursorAsync(LivesDatabase db, Guid stream, long generation) {
    await db.ExecuteAsync("INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status) VALUES (@s, @p, 2)",
      ("s", stream), ("p", PERSPECTIVE));
    await db.ExecuteAsync("UPDATE wh_perspective_cursors SET generation = @g WHERE stream_id = @s AND perspective_name = @p",
      ("g", generation), ("s", stream), ("p", PERSPECTIVE));
  }

  /// <summary>A model in a context on a provider other than PostgreSQL.</summary>
  public sealed class NoArchiveModel {
    /// <summary>The model's name.</summary>
    public string Name { get; set; } = "";
  }

  private sealed class NoArchiveContext(DbContextOptions<NoArchiveContext> options, bool mapsLives) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      base.OnModelCreating(modelBuilder);
      modelBuilder.Entity<PerspectiveRow<NoArchiveModel>>(entity => {
        entity.ToTable("wh_per_no_archive__store");
        entity.HasKey(e => e.Id);
        entity.OwnsOne(e => e.Data, d => d.WithOwner());
        entity.OwnsOne(e => e.Metadata, m => {
          m.WithOwner();
          m.Property(x => x.EventType).IsRequired();
          m.Property(x => x.EventId).IsRequired();
          m.Property(x => x.Timestamp).IsRequired();
        });
        entity.Property(e => e.Scope)
          .HasConversion(
            v => System.Text.Json.JsonSerializer.Serialize(v, System.Text.Json.JsonSerializerOptions.Default),
            v => System.Text.Json.JsonSerializer.Deserialize<PerspectiveScope>(v, System.Text.Json.JsonSerializerOptions.Default)!);
        if (mapsLives) {
          entity.Property<Guid>(PerspectiveLives.KEY_MEMBER);
        }
      });
    }

    // EF Core caches a model per context type; the two shapes need a key of their own.
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
      optionsBuilder.ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, NoArchiveModelCacheKey>();

    internal bool MapsLives => mapsLives;
  }

  private sealed class NoArchiveModelCacheKey : Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory {
    public object Create(DbContext context, bool designTime) =>
      (context.GetType(), context is NoArchiveContext { MapsLives: true }, designTime);
  }
}
