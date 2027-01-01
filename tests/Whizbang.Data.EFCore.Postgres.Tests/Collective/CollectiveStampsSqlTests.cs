// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The reads a replay and a snapshot make of a row's stamps (#3028 phase 2), against the schema migration 1352 creates:
/// the row's stamps of stamped applies in stamp order (a stamp whose apply record is gone too, naming no collective), the
/// stamped applies among the collectives asked about, and whether stamping is in force; the highest stamp a snapshot
/// holds; and the hot stream a collective a stamp names is stored on.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveStamps.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveStampsSqlTests : EFCoreTestBase {
  private const string MODEL = "Tests.StampModel";

  [Test]
  public async Task Read_ReturnsTheRowsStampsOfStampedApplies_TheStampedAppliesAsked_AndWhetherStampingIsInForceAsync() {
    var (row, other, life) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var (stamped, partial, notAsked) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var stampedApply = await _applyAsync(stamped, "H.Apply:M", stamped: true, tenant: "tenant-a");
    var partialApply = await _applyAsync(partial, "H.Apply:M", stamped: false, tenant: "tenant-a");
    _ = await _applyAsync(notAsked, "H.Apply:M", stamped: true, tenant: "tenant-a");
    var anchor = Guid.CreateVersion7();
    await _stampAsync(model, row, life, stampedApply, anchor, 7);
    await _stampAsync(model, row, life, partialApply, anchor, 8);
    await _stampAsync(model, row, life, applyId: 987654, anchor: null, anchorCommitSequence: null);
    await _stampAsync(model, other, life, stampedApply, anchor, 9);

    var read = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, row, AfterSeq: null, [stamped, partial], Perspective: null), CancellationToken.None);
    var aboveFirst = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, row, read.Stamps[0].Seq, [], Perspective: null), CancellationToken.None);
    await _executeAsync("DELETE FROM wh_settings WHERE setting_key = 'collective_stamping'");
    var upgraded = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, Row: null, AfterSeq: null, [], Perspective: null), CancellationToken.None);

    await Assert.That(read.Stamps.Select(s => (s.ApplyId, s.CollectiveId, s.EntryKey, s.AnchorEventId, s.AnchorCommitSequence, s.Tenant)))
      .IsEquivalentTo([(stampedApply, (Guid?)stamped, "H.Apply:M", (Guid?)anchor, (long?)7, "tenant-a"), (987654L, (Guid?)null, (string?)null, (Guid?)null, (long?)null, (string?)null)],
        TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the row's stamps of stamped applies, in stamp order; a partial apply's stamp is the rule before stamping's");
    await Assert.That(read.StampedApplies).IsEquivalentTo([(stamped, "H.Apply:M")]);
    await Assert.That(aboveFirst.Stamps.Select(s => s.ApplyId)).IsEquivalentTo([987654L]).Because("only the stamps above the mark are read");
    await Assert.That(read.StampingInForce).IsTrue().Because("a database no instance registered in starts with stamping in force");
    await Assert.That(upgraded.Stamps).IsEmpty().Because("no row asked, no stamp read");
    await Assert.That(upgraded.StampingInForce).IsFalse();
  }

  [Test]
  public async Task Mark_IsTheRowsHighestStamp_LeavingOutThoseAnchoredAtTheGivenEvent_AndZeroForNoneAsync() {
    var (row, life, last) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    await _stampAsync(model, row, life, await _applyAsync(Guid.CreateVersion7(), "H.Apply:M", true, "t"), Guid.CreateVersion7(), 1);
    await _stampAsync(model, row, life, await _applyAsync(Guid.CreateVersion7(), "H.Apply:M", true, "t"), last, 2);
    var seqs = await _scalarAsync<long[]>("SELECT array_agg(seq ORDER BY seq) FROM wh_collective_stamps WHERE row_id = @r", ("r", row));

    var all = await CollectiveStamps.MarkAsync(_database(), MODEL, row, lastEventId: null, CancellationToken.None);
    var held = await CollectiveStamps.MarkAsync(_database(), MODEL, row, last, CancellationToken.None);
    var none = await CollectiveStamps.MarkAsync(_database(), MODEL, Guid.CreateVersion7(), null, CancellationToken.None);

    await Assert.That(all).IsEqualTo(seqs![1]);
    await Assert.That(held).IsEqualTo(seqs[0]).Because("a stamp anchored at the row's last event came after the write a snapshot follows");
    await Assert.That(none).IsEqualTo(0L);
  }

  [Test]
  public async Task Streams_NameTheHotStreamOfEachCollectiveTheStoreHoldsAsync() {
    var (stream, collective) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _executeAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', 1)", ("e", collective), ("s", stream));

    var streams = await CollectiveStamps.StreamsAsync(_database(), [collective, Guid.CreateVersion7()], CancellationToken.None);

    await Assert.That(streams).IsEquivalentTo(new Dictionary<Guid, Guid> { [collective] = stream })
      .Because("a collective the hot store does not hold is not named");
  }

  [Test]
  public async Task Read_SaysWhereTheRowsHistoryChanged_OnlyWhileItsRewindFlagIsSetAsync() {
    var (row, changedAt) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _executeAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, status, processed_at, history_changed_at) VALUES (@r, 'P', 0, NOW(), @c)",
      ("r", row), ("c", changedAt));
    var cleared = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, row, null, [], "P"), CancellationToken.None);
    await _executeAsync("UPDATE wh_perspective_cursors SET status = status | 32 WHERE stream_id = @r", ("r", row));

    var flagged = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, row, null, [], "P"), CancellationToken.None);
    var otherPerspective = await CollectiveStamps.ReadAsync(_database(), new CollectiveStampQuery(MODEL, row, null, [], "Q"), CancellationToken.None);

    await Assert.That(cleared.HistoryChangedAt).IsNull().Because("a change point a cleared flag left behind means nothing");
    await Assert.That(flagged.HistoryChangedAt).IsEqualTo(changedAt);
    await Assert.That(otherPerspective.HistoryChangedAt).IsNull().Because("the change point is the cursor's of the perspective rewound");
  }

  [Test]
  public async Task Markers_AreTheCompletedStampedAppliesOfTheModelAndTenantThatLeftNoStamp_CommittedAfterTheChange_InPagesAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var (hot1, hot2, archived, before, reached, otherTenant, abandoned, unstamped) = (
      await _collectiveAsync(20), await _collectiveAsync(30), await _collectiveAsync(25, archived: true), await _collectiveAsync(5),
      await _collectiveAsync(40), await _collectiveAsync(50), await _collectiveAsync(60), await _collectiveAsync(70));
    var first = await _markerApplyAsync(hot1, model, "tenant-a");
    var second = await _markerApplyAsync(hot2, model, "tenant-a");
    var third = await _markerApplyAsync(archived, model, "tenant-a");
    _ = await _markerApplyAsync(before, model, "tenant-a");
    await _stampAsync(model, row, life, await _markerApplyAsync(reached, model, "tenant-a"), null, null);
    _ = await _markerApplyAsync(otherTenant, model, "tenant-b");
    await _executeAsync("UPDATE wh_collective_apply_progress SET abandoned = true WHERE apply_id = @a",
      ("a", await _markerApplyAsync(abandoned, model, "tenant-a")));
    await _executeAsync("UPDATE wh_collective_apply_progress SET stamped = false WHERE apply_id = @a",
      ("a", await _markerApplyAsync(unstamped, model, "tenant-a")));

    var page1 = await CollectiveStamps.MarkersAsync(_database(), new CollectiveMarkerQuery(MODEL, row, "tenant-a", 10, null, 2), CancellationToken.None);
    var page2 = await CollectiveStamps.MarkersAsync(_database(),
      new CollectiveMarkerQuery(MODEL, row, "tenant-a", 10, (page1[^1].CommitSequence, page1[^1].ApplyId), 2), CancellationToken.None);

    await Assert.That(page1).IsEquivalentTo([
      new CollectiveMarker(first, hot1, "H.Apply:M", 20), new CollectiveMarker(third, archived, "H.Apply:M", 25),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("in commit order, a collective archived whole placed by its archived commit sequence");
    var noTenant = await CollectiveStamps.MarkersAsync(_database(), new CollectiveMarkerQuery(MODEL, row, null, 10, null, 2), CancellationToken.None);

    await Assert.That(noTenant).IsEmpty().Because("a row of no tenant has none of a tenant's markers");
    await Assert.That(page2).IsEquivalentTo([new CollectiveMarker(second, hot2, "H.Apply:M", 30)])
      .Because("committed before the change, reached the row, another tenant's, abandoned or unstamped: none is a marker");
  }

  // #3028 addendum A.7: an absence is pruned with the stamps once it is closed and caught up and the row's replay floor
  // has passed its return (its returned mark, the commit-order position of collective events when the record came back).
  // P5's stamp prune calls the predicate; an open or still-catching-up absence, or a floor short of the return, is kept.
  [Test]
  public async Task AnAbsence_IsPrunable_OnlyCaughtUp_AndOnceTheFloorPassesItsReturnAsync() {
    var cases = await _scalarAsync<string>(
      "SELECT concat_ws(',', wh_collective_absence_prunable(NULL, NULL, 10), wh_collective_absence_prunable(5, NULL, 10), "
      + "wh_collective_absence_prunable(5, now(), 4), wh_collective_absence_prunable(5, now(), NULL), "
      + "wh_collective_absence_prunable(5, now(), 5), wh_collective_absence_prunable(5, now(), 9))");

    await Assert.That(cases).IsEqualTo("f,f,f,f,t,t");
  }

  // #3028 A.7: a cursor an archive parked before 1353 is stored without catch_up_pending. A restore brings a parked cursor
  // back through jsonb_populate_record, which writes NULL for the missing key, so the column takes NULL (read as false).
  [Test]
  public async Task ACursorParkedBeforeCatchUpsExisted_ComesBackThroughItsStoredJsonAsync() {
    var stream = Guid.CreateVersion7();
    var hot = await _collectiveAsync(commitSequence: 1);
    var restored = await _scalarAsync<string>(
      "WITH parked AS (SELECT jsonb_build_object('stream_id', @s, 'perspective_name', 'Tests.Parked', 'last_event_id', @e, "
      + "'status', 2, 'processed_at', now()) AS cursor_row), "
      + "back AS (INSERT INTO wh_perspective_cursors SELECT (jsonb_populate_record(NULL::wh_perspective_cursors, p.cursor_row)).* "
      + "FROM parked p RETURNING status, catch_up_pending) "
      + "SELECT status || ':' || COALESCE(catch_up_pending::text, 'null') FROM back", ("s", stream), ("e", hot));

    await Assert.That(restored).IsEqualTo("2:null").Because("the parked cursor comes back; a missing flag reads as no catch-up");
  }

  // #3028 A.7 (H36, and part 2's restore): a stream's archived records that are back return at its last archived event.
  // A live cursor of the record's perspective is flagged for the catch-up; a parked one names an archived event, which a
  // live cursor cannot, so it is flagged where it is parked. A dropped record's absence (kind 3) returns too (part 2: the
  // restore is where it comes back, its cursor made again for each of its model's perspectives); a stream with nothing
  // archived returns none.
  [Test]
  public async Task ReturnArchived_ReturnsTheMovedRecords_AtTheLastArchivedEvent_WithTheParkedCursorFlaggedAsync() {
    var (parkedStream, liveStream) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var (first, last, otherLast, parkedAt) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var hot = await _collectiveAsync(commitSequence: 1);
    const string PERSPECTIVE = "Tests.ReturnedPerspective";
    await _executeAsync("SELECT * FROM reconcile_perspective_registry(@p::jsonb, @svc)",
      ("p", $$"""[{"ClrTypeName":"{{MODEL}}","TableName":"wh_per_returned","SchemaJson":{},"SchemaHash":"h","ServiceName":"returning","PerspectiveName":"{{PERSPECTIVE}}"}]"""),
      ("svc", "returning"));
    await _executeAsync(
      "INSERT INTO wh_event_archive (event_id, stream_id, event_type, version) VALUES (@a, @s, 'T', 1), (@b, @s, 'T', 2), (@c, @l, 'T', 1)",
      ("a", first), ("b", last), ("s", parkedStream), ("c", otherLast), ("l", liveStream));
    await _executeAsync(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark) "
      + "VALUES (@m, @s, @s, 2, 0), ('Tests.Dropped', @s, @s, 3, 0), (@m, @l, @l, 2, 0)",
      ("m", MODEL), ("s", parkedStream), ("l", liveStream));
    await _executeAsync(
      "INSERT INTO wh_event_archive_cursors (stream_id, perspective_name, cursor_row) VALUES (@s, @p, jsonb_build_object("
      + "'stream_id', @s, 'perspective_name', @p, 'last_event_id', @e, 'status', 2, 'processed_at', now()))",
      ("s", parkedStream), ("p", PERSPECTIVE), ("e", parkedAt));
    await _executeAsync(
      "INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status) VALUES (@l, @p, @e, 2)",
      ("l", liveStream), ("p", PERSPECTIVE), ("e", hot));

    var returned = await _scalarAsync<int>("SELECT _wh_collective_return_archived(@s)", ("s", parkedStream));
    var live = await _scalarAsync<int>("SELECT _wh_collective_return_archived(@s)", ("s", liveStream));
    var none = await _scalarAsync<int>("SELECT _wh_collective_return_archived(@s)", ("s", Guid.CreateVersion7()));

    await Assert.That((returned, live, none)).IsEqualTo((2, 1, 0));
    await Assert.That(await _scalarAsync<string>(
        "SELECT string_agg(kind || ':' || COALESCE((return_event_id = @l)::text, 'open'), ',' ORDER BY kind) FROM wh_collective_absences WHERE row_id = @s",
        ("l", last), ("s", parkedStream)))
      .IsEqualTo("2:true,3:true").Because("the moved record and the dropped one both return at the stream's last archived event");
    await Assert.That(await _scalarAsync<string>(
        "SELECT ((cursor_row ->> 'status')::int & 32)::text || ':' || (cursor_row ->> 'catch_up_pending') || ':' "
        + "|| ((cursor_row ->> 'rewind_trigger_event_id')::uuid = @l) || ':' || ((cursor_row ->> 'last_event_id')::uuid = @e) "
        + "FROM wh_event_archive_cursors WHERE stream_id = @s AND perspective_name = @p",
        ("l", last), ("e", parkedAt), ("s", parkedStream), ("p", PERSPECTIVE)))
      .IsEqualTo("32:true:true:true").Because("the parked cursor is flagged where it is parked, its position kept");
    await Assert.That(await _scalarAsync<string>(
        "SELECT (status & 32)::text || ':' || catch_up_pending || ':' || (rewind_trigger_event_id = @o) "
        + "FROM wh_perspective_cursors WHERE stream_id = @l AND perspective_name = @p",
        ("o", otherLast), ("l", liveStream), ("p", PERSPECTIVE)))
      .IsEqualTo("32:true:true").Because("a live cursor is flagged as any return flags it");
  }

  // #3028 A.7 (part 2's restore): a restore takes the stream's events out of the archive before its records return, so a
  // record returns at the event it left on (its absence's own), not at whatever the archive still holds.
  [Test]
  public async Task ReturnArchived_AfterARestoreEmptiedTheArchive_ReturnsAtTheEventTheRecordLeftOnAsync() {
    var stream = Guid.CreateVersion7();
    var left = await _collectiveAsync(commitSequence: 3);
    await _executeAsync(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, left_mark, left_event_id) VALUES (@m, @s, @s, 2, 0, @l)",
      ("m", MODEL), ("s", stream), ("l", left));

    var returned = await _scalarAsync<int>("SELECT _wh_collective_return_archived(@s)", ("s", stream));

    await Assert.That(returned).IsEqualTo(1);
    await Assert.That(await _scalarAsync<Guid>(
        "SELECT return_event_id FROM wh_collective_absences WHERE row_id = @s AND returned_mark IS NOT NULL", ("s", stream)))
      .IsEqualTo(left);
  }

  // #3028 D14, E26: a per-backend cache hands interleaved blocks to two backends, so neither the stamps' order nor the
  // applies' (the order a catch-up advances through) would follow time.
  // #3028 A.7 with D4: an apply that already stamped the record is not pending at its return, whichever table keeps the
  // stamp: one archived with its anchor's history is the record's stamp as much as a hot one.
  [Test]
  public async Task Pending_LeavesOutAnApplyThatStampedTheRecord_HotOrArchivedAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var (hot, archived, none) = (await _collectiveAsync(20), await _collectiveAsync(21), await _collectiveAsync(22));
    // Each defers a soft-deleted record (coverage bits 0-1 = 2), so each passed the record while it was away.
    var applies = new List<long>();
    foreach (var collective in new[] { hot, archived, none }) {
      applies.Add(await _scalarAsync<long>(
        "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
        + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, 'tenant-a', @m, 2) RETURNING apply_id",
        ("e", collective), ("m", model)));
    }
    await _stampAsync(model, row, life, applies[0], anchor: null, anchorCommitSequence: null);
    await _executeAsync(
      "INSERT INTO wh_collective_stamps_archive (model_key, row_id, life_id, apply_id, seq) VALUES (@m, @r, @l, @a, nextval('wh_collective_stamp_seq'))",
      ("m", model), ("r", row), ("l", life), ("a", applies[1]));
    var absence = await _scalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark, returned_mark) "
      + "VALUES (@n, @r, @l, 1, 'tenant-a', 10, 30) RETURNING absence_id",
      ("n", MODEL), ("r", row), ("l", life));

    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(pending.Select(static p => p.ApplyId)).IsEquivalentTo([applies[2]])
      .Because("the hot and the archived stamp each say the apply reached the record; only the third is caught up");
  }

  // An apply recorded with no tenant (a collective scoped to no tenant) is pending at any tenant's record's return, and is
  // read back with no tenant.
  [Test]
  public async Task Pending_ReadsAnApplyWithNoTenant_WithNoTenantAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var apply = await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
      + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, NULL, @m, 2) RETURNING apply_id",
      ("e", await _collectiveAsync(20)), ("m", model));
    var absence = await _scalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark, returned_mark) "
      + "VALUES (@n, @r, @l, 1, 'tenant-a', 10, 30) RETURNING absence_id",
      ("n", MODEL), ("r", row), ("l", life));

    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(pending.Select(static p => (p.ApplyId, p.Tenant))).IsEquivalentTo([(apply, (string?)null)]);
  }

  // #3028 D8: a forced loss is read back with the tenant its apply recorded, or none.
  [Test]
  public async Task ForcedLosses_AreReadWithTheirTenant_OrNoneAsync() {
    var (tenanted, untenanted) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    foreach (var (applyId, collective, tenant) in new[] { (9001L, tenanted, (string?)"tenant-a"), (9002L, untenanted, null) }) {
      await _executeAsync(
        "INSERT INTO wh_collective_retention_losses (operation, requested_by, reason, stream_id, apply_id, collective_id, entry_key, tenant, "
        + "held_stamps, awaited, unfinished) VALUES ('purge', 'ops', 'test', @s, @a, @c, 'H.Apply:M', @t, true, false, false)",
        ("s", Guid.CreateVersion7()), ("a", applyId), ("c", collective), ("t", (object?)tenant ?? DBNull.Value));
    }

    var losses = await CollectiveStamps.ForcedLossesAsync(_database(), [9001L, 9002L], CancellationToken.None);

    await Assert.That(losses.Select(static l => (l.ApplyId, l.Tenant, l.RecordedNow))).IsEquivalentTo([
      (9001L, (string?)"tenant-a", true), (9002L, (string?)null, true),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  // #3028 A.7 with D8: an apply whose collective an operator purged anyway (payload_lost_at) is left out of every replay, so
  // a return does not wait on it: it is not pending, and the absence can close.
  [Test]
  public async Task Pending_LeavesOutAnApplyWhosePayloadWasForcedAwayAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var applies = new List<long>();
    foreach (var collective in new[] { await _collectiveAsync(20), await _collectiveAsync(21) }) {
      applies.Add(await _scalarAsync<long>(
        "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
        + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, 'tenant-a', @m, 2) RETURNING apply_id",
        ("e", collective), ("m", model)));
    }
    await _executeAsync("UPDATE wh_collective_apply_progress SET payload_lost_at = now() WHERE apply_id = @a", ("a", applies[0]));
    var absence = await _scalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark, returned_mark) "
      + "VALUES (@n, @r, @l, 1, 'tenant-a', 10, 30) RETURNING absence_id",
      ("n", MODEL), ("r", row), ("l", life));

    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(pending.Select(static p => p.ApplyId)).IsEquivalentTo([applies[1]])
      .Because("the forced-away collective is left out, as every replay leaves it out");
  }

  // #3028 A.7 with D12: a return marks where commit order stands, not the highest commit sequence the hot store still holds.
  // A collective whose stream was archived whole before the record came back committed before it, though its commit
  // sequence sits above every hot row (the archive took the highest ones out), and it is pending at the return.
  [Test]
  public async Task AReturn_IsMarkedWhereCommitOrderStands_SoACollectiveArchivedBeforeItIsPendingAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    // Committed in commit order, then archived whole: its sequence is the commit order's newest, above every hot row's, and no
    // hot row holds it.
    _ = await _scalarAsync<long>(
      "SELECT setval('wh_commit_seq', GREATEST((SELECT COALESCE(max(commit_sequence), 0) FROM wh_event_store), "
      + "(SELECT last_value FROM wh_commit_seq)) + 1)");
    var archived = await _collectiveAsync(await _scalarAsync<long>("SELECT nextval('wh_commit_seq')"), archived: true);
    var apply = await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
      + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, 'tenant-a', @m, 2) RETURNING apply_id",
      ("e", archived), ("m", model));
    var absence = await _scalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark) "
      + "VALUES (@n, @r, @l, 1, 'tenant-a', 0) RETURNING absence_id",
      ("n", MODEL), ("r", row), ("l", life));

    _ = await _scalarAsync<long>("SELECT _wh_collective_return(@n, @r, @e, NULL)", ("n", MODEL), ("r", row), ("e", Guid.CreateVersion7()));
    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(pending.Select(static p => p.ApplyId)).IsEquivalentTo([apply])
      .Because("the return is marked where commit order stands, so the archived collective committed before it");
  }

  // #3028 A.7, the marks' asymmetry: a departure is marked at the hot maximum, deliberately low, never where the commit-order
  // sequence stands. With the newest rows archived the sequence runs above the hot maximum; an apply committed between the
  // two is caught up at the return (the no-stamp check leaves out one that reached the record). Marked at the sequence, the
  // departure would sit above it and pass it over.
  [Test]
  public async Task ADeparture_IsMarkedAtTheHotMaximum_SoAnApplyAboveItIsCaughtUp_ThoughTheSequenceRanAheadAsync() {
    var (row, life) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    var hotMaximum = await _scalarAsync<long>("SELECT COALESCE(max(commit_sequence), 0) FROM wh_event_store");
    // Above the hot maximum and at the sequence's newest: archived, so no hot row holds them.
    _ = await _scalarAsync<long>("SELECT setval('wh_commit_seq', GREATEST(@h, (SELECT last_value FROM wh_commit_seq)) + 1)", ("h", hotMaximum));
    var between = await _collectiveAsync(await _scalarAsync<long>("SELECT nextval('wh_commit_seq')"), archived: true);
    var reached = await _collectiveAsync(await _scalarAsync<long>("SELECT nextval('wh_commit_seq')"), archived: true);
    var applies = new List<long>();
    foreach (var collective in new[] { between, reached }) {
      applies.Add(await _scalarAsync<long>(
        "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
        + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, 'tenant-a', @m, 2) RETURNING apply_id",
        ("e", collective), ("m", model)));
    }
    await _stampAsync(model, row, life, applies[1], anchor: null, anchorCommitSequence: null);
    await _executeAsync("SELECT _wh_collective_depart(@n, @r, @l, 1::smallint, 'tenant-a', NULL::uuid, NULL::bigint, NULL::text[])",
      ("n", MODEL), ("r", row), ("l", life));
    var leftMark = await _scalarAsync<long>("SELECT left_mark FROM wh_collective_absences WHERE row_id = @r", ("r", row));
    _ = await _scalarAsync<long>("SELECT _wh_collective_return(@n, @r, @e, NULL)", ("n", MODEL), ("r", row), ("e", Guid.CreateVersion7()));
    var absence = await _scalarAsync<long>("SELECT absence_id FROM wh_collective_absences WHERE row_id = @r", ("r", row));

    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(leftMark).IsEqualTo(hotMaximum).Because("the departure is marked at the hot maximum, never at the sequence");
    await Assert.That(pending.Select(static p => p.ApplyId)).IsEquivalentTo([applies[0]])
      .Because("the apply above the departure's mark is caught up; the one that stamped the record is left out");
  }

  // #3028 A.7: a collective the commit-order stamper has not reached when the record returns has no commit sequence yet. It can
  // only be newer than the departure (one that reached the record before it left left a stamp), so it counts as after the
  // departure and is pending, never passed over.
  [Test]
  public async Task Pending_TakesAnApplyWhoseCollectiveTheStamperHasNotReachedAsync() {
    var (row, life, unstamped) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var model = await _scalarAsync<int>("SELECT wh_collective_model_key(@m)", ("m", MODEL));
    await _executeAsync(
      "INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', 1, NULL)", ("e", unstamped), ("s", Guid.CreateVersion7()));
    var apply = await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key, coverage) "
      + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, 'tenant-a', @m, 2) RETURNING apply_id",
      ("e", unstamped), ("m", model));
    var absence = await _scalarAsync<long>(
      "INSERT INTO wh_collective_absences (model_name, row_id, life_id, kind, tenant, left_mark, returned_mark) "
      + "VALUES (@n, @r, @l, 1, 'tenant-a', 10, 30) RETURNING absence_id",
      ("n", MODEL), ("r", row), ("l", life));

    var pending = await CollectiveStamps.PendingAsync(_database(), absence, 10, CancellationToken.None);

    await Assert.That(pending.Select(static p => p.ApplyId)).IsEquivalentTo([apply])
      .Because("an unstamped collective counts as after the departure; its apply passed the record and left no stamp");
  }

  [Test]
  public async Task TheStampOrder_AndTheApplyIds_AreNumberedWithACacheOfOneAsync() {
    var caches = await _scalarAsync<long[]>(
      "SELECT array_agg(s.cache_size ORDER BY s.sequencename) FROM pg_sequences s WHERE s.sequencename IN "
      + "('wh_collective_stamp_seq', pg_get_serial_sequence('wh_collective_apply_progress', 'apply_id')::regclass::text, "
      + "split_part(pg_get_serial_sequence('wh_collective_apply_progress', 'apply_id'), '.', 2))");

    await Assert.That(caches).IsEquivalentTo(new long[] { 1, 1 });
  }

  // -------------------------------------------------------------------------------------------

  private async Task<Guid> _collectiveAsync(long commitSequence, bool archived = false) {
    var (collective, stream) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _executeAsync(
      $"INSERT INTO {(archived ? "wh_event_archive" : "wh_event_store")} (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence) "
      + "VALUES (@e, @s, @s, 'Collective', 'Tests.Bonus, Tests', 1, @c)", ("e", collective), ("s", stream), ("c", commitSequence));
    return collective;
  }

  private async Task<long> _markerApplyAsync(Guid eventId, int model, string tenant) =>
    await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant, model_key) "
      + "VALUES (@e, 'H.Apply:M', NULL, true, now(), true, @t, @m) RETURNING apply_id",
      ("e", eventId), ("t", tenant), ("m", model));

  private PostgresArchiveConnection _database() =>
    new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null);

  private async Task<long> _applyAsync(Guid eventId, string entryKey, bool stamped, string tenant) =>
    await _scalarAsync<long>(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, through_id, completed, applied_at, stamped, tenant) "
      + "VALUES (@e, @k, NULL, true, now(), @s, @t) RETURNING apply_id",
      ("e", eventId), ("k", entryKey), ("s", stamped), ("t", tenant));

  private Task _stampAsync(int model, Guid row, Guid life, long applyId, Guid? anchor, long? anchorCommitSequence) =>
    _executeAsync(
      "INSERT INTO wh_collective_stamps (model_key, row_id, life_id, apply_id, anchor_event_id, anchor_commit_sequence) "
      + "VALUES (@m, @r, @l, @a, @anchor, @acs)",
      ("m", model), ("r", row), ("l", life), ("a", applyId),
      ("anchor", (object?)anchor ?? DBNull.Value), ("acs", (object?)anchorCommitSequence ?? DBNull.Value));

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.Add(value is DBNull ? _nullOf(name) : new NpgsqlParameter(name, value));
    }
    await command.ExecuteNonQueryAsync();
  }

  // A null bound with the type of the column it fills: the anchor's commit sequence, or the anchor itself.
  private static NpgsqlParameter _nullOf(string name) =>
    new(name, name == "acs" ? NpgsqlTypes.NpgsqlDbType.Bigint : NpgsqlTypes.NpgsqlDbType.Uuid) { Value = DBNull.Value };

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    return (T)(await command.ExecuteScalarAsync())!;
  }
}
