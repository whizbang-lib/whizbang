// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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

    await Assert.That(afterNamed.Select(l => l.DeletedId).ToList()).IsEquivalentTo(new List<Guid> { _live, second });
    await Assert.That(afterAll.Select(l => l.DeletedId).ToList()).IsEquivalentTo(new List<Guid> { _live });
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
