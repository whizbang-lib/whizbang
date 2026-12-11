// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3035: the stored per-stream digest (<c>wh_stream_digests</c>) of a stream holding composite children placed by
/// correspondence (#2991) still folds the legacy ids they are held under, and is never rewritten. The paths that read it
/// (the table-level manifest an older peer asks for, and the stored-digest heal) name such a stream as a known difference,
/// explained by the recorded placements, when and only when the placements explain the whole difference. A child archived
/// after its placement is still known by its record, and every epoch refolded after the cut folds it under the origin's id;
/// a child excluded after its placement is removed from the origin's answer under the origin's id.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1240_APlacedChildArchivedStillFoldsUnderTheOriginsId.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1241_AChildExcludedAfterPlacementLeavesTheOriginsAnswerUnderTheOriginsId.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1242_AStoredDigestDifferingOnlyByPlacedChildrenIsKnown.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-stored-digest-differing-only-by-placed-children-is-known</docs>
[Category("Integration")]
[Category("Shard4")]
public class PlacedChildStoredDigestSqlTests : EFCoreTestBase {
  private const string TYPE = PlacedChildSql.TYPE;
  private static readonly DateTimeOffset _t0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

  // ── the stored digest is explained exactly ─────────────────────────

  [Test]
  public async Task TheStoredDigest_DiffersOnlyByThePlacedChildren_AndTheStoredCorrectionSaysExactlyThatAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);

    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);

    var stored = await _storedAsync(conn, s.Origin, s.Stream);
    await Assert.That(stored).IsEqualTo(await _foldOfAsync(conn, s.AsHeld))
      .Because("precondition: the stored digest folds each event under the id it is held under, and is never rewritten");
    var byStream = await _correctionAsync(conn, s.Origin, s.Stream, byStream: true);
    await Assert.That(stored.Xor(byStream)).IsEqualTo(await _foldOfAsync(conn, s.AsTheOriginHoldsIt))
      .Because("the correction turns each recorded child's four lanes from its legacy id into the origin's, count unchanged");
    var byType = await _correctionAsync(conn, s.Origin, Guid.Empty, byStream: false);
    await Assert.That(byType).IsEqualTo(byStream)
      .Because("by type, the stream corrections of the type roll up under the empty stream");
  }

  [Test]
  public async Task TheStoredDigestHeal_ProvesAStreamExplainedByItsPlacements_AndNeverOneWithAnotherDifferenceAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);
    var origin = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    var withAnotherEvent = await _foldOfAsync(conn, [.. s.AsTheOriginHoldsIt, TrackedGuid.New().Value]);
    var withoutAChild = await _foldOfAsync(conn, [.. s.AsTheOriginHoldsIt.Where(id => id != s.Origins[1])]);

    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, origin)).IsTrue()
      .Because("the stored digest differs from the origin's only by the recorded placements: a known difference, healed");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, Guid.Empty, origin)).IsFalse()
      .Because("a type lane is never a stream bucket of the stored whole-stream heal");
    await Assert.That(await _localMatchesAsync(conn, s.Origin, Guid.Empty, origin)).IsTrue()
      .Because("the type lane's stored roll-up is explained by the same placements");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, withAnotherEvent)).IsFalse()
      .Because("an event the placements do not explain is a difference, and is still reported");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, withoutAChild)).IsFalse()
      .Because("so is a placed child the origin no longer counts");
  }

  [Test]
  public async Task AStreamWithNoPlacement_IsHealedOnlyByItsOwnStoredDigest_AsBeforeAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);

    await Assert.That(await _correctionAsync(conn, s.Origin, s.Stream, byStream: true)).IsEqualTo(new Fold(0, 0, 0, 0, 0))
      .Because("nothing was placed with the origin's id, so nothing is corrected");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, await _foldOfAsync(conn, s.AsHeld))).IsTrue();
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, await _foldOfAsync(conn, s.AsTheOriginHoldsIt))).IsFalse();
  }

  // ── a child excluded after its placement ────────────────────────────

  [Test]
  public async Task AChildExcludedAfterPlacement_LeavesTheOriginsAnswerUnderTheOriginsId_AndIsCorrectedNoMoreAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);

    await _execAsync(conn, $"SELECT count(*) FROM wh_integrity_exclude(ARRAY['{s.Legacy[0]}'::uuid], 'test', 'test', NULL, 'consumer', NOW())");

    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_integrity_exclusions WHERE event_id = @id AND origin_state = 1", ("id", s.Legacy[0])))
      .IsEqualTo(1L).Because("precondition: the mark is held at the position the origin answered");
    await Assert.That(await _adjustmentAsync(conn, s.Origin, s.Stream)).IsEqualTo(await _foldOfAsync(conn, [s.Origins[0]]))
      .Because("the origin counts its copy under its own id, so that is what comes out of its answer");
    var stored = await _storedAsync(conn, s.Origin, s.Stream);
    var originLessTheExcluded = await _foldOfAsync(conn, [.. s.AsTheOriginHoldsIt.Where(id => id != s.Origins[0])]);
    await Assert.That(stored.Xor(await _correctionAsync(conn, s.Origin, s.Stream, byStream: true))).IsEqualTo(originLessTheExcluded)
      .Because("the excluded child left the stored digest under its legacy id and is no longer corrected");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, originLessTheExcluded)).IsTrue()
      .Because("the origin's digest less what this side excluded is explained by the remaining placement");

    await _archiveAsync(conn, s.Stream);

    await Assert.That(stored.Xor(await _correctionAsync(conn, s.Origin, s.Stream, byStream: true))).IsEqualTo(originLessTheExcluded)
      .Because("an excluded child is never carried by a cut, so its record explains nothing once its row is archived");
  }

  // ── a child archived after its placement ────────────────────────────

  [Test]
  public async Task AChildArchivedAfterPlacement_IsStillKnown_AndEveryEpochRefoldedAfterTheCutFoldsTheOriginsIdAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await PlacedChildSql.SealAsync(conn);
    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);
    var epoch = await _foldOfAsync(conn, [s.Origins[0], s.Origins[1]]);
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo(epoch.AsType())
      .Because("precondition: the fill refolded the sealed epoch under the origin's ids");

    await _archiveAsync(conn, s.Stream);
    await _execAsync(conn, $"SELECT refold_digest_epochs('{s.Origin}', 0, 1)");

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", s.Stream)))
      .IsEqualTo(0L).Because("precondition: the cut removed every row of the stream and carried its digest");
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo(epoch.AsType())
      .Because("the cut carried the children under their legacy ids, and the refold reads them under the origin's");
    var origin = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6)).IsEqualTo(origin.AsType())
      .Because("a window over the sealed run and the carried open epoch reads the origin's ids too");
    await Assert.That(await _typeEpochAsync(conn, s.Origin)).IsEqualTo(origin.AsType())
      .Because("and so does the epoch-served type fold");
    await Assert.That((await _storedAsync(conn, s.Origin, s.Stream)).Xor(await _correctionAsync(conn, s.Origin, s.Stream, byStream: true)))
      .IsEqualTo(origin).Because("the stored digest keeps the carried legacy ids, and the record still explains them");
    await Assert.That(await _storedMatchesAsync(conn, s.Origin, s.Stream, origin)).IsTrue()
      .Because("so the stored-digest heal of a stream archived here proves it");
  }

  [Test]
  public async Task AChildArchivedInAnOpenEpoch_IsReadUnderTheOriginsId_ByTheOpenWindowAndTheWindowedFoldAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);

    await _archiveAsync(conn, s.Stream);

    var origin = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    await Assert.That(await _typeEpochAsync(conn, s.Origin)).IsEqualTo(origin.AsType())
      .Because("no epoch is sealed: the open window's carried part reads each recorded child under the origin's id");
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6)).IsEqualTo(origin.AsType())
      .Because("a window holding the carried epochs whole reads them so too");
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 3, 6)).IsEqualTo((await _foldOfAsync(conn, [s.Own[1], s.Legacy[2]])).AsType())
      .Because("an epoch's carried part is read only by a window holding every position it removed, and its correction with it");
  }

  [Test]
  public async Task ARestoredStream_IsCorrectedByItsRowsAgain_AndRefoldsAsBeforeTheCutAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await PlacedChildSql.SealAsync(conn);
    _ = await _store().FillAsync(_answer(s), _t0, CancellationToken.None);
    await _archiveAsync(conn, s.Stream);

    await _execAsync(conn, $"SELECT * FROM wh_restore_archived_stream('{s.Stream}')");
    await _execAsync(conn, $"SELECT refold_digest_epochs('{s.Origin}', 0, 1)");

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_event_store WHERE stream_id = @s", ("s", s.Stream)))
      .IsEqualTo(5L).Because("precondition: the restore put every row back");
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo((await _foldOfAsync(conn, [s.Origins[0], s.Origins[1]])).AsType())
      .Because("the restored children are corrected by their rows, and nothing carried is counted twice");
    var origin = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    await Assert.That((await _storedAsync(conn, s.Origin, s.Stream)).Xor(await _correctionAsync(conn, s.Origin, s.Stream, byStream: true)))
      .IsEqualTo(origin).Because("each child is corrected once, by its row");
  }

  // ── the history ────────────────────────────────────────────────────

  /// <summary>
  /// One stream received from an origin, epoch width 2: an event at origin position 1, three composite children held under
  /// legacy ids (the origin holds the first two under its own ids at 2 and 3, the third under the asked id at 5), and an
  /// event at 4.
  /// </summary>
  private sealed record History(Guid Origin, Guid Stream, Guid[] Own, Guid[] Legacy, Guid[] Origins) {
    public Guid[] AsHeld => [Own[0], .. Legacy, Own[1]];
    public Guid[] AsTheOriginHoldsIt => [Own[0], Origins[0], Origins[1], Legacy[2], Own[1]];
  }

  private static async Task<History> _streamAsync(NpgsqlConnection conn) {
    await PlacedChildSql.EpochWidthAsync(conn, 2);
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    Guid[] own = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    Guid[] legacy = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];
    Guid[] origins = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    await PlacedChildSql.ReceiveAsync(conn, origin, stream,
      [(own[0], 1), (legacy[0], null), (legacy[1], null), (legacy[2], null), (own[1], 4)]);
    return new History(origin, stream, own, legacy, origins);
  }

  private static OriginPositionsAnswer _answer(History s) => new() {
    OriginServiceId = s.Origin,
    Positions = [
      new OriginPosition(s.Legacy[0], 2) { OriginEventId = s.Origins[0] },
      new OriginPosition(s.Legacy[1], 3) { OriginEventId = s.Origins[1] },
      new OriginPosition(s.Legacy[2], 5),
    ],
  };

  private static Task _archiveAsync(NpgsqlConnection conn, Guid stream) =>
    _execAsync(conn, $"SELECT * FROM wh_archive_stream('{stream}', NULL, 'test://archive')");

  // ── the folds ──────────────────────────────────────────────────────

  /// <summary>A fold: the two digest lanes, the count and the two id lanes.</summary>
  private readonly record struct Fold(long Lo, long Hi, long Count, long IdLo, long IdHi) {
    public Fold AsType() => new(Lo, Hi, Count, 0, 0);

    public Fold Xor(Fold correction) =>
      new(Lo ^ correction.Lo, Hi ^ correction.Hi, Count + correction.Count, IdLo ^ correction.IdLo, IdHi ^ correction.IdHi);
  }

  private static Task<Fold> _foldOfAsync(NpgsqlConnection conn, Guid[] ids) =>
    _foldAsync(conn, """
      SELECT bit_xor(_wh_digest_lane(i, 0)), bit_xor(_wh_digest_lane(i, 1)), count(*), bit_xor(_wh_digest_lane(i, 2)),
             bit_xor(_wh_digest_lane(i, 3))
      FROM unnest(@ids) AS i
      """, ("ids", ids));

  private static Task<Fold> _storedAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    _foldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, id_lo, id_hi FROM wh_stream_digests
      WHERE origin_service_id = @o AND event_type = @t AND stream_id = @s
      """, ("o", origin), ("t", TYPE), ("s", stream));

  /// <summary>The stored-digest correction of one bucket: a stream's, or a type's under the empty stream.</summary>
  private static Task<Fold> _correctionAsync(NpgsqlConnection conn, Guid origin, Guid stream, bool byStream) =>
    _foldAsync(conn, """
      SELECT digest_lo, digest_hi, 0, id_lo, id_hi
      FROM wh_placed_child_stored_corrections(@o, ARRAY[@t], CASE WHEN @by THEN ARRAY[@s] END, @by)
      WHERE stream_id = @s
      """, ("o", origin), ("t", TYPE), ("s", stream), ("by", byStream));

  private static Task<Fold> _adjustmentAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    _foldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, id_lo, id_hi
      FROM wh_integrity_exclusion_adjustment(@o, ARRAY[@t], ARRAY[@s], NULL, NULL, true)
      """, ("o", origin), ("t", TYPE), ("s", stream));

  private static async Task<Fold> _typeWindowAsync(NpgsqlConnection conn, Guid origin, long since, long until) =>
    (await _foldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, 0, 0 FROM compute_type_digests_epoch_window(@o, ARRAY[@t], @since, @until, NOW(), 0)
      """, ("o", origin), ("t", TYPE), ("since", since), ("until", until))).AsType();

  private static async Task<Fold> _typeEpochAsync(NpgsqlConnection conn, Guid origin) =>
    (await _foldAsync(conn, "SELECT digest_lo, digest_hi, event_count, 0, 0 FROM compute_type_digests_epoch(@o, ARRAY[@t], NOW(), 0)",
      ("o", origin), ("t", TYPE))).AsType();

  private static async Task<Fold> _sealedEpochAsync(NpgsqlConnection conn, Guid origin, long epoch) =>
    (await _foldAsync(conn, """
      SELECT COALESCE(bit_xor(digest_lo), 0), COALESCE(bit_xor(digest_hi), 0), COALESCE(SUM(event_count), 0), 0, 0
      FROM wh_digest_epochs WHERE origin_service_id = @o AND epoch_id = @e
      """, ("o", origin), ("e", epoch))).AsType();

  /// <summary>The #2722 stored whole-stream heal (<c>wh_integrity_stored_digests_match</c>) of one bucket.</summary>
  private static async Task<bool> _storedMatchesAsync(NpgsqlConnection conn, Guid origin, Guid stream, Fold digest) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT (wh_integrity_stored_digests_match(@o, ARRAY[''], ARRAY[@t], ARRAY[@s], ARRAY[@lo], ARRAY[@hi]))[1]";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("lo", digest.Lo);
    cmd.Parameters.AddWithValue("hi", digest.Hi);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The ledger heals' shared equality (<c>_wh_integrity_local_matches_origin</c>), a stream or a type lane.</summary>
  private static async Task<bool> _localMatchesAsync(NpgsqlConnection conn, Guid origin, Guid stream, Fold digest) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(_wh_integrity_local_matches_origin(@o, '', @t, @s, @lo, @hi), false)";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("t", TYPE);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("lo", digest.Lo);
    cmd.Parameters.AddWithValue("hi", digest.Hi);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Fold> _foldAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.Add(value is Guid[] ids
        ? new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids }
        : new NpgsqlParameter(name, value));
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return default;
    }
    var fold = new Fold(_long(reader, 0), _long(reader, 1), _long(reader, 2), _long(reader, 3), _long(reader, 4));
    await Assert.That(await reader.ReadAsync()).IsFalse().Because("precondition: one bucket");
    return fold;
  }

  private static long _long(NpgsqlDataReader reader, int i) =>
    reader.IsDBNull(i) ? 0 : Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture);

  // ── plumbing ───────────────────────────────────────────────────────

  private OriginPositionStore _store() => PlacedChildSql.Store(ConnectionString);

  private Task<NpgsqlConnection> _openAsync() => PlacedChildSql.OpenAsync(ConnectionString);

  private static Task<long> _countAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) =>
    PlacedChildSql.CountAsync(conn, sql, args);

  private static Task _execAsync(NpgsqlConnection conn, string sql) => PlacedChildSql.ExecAsync(conn, sql);
}
