// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3010 (migration 1305): a composite child placed under its legacy id with no origin id recorded, in a stream recorded
/// as a settled identity difference (1304), is asked for its origin's id again, with the held set of its own prefix, at
/// most three times; once its id is recorded the stream's identity row is released so the audit compares it again.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1305_APlacedChildWithoutItsOriginsIdIsAskedForItAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1344_ALegacyChildWithoutItsFlagIsAskedInAnUnresolvedStream.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/OriginPositionStore.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
[Category("Integration")]
[Category("Shard2")]
public class PlacedChildReaskSqlTests : EFCoreTestBase {
  private const string TYPE = "Contracts.ReaskProbe, Contracts";
  private static readonly DateTimeOffset _t0 = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
  private const int NAMES_IDS = Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS;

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
    // Setup, not the statement under test: a seed of 120,000 rows outlasted Npgsql's default 30 s command timeout on a
    // loaded build server and failed the test with "Exception while reading from stream". The plans the test asserts are
    // read by _plansOfAsync, whose own timing is not what the test measures either.
    cmd.CommandTimeout = 0;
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

  // EventFlags.NoRebroadcast: composite fan-out stamps it on every child it expands, and has since composites were added.
  private const int COMPOSITE_CHILD = 4;

  // EventFlags.IntegrityExcluded.
  private const int EXCLUDED = 256;

  // An event received without an origin stream version is one the earlier release delivered, which kept none (#3087).
  private static Task _heldAsync(NpgsqlConnection conn, Guid id, Guid stream, Guid origin, long? position, int version,
      int flags = COMPOSITE_CHILD, long? originStreamVersion = null) =>
    _execAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                  origin_service_id, origin_commit_sequence, flags, origin_stream_version)
      VALUES (@id, @s, @s, 'Probe', @v, @t, nextval('wh_commit_seq'), NOW(), @o, @p, @f, @osv)
      """, ("id", id), ("s", stream), ("v", version), ("t", TYPE), ("o", origin), ("p", (object?)position ?? DBNull.Value),
      ("f", flags), ("osv", (object?)originStreamVersion ?? DBNull.Value));

  // An origin that answered as this release does, which names its ids.
  private static Task _answersIdsAsync(NpgsqlConnection conn, Guid origin) =>
    _execAsync(conn, "SELECT wh_record_origin_answers_ids(@o, NOW(), ARRAY[]::uuid[])", ("o", origin));

  // #3070: a settled identity difference is recorded unresolved; the re-ask resolves it, or records it lost.
  private static Task _identityRowAsync(NpgsqlConnection conn, Guid origin, Guid stream, string reason = "identity_unresolved") =>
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
    await _heldAsync(conn, lone, stream, origin, 23, 4, flags: 0);  // #3087: a legacy child carries no flag, and is asked all the same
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

    await Assert.That(first!.EventIds).IsEquivalentTo([children[0], lone])
      .Because("the placed events of the origin with no origin id recorded, in the identity stream, whatever their flag (#3087)");
    await Assert.That(first.PlacementReask).IsTrue();
    await Assert.That(first.OriginServiceId).IsEqualTo(origin);
    await Assert.That(tooSoon).IsNull();
    await Assert.That(second!.EventIds).IsEquivalentTo([children[0], lone]);
    await Assert.That(beforeDoubled).IsNull().Because("the wait doubles after each ask");
    await Assert.That(third!.EventIds).IsEquivalentTo([children[0], lone]);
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
  public async Task Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    var store = _store();

    // #3087: an answer from an instance below the level that names ids is not evidence that its origin names them, even
    // one that carries stream versions.
    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [], AnswersStreamVersions = true },
      _t0, CancellationToken.None);
    var afterEarlier = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [], IntegrityLevel = NAMES_IDS },
      _t0, CancellationToken.None);
    _ = await store.FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [], IntegrityLevel = NAMES_IDS },
      _t0.AddDays(1), CancellationToken.None);
    var afterThis = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(afterEarlier).IsNull().Because("an answer from an instance below the level that names ids names none");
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
      RequestId = asked!.RequestId,
      Positions = [new OriginPosition(children[0], 21)],
      Unknown = [children[1]],
      IntegrityLevel = NAMES_IDS,
    }, _t0, CancellationToken.None);
    var again = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(1), CancellationToken.None);

    await Assert.That(asked.EventIds).IsEquivalentTo(children).Because("precondition");
    await Assert.That(again!.EventIds).IsEquivalentTo([children[2]])
      .Because("an origin that names ids answered the first two as it can; only the child whose answer was lost is asked again");
  }

  /// <summary>
  /// #3087, the rolling deploy: an answer settles only the request it answers. The stream-version walk asks a placed child
  /// by the id it is held under, without the held set, and an instance that names ids answers it unknown there; that answer
  /// is to another question, so the child's re-ask stays open and is asked again, and the answer to the re-ask settles it.
  /// </summary>
  [Test]
  public async Task Fill_AnAnswerToAnotherRequest_LeavesAPlacedChildsReaskOpen_AndTheAnswerToItSettlesItAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    for (var k = 0; k < 2; k++) {
      await _heldAsync(conn, children[k], stream, origin, 21 + k, k + 1);
    }
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    var day = TimeSpan.FromDays(1);
    var asked = await store.AskPlacedChildrenAsync(10, day, _t0, CancellationToken.None);

    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      RequestId = TrackedGuid.New().Value,
      Unknown = [.. children],
      IntegrityLevel = NAMES_IDS,
    }, _t0, CancellationToken.None);
    var again = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(1), CancellationToken.None);
    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      RequestId = again!.RequestId,
      Unknown = [.. children],
      IntegrityLevel = NAMES_IDS,
    }, _t0.AddDays(1), CancellationToken.None);
    var settled = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(10), CancellationToken.None);

    await Assert.That(asked!.RequestId.HasValue).IsTrue().Because("a placed-child re-ask names the request it is asked under");
    await Assert.That(again.EventIds).IsEquivalentTo(children)
      .Because("an answer to another request (the stream-version walk's) does not settle the re-ask");
    await Assert.That(again.RequestId).IsNotEqualTo(asked.RequestId);
    await Assert.That(settled).IsNull().Because("the answer to the re-ask's own request, from an instance that names ids, settles it");
  }

  // ── round 11: candidates by the composite-child flag, a read bound per call, and the stream index only ─────────

  /// <summary>
  /// A consumer that consumes one child type of a composite holds one child under each composite's prefix, so no sibling
  /// shares it. Its flag still says a composite expanded it, so it is asked again; one excluded from integrity is not.
  /// </summary>
  [Test]
  public async Task Ask_AChildHeldAloneUnderItsCompositePrefix_IsAskedAgainAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var alone = _children(1)[0];
    var excluded = _children(1)[0];
    await _heldAsync(conn, alone, stream, origin, 21, 1);
    await _heldAsync(conn, excluded, stream, origin, 22, 2, flags: COMPOSITE_CHILD | EXCLUDED);
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNotNull().Because("a consumer holding one child type per composite has its children asked again too");
    await Assert.That(asked!.EventIds).IsEquivalentTo([alone])
      .Because("the composite child, alone under its prefix; the one excluded from integrity is not asked");
  }

  /// <summary>
  /// The ask reads at most <c>p_max_read</c> held events per call to find the children to ask again, and the next call
  /// goes on in the stream where the last one stopped, so a large identity backlog is read across calls, never in one.
  /// </summary>
  [Test]
  public async Task Ask_ReadsAtMostItsBoundOfHeldEventsPerCall_AndGoesOnWhereItStoppedAsync() {
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var (first, second) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var firstChildren = _children(5);
    var secondChildren = _children(2);
    for (var k = 0; k < firstChildren.Length; k++) {
      await _heldAsync(conn, firstChildren[k], first, origin, 21 + k, k + 1);
    }
    for (var k = 0; k < secondChildren.Length; k++) {
      await _heldAsync(conn, secondChildren[k], second, origin, 31 + k, k + 1);
    }
    await _identityRowAsync(conn, origin, first);
    await _identityRowAsync(conn, origin, second);
    await _answersIdsAsync(conn, origin);

    var found = new List<long>();
    for (var call = 0; call < 4; call++) {
      _ = await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reask_ask(1, INTERVAL '1 day', @now, p_max_read => 3)",
        ("now", _t0));
      found.Add(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks"));
    }

    await Assert.That(found).IsEquivalentTo(new List<long> { 3, 6, 7, 7 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("three held events read per call, each call going on where the last stopped, until both streams are read");
  }

  /// <summary>
  /// A stream read to its end is not read again while its identity row stands; recorded again by a later audit (its row
  /// released and settled once more), it is read again.
  /// </summary>
  [Test]
  public async Task Ask_AStreamReadToItsEnd_IsReadAgainOnlyOnceItsIdentityIsRecordedAgainAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    _ = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    // A child held after the stream was read: as a fill that placed it before its origin's id came would leave it.
    await _heldAsync(conn, children[1], stream, origin, 22, 2);

    var unchanged = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET lost_at = lost_at + INTERVAL '1 hour' WHERE stream_id = @s", ("s", stream));
    var again = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(unchanged).IsNull().Because("the stream was read to its end for the identity row it still holds");
    await Assert.That(again!.EventIds).IsEquivalentTo([children[1]])
      .Because("recorded again, the stream is read again, and the child held since is found");
  }

  /// <summary>
  /// The production shape that timed out (diagnosed on a consumer holding a large lane of one origin): the ask must read
  /// the identity streams through the stream index and never probe the origin's lane, so its cost follows the identity
  /// streams it reads, not the lane.
  /// </summary>
  [Test]
  public async Task Ask_OnALargeOriginLane_ReadsTheIdentityStreamsByTheStreamIndex_NeverTheOriginLaneAsync() {
    const int OTHERS = 120_000;
    const int LANE = 300;
    const int STREAMS = 20;
    const int CHILDREN = 3;
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using var conn = await dataSource.OpenConnectionAsync();
    var origin = TrackedGuid.New().Value;
    // A store far larger than the origin's lane, as a consumer of many origins holds: what made the planner prefer the lane.
    await _execAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                  origin_service_id, origin_commit_sequence, flags)
      SELECT gen_random_uuid(), x.s, x.s, 'Probe', 1, @t, nextval('wh_commit_seq'), NOW(), x.o, x.g, CASE WHEN x.lane THEN 4 ELSE 0 END
      FROM (SELECT g, gen_random_uuid() AS s, g <= {LANE} AS lane,
                   CASE WHEN g <= {LANE} THEN @o ELSE gen_random_uuid() END AS o
            FROM generate_series(1, {OTHERS + LANE}) AS g) x
      """, ("t", TYPE), ("o", origin));
    for (var s = 0; s < STREAMS; s++) {
      var stream = TrackedGuid.New().Value;
      var children = _children(CHILDREN);
      for (var k = 0; k < CHILDREN; k++) {
        await _heldAsync(conn, children[k], stream, origin, 100_000 + (s * CHILDREN) + k, k + 1);
      }
      await _identityRowAsync(conn, origin, stream);
    }
    await _answersIdsAsync(conn, origin);
    await _execAsync(conn, "ANALYZE wh_event_store; ANALYZE wh_integrity_ledger");

    var nodes = await _plansOfAsync(conn, "SELECT * FROM wh_placed_child_reask_ask(10, INTERVAL '1 day', NOW())");

    var reads = nodes.Where(n => n.Relation == "wh_event_store").ToList();
    Console.WriteLine($"#3067 re-ask: wh_event_store rows read {reads.Sum(n => n.RowsRead)} by "
      + string.Join(", ", reads.Select(n => $"{n.Type} {n.Index}").Distinct()) + $", over a lane of {LANE + (STREAMS * CHILDREN)}");
    await Assert.That(reads).IsNotEmpty().Because("precondition: the ask's statements were explained");
    await Assert.That(reads.Any(n => n.Type == "Seq Scan")).IsFalse().Because("the ask never scans the store");
    await Assert.That(reads.Any(n => n.Index == "idx_event_store_origin_lane")).IsFalse()
      .Because("the ask reads its identity streams by the stream index; probing the origin's lane per child timed out");
    await Assert.That(reads.Sum(n => n.RowsRead)).IsLessThanOrEqualTo(3L * STREAMS * CHILDREN)
      .Because("each held event of an identity stream is read a bounded number of times, never the origin's whole lane");
  }

  // ── round 11, #3067: an origin announces that it names its children's ids, in its addressed-delivery hello ───────

  // The origin as this service knows it from its checkpoints, and what its hello announced (the handshake records it).
  private static async Task _announcedAsync(NpgsqlConnection conn, Guid origin, string knownAs, string announcedAs, int level) {
    await _execAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, @n, 'origin.requests', NOW()) ON CONFLICT (origin_service_id) DO NOTHING
      """, ("o", origin), ("n", knownAs));
    await _execAsync(conn, "SELECT wh_record_service_integrity_level(@n, @l, NOW())", ("n", announcedAs), ("l", level));
  }

  /// <summary>
  /// Under stream order rule 1 a consumer whose held events are all positioned never asks its origin anything, so no
  /// answer ever says the origin names ids. The origin's hello announces it instead (startup and maintainer assignment), and
  /// its children are asked without waiting for an answer. The name is matched as the handshake normalizes it.
  /// </summary>
  [Test]
  public async Task Ask_AnOriginWhoseHelloAnnouncedItNamesIds_IsAsked_BeforeAnyAnswerAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _announcedAsync(conn, origin, knownAs: " Origin-Svc ", announcedAs: "origin-svc", level: 1);

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNotNull().Because("the origin's hello announced that it names its children's ids");
    await Assert.That(asked!.EventIds).IsEquivalentTo(children);
  }

  /// <summary>An older origin says hello without the capability (level 0), or says no hello at all: never asked.</summary>
  [Test]
  public async Task Ask_AnOriginThatAnnouncedNothing_IsNeverAskedAsync() {
    await using var conn = await _openAsync();
    var (older, silent) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    foreach (var origin in new[] { older, silent }) {
      var stream = TrackedGuid.New().Value;
      await _heldAsync(conn, _children(1)[0], stream, origin, 21, 1);
      await _identityRowAsync(conn, origin, stream);
    }
    await _announcedAsync(conn, older, knownAs: "older-svc", announcedAs: "older-svc", level: 0);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'silent-svc', 'silent.requests', NOW())
      """, ("o", silent));

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNull().Because("an origin that did not announce the capability names no ids, so it is never asked");
  }

  /// <summary>
  /// #3087, a rolling deploy: a new copy of the origin announced the capability, while an old copy answers the asks without
  /// the children's ids. The old copy's answers are below the level the question needs, so they are not evidence: they
  /// settle nothing and spend none of the child's bounded asks, and the question stays open, asked again at its interval.
  /// The new copy's answer, which names the ids, settles it.
  /// </summary>
  [Test]
  public async Task Ask_ANewCopyAnnounces_WhileAnOldCopyAnswers_TheOldCopysAnswersSpendNothing_AndTheNewCopysSettlesItAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _announcedAsync(conn, origin, knownAs: "origin-svc", announcedAs: "origin-svc", level: 1);
    var store = _store();

    var asks = 0;
    for (var day = 0; day < 6; day++) {
      var ask = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(day), CancellationToken.None);
      if (ask is null) {
        continue;
      }
      asks++;
      // The old copy answers as an earlier release does: positions, no origin ids, and no level.
      _ = await store.FillAsync(new OriginPositionsAnswer {
        OriginServiceId = origin,
        RequestId = ask.RequestId,
        Positions = [new OriginPosition(children[0], 21), new OriginPosition(children[1], 22)],
      }, _t0.AddDays(day), CancellationToken.None);
    }
    var last = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(6), CancellationToken.None);
    var (copy0, copy1) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      RequestId = last!.RequestId,
      Positions = [new OriginPosition(children[0], 21) { OriginEventId = copy0 }, new OriginPosition(children[1], 22) { OriginEventId = copy1 }],
      IntegrityLevel = NAMES_IDS,
    }, _t0.AddDays(6), CancellationToken.None);

    await Assert.That(asks).IsEqualTo(6).Because("an old copy's answer spends none of the bounded asks: the question stays open");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = ANY(@ids)",
      ("ids", children))).IsEqualTo(2L).Because("the new copy's answer names both ids, and they are recorded");
    await Assert.That(await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(40), CancellationToken.None)).IsNull()
      .Because("a child whose id is recorded is asked no more");
  }

  /// <summary>
  /// #3087: an old copy's answer to a placed-child re-ask, received through the answer receptor, is counted in
  /// <c>incompatible_answers{kind=placed_child_ids}</c> once per answer, as the composite-child unknowns of such a copy are,
  /// and the asks it answered are given back: the question stays open and is asked again at its interval.
  /// </summary>
  [Test]
  public async Task AnswerReceptor_AnOldCopysAnswerToAPlacedChildReask_IsCountedAsIncompatible_AndTheAskStaysOpenAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _announcedAsync(conn, origin, knownAs: "origin-svc", announcedAs: "origin-svc", level: 1);
    var store = _store();
    var ask = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    await using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    var factory = meters.GetRequiredService<IMeterFactory>();
    var incompatible = new List<(long Value, object? Kind)>();
    using var listener = new MeterListener {
      InstrumentPublished = (instrument, l) => {
        if (instrument.Meter.Scope == factory && instrument.Name == "whizbang.stream_integrity.incompatible_answers") {
          l.EnableMeasurementEvents(instrument);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "kind") {
          incompatible.Add((value, tag.Value));
        }
      }
    });
    listener.Start();
    var metrics = new StreamIntegrityMetrics(new WhizbangMetrics(meterFactory: factory));
    await using var services = new ServiceCollection()
      .AddSingleton(new PostgresArchiveConnection(async ct => {
        var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
      }, "public"))
      .AddSingleton(metrics)
      .BuildServiceProvider();
    var receptor = new OriginPositionsAnswerReceptor(services.GetRequiredService<IServiceScopeFactory>(),
      NullLogger<OriginPositionsAnswerReceptor>.Instance);

    // The old copy answers as an earlier release does: positions, no origin ids, and no level.
    await receptor.HandleAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      OriginServiceName = "origin-svc",
      RequestId = ask!.RequestId,
      Positions = [new OriginPosition(children[0], 21), new OriginPosition(children[1], 22)],
    });

    listener.RecordObservableInstruments();
    await Assert.That(incompatible).IsEquivalentTo(new (long, object?)[] { (1L, "placed_child_ids") })
      .Because("the answer to a question its level cannot answer is counted once, by its kind");
    var again = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(1), CancellationToken.None);
    await Assert.That(again).IsNotNull().Because("the asks the old copy answered were given back, so the question stays open");
    await Assert.That(again!.EventIds).IsEquivalentTo(children);
  }

  /// <summary>
  /// The handshake records an announcement through the service's directory store, in its own database: a consumer that
  /// restarts reads it at once and keeps asking, without waiting for the origin's next hello. A later reply without the
  /// capability (an older copy) records none: a stream recorded after it is not read for children to ask, while a child
  /// already asked keeps its bounded asks.
  /// </summary>
  [Test]
  public async Task Ask_AnAnnouncementRecordedByTheDirectoryStore_SurvivesARestartAsync() {
    await using var conn = await _openAsync();
    var (origin, stream, later) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'Origin Svc', 'origin.requests', NOW())
      """, ("o", origin));
    Whizbang.Data.Postgres.Addressing.PgConsumerDirectoryStore directory() => new(
      Microsoft.Extensions.Options.Options.Create(new Whizbang.Core.Notifications.WhizbangNotificationOptions()),
      new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
      new Whizbang.Data.Postgres.Notifications.DriverConnectionStringFallback(ConnectionString));

    await directory().RecordIntegrityLevelAsync("Origin Svc", Whizbang.Core.Addressing.IntegrityCapability.NAMES_COMPOSITE_CHILD_IDS,
      CancellationToken.None);
    // A restart: a new store and a new fill, over the same database.
    var afterRestart = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);
    await directory().RecordIntegrityLevelAsync("ORIGIN SVC", Whizbang.Core.Addressing.IntegrityCapability.NONE, CancellationToken.None);
    var laterChild = _children(1)[0];
    await _heldAsync(conn, laterChild, later, origin, 31, 1);
    await _identityRowAsync(conn, origin, later);
    var afterOlderReply = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(1), CancellationToken.None);

    await Assert.That(afterRestart!.EventIds).IsEquivalentTo(children)
      .Because("the announcement is kept in the database, under the name as the handshake normalizes it");
    await Assert.That(afterOlderReply!.EventIds).IsEquivalentTo(children)
      .Because("the latest heard wins: the later stream is not read, while the children already asked keep their bounded asks");
  }

  // ── #3070: identity unresolved, bounded ─────────────────────────────────────────────────────────────────────

  private static Task<long> _reasonCountAsync(NpgsqlConnection conn, Guid stream, string reason) =>
    _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND lost_reason = @r", ("s", stream), ("r", reason));

  /// <summary>
  /// An unresolved row becomes a recorded loss with its reason once each of its children was asked the bounded number of
  /// times and the last ask's answer had its wait, without the origin naming an id: not before, and never asked again.
  /// </summary>
  [Test]
  public async Task Ask_AnUnresolvedRow_BecomesARecordedLoss_OnceItsChildrenWereAskedTheBoundedTimes_AndTheLastAnswerHadItsWaitAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    await _heldAsync(conn, children[0], stream, origin, 21, 1);
    await _heldAsync(conn, children[1], stream, origin, 22, 2);
    await _identityRowAsync(conn, origin, stream);
    await _announcedAsync(conn, origin, knownAs: "origin-svc", announcedAs: "origin-svc", level: 1);
    var store = _store();
    var day = TimeSpan.FromDays(1);

    // Asked on days 0, 1 and 3 (the wait doubling); the third ask's answer may come until day 7.
    foreach (var d in new[] { 0, 1, 3 }) {
      _ = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(d), CancellationToken.None);
    }
    var beforeTheLastWait = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(6), CancellationToken.None);
    var stillUnresolved = await _reasonCountAsync(conn, stream, "identity_unresolved");
    var afterIt = await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(7), CancellationToken.None);

    await Assert.That(beforeTheLastWait).IsNull();
    await Assert.That(stillUnresolved).IsEqualTo(1L).Because("the third ask's answer may still come: it is not a loss yet");
    await Assert.That(afterIt).IsNull().Because("asked the bounded number of times, it is never asked again");
    await Assert.That(await _reasonCountAsync(conn, stream, "identity")).IsEqualTo(1L)
      .Because("the bounded asks are spent without an id: a recorded loss, with its reason");
  }

  /// <summary>
  /// An origin that never announced that it names ids (an older release) is never asked, so nothing is spent: its rows stay
  /// unresolved, holding the seal, however long, and are never timed out into losses.
  /// </summary>
  [Test]
  public async Task Ask_AnOriginThatNeverAnnounces_KeepsItsRowsUnresolved_WithNoTimeoutAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _heldAsync(conn, _children(1)[0], stream, origin, 21, 1);
    await _identityRowAsync(conn, origin, stream);
    var store = _store();

    foreach (var d in new[] { 0, 30, 400 }) {
      _ = await store.AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0.AddDays(d), CancellationToken.None);
    }

    await Assert.That(await _reasonCountAsync(conn, stream, "identity_unresolved")).IsEqualTo(1L)
      .Because("the seal never passes unverified data: no timeout turns it into a loss");
  }

  /// <summary>
  /// A stream with no event to ask is spent at once: nothing can resolve it, so it is a recorded loss. Its one event is
  /// excluded from integrity, so it is never asked (#3087 asks an unflagged legacy child, never an excluded one).
  /// </summary>
  [Test]
  public async Task Ask_AnUnresolvedStreamWithNoChildToAsk_IsARecordedLossOnceItWasReadAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _heldAsync(conn, TrackedGuid.New().Value, stream, origin, 21, 1, flags: EXCLUDED);
    await _identityRowAsync(conn, origin, stream);
    await _announcedAsync(conn, origin, knownAs: "origin-svc", announcedAs: "origin-svc", level: 1);

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNull();
    await Assert.That(await _reasonCountAsync(conn, stream, "identity")).IsEqualTo(1L);
  }

  // ── #3087, the owner's decision: a legacy child carries no composite-child flag ────────────────────────────────

  /// <summary>
  /// #3087, a rolling deploy: a composite child placed by correspondence while both sides ran the earlier release carries
  /// no composite-child flag (that release stamped none on the consumer's copy) and no origin id. In a stream recorded
  /// identity unresolved for its origin it is asked all the same, beside a flagged child, and the answer to its request,
  /// from an instance that names ids, records its origin id and settles it. An event excluded from integrity, and one not
  /// yet placed, are not asked.
  /// </summary>
  [Test]
  public async Task Ask_AnUnflaggedLegacyChild_InAnIdentityUnresolvedStream_IsAsked_AndTheAnswerToItsRequestSettlesItAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(4);
    await _heldAsync(conn, children[0], stream, origin, 21, 1, flags: 0);          // the legacy child: no flag
    await _heldAsync(conn, children[1], stream, origin, 22, 2);                    // flagged
    await _heldAsync(conn, children[2], stream, origin, 23, 3, flags: EXCLUDED);   // excluded from integrity
    await _heldAsync(conn, children[3], stream, origin, null, 4, flags: 0);        // not placed: the walk asks it, not this
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);
    var store = _store();
    var day = TimeSpan.FromDays(1);

    var asked = await store.AskPlacedChildrenAsync(10, day, _t0, CancellationToken.None);
    var (legacyOriginId, flaggedOriginId) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    _ = await store.FillAsync(new OriginPositionsAnswer {
      OriginServiceId = origin,
      RequestId = asked!.RequestId,
      Positions = [
        new OriginPosition(children[0], 21) { OriginEventId = legacyOriginId },
        new OriginPosition(children[1], 22) { OriginEventId = flaggedOriginId },
      ],
      IntegrityLevel = NAMES_IDS,
    }, _t0, CancellationToken.None);

    await Assert.That(asked.EventIds).IsEquivalentTo([children[0], children[1]])
      .Because("in an identity-unresolved stream every placed event of the origin with no origin id is asked, flagged or not");
    await Assert.That(await _countAsync(conn,
      "SELECT count(*) FROM wh_placed_child_origin_ids WHERE event_id = @e AND origin_event_id = @o AND origin_service_id = @s",
      ("e", children[0]), ("o", legacyOriginId), ("s", origin))).IsEqualTo(1L)
      .Because("the answer to its request names the legacy child's origin id, and it is recorded");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream)))
      .IsEqualTo(0L).Because("with its children's ids recorded, the stream is compared again rather than recorded lost");
    await Assert.That(await store.AskPlacedChildrenAsync(10, day, _t0.AddDays(40), CancellationToken.None)).IsNull()
      .Because("a child whose id is recorded is asked no more");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks")).IsEqualTo(0L);
  }

  /// <summary>
  /// #3087, the owner's decision: an unflagged event is a legacy child only when it was received without an origin stream
  /// version, as the earlier release delivered every event. A live event appended to an identity-unresolved stream after
  /// the upgrade carries its origin stream version, so it is never asked by position, while a legacy child in the same
  /// stream still is. A flagged child is asked as before, whatever it carries.
  /// </summary>
  [Test]
  public async Task Ask_ALiveEventAppendedAfterTheUpgrade_IsNeverAskedByPosition_WhileALegacyChildInTheSameStreamIsAsync() {
    await using var conn = await _openAsync();
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var children = _children(2);
    var live = TrackedGuid.New().Value;
    await _heldAsync(conn, children[0], stream, origin, 21, 1, flags: 0);                              // legacy: no version
    await _heldAsync(conn, children[1], stream, origin, 22, 2, originStreamVersion: 2);              // flagged, with a version
    await _heldAsync(conn, live, stream, origin, 23, 3, flags: 0, originStreamVersion: 3);           // live, after the upgrade
    await _identityRowAsync(conn, origin, stream);
    await _answersIdsAsync(conn, origin);

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNotNull().Because("the legacy child and the flagged child are asked");
    await Assert.That(asked!.EventIds).IsEquivalentTo([children[0], children[1]])
      .Because("a live event carries its origin stream version: it is no legacy child, and is never asked by position");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks WHERE event_id = @e", ("e", live)))
      .IsEqualTo(0L);
  }

  /// <summary>
  /// #3087: the widened candidates are read only from streams recorded identity unresolved for the event's own origin. An
  /// unflagged event of an origin that names ids, in a stream with no ledger row, one recorded lost, one the origin cannot
  /// compare, or one unresolved only for another origin, is never asked.
  /// </summary>
  [Test]
  public async Task Ask_AnUnflaggedEvent_OutsideAStreamUnresolvedForItsOrigin_IsNeverAskedAsync() {
    await using var conn = await _openAsync();
    var (origin, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var (plain, lost, uncomparable, foreign) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _heldAsync(conn, TrackedGuid.New().Value, plain, origin, 21, 1, flags: 0);
    await _heldAsync(conn, TrackedGuid.New().Value, lost, origin, 22, 1, flags: 0);
    await _identityRowAsync(conn, origin, lost, reason: "identity");
    await _heldAsync(conn, TrackedGuid.New().Value, uncomparable, origin, 23, 1, flags: 0);
    await _identityRowAsync(conn, origin, uncomparable, reason: "uncomparable");
    await _heldAsync(conn, TrackedGuid.New().Value, foreign, origin, 24, 1, flags: 0);
    await _identityRowAsync(conn, other, foreign);
    await _answersIdsAsync(conn, origin);
    await _answersIdsAsync(conn, other);

    var asked = await _store().AskPlacedChildrenAsync(10, TimeSpan.FromDays(1), _t0, CancellationToken.None);

    await Assert.That(asked).IsNull().Because("only a stream unresolved for the event's own origin is read for events to ask");
    await Assert.That(await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks")).IsEqualTo(0L);
  }

  /// <summary>
  /// #3087: with the flag no longer a filter, the ask still reads only the identity streams, through the stream index. On
  /// a large store holding a long lane of the origin's unflagged events in streams that are not identity unresolved, one
  /// call reads at most its page of held events (<c>p_max_read</c>) and takes the legacy children in it; the identity
  /// streams past its page wait for the next call.
  /// </summary>
  [Test]
  public async Task Ask_UnflaggedLegacyChildren_OnALargeStore_OneCallReadsAtMostItsPage_ByTheStreamIndexAsync() {
    const int OTHERS = 60_000;
    const int LANE = 20_000;
    const int STREAMS = 40;
    const int CHILDREN = 5;
    const long PAGE = 50;
    const int BATCH = 10;
    await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
    await using var conn = await dataSource.OpenConnectionAsync();
    var origin = TrackedGuid.New().Value;
    // The origin's long lane of unflagged, positioned events, one per stream, none identity unresolved, among other origins.
    await _execAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, commit_sequence, created_at,
                                  origin_service_id, origin_commit_sequence, flags)
      SELECT gen_random_uuid(), x.s, x.s, 'Probe', 1, @t, nextval('wh_commit_seq'), NOW(), x.o, x.g, 0
      FROM (SELECT g, gen_random_uuid() AS s, CASE WHEN g <= {LANE} THEN @o ELSE gen_random_uuid() END AS o
            FROM generate_series(1, {OTHERS + LANE}) AS g) x
      """, ("t", TYPE), ("o", origin));
    for (var s = 0; s < STREAMS; s++) {
      var stream = TrackedGuid.New().Value;
      var children = _children(CHILDREN);
      for (var k = 0; k < CHILDREN; k++) {
        await _heldAsync(conn, children[k], stream, origin, 100_000 + (s * CHILDREN) + k, k + 1, flags: 0);
      }
      await _identityRowAsync(conn, origin, stream);
    }
    await _answersIdsAsync(conn, origin);
    await _execAsync(conn, "ANALYZE wh_event_store; ANALYZE wh_integrity_ledger");

    var nodes = await _plansOfAsync(conn, $"SELECT * FROM wh_placed_child_reask_ask({BATCH}, INTERVAL '1 day', NOW(), p_max_read => {PAGE})");
    var taken = await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reasks");
    var streamsRead = await _countAsync(conn, "SELECT count(*) FROM wh_placed_child_reask_streams");

    var reads = nodes.Where(n => n.Relation == "wh_event_store").ToList();
    var rowsRead = reads.Sum(n => n.RowsRead);
    Console.WriteLine($"#3087 widened re-ask: wh_event_store rows read {rowsRead} by "
      + string.Join(", ", reads.Select(n => $"{n.Type} {n.Index}").Distinct())
      + $", page {PAGE}, children taken {taken}, streams read {streamsRead} of {STREAMS}, lane {LANE}, store {OTHERS + LANE + (STREAMS * CHILDREN)}");
    await Assert.That(taken).IsEqualTo(PAGE).Because("one call takes the unflagged legacy children of its page, and no more");
    await Assert.That(streamsRead).IsEqualTo(PAGE / CHILDREN).Because("the identity streams past the page wait for the next call");
    await Assert.That(reads).IsNotEmpty().Because("precondition: the ask's statements were explained");
    await Assert.That(reads.Any(n => n.Type == "Seq Scan")).IsFalse().Because("the ask never scans the store");
    await Assert.That(reads.Any(n => n.Index == "idx_event_store_origin_lane")).IsFalse()
      .Because("the ask reads its identity streams by the stream index, never the origin's lane");
    await Assert.That(rowsRead).IsLessThanOrEqualTo((2 * PAGE) + BATCH)
      .Because("the page, the spent check over the streams the page read to their end, and the asked batch by its key");
  }

  private sealed record PlanNode(string Type, string? Relation, string? Index, long RowsRead);

  // Every statement the call runs, nested ones included, as auto_explain reports it (ANALYZE, so rows are actual).
  private static async Task<IReadOnlyList<PlanNode>> _plansOfAsync(NpgsqlConnection conn, string sql) {
    var notices = new List<string>();
    void Collect(object? _, NpgsqlNoticeEventArgs e) => notices.Add(e.Notice.MessageText);
    await _execAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_timing = off;
      SET auto_explain.log_nested_statements = on;
      SET auto_explain.log_format = 'json';
      SET auto_explain.log_level = 'notice';
      """);
    conn.Notice += Collect;
    await _execAsync(conn, sql);
    conn.Notice -= Collect;
    await _execAsync(conn, "SET auto_explain.log_min_duration = -1");
    var nodes = new List<PlanNode>();
    foreach (var notice in notices.Where(n => n.Contains("\"Plan\"", StringComparison.Ordinal))) {
      using var document = JsonDocument.Parse(notice[notice.IndexOf('{', StringComparison.Ordinal)..]);
      _flatten(document.RootElement.GetProperty("Plan"), nodes);
    }
    return nodes;
  }

  private static void _flatten(JsonElement node, List<PlanNode> nodes) {
    if (node.TryGetProperty("Plans", out var children)) {
      foreach (var child in children.EnumerateArray()) {
        _flatten(child, nodes);
      }
    }
    var loops = node.GetProperty("Actual Loops").GetDouble();
    nodes.Add(new PlanNode(
      node.GetProperty("Node Type").GetString()!,
      node.TryGetProperty("Relation Name", out var relation) ? relation.GetString() : null,
      node.TryGetProperty("Index Name", out var index) ? index.GetString() : null,
      (long)((node.GetProperty("Actual Rows").GetDouble()
        + (node.TryGetProperty("Rows Removed by Filter", out var removed) ? removed.GetDouble() : 0)
        + (node.TryGetProperty("Rows Removed by Index Recheck", out var recheck) ? recheck.GetDouble() : 0)) * loops)));
  }
}
