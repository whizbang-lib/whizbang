// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3416: an event placed by verification has its place, so a cut of its stream waits only for what its epoch needs (closed,
/// sealed, no refold queued), never for a position nothing asks for. The cut carries it into the removed row of its verified
/// epoch, so the epoch's digest is the same before and after, and a restore puts the placement back. A stream held for a
/// position is due again as soon as the event is placed, and the upgrade makes those already held due.
/// </summary>
/// <remarks>
/// The lane is <see cref="_subsetLaneAsync"/>'s: epoch width 10, epochs 0 to 2 closed, each held event alone on its stream and
/// verified into epoch 2, [20, 30). The origin is audited here and the cut gate is on, except where a test says otherwise.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1965_AVerifiedPlacementIsCarriedIntoItsEpoch.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1966_ACutTakesAVerifiedPlacementAsItsPlace.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1967_APlacementReleasesTheStreamsHeldForIt.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
public partial class VerifiedPlacementSqlTests {
  private const string AWAITING_SEAL = "awaiting_seal";
  private const string ARCHIVED = "archived";

  /// <summary>The migrations of #3416, oldest first.</summary>
  private static readonly string[] _cutMigrations = [
    "1965_AVerifiedPlacementIsCarriedIntoItsEpoch",
    "1966_ACutTakesAVerifiedPlacementAsItsPlace",
    "1967_APlacementReleasesTheStreamsHeldForIt",
  ];

  // ── the cut and its epoch ─────────────────────────────

  [Test]
  public async Task Archive_OfAnEventPlacedInASealedEpoch_IsCut_AndTheEpochsDigestStaysAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var before = await _answersAsync(conn, origin);

    var status = await _archiveStreamOfAsync(conn, ids[0]);

    await Assert.That(status).IsEqualTo(ARCHIVED).Because("the event's place is proven and its epoch is closed and sealed");
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before)
      .Because("the closed epoch, the window over it and the whole lane count the event exactly as before the cut");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue()
      .Because("the sealed epoch's stored fold is what a refold of it gives");
    var (lo, hi, n) = await _foldOfAsync(conn, ids[0]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo($"2:{n}:{lo}:{hi}:20-29")
      .Because("its part sits in its verified epoch's removed row, which says only that it sat in the epoch; none is at epoch -1");
    await Assert.That(await _placedOfAsync(conn, ids[0])).IsEqualTo(0L).Because("no placement is left for an event the store does not hold");
    await Assert.That(await _waitingForAPositionAsync(conn, origin)).IsEqualTo(0L).Because("a carried event with its place waits for no position");
    await Assert.That(await _askedAsync(conn)).DoesNotContain(ids[0]).Because("and the walk does not ask for it");
    await Assert.That(await _textAsync(conn, $"SELECT shape FROM wh_check_removed_row_group('{origin}', '{TENANT}', '{TYPE}', NOW())")).IsEqualTo("none")
      .Because("the removed rows are exactly what the buckets carried");
  }

  [Test]
  public async Task Truncate_OfAPrefixHoldingAPlacedEvent_KeepsTheEpochsDigest_AndTheRestOfTheStreamAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var stream = await _streamOfAsync(conn, ids[0]);
    var kept = await _insertAsync(conn, origin, stream, TYPE, 2, position: 25);
    await _foldStreamAsync(conn, stream);
    var before = await _answersAsync(conn, origin);

    var status = await _textAsync(conn, $"SELECT truncate_status FROM wh_truncate_stream_prefix('{stream}', 1, FALSE)");

    await Assert.That(status).IsEqualTo("truncated");
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before);
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue();
    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_event_store WHERE event_id = '{kept}'")).IsEqualTo(1L);
  }

  [Test]
  public async Task Purge_OfAStreamHoldingAPlacedEvent_KeepsTheEpochsDigestAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var stream = await _streamOfAsync(conn, ids[0]);
    var before = await _answersAsync(conn, origin);

    await _execAsync(conn, $"SELECT count(*) FROM wh_purge_streams(ARRAY['{stream}'::uuid], false, gen_random_uuid(), 0, 'test', 'test')");

    await Assert.That(await _scalarAsync(conn, $"SELECT count(*) FROM wh_event_store WHERE event_id = '{ids[0]}'")).IsEqualTo(0L);
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before)
      .Because("a purge never waits for the seal, so the cut itself must carry the event into its verified epoch");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue();
  }

  [Test]
  public async Task Restore_OfAnArchivedPlacedEvent_PutsItsPlacementBack_AndCountsItOnceAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 2);
    var stream = await _streamOfAsync(conn, ids[0]);
    var before = await _answersAsync(conn, origin);
    var placement = await _placementOfAsync(conn, ids[0]);
    _ = await _archiveStreamOfAsync(conn, ids[0]);

    var restored = await _textAsync(conn, $"SELECT restore_status FROM wh_restore_archived_stream('{stream}')");

    await Assert.That(restored).IsEqualTo("restored");
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before)
      .Because("the restored event is counted once, in the epoch it was verified into");
    await Assert.That(await _foldIsFreshAsync(conn, origin, 2)).IsTrue();
    await Assert.That(await _placementOfAsync(conn, ids[0])).IsEqualTo(placement)
      .Because("the proof still holds for the same event, so its placement returns whole: epoch, width, reason, when and by which ask");
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo("").Because("the removed row gives the event back");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_unplaced_carried_events")).IsEqualTo(0L);
    await Assert.That(await _heldAnswerAsync(conn, origin)).IsEqualTo(await _heldFoldOfTheRowsAsync(conn, origin))
      .Because("the held totals leave a placed event out, as before the cut");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED).Because("it can be cut again, as before");
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before);
  }

  [Test]
  public async Task Restore_OfAnEventPlacedOnlyAfterItsCut_GivesItsPartBack_AndMakesNoPlacementAsync() {
    await using var conn = await _openAsync();
    var (origin, _, carried) = await _carriedLaneAsync(conn, 1, 0);
    var shortEpoch = await _windowAsync(conn, origin, 20, 30);
    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, carried[0]), maxPairs: 100_000);
    var stream = await _textAsync(conn, $"SELECT stream_id::text FROM wh_unplaced_carried_events WHERE event_id = '{carried[0]}'");

    await _execAsync(conn, $"SELECT * FROM wh_restore_archived_stream('{stream}')");

    await Assert.That(await _windowAsync(conn, origin, 20, 30)).IsEqualTo(shortEpoch);
    await Assert.That(await _placedOfAsync(conn, carried[0])).IsEqualTo(0L)
      .Because("only an event that was placed while it was held gets that placement back; this one is asked for again (1574)");
  }

  [Test]
  public async Task ACutWithTheGateOff_OfAnEventPlacedUnderAnotherEpochWidth_CarriesItUnplacedAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    await _execAsync(conn, "UPDATE wh_verified_placements SET epoch_width = 7");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL)
      .Because("a placement counts only under the width it was verified at: under another the event has no place");
    await Assert.That(await _heldForPositionOfAsync(conn, ids[0])).IsEqualTo(origin.ToString());
    await _settingAsync(conn, "integrity_cut_waits_for_seal", "false", "boolean");

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);

    await Assert.That(await _carriedUnplacedOfAsync(conn, ids[0])).IsEqualTo(1L).Because("it is asked for and placed once its position is known");
    var (lo, hi, n) = await _foldOfAsync(conn, ids[0]);
    await Assert.That(await _removedRowsAsync(conn, origin)).IsEqualTo($"-1:{n}:{lo}:{hi}:---");
  }

  [Test]
  public async Task ACutOfAPlacedEvent_AStaleCarriedRecordSaysIsUnplaced_RecordsWhereItSitsAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var stream = await _streamOfAsync(conn, ids[0]);
    var before = await _answersAsync(conn, origin);
    // A restore that folds a short bucket back in keeps its events' carried records (1321).
    await _execAsync(conn, $"""
      INSERT INTO wh_unplaced_carried_events (event_id, digest_id, origin_service_id, scope_tenant, event_type, stream_id, created_at, carried_at)
      VALUES ('{ids[0]}', '{ids[0]}', '{origin}', '{TENANT}', '{TYPE}', '{stream}', NOW(), NOW())
      """);

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);

    await Assert.That(await _carriedPlacedInEpochTwoAsync(conn, ids[0])).IsEqualTo(1L)
      .Because("the record names where the removal sits now, so nothing looks for it at epoch -1");
    await _execAsync(conn, $"SELECT * FROM wh_restore_archived_stream('{stream}')");
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before);
  }

  // ── the gate ─────────────────────────────

  [Test]
  public async Task Archive_OfAReceivedEventWithNoPositionAndNoPlacement_StillWaits_AloneOrBesideAPlacedOneAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _subsetLaneAsync(conn, 2);
    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, ids[0]), maxPairs: 100_000);
    await _auditedAsync(conn, origin, sealedThrough: 30);
    var beside = await _insertAsync(conn, origin, await _streamOfAsync(conn, ids[0]), TYPE, 2, position: null);

    await Assert.That(await _archiveStreamOfAsync(conn, ids[1])).IsEqualTo(AWAITING_SEAL)
      .Because("its origin answered it unknown to the bound, and nothing placed it: a cut would leave its epoch short for good");
    await Assert.That(await _heldForPositionOfAsync(conn, ids[1])).IsEqualTo(origin.ToString());
    await Assert.That(await _archiveStreamOfAsync(conn, beside)).IsEqualTo(AWAITING_SEAL)
      .Because("one event of the stream is placed, the other is not");
    await Assert.That(await _heldForPositionOfAsync(conn, beside)).IsEqualTo(origin.ToString());
    await _execAsync(conn, $"DELETE FROM wh_event_store WHERE event_id = '{beside}'");
    await Assert.That(await _heldForPositionOfAsync(conn, ids[0])).IsEqualTo("").Because("a placed event waits for no position");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);
  }

  [Test]
  public async Task Archive_OfAPlacedEvent_WhoseEpochIsStillOpen_WaitsForItToCloseAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    await _execAsync(conn, "UPDATE wh_verified_placements SET epoch_id = 3");

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL).Because("epoch 3 is not closed yet");

    await _execAsync(conn, "DELETE FROM wh_digest_epoch_frontiers");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL).Because("nothing of the lane is closed");
    await Assert.That(origin).IsNotEqualTo(Guid.Empty);
  }

  [Test]
  public async Task Archive_OfAPlacedEvent_WaitsUntilTheSealIsPastItsWholeEpoch_AndIsDueOnceItIsAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1, sealedThrough: 29);
    var stream = await _streamOfAsync(conn, ids[0]);
    await _dueAtAsync(conn, stream, _now.AddDays(1));

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL)
      .Because("where in the epoch the event sits is unknown, so the seal must be past the whole of it");
    await _execAsync(conn, $"SELECT wh_record_cut_awaiting_seal('{stream}', 'archive', NULL, '{_now:O}')");
    await Assert.That(await _textAsync(conn,
        $"SELECT origin_service_id || ':' || held_through || ':' || COALESCE(position_origin_service_id::text, '-') FROM wh_integrity_cuts_awaiting_seal WHERE stream_id = '{stream}'"))
      .IsEqualTo($"{origin}:29:-").Because("the seal holds it, at its epoch's last position; no position does");
    await _execAsync(conn, $"SELECT wh_release_cuts_held_by_seal('{origin}', 29)");
    await Assert.That(await _dueAsync(conn, stream)).IsEqualTo(_now.AddDays(1));
    await _execAsync(conn, $"UPDATE wh_integrity_seals SET sealed_through = 30; SELECT wh_release_cuts_held_by_seal('{origin}', 30)");

    await Assert.That(await _dueAsync(conn, stream)).IsEqualTo(_now).Because("a seal past the epoch releases it");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);
  }

  [Test]
  public async Task Archive_OfAPlacedEvent_FromAnOriginNothingAuditsAnyMore_WaitsForItsEpochToClose_NotForTheSealAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1, sealedThrough: 0);
    await _execAsync(conn, $"DELETE FROM wh_integrity_known_origins; UPDATE wh_digest_epoch_frontiers SET closed_through_epoch = 1 WHERE origin_service_id = '{origin}'");

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL)
      .Because("as a positioned event does, it waits until its lane's frontier has passed its epoch");

    await _execAsync(conn, $"UPDATE wh_digest_epoch_frontiers SET closed_through_epoch = 2 WHERE origin_service_id = '{origin}'");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED)
      .Because("a seal nothing audits never advances, so it holds nothing (560)");
  }

  [Test]
  public async Task Archive_OfAPlacedEvent_WhoseEpochsRefoldIsQueued_WaitsForTheQueueAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    await _execAsync(conn, $"INSERT INTO wh_sealed_epoch_refold_queue (origin_service_id, epoch_id, txid) VALUES ('{origin}', 2, 1)");

    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL).Because("the epoch's stored fold is not trusted yet");

    await _execAsync(conn, "DELETE FROM wh_sealed_epoch_refold_queue");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);
  }

  [Test]
  public async Task Archive_OfAnEventThatLostItsPlacement_WaitsAgainAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    await _execAsync(conn, $"UPDATE wh_event_store SET version = 5 WHERE event_id = '{ids[0]}'");

    await Assert.That(await _placedOfAsync(conn, ids[0])).IsEqualTo(0L).Because("a held event that changes loses its placement");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL);
    await Assert.That(await _heldForPositionOfAsync(conn, ids[0])).IsEqualTo(origin.ToString());
  }

  // ── a held stream becomes due ─────────────────────────────

  [Test]
  public async Task APlacement_MakesTheStreamHeldForItDue_AndLeavesTheOthersAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _subsetLaneAsync(conn, 3);
    await _auditedAsync(conn, origin, sealedThrough: 30);
    var streams = new List<Guid>();
    foreach (var id in ids) {
      streams.Add(await _streamOfAsync(conn, id));
      await _dueAtAsync(conn, streams[^1], _now.AddDays(1));
    }
    await _execAsync(conn, $"SELECT wh_record_cut_awaiting_seal(s, 'archive', NULL, '{_now:O}') FROM unnest(ARRAY['{streams[0]}', '{streams[1]}']::uuid[]) s");

    _ = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, ids[0], ids[2]), maxPairs: 100_000);

    await Assert.That(await _dueAsync(conn, streams[0])).IsEqualTo(_now).Because("what held it is settled: the next run retries it");
    await Assert.That(await _dueAsync(conn, streams[1])).IsEqualTo(_now.AddDays(1)).Because("its event is still unplaced");
    await Assert.That(await _dueAsync(conn, streams[2])).IsEqualTo(_now.AddDays(1)).Because("no cut of it was held");
  }

  [Test]
  public async Task AStreamHeldBeforeTheUpgrade_IsDueAfterIt_WithNoOperator_AndIsCutAsync() {
    await using var conn = await _openAsync();
    foreach (var migration in _cutMigrations.Reverse()) {
      await _execAsync(conn, _migrationScript($"MigrationReversals.{migration}.down.sql"));
    }
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var stream = await _streamOfAsync(conn, ids[0]);
    await _dueAtAsync(conn, stream, _now.AddDays(1));
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(AWAITING_SEAL)
      .Because("the release before held it for a position nothing asks for");
    await _execAsync(conn, $"SELECT wh_record_cut_awaiting_seal('{stream}', 'archive', NULL, '{_now:O}')");
    var before = await _answersAsync(conn, origin);

    foreach (var migration in _cutMigrations) {
      await _execAsync(conn, _migrationScript($"Migrations.{migration}.sql"));
    }

    await Assert.That(await _dueAsync(conn, stream)).IsEqualTo(_now).Because("the upgrade makes the held stream due at once");
    await Assert.That(await _archiveStreamOfAsync(conn, ids[0])).IsEqualTo(ARCHIVED);
    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before);
  }

  [Test]
  public async Task TheReverse_OfAStreamCutWithItsPlacement_LeavesItsEpochWhole_AndARestoreHoldsTheEventAgainAsync() {
    await using var conn = await _openAsync();
    var (origin, ids) = await _placedInEpochTwoAsync(conn, 1);
    var stream = await _streamOfAsync(conn, ids[0]);
    var (_, _, counted) = await _windowAsync(conn, origin, 20, 30);
    var before = await _answersAsync(conn, origin);
    _ = await _archiveStreamOfAsync(conn, ids[0]);

    foreach (var migration in _cutMigrations.Reverse()) {
      await _execAsync(conn, _migrationScript($"MigrationReversals.{migration}.down.sql"));
    }

    await Assert.That(await _answersAsync(conn, origin)).IsEqualTo(before);
    await _execAsync(conn, $"SELECT * FROM wh_restore_archived_stream('{stream}')");
    await Assert.That((await _windowAsync(conn, origin, 20, 30)).Count).IsEqualTo(counted - 1)
      .Because("the release before gives the part back to no placement: the event is held and verified again");
    await Assert.That(await _unwindowedCountAsync(conn, origin)).IsEqualTo(await _eligibleCountAsync(conn, origin)).Because("and counted once");
  }

  // ===== shapes =====

  /// <summary><see cref="_subsetLaneAsync"/>'s lane with every held event verified into epoch 2, its origin audited here.</summary>
  private static async Task<(Guid Origin, Guid[] Placed)> _placedInEpochTwoAsync(NpgsqlConnection conn, int events, long sealedThrough = 30) {
    var (origin, ids) = await _subsetLaneAsync(conn, events);
    var (outcome, placed, _, _) = await _placeSubsetBoundedAsync(conn, origin, await _originEpochWithAsync(conn, origin, ids), maxPairs: 100_000);
    if (outcome != "placed" || placed != events) {
      throw new InvalidOperationException($"the setup placed {placed} of {events} events: {outcome}");
    }
    await _auditedAsync(conn, origin, sealedThrough);
    return (origin, ids);
  }

  /// <summary>An origin this service audits (known, with a request address), sealed here to a position, and the cut gate on.</summary>
  private static async Task _auditedAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) {
    await _execAsync(conn, $"""
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES ('{origin}', {sealedThrough}, NOW());
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES ('{origin}', 'origin-svc', 'origin.requests', NOW());
      """);
    await _settingAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");
  }

  private static Task _settingAsync(NpgsqlConnection conn, string key, string value, string type) => _execAsync(conn, $"""
    INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('{key}', '{value}', '{type}', 'test')
    ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
    """);

  private static async Task<Guid> _streamOfAsync(NpgsqlConnection conn, Guid eventId) =>
    Guid.Parse(await _textAsync(conn, $"SELECT stream_id::text FROM wh_event_store WHERE event_id = '{eventId}'"));

  private static async Task<string> _archiveStreamOfAsync(NpgsqlConnection conn, Guid eventId) =>
    await _textAsync(conn, $"SELECT archive_status FROM wh_archive_stream('{await _streamOfAsync(conn, eventId)}'::uuid, NULL, 'test://archive')");

  /// <summary>The origin whose position a cut of the event's stream waits on, or empty.</summary>
  private static async Task<string> _heldForPositionOfAsync(NpgsqlConnection conn, Guid eventId) =>
    await _textAsync(conn, $"SELECT COALESCE(_wh_cut_position_holder('{await _streamOfAsync(conn, eventId)}', NULL)::text, '')");

  /// <summary>What the lane answers wherever the event could count: epoch 2's stored fold, the window over it, the whole lane.</summary>
  private static async Task<string> _answersAsync(NpgsqlConnection conn, Guid origin) {
    var stored = await _textAsync(conn,
      $"SELECT COALESCE(string_agg(event_type || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ',' ORDER BY event_type), '') FROM wh_digest_epochs WHERE origin_service_id = '{origin}' AND epoch_id = 2");
    return $"{stored} | {await _windowAsync(conn, origin, 20, 30)} | {await _wholeAnswerAsync(conn, origin)}";
  }

  private static Task<string> _placementOfAsync(NpgsqlConnection conn, Guid eventId) => _textAsync(conn,
    $"SELECT COALESCE(string_agg(p::text, ','), '') FROM wh_verified_placements p WHERE p.event_id = '{eventId}'");

  private static Task<long> _waitingForAPositionAsync(NpgsqlConnection conn, Guid origin) =>
    _scalarAsync(conn, $"SELECT COALESCE(SUM(unfilled), 0) FROM wh_origin_positions_unfilled() WHERE origin_service_id = '{origin}'");

  private static async Task<IReadOnlyList<Guid>> _askedAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(array_agg(e), '{}'::uuid[]) FROM wh_origin_position_ask(100, INTERVAL '1 minute', NOW() + INTERVAL '90 days', INTERVAL '1 day', 1000) a, unnest(a.event_ids) e";
    return (Guid[])(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The stream's ledger row, sealed, its disposition due at <paramref name="due"/>.</summary>
  private static Task _dueAtAsync(NpgsqlConnection conn, Guid stream, DateTimeOffset due) => _execAsync(conn, $"""
    INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state, sealed_at, disposition_due_at)
    VALUES ('{stream}', 'SagaItem', '{_now:O}', '{_now:O}', 1, 'Sealed', '{_now:O}', '{due:O}')
    ON CONFLICT (stream_id) DO UPDATE SET state = 'Sealed', sealed_at = EXCLUDED.sealed_at, disposition_due_at = EXCLUDED.disposition_due_at
    """);

  private static async Task<DateTimeOffset> _dueAsync(NpgsqlConnection conn, Guid stream) => DateTimeOffset.Parse(
    await _textAsync(conn, $"SELECT to_char(disposition_due_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM wh_stream_lifecycle WHERE stream_id = '{stream}'"),
    CultureInfo.InvariantCulture);

  private static string _migrationScript(string resource) {
    using var stream = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres." + resource) ?? throw new InvalidOperationException($"{resource} is embedded");
    using var reader = new StreamReader(stream);
    return Whizbang.Data.Postgres.MigrationConstants.Apply(reader.ReadToEnd().Replace("__SCHEMA__", "public", StringComparison.Ordinal));
  }
}
