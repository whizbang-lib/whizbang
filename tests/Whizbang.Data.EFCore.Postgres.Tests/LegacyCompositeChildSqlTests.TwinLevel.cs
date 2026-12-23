// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3264: an origin below the integrity level that sets a legacy twin aside (#3242) cannot place the siblings of a legacy
/// composite child the receiver also holds under the origin's own id, so its unknown answer about such a sibling says only
/// that it could not try. It is recorded as an unable answer, which the unknown-answer bound and its backoff do not count;
/// the twin's own legacy copy is answered unknown by every release, so its answer counts as before. The first time the
/// origin answers at the level that sets twins aside, every child under such a composite is asked again at once, and the
/// upgrade gives back, once, the answers an earlier release already counted for those siblings.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1571_AnOldOriginsUnknownBesideATwinDoesNotCount.sql</code-under-test>
public partial class LegacyCompositeChildSqlTests {
  private const string UPGRADE_1571 = "1571_AnOldOriginsUnknownBesideATwinDoesNotCount";

  [Test]
  public async Task AnUnknownBelowTheTwinLevel_IsUnableForTheSiblingsOfATwin_AndCountsForTheTwinAndElsewhereAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var twinned = await _twinnedCompositeAsync(conn, origin);
    var placed = await _legacyChildAsync(conn, origin, twinned.Composite, 3, twinned.Stream, sequence: 4_300, BODY);
    var lone = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    var current = await _storeAsync(conn, Guid.CreateVersion7(_currentAt), origin, twinned.Stream, 20, null, TENANT, OTHER_TYPE);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, escalated_at)
      VALUES ($1, $2, $3, 5, $3)
      """, twinned.First, origin, _now);
    Guid[] asked = [twinned.First, twinned.Duplicate, twinned.Last, placed, lone, current];

    var unable = await _listAsync(conn, "SELECT * FROM wh_origin_position_record_unable_twin_answers($1, $2, $3)", origin, asked, _now);
    var counted = await _listTextAsync(conn, """
      SELECT event_id::text || ':' || answers || '|' || unable_answers FROM wh_origin_position_unknown ORDER BY event_id
      """);
    var otherOrigin = await _listAsync(conn, "SELECT * FROM wh_origin_position_record_unable_twin_answers($1, $2, $3)",
      TrackedGuid.New().Value, asked, _now);
    await _excludeByRuleAsync(conn, twinned.Duplicate);
    var afterTheTwinIsExcluded = await _listAsync(conn, "SELECT * FROM wh_origin_position_record_unable_twin_answers($1, $2, $3)",
      origin, asked, _now);

    await Assert.That(unable).IsEquivalentTo([twinned.First, twinned.Last])
      .Because("only the twin's siblings held without a position are answers the earlier release could not give; the twin's "
               + "own copy, a placed sibling, a child with no twin and an event that is no legacy child are evidence as before");
    await Assert.That(counted).IsEquivalentTo([$"{twinned.First}:5|1", $"{twinned.Last}:0|1"])
      .Because("one more unable answer each: a counted answer is kept, and a new row counts none");
    await Assert.That(otherOrigin).IsEmpty().Because("only events held from the origin that answered");
    await Assert.That(afterTheTwinIsExcluded).IsEmpty()
      .Because("with the twin's copy excluded, the receiver's held set corresponds and any release can place the siblings");
  }

  [Test]
  public async Task AnOriginFirstAnsweringAtTheTwinLevel_AsksEveryChildBesideATwinAgainAtOnce_AndWakesItsWalk_OnceAsync() {
    await using var conn = await _openAsync();
    var (origin, fresh, older) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var twinned = await _twinnedCompositeAsync(conn, origin);
    var lone = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    var freshTwinned = await _twinnedCompositeAsync(conn, fresh, _legacyAt.AddMinutes(2));
    Guid[] waiting = [twinned.First, twinned.Duplicate, twinned.Last, lone, freshTwinned.First];
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers)
      SELECT es.event_id, es.origin_service_id, $2, 5 FROM wh_event_store es WHERE es.event_id = ANY($1)
      """, waiting, _now);
    await _parkAsync(conn, origin);

    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 1)", origin, _now);
    var dueAtTheNamesLevel = await _dueAsync(conn);
    await _parkAsync(conn, origin);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", origin, _now);
    // #3281: the answer records that the re-ask is due; the fill's cycle asks them, in bounded batches.
    _ = await _twinReaskAsync(conn, 100);
    var dueAtTheTwinLevel = await _dueAsync(conn);
    var woke = await _listAsync(conn, "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL AND parked_count IS NULL");
    await _executeAsync(conn, "UPDATE wh_origin_position_unknown SET recorded_at = $1", _now);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", origin, _now);
    _ = await _twinReaskAsync(conn, 100);
    var dueAgain = await _dueAsync(conn);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[], NULL, 2)", fresh, _now);
    _ = await _twinReaskAsync(conn, 100);
    var dueForAFirstAnswerAtTheTwinLevel = await _dueAsync(conn);
    await _executeAsync(conn, "SELECT wh_record_origin_answers_ids($1, $2, ARRAY[]::uuid[])", older, _now);
    var levels = await _listTextAsync(conn, $"""
      SELECT CASE origin_service_id WHEN '{origin}' THEN 'origin' WHEN '{fresh}' THEN 'fresh' ELSE 'older' END || ':' || integrity_level
      FROM wh_origin_answers_ids WHERE origin_service_id IN ('{origin}', '{fresh}', '{older}')
      """);

    await Assert.That(dueAtTheNamesLevel).IsEmpty()
      .Because("an answer at the level that names ids is no news for a twin's siblings: it cannot set the twin aside");
    await Assert.That(dueAtTheTwinLevel).IsEquivalentTo([twinned.First, twinned.Duplicate, twinned.Last])
      .Because("the first answer at the level that sets twins aside asks every child of a twinned composite again at once; "
               + "a child with no twin, and another origin's, keep their waits");
    await Assert.That(woke).IsEquivalentTo([origin]).Because("and the walk parked over them wakes");
    await Assert.That(dueAgain).IsEmpty().Because("only the first answer at that level: later ones find it recorded");
    await Assert.That(dueForAFirstAnswerAtTheTwinLevel).IsEquivalentTo([freshTwinned.First])
      .Because("an origin whose first answer of all is at that level is asked again at once too");
    await Assert.That(levels).IsEquivalentTo(["origin:2", "fresh:2", "older:1"])
      .Because("the highest level each origin answered at; a call without one is a release that names ids");
  }

  [Test]
  public async Task TheUpgrade_GivesBackTheAnswersCountedForATwinsSiblings_KeepsEveryOtherCount_AndAsksThemAtOnce_OnceAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var twinned = await _twinnedCompositeAsync(conn, origin);
    var lone = await _legacyChildAsync(conn, origin, Guid.CreateVersion7(_legacyAt.AddMinutes(1)), 0, TrackedGuid.New().Value,
      sequence: null, BODY);
    await _executeAsync(conn, """
      INSERT INTO wh_origin_position_unknown (event_id, origin_service_id, recorded_at, answers, unable_answers, escalated_at)
      VALUES ($1, $5, $6, 5, 0, $6), ($2, $5, $6, 5, 0, $6), ($3, $5, $6, 1, 2, NULL), ($4, $5, $6, 5, 0, $6)
      """, twinned.First, twinned.Duplicate, twinned.Last, lone, origin, _now);
    await _parkAsync(conn, origin);
    await _executeAsync(conn, "DELETE FROM wh_settings WHERE setting_key = 'legacy_twin_siblings_answers_given_back'");

    await _applyMigrationAsync(conn, UPGRADE_1571);
    var rows = await _unknownRowsAsync(conn);
    var woke = await _listAsync(conn, "SELECT origin_service_id FROM wh_origin_position_walk WHERE next_lap_at IS NULL AND parked_count IS NULL");
    var marker = await _listTextAsync(conn, "SELECT setting_value FROM wh_settings WHERE setting_key = 'legacy_twin_siblings_answers_given_back'");
    await _executeAsync(conn, "UPDATE wh_origin_position_unknown SET answers = 1, recorded_at = $2 WHERE event_id = $1", twinned.First, _now);
    await _applyMigrationAsync(conn, UPGRADE_1571);
    var again = await _unknownRowsAsync(conn);

    await Assert.That(rows).IsEquivalentTo([
      $"{twinned.First}:0|5|f|t", $"{twinned.Duplicate}:5|0|t|f", $"{twinned.Last}:0|3|f|t", $"{lone}:5|0|t|f"])
      .Because("a twin's sibling counts its answers as an earlier release's, its escalation is withdrawn and it is asked at "
               + "once; the twin's own copy and a child with no twin keep their counts");
    await Assert.That(woke).IsEquivalentTo([origin]);
    await Assert.That(marker).IsEquivalentTo(["2"]).Because("the marker says how many rows the upgrade gave back");
    await Assert.That(again).Contains($"{twinned.First}:1|5|f|f").Because("once: a re-run of the file finds its marker");
  }

  // ── fixture ──

  /// <summary>
  /// A composite whose three legacy children the receiver holds without a position, beside the origin's positioned copy
  /// of the middle one (its twin), all in one stream.
  /// </summary>
  private static async Task<(Guid Composite, Guid Stream, Guid First, Guid Duplicate, Guid Last)> _twinnedCompositeAsync(
      NpgsqlConnection conn, Guid origin, DateTimeOffset? at = null) {
    var composite = Guid.CreateVersion7(at ?? _legacyAt);
    var stream = TrackedGuid.New().Value;
    var first = await _legacyChildAsync(conn, origin, composite, 0, stream, sequence: null, BODY);
    var duplicate = await _legacyChildAsync(conn, origin, composite, 1, stream, sequence: null, RECEIVER_BODY);
    var last = await _legacyChildAsync(conn, origin, composite, 2, stream, sequence: null, BODY);
    _ = await _originChildAsync(conn, origin, composite, 1, stream, 4_200, TYPE);
    return (composite, stream, first, duplicate, last);
  }

  // A walk that ended its lap and waits a month: only a wake makes it walk now.
  private static Task _parkAsync(NpgsqlConnection conn, Guid origin) => _executeAsync(conn, """
    INSERT INTO wh_origin_position_walk (origin_service_id, next_lap_at, parked_lo, parked_hi, parked_count, updated_at)
    VALUES ($1, $2 + INTERVAL '30 days', 1, 2, 3, $2)
    ON CONFLICT (origin_service_id) DO UPDATE SET next_lap_at = EXCLUDED.next_lap_at, parked_lo = 1, parked_hi = 2, parked_count = 3
    """, origin, _now);

  private static Task<List<Guid>> _dueAsync(NpgsqlConnection conn) =>
    _listAsync(conn, "SELECT event_id FROM wh_origin_position_unknown WHERE recorded_at = '-infinity'");

  private static Task<List<string>> _unknownRowsAsync(NpgsqlConnection conn) => _listTextAsync(conn, """
    SELECT event_id::text || ':' || answers || '|' || unable_answers || '|' || (escalated_at IS NOT NULL)::text::char || '|'
           || (recorded_at = '-infinity')::text::char
    FROM wh_origin_position_unknown ORDER BY event_id
    """);
}
