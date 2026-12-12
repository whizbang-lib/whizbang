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
/// #3010 (migration 1305): a composite child placed under its legacy id with no origin id recorded, in a stream recorded
/// as a settled identity difference (1304), is asked for its origin's id again, with the held set of its own prefix, at
/// most three times; once its id is recorded the stream's identity row is released so the audit compares it again.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1305_APlacedChildWithoutItsOriginsIdIsAskedForItAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
[Category("Integration")]
[Category("Shard2")]
public class PlacedChildReaskSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.ReaskProbe, Contracts";
  private static readonly DateTimeOffset _t0 = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private OriginPositionStore _store() => new(new PostgresArchiveConnection(async ct => {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(ct);
    return connection;
  }, "public"));

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<long> _countAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in args) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  /// <summary>Ids sharing one 80-bit composite prefix, as a composite's children do.</summary>
  private static Guid[] _children(int count) {
    var prefix = TrackedGuid.New().Value.ToString("N")[..20];
    return [.. Enumerable.Range(1, count).Select(k => Guid.ParseExact(prefix + k.ToString("x12", CultureInfo.InvariantCulture), "N"))];
  }

  private static Task _heldAsync(NpgsqlConnection conn, Guid id, Guid stream, Guid origin, long? position, int version) =>
    _execAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                  origin_service_id, origin_commit_sequence, flags)
      VALUES (@id, @s, @s, 'Probe', @v, @t, nextval('wh_commit_seq'), NOW(), @o, @p, 0)
      """, ("id", id), ("s", stream), ("v", version), ("t", TYPE), ("o", origin), ("p", (object?)position ?? DBNull.Value));

  // An origin that answered as this release does, which names its ids.
  private static Task _answersIdsAsync(NpgsqlConnection conn, Guid origin) =>
    _execAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));

  private static Task _identityRowAsync(NpgsqlConnection conn, Guid origin, Guid stream, string reason = "identity") =>
    _execAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, is_deficit, deficit_events, given_up_rearms,
        window_from, window_until, unhealable_at, lost_at, lost_reason)
      VALUES (@o, '', @t, @s, 1, 2, 3, 4, NOW(), 0, NOW(), NOW(), false, 0, 0, 20, 30, NOW(), NOW(), @r)
      """, ("o", origin), ("t", TYPE), ("s", stream), ("r", reason));

  [Test]
  public async Task Ask_TakesThePlacedChildrenOfAnIdentityStream_AtMostThreeTimes_WithADoublingWaitAsync() {
    await using var conn = await _openAsync();
    var (origin, stream, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(3);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _heldAsync(conn, children[2], stream, origin, null, 3);   // not placed: the walk asks it, not this
    var lone = TrackedGuid.New().Value;
    await _heldAsync(conn, lone, stream, origin, 23, 4);            // no sibling under its prefix: not a composite child
    await _heldAsync(conn, _children(2)[0], other, origin, 31, 1);  // a stream with no identity row
    await _execAsync(conn, "INSERT INTO wh_placed_child_origin_ids (event_id, origin_event_id, origin_service_id, origin_commit_sequence, recorded_at) "
      + "SELECT @id, gen_random_uuid(), @o, 22, NOW()", ("id", children[1]), ("o", origin));
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    var day = TimeSpan.FromDays(1);

    var first = await store.AskPlacedChildrenAsync(10, day, _t0, CancellationToken.None);
    var tooSoon = await store.AskPlacedChildrenAsync(10, day, _t0.AddHours(23), CancellationToken.None);
    var second = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(1), CancellationToken.None);
    var beforeDoubled = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(2), CancellationToken.None);
    var third = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(3), CancellationToken.None);
    var never = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(30), CancellationToken.None);

    await Assert.That(first!.EventIds).IsEquivalentTo([children[0]])
      .Because("only the placed child with no origin id recorded, sharing its prefix with a sibling, in the identity stream");
    await Assert.That(first.PlacementReask).IsTrue();
    await Assert.That(first.OriginServiceId).IsEqualTo(origin);
    await Assert.That(tooSoon).IsNull();
    await Assert.That(second!.EventIds).IsEquivalentTo([children[0]]);
    await Assert.That(beforeDoubled).IsNull().Because("the wait doubles after each ask");
    await Assert.That(third!.EventIds).IsEquivalentTo([children[0]]);
    await Assert.That(never).IsNull().Because("asked three times, it is not asked again");
  }

  [Test]
  public async Task Ask_ForgetsAChildOnceItsIdIsRecorded_AndAsksNothingWithoutAnIdentityRowAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    var store = _store();

    await Assert.That(await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None)).IsNull()
      .Because("no stream is recorded as a settled identity difference");
    await _identityRowAsync(conn, origin, stream, reason: "uncomparable");
    await Assert.That(await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None)).IsNull()
      .Because("a stream the origin cannot compare (#3054) is not one a re-ask resolves");

    await _execAsync(conn, "DELETE FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));
    await _identityRowAsync(conn, origin, stream);
    await Assert.That(await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None)).IsNull()
      .Because("an origin that never answered as this release does names no ids: it is never asked");
    await _answersIdsAsync(conn, origin);
    var asked = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    await _execAsync(conn, "INSERT INTO wh_placed_child_origin_ids (event_id, origin_event_id, origin_service_id, origin_commit_sequence, recorded_at) "
      + "SELECT unnest(@ids), gen_random_uuid(), @o, 21, NOW()", ("ids", children), ("o", origin));
    var after = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(5), CancellationToken.None);

    await Assert.That(asked!.EventIds).IsEquivalentTo(children);
    await Assert.That(after).IsNull();
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks")).IsEqualTo(0L)
      .Because("a child whose id is recorded is forgotten");
  }

  [Test]
  public async Task HeldSet_IsWhatTheAskerHoldsUnderTheAskedIdsPrefixesAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(3);
    for (var k = 0; k < 3; k++) {
      await _heldAsync(conn, children[k], stream, origin, 21 + k, k + 1);
    }
    await _heldAsync(conn, TrackedGuid.New().Value, stream, origin, 30, 4);

    var held = await _store().HeldUnderPrefixesOfAsync(origin, [children[1]], CancellationToken.None);

    await Assert.That(held.Held.Select(h => h.EventId)).IsEquivalentTo(children)
      .Because("every event held from the origin under the asked id's prefix, so the origin can match them by rank");
    await Assert.That(held.PrefixesLeftOut).IsEqualTo(0);
  }

  [Test]
  public async Task Release_RemovesOnlyTheIdentityRowsOfTheGivenEventsStreamsAsync() {
    await using var conn = await _openAsync();
    var (origin, stream, kept, uncomparable) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var child = _children(1)[0];
    await _heldAsync(conn, child, stream, origin, 21, 1);
    await _identityRowAsync(conn, origin, stream);
    await _identityRowAsync(conn, origin, kept);
    await _heldAsync(conn, TrackedGuid.New().Value, uncomparable, origin, 22, 1);
    await _identityRowAsync(conn, origin, uncomparable, reason: "uncomparable");

    var released = await _countAsync(conn, "SELECT wh_integrity_release_identity_rows(@o, @ids)", ("o", origin), ("ids", new[] { child }));

    await Assert.That(released).IsEqualTo(1L);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream))).IsEqualTo(0L);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = ANY(@s)", ("s", new[] { kept, uncomparable })))
      .IsEqualTo(2L).Because("another stream's identity row, and a stream the origin cannot compare, stay");
  }

  [Test]
  public async Task AnIdentityRow_ExplainsItsWindow_AsAnUncomparableRowDoesAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _identityRowAsync(conn, origin, stream);

    var learned = await _countAsync(conn,
      "SELECT CASE WHEN wh_integrity_window_mismatch_is_uncomparable(@o, NULL, @t, 20, 30, 5, 6, 0) THEN 1 ELSE 0 END",
      ("o", origin), ("t", TYPE));
    var again = await _countAsync(conn,
      "SELECT CASE WHEN wh_integrity_window_mismatch_is_uncomparable(@o, NULL, @t, 20, 30, 5, 6, 0) THEN 1 ELSE 0 END",
      ("o", origin), ("t", TYPE));

    await Assert.That(learned).IsEqualTo(1L).Because("the identity row's window is learned once its drill-down is done");
    await Assert.That(again).IsEqualTo(1L);
  }

  [Test]
  public async Task Fill_RecordingAPlacedChildsOriginId_ReleasesItsStreamsIdentityRow_AndTheReaskForgetsItAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    var asked = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [
        new OriginPosition(children[0], 21) { OriginEventId = TrackedGuid.New().Value },
        new OriginPosition(children[1], 22) { OriginEventId = TrackedGuid.New().Value },
      ],
    }, _t0, CancellationToken.None);

    await Assert.That(asked!.EventIds).IsEquivalentTo(children).Because("precondition: both placed children were asked");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids)", ("ids", children)))
      .IsEqualTo(2L).Because("an answer for children already placed records the origin's ids all the same");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("with the ids recorded, the stream folds as the origin's does, so the audit compares it again");
    await Assert.That(await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(5), CancellationToken.None)).IsNull();
  }

  [Test]
  public async Task Fill_AnAnswerNamingNoOriginId_LeavesTheIdentityRowAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);

    _ = await _store().FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [new OriginPosition(children[0], 21), new OriginPosition(children[1], 22)],
    }, _t0, CancellationToken.None);

    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(1L).Because("an origin of an earlier release names no id, so nothing is resolved");
  }

  [Test]
  public async Task Fill_AnAnswerWithStreamVersions_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    var store = _store();

    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [] }, _t0, CancellationToken.None);
    var afterEarlier = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [], AnswersStreamVersions = true },
      _t0, CancellationToken.None);
    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [], AnswersStreamVersions = true },
      _t0.AddDays(1), CancellationToken.None);
    var afterThis = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(afterEarlier).IsNull().Because("an answer without stream versions is an earlier release's, which names no ids");
    await Assert.That(afterThis!.EventIds).IsEquivalentTo(children);
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_origin_answers_ids WHERE origin_service_id = @o AND recorded_at = @t",
      ("o", origin), ("t", _t0))).IsEqualTo(1L).Because("recorded once, by the first such answer");
  }

  [Test]
  public async Task Ask_AChildTheOriginAnswered_IsNotAskedAgain_AndOneWhoseAnswerWasLostIsAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(3);
    for (var k = 0; k < 3; k++) {
      await _heldAsync(conn, children[k], stream, origin, 21 + k, k + 1);
    }
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    var day = TimeSpan.FromDays(1);
    var asked = await store.AskPlacedChildrenAsync(10, day, _t0, CancellationToken.None);

    // The origin places the first without naming its id, answers the second unknown, and the third's answer is lost.
    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      Positions = [new OriginPosition(children[0], 21)],
      Unknown = [children[1]],
      AnswersStreamVersions = true,
    }, _t0, CancellationToken.None);
    var again = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(1), CancellationToken.None);

    await Assert.That(asked!.EventIds).IsEquivalentTo(children).Because("precondition");
    await Assert.That(again!.EventIds).IsEquivalentTo([children[2]])
      .Because("an origin that names ids answered the first two as it can; only the child whose answer was lost is asked again");
  }
}
