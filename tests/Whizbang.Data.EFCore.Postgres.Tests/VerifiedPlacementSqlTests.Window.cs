// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3014: a seal never passes an event nobody positioned, placed or excluded (owner's decision 2A). An audit window that
/// matches only with events held without the origin's position counted in (#2102) is proof that they belong in it, and
/// when the window is one epoch of the lane, that is the proof verified placement records: the epoch's fold here with them
/// placed equals the origin's digest of the epoch. <c>wh_verified_placement_place_window</c> records it, all or nothing,
/// for held events the origin answered unknown to the bound; anything less places nothing and the window stays unsealed.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1220_AnEventHeldWithoutAPositionIsPlacedByTheWindowItCompletes.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-seal-never-passes-an-event-nobody-settled</docs>
public partial class VerifiedPlacementSqlTests {
  /// <summary>A lane whose only held event sits between positioned neighbours at 21 and 24, its epochs 0 to 2 closed.</summary>
  private sealed record WindowLane(Guid Origin, Guid Stream, Guid Held);

  private static async Task<WindowLane> _windowLaneAsync(NpgsqlConnection conn, int answers = BOUND) {
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    _ = await _insertAsync(conn, origin, stream, TYPE, 1, position: 21);
    var held = await _insertAsync(conn, origin, stream, TYPE, 2, position: null);
    _ = await _insertAsync(conn, origin, stream, TYPE, 3, position: 24);
    await _unknownAsync(conn, held, answers);
    var filler = TrackedGuid.New().Value;
    var version = 1;
    foreach (var position in new long[] { 1, 2, 12, 31 }) {
      _ = await _insertAsync(conn, origin, filler, TYPE, version++, position);
    }
    await _foldStreamAsync(conn, stream);
    await _foldStreamAsync(conn, filler);
    await _execAsync(conn, "SELECT close_digest_epochs(NOW(), 3600, 100)");
    return new WindowLane(origin, stream, held);
  }

  /// <summary>What the origin answers for the window: this service's fold of it with the held events in it.</summary>
  private static async Task<(long Lo, long Hi, int Count)> _originWindowAsync(NpgsqlConnection conn, Guid origin, long since, long until,
      params Guid[] held) {
    var (lo, hi, count) = await _windowAsync(conn, origin, since, until);
    foreach (var id in held) {
      lo ^= await _scalarAsync(conn, $"SELECT _wh_digest_lane('{id}', 0)");
      hi ^= await _scalarAsync(conn, $"SELECT _wh_digest_lane('{id}', 1)");
      count++;
    }
    return (lo, hi, count);
  }

  private static async Task<int> _placeWindowAsync(NpgsqlConnection conn, Guid origin, long since, long until, long lo, long hi, int count) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_verified_placement_place_window(@o, @since, @until, @te, @ty, @lo, @hi, @n, @bound, 0, @now)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue(nameof(since), since);
    cmd.Parameters.AddWithValue(nameof(until), until);
    cmd.Parameters.AddWithValue("te", new[] { TENANT });
    cmd.Parameters.AddWithValue("ty", new[] { TYPE });
    cmd.Parameters.AddWithValue(nameof(lo), new[] { lo });
    cmd.Parameters.AddWithValue(nameof(hi), new[] { hi });
    cmd.Parameters.AddWithValue("n", new[] { count });
    cmd.Parameters.AddWithValue("bound", BOUND);
    cmd.Parameters.AddWithValue("now", _now);
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  [Test]
  public async Task PlaceWindow_HeldEventsCompletingOneEpoch_ArePlacedThere_AndTheWindowFoldsTheOriginsDigestAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn);
    var (lo, hi, count) = await _originWindowAsync(conn, lane.Origin, 20, 30, lane.Held);
    var sealedBefore = await _sealedCountAsync(conn, lane.Origin, 2);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 20, 30, lo, hi, count)).IsEqualTo(1);

    await Assert.That(await _scalarAsync(conn,
        $"SELECT count(*) FROM wh_verified_placements WHERE event_id = '{lane.Held}' AND epoch_id = 2 AND epoch_width = 10 AND reason <> ''"))
      .IsEqualTo(1L).Because("the placement is recorded in the epoch the window is, with its reason");
    await Assert.That(await _windowAsync(conn, lane.Origin, 20, 30)).IsEqualTo((lo, hi, count))
      .Because("the window now folds exactly what the origin answered, so the audit seals it on its own evidence");
    await Assert.That(await _sealedCountAsync(conn, lane.Origin, 2)).IsEqualTo(sealedBefore + 1)
      .Because("the sealed epoch refolded at commit and counts the placed event");
    await Assert.That(await _foldIsFreshAsync(conn, lane.Origin, 2)).IsTrue();
    await Assert.That(await _heldCountAsync(conn, lane.Origin)).IsEqualTo(0L)
      .Because("a placed event leaves the held totals, so no window counts it twice");
  }

  [Test]
  public async Task PlaceWindow_AWindowWiderThanOneEpoch_PlacesNothingAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn);
    var (lo, hi, count) = await _originWindowAsync(conn, lane.Origin, 10, 30, lane.Held);
    var before = await _snapshotAsync(conn, lane.Origin);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 10, 30, lo, hi, count)).IsEqualTo(0)
      .Because("a placement names one epoch; the audit narrows toward it first");
    await Assert.That(await _snapshotAsync(conn, lane.Origin)).IsEqualTo(before);
  }

  [Test]
  public async Task PlaceWindow_AnOriginDigestTheHeldEventsDoNotComplete_PlacesNothingAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn);
    var (lo, hi, count) = await _originWindowAsync(conn, lane.Origin, 20, 30, lane.Held);
    var before = await _snapshotAsync(conn, lane.Origin);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 20, 30, lo ^ 7, hi, count)).IsEqualTo(0)
      .Because("the window's fold here with them placed must equal the origin's exactly");
    await Assert.That(await _snapshotAsync(conn, lane.Origin)).IsEqualTo(before);
  }

  [Test]
  public async Task PlaceWindow_AHeldEventTheOriginMayStillPosition_PlacesNothingAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn, answers: BOUND - 1);
    var (lo, hi, count) = await _originWindowAsync(conn, lane.Origin, 20, 30, lane.Held);
    var before = await _snapshotAsync(conn, lane.Origin);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 20, 30, lo, hi, count)).IsEqualTo(0)
      .Because("the origin-position fill can still give it its real position, which a placement would stop it asking for");
    await Assert.That(await _snapshotAsync(conn, lane.Origin)).IsEqualTo(before);
  }

  [Test]
  public async Task PlaceWindow_ASecondHeldEventOfTheType_MakesTheWindowsProofTooSmall_AndPlacesNothingAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn);
    var (lo, hi, count) = await _originWindowAsync(conn, lane.Origin, 20, 30, lane.Held);
    var other = await _insertAsync(conn, lane.Origin, TrackedGuid.New().Value, TYPE, 1, position: null);
    await _unknownAsync(conn, other, BOUND);
    var before = await _snapshotAsync(conn, lane.Origin);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 20, 30, lo, hi, count)).IsEqualTo(0)
      .Because("every held event of the type is placed or none: the origin's digest proves the set, not a part of it");
    await Assert.That(await _snapshotAsync(conn, lane.Origin)).IsEqualTo(before);
  }

  [Test]
  public async Task PlaceWindow_ABucketNoEventIsHeldIn_PlacesNothingAsync() {
    await using var conn = await _openAsync();
    var lane = await _windowLaneAsync(conn);
    var (lo, hi, count) = await _windowAsync(conn, lane.Origin, 0, 10);

    await Assert.That(await _placeWindowAsync(conn, lane.Origin, 0, 10, lo, hi, count)).IsEqualTo(0)
      .Because("nothing held belongs in a window the placed fold already matches");
  }
}
