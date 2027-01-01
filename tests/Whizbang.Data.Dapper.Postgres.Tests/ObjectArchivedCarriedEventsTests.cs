// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Globalization;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #2727: received events a cut carried without their origin position, and that an archive put into an object store
/// before the cut recorded what it carries (801), sit in the open window only (epoch -1): every closed window they belong
/// to reads short by them for good. 801's backfill reads only the database archive, so these never reach
/// <c>wh_unplaced_carried_events</c>. The read-back of archived objects (800, #2708) now also records them, by 801's rule,
/// so the position fill asks their origin and places each into its window.
/// </summary>
/// <docs>resilience/stream-integrity#events-archived-to-an-object-store-without-a-position-are-placed</docs>
/// <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
public class ObjectArchivedCarriedEventsTests : PostgresTestBase {
  private const string TYPE = "Whizbang.Tests.CarriedObjectEvent, Whizbang.Tests";
  private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _recheck = TimeSpan.FromDays(1);

  [Test]
  public async Task Index_AReceivedEventArchivedToAnObjectWithoutItsPosition_IsPlacedInItsClosedWindowOnceTheOriginAnswersAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null, null]);
    var other = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 4, 6, 7, 8, 9, 10]);
    await _sealAsync(conn, width: 2);
    var total = await _typeAnswerAsync(conn, origin);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream);
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(await _expectedAsync(conn, ids[0], other[0]))
      .Because("the precondition: the carried events count only in the open window, so [0, 4) reads short by ids[1]");

    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var ask = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0, CancellationToken.None);
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 3), new(ids[2], 5)] };
    var filled = await _store().FillAsync(answer, _t0, CancellationToken.None);

    await Assert.That(ask?.EventIds ?? []).IsEquivalentTo([ids[1], ids[2]])
      .Because("the read-back records the carried events the object holds, so the walk asks their origin for them");
    await Assert.That(filled.Filled).IsEqualTo(2);
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(await _expectedAsync(conn, ids[0], other[0], ids[1]))
      .Because("the event placed at 3 now counts in the closed window [2, 4), which answers in full");
    await Assert.That(await _windowAsync(conn, origin, 4, 6)).IsEqualTo(await _expectedAsync(conn, other[1], ids[2]));
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total)
      .Because("placing moves the events from the open window into their epochs: the whole answer never changes");
  }

  [Test]
  public async Task Index_AnObjectWhosePositionsAreKeptAlready_IsReadOnceMoreForItsCarriedEvents_AndNeverAgainAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null, null]);
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream, positionsKept: true);

    var before = _gets(objects);
    var first = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var again = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(first).IsEqualTo(2).Because("800 read both objects for their positions already; each still owes its carried events");
    await Assert.That(again).IsEqualTo(0).Because("an object read for both is never read again");
    await Assert.That(_gets(objects) - before).IsEqualTo(2).Because("each object is read once");
    await Assert.That(await _unplacedAsync(conn, stream)).IsEquivalentTo([ids[1], ids[2]]);
  }

  [Test]
  public async Task Index_RecordsByTheBucketRule_NotABucketThatCarriedNothing_NorASupersedingOrIneligibleEvent_NorOneHeldAgainAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var carried = (Guid)TrackedGuid.New();
    var neverCarried = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, carried, [null, null, null, null, null]);
    _ = await _receiveAsync(conn, origin, neverCarried, [null]);
    // ids[1] is ephemeral (EventFlags 8, never counted), ids[2] superseding (its digest counts its key's slot, which the
    // object cannot name), ids[4] written here (no origin: its own lane holds its position).
    await conn.ExecuteAsync("UPDATE wh_event_store SET origin_service_id = NULL WHERE event_id = @id", new { id = ids[4] });
    await conn.ExecuteAsync("UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 8 WHERE event_id = @id", new { id = ids[1] });
    await conn.ExecuteAsync("UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 128 WHERE event_id = @id", new { id = ids[2] });
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(carried));
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(neverCarried));
    await _asIfArchivedBeforeTheRecordAsync(conn, carried);
    await _asIfArchivedBeforeTheRecordAsync(conn, neverCarried);
    // As archived before cuts carried (460): the bucket carried nothing.
    await conn.ExecuteAsync("UPDATE wh_stream_digests SET carried_count = 0 WHERE stream_id = @neverCarried", new { neverCarried });
    // ids[3] is held by the store again (a copy put back by hand, beside a hot stream's event): it counts where the
    // store holds it.
    var hot = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [7]);
    await conn.ExecuteAsync("CREATE TEMP TABLE held_again AS SELECT * FROM wh_event_store WHERE event_id = @hot", new { hot = hot[0] });
    await conn.ExecuteAsync("UPDATE held_again SET event_id = @id, version = version + 1000", new { id = ids[3] });
    await conn.ExecuteAsync("INSERT INTO wh_event_store SELECT * FROM held_again");
    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(await _unplacedAsync(conn, carried)).IsEquivalentTo([ids[0]])
      .Because("only an eligible, non-superseding event the store no longer holds is recorded");
    await Assert.That(await _unplacedAsync(conn, neverCarried)).IsEmpty()
      .Because("a bucket that carried nothing never took the event out of its window (801's rule)");
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archived_carried_candidates")).IsEqualTo(0L)
      .Because("a decided stream keeps no staged row");
  }

  [Test]
  public async Task Index_AStreamSpreadOverObjects_IsDecidedOnlyOnceEveryObjectIsRead_EvenPastAnUnreadableOneAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [null, null, null, null]);
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream, positionsKept: true);
    var first = objects.Paths.First(p => p.StartsWith($"{stream:D}/", StringComparison.Ordinal));
    var original = await objects.GetAsync(first);
    objects.Corrupt(first, [1, 2, 3]);

    var partly = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var staged = await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archived_carried_candidates WHERE stream_id = @stream", new { stream });
    var unplacedWhileUnread = await _unplacedAsync(conn, stream);
    objects.Corrupt(first, original);
    var rest = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(partly).IsEqualTo(1).Because("the unreadable object is passed, the other one is read");
    await Assert.That(staged).IsEqualTo(2L).Because("the read object's events wait for the rest of the stream");
    await Assert.That(unplacedWhileUnread).IsEmpty().Because("a stream is decided whole, never from part of its archive");
    await Assert.That(rest).IsEqualTo(1);
    await Assert.That(await _unplacedAsync(conn, stream)).IsEquivalentTo(ids);
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archived_carried_candidates")).IsEqualTo(0L);
  }

  [Test]
  public async Task Index_AnObjectRemovedBeforeItsCarriedEventsAreRecorded_RecordsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, (Guid)TrackedGuid.New(), stream, [null]);
    var objects = _objects();
    var coordinator = _coordinator(objects);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream, positionsKept: true);
    // A delete of the stream's archive lands while the step reads the object.
    objects.Faults = (operation, _) => {
      if (operation == "get") {
        using var connection = new NpgsqlConnection(ConnectionString);
        connection.Open();
        connection.Execute("DELETE FROM wh_archive_manifest WHERE stream_id = @stream", new { stream });
      }
      return InMemoryArchiveObjectStore.Fault.None;
    };

    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(0).Because("an object no longer listed has nothing to record");
    await Assert.That(await _unplacedAsync(conn, stream)).IsEmpty();
  }

  [Test]
  public async Task Archive_WrittenNow_IsNeverReadBackForItsCarriedEvents_TheCutRecordedThemAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, (Guid)TrackedGuid.New(), stream, [1, null, null]);
    var objects = _objects();
    var coordinator = _coordinator(objects);

    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    var before = _gets(objects);
    var indexed = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(indexed).IsEqualTo(0);
    await Assert.That(_gets(objects) - before).IsEqualTo(0).Because("an object listed after 908 owes nothing: its cut recorded what it carried");
    await Assert.That(await _unplacedAsync(conn, stream)).IsEquivalentTo([ids[1], ids[2]]);
  }

  [Test]
  public async Task Mark_LeavesToReadOnlyObjectsOfAStreamAReceivedBucketCarriedFor_OnceAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var carried = (Guid)TrackedGuid.New();
    var neverCarried = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, origin, carried, [1, null]);
    _ = await _receiveAsync(conn, origin, neverCarried, [1, 2, 3]);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(carried));
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(neverCarried));
    await conn.ExecuteAsync("UPDATE wh_stream_digests SET carried_count = 0 WHERE stream_id = @neverCarried", new { neverCarried });
    await conn.ExecuteAsync("UPDATE wh_archive_manifest SET carried_indexed = false");

    var marked = await conn.ExecuteScalarAsync<long>("SELECT _wh_mark_objects_without_carried_events()");
    var again = await conn.ExecuteScalarAsync<long>("SELECT _wh_mark_objects_without_carried_events()");

    await Assert.That(marked).IsEqualTo(2L).Because("three events at two per object: the stream nothing carried for holds two objects");
    await Assert.That(again).IsEqualTo(0L);
    await Assert.That(await conn.ExecuteScalarAsync<long>(
        "SELECT count(*) FROM wh_archive_manifest WHERE NOT carried_indexed AND stream_id = @carried", new { carried }))
      .IsEqualTo(1L).Because("a stream a received bucket carried for is left for the read-back");
  }

  [Test]
  public async Task Step_ReportsTheObjectsLeftToRead_AndNothingBeforeItMeasuredAsync() {
    await using var conn = await _openAsync();
    var stream = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, (Guid)TrackedGuid.New(), stream, [null, null, null, null]);
    var objects = _objects();
    var remaining = new RemainingGauge();
    var coordinator = _coordinator(objects, remaining.Metrics);
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream);
    var first = objects.Paths.First(p => p.StartsWith($"{stream:D}/", StringComparison.Ordinal));
    var original = await objects.GetAsync(first);
    objects.Corrupt(first, [1, 2, 3]);
    await using var host = new ServiceCollection().AddLogging().AddSingleton<IArchiveStore>(coordinator).BuildServiceProvider();
    var step = ArchivedPositionIndexStep.FromServices(host);

    var unmeasured = remaining.Read();
    await step.RunAsync(host, CancellationToken.None);
    var oneLeft = remaining.Read();
    objects.Corrupt(first, original);
    await step.RunAsync(host, CancellationToken.None);

    await Assert.That(unmeasured).IsNull().Because("the gauge reports nothing until a cycle measured it");
    await Assert.That(oneLeft).IsEqualTo(1L).Because("the unreadable object is still to read");
    await Assert.That(remaining.Read()).IsEqualTo(0L).Because("the read-back caught up");
    await Assert.That(await _coordinator(_objects("elsewhere")).CountObjectsToIndexAsync(CancellationToken.None)).IsEqualTo(0L)
      .Because("a location this database never wrote holds nothing to read");
  }

  /// <summary>
  /// #3074, #3073: once a bucket's carried detail rolls off its carried_count reads NULL, and 908 recorded nothing for its
  /// objects: their events stayed in the open window for good. A rolled-off bucket of a stream the store holds no event of
  /// carried every event it counts, as 1255 accepts it for a restore, so its objects' events are recorded.
  /// </summary>
  [Test]
  public async Task Index_ARolledOffBucketOfAWhollyArchivedStream_IsRecordedAsCarryingEveryEventItCountsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null, null]);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(stream));
    await _asIfArchivedBeforeTheRecordAsync(conn, stream);
    await conn.ExecuteAsync("UPDATE wh_stream_digests SET carried_at = NOW() - INTERVAL '15 days' WHERE stream_id = @stream", new { stream });
    _ = await conn.ExecuteScalarAsync<long>("SELECT wh_roll_off_carried_detail(INTERVAL '14 days', 100)");
    await Assert.That(await conn.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_stream_digests WHERE stream_id = @stream AND carried_count IS NULL AND carried_at IS NOT NULL", new { stream }))
      .IsEqualTo(1L).Because("precondition: the bucket's carried detail rolled off");

    _ = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);

    await Assert.That(await _unplacedAsync(conn, stream)).IsEquivalentTo([ids[1], ids[2]])
      .Because("the rolled-off bucket of a stream held only in its objects carried every event it counts");
  }

  /// <summary>
  /// #3074: a group whose restored events the give-back cannot place by digest is rebuilt from its archive. Its objects are
  /// read back by the archived-position read-back, which records each line at the epoch its removal sits in, and the
  /// rebuild writes the rows only once they sum to the group's carried parts and differ from the old rows by exactly the
  /// recorded events.
  /// </summary>
  [Test]
  public async Task Rebuild_AGroupItCannotDecide_IsReadBackFromItsObjects_AndRebuiltAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var (archived, held) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await conn.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    _ = await _receiveAsync(conn, origin, archived, [1]);
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(archived));
    var archivedRow = await _removedRowsAsync(conn, origin);
    // A restored event the store holds at position 5, still counted as removed at -1 where its cut put it, as the
    // doubled-bucket repair leaves it: recorded for the give-back.
    var ghost = await _receiveAsync(conn, origin, held, [5]);
    await conn.ExecuteAsync("""
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      VALUES (@origin, '', @type, -1, _wh_digest_lane(@ghost, 0), _wh_digest_lane(@ghost, 1), 1, NOW());
      INSERT INTO wh_unreturned_removed_events (origin_service_id, scope_tenant, event_type, digest_id, event_id, stream_id, recorded_at)
      VALUES (@origin, '', @type, @ghost, @ghost, @held, NOW());
      """, new { origin, type = TYPE, ghost = ghost[0], held });

    var decided = await conn.QueryAsync<string>("SELECT outcome FROM wh_give_back_unreturned_removed(10, NOW())");
    var first = await conn.QueryAsync<string>("SELECT outcome FROM wh_rebuild_removed_rows(10, NOW())");
    var read = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var second = await conn.QueryAsync<string>("SELECT outcome FROM wh_rebuild_removed_rows(10, NOW())");

    await Assert.That(decided).IsEquivalentTo(["undecided"])
      .Because("epoch 0 holds an archived event no record names, beside the epoch the held event's position names");
    await Assert.That(first).IsEquivalentTo(["reading"]).Because("its archive is an object, which the read-back reads");
    await Assert.That(read).IsEqualTo(1).Because("the object the group needs is read back once");
    await Assert.That(second).IsEquivalentTo(["rebuilt"]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo(archivedRow)
      .Because("the rows are exactly what the archive holds: the held event is counted as removed nowhere");
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_archive_manifest WHERE removed_rebuild_owed")).IsEqualTo(0L);
  }

  /// <summary>
  /// #3074: an object read back for a rebuild holds every event of its stream, this service's own among the received ones.
  /// Each line goes to the rebuild at the position its removal sits at, a received event's origin position or a local
  /// event's commit sequence; the received group is rebuilt as the archive holds it, and the local lane, which no rebuild
  /// was queued for, is left as it was.
  /// </summary>
  [Test]
  public async Task Rebuild_AnObjectThatAlsoHoldsThisServicesOwnEvent_RebuildsOnlyTheQueuedGroupAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var (archived, held) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    await conn.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    _ = await _receiveAsync(conn, origin, archived, [1]);
    var local = (Guid)TrackedGuid.New();
    await conn.ExecuteAsync("""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, created_at, scope)
      VALUES (@local, @archived, @archived, 'Carried', @type, 2, nextval('wh_commit_seq'), NOW() - INTERVAL '1 hour', '{}'::jsonb);
      INSERT INTO wh_event_body (event_id, event_data, metadata) VALUES (@local, '{}'::jsonb, '{}'::jsonb);
      """, new { local, archived, type = TYPE });
    var coordinator = _coordinator(_objects());
    _ = await coordinator.WriteAsync(ArchiveBatch.WholeStream(archived));
    var archivedRow = await _removedRowsAsync(conn, origin);
    var localRows = await _removedRowsAsync(conn, Guid.Empty);
    var ghost = await _receiveAsync(conn, origin, held, [5]);
    await conn.ExecuteAsync("""
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      VALUES (@origin, '', @type, -1, _wh_digest_lane(@ghost, 0), _wh_digest_lane(@ghost, 1), 1, NOW());
      INSERT INTO wh_unreturned_removed_events (origin_service_id, scope_tenant, event_type, digest_id, event_id, stream_id, recorded_at)
      VALUES (@origin, '', @type, @ghost, @ghost, @held, NOW());
      """, new { origin, type = TYPE, ghost = ghost[0], held });

    _ = await conn.QueryAsync<string>("SELECT outcome FROM wh_give_back_unreturned_removed(10, NOW())");
    var first = await conn.QueryAsync<string>("SELECT outcome FROM wh_rebuild_removed_rows(10, NOW())");
    var read = await coordinator.IndexArchivedPositionsAsync(maxObjects: 10);
    var second = await conn.QueryAsync<string>("SELECT outcome FROM wh_rebuild_removed_rows(10, NOW())");

    await Assert.That(first).IsEquivalentTo(["reading"]).Because("precondition: the group's archive is an object, read back");
    await Assert.That(read).IsEqualTo(1).Because("the object holding both events is read back once");
    await Assert.That(second).IsEquivalentTo(["rebuilt"]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo(archivedRow)
      .Because("the received group is rebuilt as the archive holds it");
    await Assert.That(await _removedRowsAsync(conn, Guid.Empty)).IsEqualTo(localRows)
      .Because("the local event's line names a group no rebuild was queued for, so the local lane is left as it was");
  }

  /// <summary>
  /// #3416 on this driver, through both archive stores: a stream whose event was placed by verification is held while the
  /// event has no placement, is due at once when it gets one, and is archived. The closed window answers the same before the
  /// cut, after it and after the restore; the read-back of the objects never takes the event for one waiting for a position.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AnEventPlacedByVerification_IsArchivedInItsEpoch_AndRestoredIntoItAsync(bool objectArchive) {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var placed = await _receiveAsync(conn, origin, stream, [null]);
    var other = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [1, 2, 4, 5, 6]);
    await _sealAsync(conn, width: 2);
    await conn.ExecuteAsync("""
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@origin, 6, NOW());
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@origin, 'origin-svc', 'origin.requests', NOW());
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'true', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers) VALUES (@id, @origin, NOW(), 3);
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, sealed_at, disposition_due_at)
      VALUES (@stream, 'Carried', @now, @now, 1, 'Sealed', @now, @later)
      ON CONFLICT (stream_id) DO UPDATE SET state = 'Sealed', sealed_at = EXCLUDED.sealed_at, disposition_due_at = EXCLUDED.disposition_due_at;
      """, new { origin, id = placed[0], stream, now = _t0, later = _t0.AddDays(1) });
    IArchiveStore store = objectArchive ? _coordinator(_objects()) : new PostgresTableArchiveStore(_database().Open);

    var held = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    _ = await conn.ExecuteScalarAsync<int>("SELECT wh_record_cut_awaiting_seal(@stream, 'archive', NULL, @now)", new { stream, now = _t0 });
    // The origin's answer for the epoch [2, 4): the event at 2 and the one held here.
    var inEpoch = await conn.ExecuteScalarAsync<int>("""
      SELECT wh_verified_placement_place_window(@origin, 2, 4, ARRAY[''], ARRAY[@type],
        ARRAY[_wh_digest_lane(@a, 0) # _wh_digest_lane(@b, 0)], ARRAY[_wh_digest_lane(@a, 1) # _wh_digest_lane(@b, 1)], ARRAY[2], 3, 0, NOW())
      """, new { origin, type = TYPE, a = other[1], b = placed[0] });
    var due = await conn.ExecuteScalarAsync<DateTimeOffset>("SELECT disposition_due_at FROM wh_stream_lifecycle WHERE stream_id = @stream", new { stream });
    var whole = await _expectedAsync(conn, other[1], placed[0]);
    var total = await _typeAnswerAsync(conn, origin);
    var archived = await store.WriteAsync(ArchiveBatch.WholeStream(stream));
    await conn.ExecuteAsync("UPDATE wh_archive_manifest SET carried_indexed = false");
    if (store is PostgresObjectArchiveStore objects) {
      await Assert.That(await objects.IndexArchivedPositionsAsync(maxObjects: 10)).IsEqualTo(1).Because("precondition: the object is read back");
    }
    var afterTheCut = (await _windowAsync(conn, origin, 2, 4), await _typeAnswerAsync(conn, origin));
    var waiting = (await _store().UnfilledAsync(CancellationToken.None)).Any(u => u.OriginServiceId == origin);
    var restored = await store.RestoreAsync(stream);

    await Assert.That(held.Status).IsEqualTo(ArchiveStatus.AWAITING_SEAL).Because("the event has neither a position nor a placement yet");
    await Assert.That(inEpoch).IsEqualTo(1);
    await Assert.That(due).IsEqualTo(_t0).Because("the placement settles what held the stream");
    await Assert.That(archived.Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    await Assert.That(afterTheCut).IsEqualTo((whole, total)).Because("the cut moves the event inside its epoch, never out of it");
    await Assert.That(waiting).IsFalse();
    await Assert.That(restored.Status).IsEqualTo(ArchiveStatus.RESTORED);
    await Assert.That(await _windowAsync(conn, origin, 2, 4)).IsEqualTo(whole).Because("the restored event is placed again, counted once");
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total);
  }

  // ===== helpers =====

  private PostgresArchiveConnection _database() => new(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, Schema: null);

  private PostgresObjectArchiveStore _coordinator(InMemoryArchiveObjectStore objects, ArchiveSweepMetrics? metrics = null) =>
    new(_database(), objects, logger: null, new FakeTimeProvider(), metrics);

  private static InMemoryArchiveObjectStore _objects(string container = "archive") =>
    new(new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)),
      new ArchiveObjectStoreSettings { MaxEventsPerChunk = 2 }, container);

  private static int _gets(InMemoryArchiveObjectStore objects) =>
    objects.Requests.Count(r => r.StartsWith("get", StringComparison.Ordinal));

  private static async Task<Guid[]> _unplacedAsync(NpgsqlConnection conn, Guid stream) =>
    [.. await conn.QueryAsync<Guid>("SELECT event_id FROM wh_unplaced_carried_events WHERE stream_id = @stream", new { stream })];

  // The coordinator's metrics, and what the remaining gauge reports, read through a listener (null: nothing reported).
  private sealed class RemainingGauge {
    public ArchiveSweepMetrics Metrics { get; } = new(new WhizbangMetrics(
      new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

    public long? Read() {
      long? value = null;
      using var listener = new MeterListener {
        InstrumentPublished = (instrument, l) => {
          if (instrument == Metrics.PositionIndexObjectsRemaining) {
            l.EnableMeasurementEvents(instrument);
          }
        },
      };
      listener.SetMeasurementEventCallback<long>((_, measured, _, _) => value = measured);
      listener.Start();
      listener.RecordObservableInstruments();
      return value;
    }
  }

  private OriginPositionStore _store() => new(_database());

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  // What a stream archived to an object store by a release before 800 and 801 looks like: its objects listed, nothing
  // recorded for the events its cut carried without a position, and no position kept for the objects (as 908 finds it).
  private static async Task _asIfArchivedBeforeTheRecordAsync(NpgsqlConnection conn, Guid stream, bool positionsKept = false) {
    await conn.ExecuteAsync("DELETE FROM wh_unplaced_carried_events WHERE stream_id = @stream", new { stream });
    await conn.ExecuteAsync("UPDATE wh_archive_manifest SET positions_indexed = @positionsKept, carried_indexed = false WHERE stream_id = @stream",
      new { stream, positionsKept });
  }

  /// <summary>Stores events received from an origin through the inbox, each at the given origin position (null: none).</summary>
  private static async Task<Guid[]> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, long?[] sequences) {
    Guid[] ids = [.. Enumerable.Range(0, sequences.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = (Guid)TrackedGuid.New();
    for (var i = 0; i < ids.Length; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'CarriedHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("sid", stream);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)sequences[i] ?? DBNull.Value });
      cmd.Parameters.AddWithValue("inst", (Guid)TrackedGuid.New());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        // Drained.
      }
    }
    await conn.ExecuteAsync(
      "UPDATE wh_inbox_state SET instance_id = @instance, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      new { instance, ids });
    await conn.ExecuteAsync(
      "SELECT _emit_event_store_chain_for_inbox(@instance, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)", new { instance });
    await conn.ExecuteAsync("DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", new { ids });
    await conn.ExecuteAsync("DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", new { ids });
    await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    await conn.ExecuteAsync("UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", new { ids });
    var unpositioned = await conn.ExecuteScalarAsync<long>(
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id = @origin AND origin_commit_sequence IS NULL",
      new { ids, origin });
    if (unpositioned != sequences.Count(s => s is null)) {
      throw new InvalidOperationException($"the setup stored {unpositioned} events with no origin position");
    }
    return ids;
  }

  private static async Task _sealAsync(NpgsqlConnection conn, int width) {
    await conn.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', @v, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, new { v = width.ToString(CultureInfo.InvariantCulture) });
    await conn.ExecuteAsync("UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await conn.ExecuteAsync("SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  /// <summary>The closed window [since, until) of the origin's lane, as a comparison reads it: count, then both lanes.</summary>
  private static async Task<string> _windowAsync(NpgsqlConnection conn, Guid origin, long since, long until) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COALESCE(string_agg(event_count || ':' || digest_lo || ':' || digest_hi, ','), '')
      FROM compute_type_digests_epoch_window(@origin, NULL, @since, @until, NOW(), 0)
      """, new { origin, since, until }) ?? "";

  /// <summary>The window answer a fold of exactly these events gives, in the form <see cref="_windowAsync"/> reads.</summary>
  private static async Task<string> _expectedAsync(NpgsqlConnection conn, params Guid[] ids) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COUNT(*) || ':' || bit_xor(_wh_digest_lane(x, 0)) || ':' || bit_xor(_wh_digest_lane(x, 1))
      FROM unnest(@ids) AS x
      """, new { ids }) ?? "";

  private static async Task<string> _removedRowsAsync(NpgsqlConnection conn, Guid origin) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COALESCE(string_agg(epoch_id || ':' || removed_lo || ':' || removed_hi || ':' || removed_count, ',' ORDER BY epoch_id), '')
      FROM wh_digest_epoch_removed WHERE origin_service_id = @origin
      """, new { origin }) ?? "";

  private static async Task<string> _typeAnswerAsync(NpgsqlConnection conn, Guid origin) =>
    await conn.ExecuteScalarAsync<string>("""
      SELECT COALESCE(string_agg(event_type || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ','), '')
      FROM compute_type_digests_epoch(@origin, NULL, NOW(), 0)
      """, new { origin }) ?? "";
}
