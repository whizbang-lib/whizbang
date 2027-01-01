// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The deleted records archived apart from their stream (#3063, <c>wh_perspective_archived_lives</c>) follow their stream
/// through every path that ends or parks it: an operator's purge (<c>wh_purge_streams</c>) removes them, a whole-stream
/// archive whose perspectives declare <c>Drop</c> drops them, one that declares <c>Archive</c> takes them beside the
/// stream's archived rows (<c>wh_event_archive_rows.archived_lives</c>) and a restore or a new generation brings them back
/// as archived records, never into the perspective table; deleting the archive or purging the archived stream removes them
/// with it. <c>Keep</c>, the default, leaves them where they are.
/// </summary>
/// <docs>fundamentals/events/archive-store#perspective-rows</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1351_ADeletedRecordIsArchivedApartFromItsStream.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ArchivedLivesStreamPathsSqlTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;
  private static readonly DateTimeOffset _longAgo = DateTimeOffset.UnixEpoch.AddDays(1);

  // ===== The operator's purge =====

  [Test]
  public async Task APurge_RemovesTheStreamsArchivedDeletedRecords_AndADryRunOnlyCountsThemAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_purge");
    var (purged, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { purged, other }) {
      await _deletedAndLiveAsync(db, stream);
    }
    await _moveAsync(db);

    var counted = await _purgedAsync(db, purged, dryRun: true);
    var afterDryRun = await _archivedAsync(db, purged);
    var removed = await _purgedAsync(db, purged, dryRun: false);

    await Assert.That(counted).IsEqualTo(1L).Because("a dry run counts the archived deleted record it would remove");
    await Assert.That(afterDryRun).IsEqualTo(1L).Because("and removes nothing");
    await Assert.That(removed).IsEqualTo(1L);
    await Assert.That(await _archivedAsync(db, purged)).IsEqualTo(0L)
      .Because("a purged stream never existed: its records archived apart go with the ones in its table");
    await Assert.That(await _archivedAsync(db, other)).IsEqualTo(1L).Because("another stream's archive is not the purge's");
  }

  // ===== A whole-stream archive =====

  [Test]
  public async Task UnderKeep_AStreamArchivedWhole_LeavesItsArchivedDeletedRecordsWhereTheyAreAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_keep");
    var stream = Guid.CreateVersion7();
    await _deletedAndLiveAsync(db, stream);
    await _moveAsync(db);
    await _declareAsync(db, "Keep", stream);

    var disposed = await _disposeAsync(db, stream);

    await Assert.That(disposed).IsEqualTo(0);
    await Assert.That(await _archivedAsync(db, stream)).IsEqualTo(1L);
    await Assert.That((await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task UnderDrop_AStreamArchivedWhole_DropsItsArchivedDeletedRecords_AndAHeldStreamKeepsThemAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_drop");
    var (dropped, held, other) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var stream in new[] { dropped, held, other }) {
      await _deletedAndLiveAsync(db, stream);
    }
    await _moveAsync(db);
    await _declareAsync(db, "Drop", dropped, held, other);
    await db.ExecuteAsync("INSERT INTO wh_perspective_row_hold (table_name, row_id, hold_until) VALUES (@t, @r, NOW() + interval '1 hour')",
      ("t", LivesDatabase.ORDER_TABLE), ("r", held));

    var disposed = await _disposeAsync(db, dropped);
    var keptByHold = await _disposeAsync(db, held);

    await Assert.That(disposed).IsEqualTo(2).Because("the live record in its table and the deleted record archived apart");
    await Assert.That(await _archivedAsync(db, dropped)).IsEqualTo(0L)
      .Because("Drop removes every record of the stream, wherever it is kept");
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, dropped)).IsEmpty();
    await Assert.That(keptByHold).IsEqualTo(0);
    await Assert.That(await _archivedAsync(db, held)).IsEqualTo(1L).Because("a row hold keeps the stream's records, archived ones too");
    await Assert.That(await _archivedAsync(db, other)).IsEqualTo(1L);
  }

  [Test]
  public async Task UnderArchive_AStreamArchivedWhole_TakesItsArchivedDeletedRecords_AndARestoreBringsThemBackArchivedAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_archive");
    // One stream with a live record and a deleted record archived apart; one whose only record is archived apart.
    var (stream, lone) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _deletedAndLiveAsync(db, stream);
    await SoftDeleteStoreSqlTests._insertAsync(db, lone, Guid.CreateVersion7(), _longAgo, "lone");
    await _moveAsync(db);
    await _declareAsync(db, "Archive", stream, lone);
    var archivedBefore = await _archivedRowsAsync(db, stream);
    var loneBefore = await _archivedRowsAsync(db, lone);
    var liveBefore = await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream);

    var disposed = await _disposeAsync(db, stream);
    var disposedLone = await _disposeAsync(db, lone);
    var whileArchived = await _archivedAsync(db, stream) + await _archivedAsync(db, lone);
    var taken = await db.ScalarAsync<int>(
      "SELECT coalesce(sum(jsonb_array_length(archived_lives)), 0)::integer FROM wh_event_archive_rows WHERE stream_id IN (@s, @l)",
      ("s", stream), ("l", lone));
    var restored = await db.ScalarAsync<int>("SELECT _wh_restore_archived_stream_rows(@s)", ("s", stream));
    _ = await db.ScalarAsync<int>("SELECT _wh_restore_archived_stream_rows(@s)", ("s", lone));

    await Assert.That(disposed).IsEqualTo(2);
    await Assert.That(disposedLone).IsEqualTo(1).Because("a stream whose only record is archived apart still takes it");
    await Assert.That(whileArchived).IsEqualTo(0L).Because("the archived deleted records leave with their stream");
    await Assert.That(taken).IsEqualTo(2).Because("they are kept beside the stream's archived rows, so nothing is lost");
    await Assert.That(restored).IsEqualTo(2).Because("the live record into its table, the deleted one into the archive apart");
    await Assert.That(await _archivedRowsAsync(db, stream)).IsEqualTo(archivedBefore)
      .Because("a restore brings an archived deleted record back as archived, exactly as it was");
    await Assert.That(await _archivedRowsAsync(db, lone)).IsEqualTo(loneBefore);
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).IsEquivalentTo(liveBefore)
      .Because("never into the perspective table: only the live record is back there");
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, lone)).IsEmpty();
    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_event_archive_rows WHERE stream_id IN (@s, @l)",
      ("s", stream), ("l", lone))).IsEqualTo(0L);
  }

  [Test]
  public async Task UnderArchive_DeletingTheArchive_DeletesTheArchivedDeletedRecordsItTookAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_delarch");
    var stream = Guid.CreateVersion7();
    await _deletedAndLiveAsync(db, stream);
    await _moveAsync(db);
    await _declareAsync(db, "Archive", stream);
    _ = await _disposeAsync(db, stream);

    _ = await db.ScalarAsync<long>("SELECT wh_delete_stream_archive(@s)", ("s", stream));
    var restored = await db.ScalarAsync<int>("SELECT _wh_restore_archived_stream_rows(@s)", ("s", stream));

    await Assert.That(restored).IsEqualTo(0);
    await Assert.That(await _archivedAsync(db, stream)).IsEqualTo(0L)
      .Because("an archived deleted record is part of the archive; nothing brings it back once the events are gone");
    await Assert.That(await db.LivesAsync(LivesDatabase.ORDER_TABLE, stream)).IsEmpty();
  }

  [Test]
  public async Task UnderArchive_PurgingTheArchivedStream_RemovesTheArchivedDeletedRecordsItTookAsync() {
    await using var db = await LivesDatabase.CreateAsync("al_purgearch");
    var stream = Guid.CreateVersion7();
    await _deletedAndLiveAsync(db, stream);
    await _moveAsync(db);
    await _declareAsync(db, "Archive", stream);
    _ = await _disposeAsync(db, stream);

    _ = await _purgedAsync(db, stream, dryRun: false);

    await Assert.That(await db.ScalarAsync<long>("SELECT count(*) FROM wh_event_archive_rows WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("the archived rows go with the stream's tombstone");
    await Assert.That(await _archivedAsync(db, stream)).IsEqualTo(0L);
  }

  // -------------------------------------------------------------------------------------------

  // A deleted record long ago and the live record, as a stream deleted then resurrected leaves them.
  private static async Task _deletedAndLiveAsync(LivesDatabase db, Guid stream) {
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, Guid.CreateVersion7(), _longAgo, "deleted");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "live");
  }

  private static Task _moveAsync(LivesDatabase db) =>
    db.ExecuteAsync("SELECT wh_archive_deleted_lives(@t, interval '1 day', 1000)", ("t", LivesDatabase.ORDER_TABLE));

  // The orders perspective's policy for rows of archived streams, and each stream's lifecycle row (an archive parks its
  // rows beside it, as a whole-stream archive leaves it).
  private static async Task _declareAsync(LivesDatabase db, string policy, params Guid[] streams) {
    await db.ExecuteAsync("""
      SELECT * FROM reconcile_perspective_registry(
        jsonb_build_array(jsonb_build_object('ClrTypeName', 'LivesOrder', 'TableName', @t::text, 'SchemaJson', jsonb_build_object(),
          'SchemaHash', 'h', 'ServiceName', 'svc', 'PerspectiveName', @p::text)), 'svc')
      """, ("t", LivesDatabase.ORDER_TABLE), ("p", LivesDatabase.ORDERS));
    await db.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
      VALUES ('archived_stream_rows', @v, 'string', 'test', NOW(), 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("v", LivesDatabase.ORDERS + "=" + policy));
    foreach (var stream in streams) {
      await db.ExecuteAsync("""
        INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version)
        VALUES (@s, 'LivesOrder', NOW(), NOW(), 1)
        """, ("s", stream));
    }
  }

  private static async Task<int> _disposeAsync(LivesDatabase db, Guid stream) =>
    await db.ScalarAsync<int>("SELECT _wh_dispose_archived_stream_rows(@s)", ("s", stream));

  // What wh_purge_streams reports for the archive of deleted records, or -1 when it reports nothing for it.
  private static async Task<long> _purgedAsync(LivesDatabase db, Guid stream, bool dryRun) =>
    await db.ScalarAsync<long>("""
      SELECT coalesce((SELECT p.purged_rows FROM wh_purge_streams(ARRAY[@s]::uuid[], @dry, gen_random_uuid(), 0, 'operator-1', 'test') p
                       WHERE p.purged_table = 'wh_perspective_archived_lives'), -1)
      """, ("s", stream), ("dry", dryRun));

  private static async Task<long> _archivedAsync(LivesDatabase db, Guid stream) =>
    await db.ScalarAsync<long>("SELECT count(*) FROM wh_perspective_archived_lives WHERE stream_id = @s", ("s", stream));

  // The stream's archived deleted records, every column, as text in key order.
  private static async Task<string?> _archivedRowsAsync(LivesDatabase db, Guid stream) =>
    await db.ScalarAsync<string>(
      "SELECT string_agg(to_jsonb(a)::text, '|' ORDER BY a.table_name, a.deleted_id) FROM wh_perspective_archived_lives a WHERE a.stream_id = @s",
      ("s", stream));
}
