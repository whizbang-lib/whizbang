// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3396: the backfill reads the cursors a page at a time from a place the store keeps, so a cycle that stops loses no
/// progress, and a finished backfill is never read again until the purging types it covers change.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1970_ThePurgeMarkerBackfillKeepsItsPlace.sql</code-under-test>
public partial class PurgeMarkerBackfillSqlTests {
  [Test]
  public async Task Page_MarksOnlyAProvenPurge_AndCountsTheOtherMissingRowsAsync() {
    await using var conn = await _openAsync();
    await _arrangeTableAsync(conn);
    var (purged, last) = await _cursorOnAsync(conn, PURGING_TYPE);
    _ = await _cursorOnAsync(conn, CONDITIONAL_TYPE);
    _ = await _cursorOnAsync(conn, CREATED_TYPE);
    var (live, _) = await _cursorOnAsync(conn, PURGING_TYPE);
    await _rowAsync(conn, live);
    var (operatorPurged, _) = await _cursorOnAsync(conn, PURGING_TYPE);
    await _markAsync(conn, operatorPurged, "*", null);
    var (pending, pendingEvent) = await _cursorOnAsync(conn, PURGING_TYPE);
    await _executeAsync(conn,
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, status, attempts, created_at) "
      + "VALUES (@w, @s, @p, @e, 0, 0, NOW())",
      ("w", (Guid)TrackedGuid.New()), ("s", pending), ("p", PERSPECTIVE), ("e", pendingEvent));
    _ = await _cursorOnAsync(conn, PURGING_TYPE, "Shop.Carts+UnregisteredView");

    var page = await _store().BackfillPageAsync(_purging, 5000);

    await Assert.That(page).IsEqualTo(new PurgeMarkerBackfillPage(Marked: 1, LeftUnmarked: 2, Finished: true))
      .Because("only the conditional purge and the row never created are missing rows nothing proves were purged");
    await Assert.That(await _markerEventAsync(conn, purged, PERSPECTIVE)).IsEqualTo(last);
    await Assert.That(await _countAsync(conn, "wh_stream_purge_markers", live)).IsEqualTo(0L);
    await Assert.That(await _countAsync(conn, "wh_stream_purge_markers", pending)).IsEqualTo(0L);
  }

  [Test]
  public async Task Page_GoesOnFromTheLastCursorRead_WhicheverProcessAsksAsync() {
    await using var conn = await _openAsync();
    await _arrangeTableAsync(conn);
    for (var i = 0; i < 2; i++) {
      _ = await _cursorOnAsync(conn, PURGING_TYPE);
      _ = await _cursorOnAsync(conn, CREATED_TYPE);
    }

    List<PurgeMarkerBackfillPage> pages = [];
    for (var i = 0; i < 4; i++) {
      // A store of its own for each page, as a restarted process has.
      pages.Add(await _store().BackfillPageAsync(_purging, 2));
    }

    await Assert.That(pages).IsEquivalentTo([
      new PurgeMarkerBackfillPage(1, 0, Finished: false),
      new PurgeMarkerBackfillPage(1, 0, Finished: false),
      new PurgeMarkerBackfillPage(0, 2, Finished: true),
      new PurgeMarkerBackfillPage(0, 0, Finished: true),
    ]).Because("each page reads two cursors after the last, the one that finds no more states the whole count, and later ones read none");
  }

  [Test]
  public async Task Page_WhenThePurgingTypesChange_StartsAgainAsync() {
    await using var conn = await _openAsync();
    await _arrangeTableAsync(conn);
    var (stream, _) = await _cursorOnAsync(conn, CREATED_TYPE);
    var first = await _store().BackfillPageAsync(_purging, 5000);

    var changed = await _store().BackfillPageAsync([.. _purging, (PERSPECTIVE, CREATED_TYPE)], 5000);

    await Assert.That(first).IsEqualTo(new PurgeMarkerBackfillPage(0, 1, Finished: true));
    await Assert.That(changed).IsEqualTo(new PurgeMarkerBackfillPage(1, 0, Finished: true))
      .Because("a type that can only purge now proves a purge the finished backfill could not");
    await Assert.That(await _countAsync(conn, "wh_stream_purge_markers", stream)).IsEqualTo(1L);
  }

  [Test]
  public async Task Page_APerspectiveTwoTablesName_IsNeverMarkedAsync() {
    await using var conn = await _openAsync();
    await _arrangeTableAsync(conn);
    await _executeAsync(conn,
      "INSERT INTO wh_perspective_registry (id, clr_type_name, table_name, schema_json, schema_hash, service_name, perspective_names, created_at, updated_at) "
      + "VALUES (@id, 'Shop.Other', 'wh_per_backfill_other', '{}'::jsonb, 'h', @svc, ARRAY[@p], NOW(), NOW())",
      ("id", (Guid)TrackedGuid.New()), ("p", PERSPECTIVE), ("svc", SERVICE));
    var (stream, _) = await _cursorOnAsync(conn, PURGING_TYPE);

    var page = await _store().BackfillPageAsync(_purging, 5000);

    await Assert.That(page.Marked).IsEqualTo(0).Because("a row missing from one table of two proves nothing");
    await Assert.That(page.LeftUnmarked).IsEqualTo(1L);
    await Assert.That(await _countAsync(conn, "wh_stream_purge_markers", stream)).IsEqualTo(0L);
  }

  /// <summary>
  /// The cost the issue is about: what a page reads follows the page, not the store. Every cursor here is one the backfill
  /// must look at: its row is missing and its last event proves nothing.
  /// </summary>
  [Test]
  public async Task Page_OnALargeStore_ReadsItsPage_NotEveryCursorAsync() {
    const int cursors = 40_000;
    const int page = 500;
    await using var conn = await _openAsync();
    await _arrangeTableAsync(conn);
    await _executeAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at)
      SELECT md5('e' || g)::uuid, md5('s' || g)::uuid, md5('s' || g)::uuid, 'Cart', @t, 1, NOW() FROM generate_series(1, {cursors}) g;
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT md5('s' || g)::uuid, @p, md5('e' || g)::uuid, 2, NOW() FROM generate_series(1, {cursors}) g;
      ANALYZE wh_event_store; ANALYZE wh_perspective_cursors;
      """, ("t", CREATED_TYPE), ("p", PERSPECTIVE));

    await using var cmd = new NpgsqlCommand(
      $"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) SELECT * FROM wh_backfill_purge_markers_page(ARRAY['{PERSPECTIVE}'], ARRAY['{PURGING_TYPE}'], {page})", conn);
    using var plan = System.Text.Json.JsonDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
    var root = plan.RootElement[0].GetProperty("Plan");
    var buffers = root.GetProperty("Shared Hit Blocks").GetInt64() + root.GetProperty("Shared Read Blocks").GetInt64();

    await Assert.That(buffers).IsLessThan(page * 30L)
      .Because("a page probes its own cursors by index: a scan of the 40,000 would read far more");
  }

  [Test]
  public async Task Page_NullPurgingTypes_ThrowsAsync() =>
    await Assert.That(async () => await _store().BackfillPageAsync(null!, 1)).ThrowsExactly<ArgumentNullException>();
}
