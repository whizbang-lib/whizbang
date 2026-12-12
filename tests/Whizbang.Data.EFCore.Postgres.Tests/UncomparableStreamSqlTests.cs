// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3054: a stream whose archived history its origin cannot place in a window. The origin names it on its stream-level
/// answer; the consumer records it once as a difference no repair changes; and a window whose type-level mismatch such
/// streams were learned to explain, once its drill-down was done, is not drilled down again.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1278_AStreamTheOriginCannotCompareIsRecordedOnce.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-stream-the-origin-cannot-compare</docs>
[Category("Integration")]
[Category("Shard2")]
public class UncomparableStreamSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.UncomparableProbe, Contracts";

  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<string> _textAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  /// <summary>An archive row of a stream with the given place.</summary>
  private static Task _archivedAsync(NpgsqlConnection conn, Guid stream, Guid? origin, long? commitSequence, long? originCommitSequence) =>
    _executeAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, event_type, version, origin_service_id, commit_sequence, origin_commit_sequence)
      VALUES (@e, @s, @t, 1, @o, @c, @oc)
      """, ("e", TrackedGuid.New().Value), ("s", stream), ("t", TYPE),
      ("o", (object?)origin ?? DBNull.Value), ("c", (object?)commitSequence ?? DBNull.Value), ("oc", (object?)originCommitSequence ?? DBNull.Value));

  /// <summary>An open per-stream deficit row of the type, in the window, with one window part.</summary>
  private static Task _openDeficitAsync(NpgsqlConnection conn, Guid origin, Guid stream, long from, long until) =>
    _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events,
        given_up_rearms, window_parts_from, window_parts_until, window_parts_deficit, window_parts_origin_lo, window_parts_origin_hi,
        window_parts_local_lo, window_parts_local_hi, window_parts_unhealable_at)
      VALUES (@o, '', @t, @s, 5, 6, 7, 8, NOW(), 1, NOW(), NOW(), @f, @u, true, 1, 0,
        ARRAY[@f]::bigint[], ARRAY[@u]::bigint[], ARRAY[1]::bigint[], ARRAY[5]::bigint[], ARRAY[6]::bigint[],
        ARRAY[7]::bigint[], ARRAY[8]::bigint[], ARRAY[NULL]::timestamptz[])
      """, ("o", origin), ("t", TYPE), ("s", stream), ("f", from), ("u", until));

  private static StreamDigest _digest(Guid stream, string? tenant, long lo, long hi) =>
    new() { StreamId = stream, TenantScope = tenant, EventType = TYPE, DigestLo = lo, DigestHi = hi, EventCount = 1 };

  [Test]
  public async Task UnplaceableArchivedStreams_NamesOnlyTheStreamsWhoseArchiveHoldsARowWithNeitherOriginNorPositionAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var (placeless, own, received, receivedUnpositioned, live) =
      (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var origin = TrackedGuid.New().Value;
    await _archivedAsync(conn, placeless, null, null, null);
    await _archivedAsync(conn, placeless, null, 12, null);
    await _archivedAsync(conn, own, null, 13, null);
    await _archivedAsync(conn, received, origin, null, 14);
    await _archivedAsync(conn, receivedUnpositioned, origin, null, null);

    var named = await _coordinator(ctx).IntegrityUnplaceableArchivedStreamsAsync([placeless, own, received, receivedUnpositioned, live, placeless]);

    await Assert.That(named).IsEquivalentTo([placeless])
      .Because("only an archive row with neither an origin nor a commit sequence has no place on any lane; a received row "
        + "without its origin's position is placed as every received event is");
    await Assert.That(await _coordinator(ctx).IntegrityUnplaceableArchivedStreamsAsync([])).IsEmpty();
  }

  [Test]
  public async Task RecordUncomparableStreams_RecordsEachStreamOnce_AsAFinalLossNoRepairAsksForAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var origin = TrackedGuid.New().Value;
    var (held, notHeld, unpaired) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    // The held stream was a deficit row of an earlier comparison, with a window part.
    await _openDeficitAsync(conn, origin, held, 0, 10);
    StreamDigest[] theirs = [_digest(held, null, 1, 2), _digest(notHeld, "tenant-a", 3, 4), _digest(unpaired, null, 5, 6)];
    var now = await DatabaseClock.NowAsync(conn);

    var first = await coordinator.IntegrityRecordUncomparableStreamsAsync(
      origin, theirs, [_digest(held, null, 9, 10), null], 20, 30, now);
    var second = await coordinator.IntegrityRecordUncomparableStreamsAsync(
      origin, theirs, [_digest(held, null, 9, 10), null], 20, 30, now);

    await Assert.That(first.Select(k => (k.TenantScope, k.StreamId))).IsEquivalentTo([((string?)null, held), ("tenant-a", notHeld), (null, unpaired)])
      .Because("each stream the origin cannot compare is recorded, an absent tenant as null");
    await Assert.That(second).IsEmpty().Because("a stream recorded once is not recorded, nor reported, again");
    await Assert.That(await _textAsync(conn, """
      SELECT string_agg(concat_ws('|', stream_id = @h, tenant_scope, origin_lo, local_lo, local_hi, is_deficit, window_from, window_until,
                                  unhealable_at IS NOT NULL, lost_at IS NOT NULL, lost_reason, window_parts_from IS NULL),
                        ';' ORDER BY stream_id = @h DESC, tenant_scope)
      FROM wh_integrity_ledger WHERE origin_service_id = @o
      """, ("h", held), ("o", origin)))
      .IsEqualTo("t||1|9|10|f|20|30|t|t|uncomparable|t;f||5|0|0|f|20|30|t|t|uncomparable|t;"
        + "f|tenant-a|3|0|0|f|20|30|t|t|uncomparable|t")
      .Because("a recorded stream is never a deficit, keeps no window part, and is a loss no repair changes; the earlier "
        + "deficit row of the held stream becomes one");
    await Assert.That(await coordinator.IntegrityRecordUncomparableStreamsAsync(origin, [], [], 20, 30, now)).IsEmpty();
  }

  [Test]
  public async Task WindowMismatch_IsLearnedOnceTheDrillDownIsDone_AndForgottenWhenItChangesAsync() {
    await using var conn = await _openAsync();
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var origin = TrackedGuid.New().Value;
    var (uncomparable, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    Task<bool> explainsAsync(long lo, long hi, long count) =>
      coordinator.IntegrityWindowMismatchIsUncomparableAsync(origin, null, TYPE, 20, 30, lo, hi, count);

    await Assert.That(await explainsAsync(1, 2, 1)).IsFalse().Because("no stream of the window was recorded as one the origin cannot compare");

    _ = await coordinator.IntegrityRecordUncomparableStreamsAsync(origin, [_digest(uncomparable, null, 1, 2)], [null], 20, 30,
      await DatabaseClock.NowAsync(conn));
    await _openDeficitAsync(conn, origin, other, 20, 30);
    await Assert.That(await explainsAsync(1, 2, 1)).IsFalse().Because("another stream of the window is still open: its drill-down is not done");
    await _executeAsync(conn, "DELETE FROM wh_integrity_ledger WHERE stream_id = @s", ("s", other));

    await _executeAsync(conn, "INSERT INTO wh_integrity_drill_cursors VALUES (@o, 20, @s, NOW())", ("o", origin), ("s", other));
    await Assert.That(await explainsAsync(1, 2, 1)).IsFalse().Because("a walk of the window stopped part way");
    await _executeAsync(conn, "DELETE FROM wh_integrity_drill_cursors");
    await _executeAsync(conn, "INSERT INTO wh_integrity_drill_type_cursors VALUES (@o, 20, @t, @s, NOW())", ("o", origin), ("t", TYPE), ("s", other));
    await Assert.That(await explainsAsync(1, 2, 1)).IsFalse().Because("a walk of the window's type stopped part way");
    await _executeAsync(conn, "DELETE FROM wh_integrity_drill_type_cursors");

    await Assert.That(await explainsAsync(1, 2, 1)).IsTrue().Because("the drill-down is done, so the window's difference is learned");
    await Assert.That(await explainsAsync(1, 2, 1)).IsTrue().Because("the same difference is what the stream explains");
    await Assert.That(await explainsAsync(1, 2, 2)).IsFalse().Because("a different difference is drilled down again");
    await Assert.That(await explainsAsync(1, 3, 1)).IsTrue().Because("once drilled, the window's new difference is learned afresh");
    await Assert.That(await explainsAsync(1, 2, 1)).IsFalse().Because("the learned difference moved again");
    await Assert.That(await explainsAsync(5, 3, 1)).IsTrue();
    await Assert.That(await explainsAsync(5, 4, 1)).IsFalse().Because("each lane is compared");

    await _executeAsync(conn, "DELETE FROM wh_integrity_ledger WHERE stream_id = @s", ("s", uncomparable));
    await Assert.That(await explainsAsync(5, 4, 1)).IsFalse().Because("no stream of the window is one the origin cannot compare any more");
    await Assert.That(await _textAsync(conn, "SELECT count(*) FROM wh_integrity_uncomparable_windows")).IsEqualTo("0")
      .Because("what was learned of the type goes with the last such stream");
  }
}
