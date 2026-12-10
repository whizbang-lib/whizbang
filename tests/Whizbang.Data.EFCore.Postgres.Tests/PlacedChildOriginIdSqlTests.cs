// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2991 (b): a composite child a receiver derived before #2266 is placed by correspondence with the origin's own copy, and
/// keeps the legacy id it is held under. Every windowed fold hashes the event id, and the origin folds its own id at that
/// position, so the receiver's window never equaled the origin's and its seal never advanced. The fill now records the
/// origin's id beside the position (never re-keying the event), and the windowed folds read the record through one helper
/// that turns the legacy id's lanes into the origin id's. The correction is derived from the current rows every time it is
/// read: an event that leaves the fold, or moves, stops being corrected with nothing to undo.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1192_APlacedChildFoldsUnderTheOriginsId.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
[Category("Integration")]
[Category("Shard4")]
public class PlacedChildOriginIdSqlTests : EFCoreTestBase {
  private const string TYPE = PlacedChildSql.TYPE;
  private const long ANYWHERE = 1_000_000_000L;
  private static readonly DateTimeOffset _t0 = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

  // ── the record and the folds ─────────────────────────────────────────

  [Test]
  public async Task AFill_ThatNamesTheOriginsId_RecordsIt_AndEveryWindowedFoldFoldsTheOriginsIdAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);

    var result = await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None);

    await Assert.That(result.Filled).IsEqualTo(3);
    var expected = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, ANYWHERE)).IsEqualTo(expected.Type)
      .Because("the windowed type fold reads each placed child under the origin's id, as the origin folds it");
    await Assert.That(await _typeEpochAsync(conn, s.Origin)).IsEqualTo(expected.Type)
      .Because("the epoch-served type fold reads the same correction in its open window");
    await Assert.That(await _streamWindowAsync(conn, s.Origin, s.Stream)).IsEqualTo(expected)
      .Because("the windowed stream fold, all four lanes, reads it too");
    await Assert.That(await _streamWindowStreamsAsync(conn, s.Origin, s.Stream)).IsEqualTo(expected)
      .Because("and the re-check's fold of named streams");
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids) AND origin_service_id = @o",
        ("ids", new[] { s.Legacy[0], s.Legacy[1] }), ("o", s.Origin)))
      .IsEqualTo(2L).Because("each child answered with the origin's id is recorded beside its position");
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = @id", ("id", s.Legacy[2])))
      .IsEqualTo(0L).Because("a child answered without the origin's id has nothing to record");
    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", s.Legacy)))
      .IsEqualTo(3L).Because("the record never re-keys the event: it is still held under its legacy id");
  }

  [Test]
  public async Task AFill_IntoASealedEpoch_RefoldsItUnderTheOriginsId_AtCommitAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await _sealThroughAsync(conn);
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo(new TypeFold(0, 0, 0))
      .Because("precondition: the epoch [2, 4) was sealed while its children had no position");

    _ = await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None);

    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1))
      .IsEqualTo((await _foldOfAsync(conn, [s.Origins[0], s.Origins[1]])).Type)
      .Because("the fill touches the sealed epoch, which refolds at commit with the record in place");
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6))
      .IsEqualTo((await _foldOfAsync(conn, s.AsTheOriginHoldsIt)).Type)
      .Because("a window over the sealed run reads the refolded epochs, and its live tail is corrected too");
  }

  /// <summary>
  /// Mixed versions: an origin on a release before the field answers no id. The fill places the children as it always has,
  /// records nothing, and they fold under their own ids (the window is still reported, and never sealed over). An older
  /// receiver ignores the field (LegacyCompositeChildPositionSqlTests covers the wire in both directions).
  /// </summary>
  [Test]
  public async Task AFill_FromAnOriginThatNamesNoId_RecordsNothing_AndFoldsAsBeforeAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await _sealThroughAsync(conn);

    var result = await _store().FillAsync(_answer(s, withOriginIds: false), _t0, CancellationToken.None);

    await Assert.That(result.Filled).IsEqualTo(3);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids")).IsEqualTo(0L);
    var asHeld = await _foldOfAsync(conn, s.AsHeld);
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6)).IsEqualTo(asHeld.Type);
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo((await _foldOfAsync(conn, [s.Legacy[0], s.Legacy[1]])).Type);
    await Assert.That(await _streamWindowAsync(conn, s.Origin, s.Stream)).IsEqualTo(asHeld);
    await Assert.That(await _streamWindowStreamsAsync(conn, s.Origin, s.Stream)).IsEqualTo(asHeld);
  }

  [Test]
  public async Task TheRecord_AndTheFill_AreOneTransactionAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await _execAsync(conn, """
      CREATE FUNCTION test_refuse_record() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END; $$;
      CREATE TRIGGER test_refuse_record BEFORE INSERT ON wh_placed_child_origin_ids FOR EACH ROW EXECUTE FUNCTION test_refuse_record();
      """);

    await Assert.That(async () => await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None))
      .Throws<PostgresException>();

    await Assert.That(await _countAsync(conn,
        "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_commit_sequence IS NOT NULL", ("ids", s.Legacy)))
      .IsEqualTo(0L).Because("a record that fails takes its fill with it: no child is placed without its origin's id");

    await _execAsync(conn, "DROP TRIGGER test_refuse_record ON wh_placed_child_origin_ids");
    var retried = await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None);
    await Assert.That(retried.Filled).IsEqualTo(3).Because("the answer applies whole when asked again");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids")).IsEqualTo(2L);
  }

  // ── removal is derived ─────────────────────────────────────────────

  [Test]
  public async Task AnExcludedPurgedArchivedOrRepositionedChild_StopsBeingCorrected_WithNothingToUndoAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var streams = new Guid[4];
    var legacy = new Guid[4];
    var copies = new Guid[4];
    var positions = new List<OriginPosition>();
    for (var k = 0; k < 4; k++) {
      streams[k] = TrackedGuid.New().Value;
      legacy[k] = TrackedGuid.New().Value;
      copies[k] = TrackedGuid.New().Value;
      await _receiveAsync(conn, origin, streams[k], [(legacy[k], null)]);
      positions.Add(new OriginPosition(legacy[k], k + 1) { OriginEventId = copies[k] });
    }
    _ = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = positions }, _t0, CancellationToken.None);
    await Assert.That(await _correctedAsync(conn, origin)).IsEquivalentTo(streams)
      .Because("precondition: each placed child is corrected in its stream");

    await _execAsync(conn, $"UPDATE wh_event_store SET flags = COALESCE(flags, 0) | 256 WHERE event_id = '{legacy[0]}'");
    await _execAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    await _execAsync(conn, $"SELECT count(*) FROM wh_purge_streams(ARRAY['{streams[1]}'::uuid], false, '{TrackedGuid.New().Value}', 0, 'test', 'test')");
    await _execAsync(conn, $"SELECT * FROM wh_archive_stream('{streams[2]}', NULL, 'test://archive')");
    await _execAsync(conn, $"UPDATE wh_event_store SET origin_commit_sequence = 40 WHERE event_id = '{legacy[3]}'");

    await Assert.That(await _correctedAsync(conn, origin)).IsEmpty()
      .Because("an excluded event is in no fold, a purged or archived one has no row, and a moved one is not where its "
        + "origin's id was answered: none is corrected, and nothing had to be told");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids")).IsEqualTo(4L)
      .Because("the record is a fact about the answer; it is never bookkept as rows change");
    await Assert.That(await _streamWindowAsync(conn, origin, streams[3]))
      .IsEqualTo(await _foldOfAsync(conn, [legacy[3]]))
      .Because("the moved child folds under its own id where it now sits");
  }

  [Test]
  public async Task TheFold_IsAFunctionOfTheRows_NotOfHowOftenTheCorrectionIsReadOrRecordedAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);
    await _sealThroughAsync(conn);
    _ = await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None);
    var expected = await _foldOfAsync(conn, s.AsTheOriginHoldsIt);
    var epoch = (await _foldOfAsync(conn, [s.Origins[0], s.Origins[1]])).Type;

    var again = await _store().FillAsync(_answer(s, withOriginIds: true), _t0.AddMinutes(1), CancellationToken.None);
    await _execAsync(conn, $"SELECT refold_digest_epochs('{s.Origin}', 0, 1)");
    await _execAsync(conn, $"SELECT refold_digest_epochs('{s.Origin}', 0, 1)");

    await Assert.That(again.Filled).IsEqualTo(0).Because("precondition: the answer was applied already");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids")).IsEqualTo(2L)
      .Because("an answer recorded again is the same record");
    await Assert.That(await _sealedEpochAsync(conn, s.Origin, 1)).IsEqualTo(epoch)
      .Because("refolding an epoch again reads the same rows and the same record, so it folds the same");
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6)).IsEqualTo(expected.Type);
    await Assert.That(await _typeWindowAsync(conn, s.Origin, 0, 6)).IsEqualTo(expected.Type).Because("read twice, the same");
    await Assert.That(await _streamWindowAsync(conn, s.Origin, s.Stream)).IsEqualTo(expected);
  }

  // ── the known limit ────────────────────────────────────────────────

  /// <summary>
  /// The stored per-stream digest (<c>wh_stream_digests</c>) is kept by the event store's own fold under the id each event is
  /// held under, and the record does not change it. The paths that read it (the table-level manifest an older peer asks for,
  /// and the #2722 stored-digest heal of a stream archived here) still see the legacy ids: they report the stream, and
  /// never seal over it. Only the windowed folds agree with the origin.
  /// </summary>
  [Test]
  public async Task TheStoredStreamDigest_StillHoldsTheLegacyIds_SoItsPathsReportTheStreamAsync() {
    await using var conn = await _openAsync();
    var s = await _streamAsync(conn);

    _ = await _store().FillAsync(_answer(s, withOriginIds: true), _t0, CancellationToken.None);

    var stored = await _storedStreamDigestAsync(conn, s.Origin, s.Stream);
    await Assert.That(stored).IsEqualTo((await _foldOfAsync(conn, s.AsHeld)).Type)
      .Because("the stored digest folds each event under the id it is held under");
    await Assert.That(stored).IsNotEqualTo((await _foldOfAsync(conn, s.AsTheOriginHoldsIt)).Type)
      .Because("so it differs from the origin's stored digest of the stream, which every path reading it reports");
  }

  // ── the history ────────────────────────────────────────────────────

  /// <summary>
  /// One stream received from an origin: an event at origin position 1, three composite children held under legacy ids
  /// without a position (the origin holds the first two under its own ids at 2 and 3, the third under the asked id at 5),
  /// and an event at 4. The epoch width is 2.
  /// </summary>
  private sealed record History(Guid Origin, Guid Stream, Guid[] Own, Guid[] Legacy, Guid[] Origins) {
    public Guid[] AsHeld => [Own[0], .. Legacy, Own[1]];
    public Guid[] AsTheOriginHoldsIt => [Own[0], Origins[0], Origins[1], Legacy[2], Own[1]];
  }

  private static async Task<History> _streamAsync(NpgsqlConnection conn) {
    await PlacedChildSql.EpochWidthAsync(conn, 2);
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    Guid[] own = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    Guid[] legacy = [TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value];
    Guid[] origins = [TrackedGuid.New().Value, TrackedGuid.New().Value];
    await _receiveAsync(conn, origin, stream,
      [(own[0], 1), (legacy[0], null), (legacy[1], null), (legacy[2], null), (own[1], 4)]);
    return new History(origin, stream, own, legacy, origins);
  }

  private static OriginPositionsAnswer _answer(History s, bool withOriginIds) => new() {
    OriginServiceId = s.Origin,
    Positions = [
      new OriginPosition(s.Legacy[0], 2) { OriginEventId = withOriginIds ? s.Origins[0] : null },
      new OriginPosition(s.Legacy[1], 3) { OriginEventId = withOriginIds ? s.Origins[1] : null },
      new OriginPosition(s.Legacy[2], 5),
    ],
  };

  /// <summary>Seals the received lane's epochs below its head: [0, 2) and [2, 4).</summary>
  private static Task _sealThroughAsync(NpgsqlConnection conn) => PlacedChildSql.SealAsync(conn);

  // ── the folds ──────────────────────────────────────────────────────

  /// <summary>A type-level fold: the two digest lanes and the count.</summary>
  private readonly record struct TypeFold(long Lo, long Hi, long Count);

  /// <summary>A stream-level fold: the two digest lanes, the count and the two id lanes.</summary>
  private readonly record struct StreamFold(long Lo, long Hi, long Count, long IdLo, long IdHi) {
    public TypeFold Type => new(Lo, Hi, Count);
  }

  /// <summary>What a fold of exactly these ids is.</summary>
  private static async Task<StreamFold> _foldOfAsync(NpgsqlConnection conn, Guid[] ids) =>
    await _streamFoldAsync(conn, """
      SELECT bit_xor(_wh_digest_lane(i, 0)), bit_xor(_wh_digest_lane(i, 1)), count(*), bit_xor(_wh_digest_lane(i, 2)),
             bit_xor(_wh_digest_lane(i, 3))
      FROM unnest(@ids) AS i
      """, ("ids", ids));

  private static async Task<TypeFold> _typeWindowAsync(NpgsqlConnection conn, Guid origin, long since, long until) =>
    (await _streamFoldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, 0, 0 FROM compute_type_digests_epoch_window(@o, ARRAY[@t], @since, @until, NOW(), 0)
      """, ("o", origin), ("t", TYPE), ("since", since), ("until", until))).Type;

  private static async Task<TypeFold> _typeEpochAsync(NpgsqlConnection conn, Guid origin) =>
    (await _streamFoldAsync(conn, "SELECT digest_lo, digest_hi, event_count, 0, 0 FROM compute_type_digests_epoch(@o, ARRAY[@t], NOW(), 0)",
      ("o", origin), ("t", TYPE))).Type;

  private static Task<StreamFold> _streamWindowAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    _streamFoldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, id_lo, id_hi
      FROM wh_compute_stream_digests_window(@o, ARRAY[@t], 0, @until, NULL, 100, NOW(), 0) WHERE stream_id = @s
      """, ("o", origin), ("t", TYPE), ("until", ANYWHERE), ("s", stream));

  private static Task<StreamFold> _streamWindowStreamsAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    _streamFoldAsync(conn, """
      SELECT digest_lo, digest_hi, event_count, id_lo, id_hi
      FROM wh_compute_stream_digests_window_streams(@o, ARRAY[@t], 0, @until, ARRAY[@s], NOW(), 0)
      """, ("o", origin), ("t", TYPE), ("until", ANYWHERE), ("s", stream));

  private static async Task<TypeFold> _sealedEpochAsync(NpgsqlConnection conn, Guid origin, long epoch) =>
    (await _streamFoldAsync(conn, """
      SELECT COALESCE(bit_xor(digest_lo), 0), COALESCE(bit_xor(digest_hi), 0), COALESCE(SUM(event_count), 0), 0, 0
      FROM wh_digest_epochs WHERE origin_service_id = @o AND epoch_id = @e
      """, ("o", origin), ("e", epoch))).Type;

  private static async Task<TypeFold> _storedStreamDigestAsync(NpgsqlConnection conn, Guid origin, Guid stream) =>
    (await _streamFoldAsync(conn, """
      SELECT COALESCE(bit_xor(digest_lo), 0), COALESCE(bit_xor(digest_hi), 0), COALESCE(SUM(event_count), 0), 0, 0
      FROM wh_stream_digests WHERE origin_service_id = @o AND stream_id = @s
      """, ("o", origin), ("s", stream))).Type;

  /// <summary>The streams the one helper corrects anything in, over the origin's whole lane.</summary>
  private static async Task<List<Guid>> _correctedAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT c_stream FROM _wh_placed_child_corrections(@o, 0, @until, NULL, NULL, NULL) ORDER BY 1";
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("until", ANYWHERE);
    var streams = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      streams.Add(reader.GetGuid(0));
    }
    return streams;
  }

  private static async Task<StreamFold> _streamFoldAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return default;
    }
    var fold = new StreamFold(_long(reader, 0), _long(reader, 1), _long(reader, 2), _long(reader, 3), _long(reader, 4));
    await Assert.That(await reader.ReadAsync()).IsFalse().Because("precondition: one bucket");
    return fold;
  }

  private static long _long(NpgsqlDataReader reader, int i) =>
    reader.IsDBNull(i) ? 0 : Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture);

  // ── plumbing ───────────────────────────────────────────────────────

  private OriginPositionStore _store() => PlacedChildSql.Store(ConnectionString);

  private Task<NpgsqlConnection> _openAsync() => PlacedChildSql.OpenAsync(ConnectionString);

  private static Task _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, (Guid Id, long? Sequence)[] events) =>
    PlacedChildSql.ReceiveAsync(conn, origin, stream, events);

  private static Task<long> _countAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) =>
    PlacedChildSql.CountAsync(conn, sql, args);

  private static Task _execAsync(NpgsqlConnection conn, string sql) => PlacedChildSql.ExecAsync(conn, sql);
}
