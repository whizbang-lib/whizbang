// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The storage of framework-owned soft delete (#3063) on PostgreSQL: a perspective table is keyed by the stream and
/// <c>deleted_id</c>, two checks keep <c>deleted_id</c> and <c>deleted_at</c> in agreement, the upsert lands on the live
/// record only, and the store reads a stream's most recent deleted record and removes deleted records by key.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
[Category("Integration")]
[Category("Shard3")]
public class SoftDeleteStoreSqlTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;

  [Test]
  public async Task TheTable_IsKeyedByTheStreamAndItsLife_AndItsChecksKeepTheColumnsInAgreementAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_key");

    var key = await db.ScalarAsync<string>($"""
      SELECT string_agg(a.attname, ',' ORDER BY k.ord)
      FROM pg_index i
      CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
      JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
      WHERE i.indrelid = '{LivesDatabase.ORDER_TABLE}'::regclass AND i.indisprimary
      """);
    await Assert.That(key).IsEqualTo("id,deleted_id");

    var stream = Guid.CreateVersion7();
    await Assert.That(await _insertFailsAsync(db, stream, _live, DateTimeOffset.UnixEpoch)).IsTrue()
      .Because("the live record never has a deleted_at");
    await Assert.That(await _insertFailsAsync(db, stream, Guid.CreateVersion7(), null)).IsTrue()
      .Because("a deleted record always has a deleted_at");
    await Assert.That(await _insertFailsAsync(db, stream, _live, null)).IsFalse();
    await Assert.That(await _insertFailsAsync(db, stream, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch)).IsFalse();
  }

  [Test]
  public async Task TheUpsert_LandsOnTheLiveRecord_AndNeverTouchesADeletedOneAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_upsert");
    var stream = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await _insertAsync(db, stream, deleting, DateTimeOffset.UnixEpoch, "deleted");
    await _insertAsync(db, stream, _live, null, "live");

    await using (var services = db.Services()) {
      await using var scope = services.CreateAsyncScope();
      var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
      await store.UpsertAsync(stream, new LivesOrder { OrderId = stream, Name = "updated", Changes = 2 });
      await Assert.That((await store.GetByStreamIdAsync(stream))!.Name).IsEqualTo("updated")
        .Because("a read by stream reads the live record");
    }

    var lives = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);
    await Assert.That(lives.Count).IsEqualTo(2);
    await Assert.That(lives[0].Data).Contains("updated");
    await Assert.That(lives[1].DeletedId).IsEqualTo(deleting);
    await Assert.That(lives[1].Data).Contains("deleted").Because("the deleted record is not the upsert's to change");
  }

  // A store reads a stream's deleted records only where it keeps them: not while a blue-green rebuild redirects the flow to
  // a shadow table (the rebuild fills it on its own), and not at all over a context that maps no lives or a provider that
  // is not PostgreSQL, where a removal is a no-op.
  [Test]
  public async Task AStoreThatReadsNoLives_ReadsNoDeletedRecord_AndRemovesNoneAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_none");
    var stream = Guid.CreateVersion7();
    await _insertAsync(db, stream, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch, "deleted");
    await using var context = db.Context();
    IPerspectiveStore<LivesOrder> store = new EFCorePostgresPerspectiveStore<LivesOrder>(context, LivesDatabase.ORDER_TABLE);
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var inMemory = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
      .UseInMemoryDatabase(Guid.CreateVersion7().ToString())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    IPerspectiveStore<TestModel> noLives = new EFCorePostgresPerspectiveStore<TestModel>(inMemory, "test_perspective");

    PerspectiveStoredLife<LivesOrder>? redirectedRead;
    IReadOnlySet<Guid>? redirectedAmong;
    using (PerspectiveTableRedirect.Begin(LivesDatabase.ORDER_TABLE, LivesDatabase.ORDER_TABLE + "_shadow")) {
      redirectedRead = await store.ReadLatestDeletedLifeAsync(stream);
      redirectedAmong = await store.DeletedAmongAsync([stream]);
    }
    await noLives.RemoveDeletedLivesAsync(stream, null);

    await Assert.That(redirectedRead).IsNull();
    await Assert.That(redirectedAmong).IsNull().Because("a store that reads no lives cannot answer for a batch");
    await Assert.That(await noLives.ReadLatestDeletedLifeAsync(stream)).IsNull();
    await Assert.That(await noLives.DeletedAmongAsync([stream])).IsNull();
    await Assert.That(await store.ReadLatestDeletedLifeAsync(stream)).IsNotNull().Because("outside the redirect the record is read");
  }

  [Test]
  public async Task ReadLatestDeletedLife_ReadsTheMostRecentlyDeletedRecordAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_latest");
    var stream = Guid.CreateVersion7();
    var older = Guid.CreateVersion7();
    var newer = Guid.CreateVersion7();
    await _insertAsync(db, stream, older, DateTimeOffset.UnixEpoch.AddDays(1), "older");
    await _insertAsync(db, stream, newer, DateTimeOffset.UnixEpoch.AddDays(2), "newer");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    var latest = await store.ReadLatestDeletedLifeAsync(stream);
    var none = await store.ReadLatestDeletedLifeAsync(Guid.CreateVersion7());

    await Assert.That(latest!.DeletedId).IsEqualTo(newer);
    await Assert.That(latest.DeletedAt).IsEqualTo(DateTimeOffset.UnixEpoch.AddDays(2));
    await Assert.That(latest.Model.Name).IsEqualTo("newer");
    await Assert.That(latest.Read.Version.State).IsEqualTo(PerspectiveRowVersionState.Present)
      .Because("a batch that continues the deleted record writes it back against the version it read");
    await Assert.That(await store.GetByStreamIdAsync(stream)).IsNull().Because("the stream has no live record");
    await Assert.That(none).IsNull();
  }

  [Test]
  public async Task DeletedAmong_NamesTheStreamsWithADeletedRecord_InOneQueryAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_among");
    var deleted = Guid.CreateVersion7();
    var resurrected = Guid.CreateVersion7();
    var live = Guid.CreateVersion7();
    await _insertAsync(db, deleted, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch.AddDays(1), "deleted");
    await _insertAsync(db, resurrected, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch.AddDays(1), "old life");
    await _insertAsync(db, resurrected, _live, null, "new life");
    await _insertAsync(db, live, _live, null, "live");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    var answer = await store.DeletedAmongAsync([deleted, resurrected, live, Guid.CreateVersion7()]);

    await Assert.That(answer).IsEquivalentTo([deleted, resurrected])
      .Because("the question is which streams hold a deleted record; a batch asks it only of streams it found no live record for");
    await Assert.That(await store.DeletedAmongAsync([])).IsEmpty();
  }

  [Test]
  public async Task RemoveDeletedLives_RemovesTheNamedLives_OrEveryOne_AndNeverTheLiveRecordAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_remove");
    var stream = Guid.CreateVersion7();
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    await _insertAsync(db, stream, first, DateTimeOffset.UnixEpoch.AddDays(1), "first");
    await _insertAsync(db, stream, second, DateTimeOffset.UnixEpoch.AddDays(2), "second");
    await _insertAsync(db, stream, _live, null, "live");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    var store = scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>();
    await store.RemoveDeletedLivesAsync(stream, [first]);
    var afterNamed = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);
    await store.RemoveDeletedLivesAsync(stream, deletedIds: null);
    var afterAll = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);

    List<Guid> expected = [_live, second];
    await Assert.That(afterNamed.Select(l => l.DeletedId).ToList()).IsEquivalentTo(expected);
    List<Guid> afterAllExpected = [_live];
    await Assert.That(afterAll.Select(l => l.DeletedId).ToList()).IsEquivalentTo(afterAllExpected);
  }

  [Test]
  public async Task APurge_RemovesEveryLifeOfTheStreamAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_purge");
    var stream = Guid.CreateVersion7();
    await _insertAsync(db, stream, Guid.CreateVersion7(), DateTimeOffset.UnixEpoch, "deleted");
    await _insertAsync(db, stream, _live, null, "live");

    await using var services = db.Services();
    await using var scope = services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<IPerspectiveStore<LivesOrder>>().PurgeAsync(stream);

    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).IsEmpty();
  }

  [Test]
  public async Task ArchivingAStream_TakesEveryLife_AndARestoreBringsThemAllBackAsync() {
    await using var db = await LivesDatabase.CreateAsync("lives_archive");
    var stream = Guid.CreateVersion7();
    var single = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    await _insertAsync(db, stream, deleting, DateTimeOffset.UnixEpoch, "deleted");
    await _insertAsync(db, stream, _live, null, "live");
    await _insertAsync(db, single, _live, null, "alone");
    await db.ExecuteAsync("""
      SELECT * FROM reconcile_perspective_registry(
        jsonb_build_array(jsonb_build_object('ClrTypeName', 'LivesOrder', 'TableName', @t::text, 'SchemaJson', jsonb_build_object(),
          'SchemaHash', 'h', 'ServiceName', 'svc', 'PerspectiveName', @p::text)), 'svc')
      """, ("t", LivesDatabase.ORDER_TABLE), ("p", LivesDatabase.ORDERS));
    await db.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('archived_stream_rows', @v, 'string', 'test', NOW(), 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("v", LivesDatabase.ORDERS + "=Archive"));
    // An archive parks the records beside its stream's lifecycle row, as a whole-stream archive leaves it.
    foreach (var id in new[] { stream, single }) {
      await db.ExecuteAsync("""
        INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version)
        VALUES (@s, 'LivesOrder', NOW(), NOW(), 1)
        """, ("s", id));
    }
    var before = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);
    var singleBefore = await db.LivesAsync(LivesDatabase.ORDER_TABLE, single);

    var disposed = await db.ScalarAsync<int>("SELECT _wh_dispose_archived_stream_rows(@s)", ("s", stream));
    _ = await db.ScalarAsync<int>("SELECT _wh_dispose_archived_stream_rows(@s)", ("s", single));
    var parked = await db.ScalarAsync<string>(
      "SELECT jsonb_typeof(row_data) FROM wh_event_archive_rows WHERE stream_id = @s", ("s", stream));
    var parkedSingle = await db.ScalarAsync<string>(
      "SELECT jsonb_typeof(row_data) FROM wh_event_archive_rows WHERE stream_id = @s", ("s", single));
    var whileArchived = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);
    var restored = await db.ScalarAsync<int>("SELECT _wh_restore_archived_stream_rows(@s)", ("s", stream));
    _ = await db.ScalarAsync<int>("SELECT _wh_restore_archived_stream_rows(@s)", ("s", single));

    await Assert.That(disposed).IsEqualTo(2).Because("the stream's live record and its deleted one leave with the stream");
    await Assert.That(whileArchived).IsEmpty();
    await Assert.That(parked).IsEqualTo("array").Because("several lives are archived together");
    await Assert.That(parkedSingle).IsEqualTo("object").Because("one record is archived as the object an earlier release reads");
    await Assert.That(restored).IsEqualTo(2);
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).IsEquivalentTo(before);
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, single)).IsEquivalentTo(singleBefore);
  }

  // A record written straight into the store table, as an earlier write left it.
  internal static Task _insertAsync(LivesDatabase db, Guid stream, Guid deletedId, DateTimeOffset? deletedAt, string name) =>
    db.ExecuteAsync($"""
      INSERT INTO {LivesDatabase.ORDER_TABLE} (id, deleted_id, deleted_at, data, metadata, scope, created_at, updated_at, version)
      VALUES (@id, @d, @at, jsonb_build_object('OrderId', @id::text, 'Name', @name::text, 'Changes', 1), jsonb_build_object(), jsonb_build_object(), NOW(), NOW(), 1)
      """, ("id", stream), ("d", deletedId), ("at", (object?)deletedAt ?? DBNull.Value), ("name", name));

  private static async Task<bool> _insertFailsAsync(LivesDatabase db, Guid stream, Guid deletedId, DateTimeOffset? deletedAt) {
    try {
      await _insertAsync(db, stream, deletedId, deletedAt, "probe");
      await db.ExecuteAsync($"DELETE FROM {LivesDatabase.ORDER_TABLE} WHERE id = @id", ("id", stream));
      return false;
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) {
      return true;
    }
  }
}
