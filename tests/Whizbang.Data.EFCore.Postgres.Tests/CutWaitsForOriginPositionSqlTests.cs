// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2700: a cut waits until a received event has its origin position. A received event stored without one is counted only
/// in its origin lane's open window; a cut used to carry it into the removed row at epoch -1, which only the open window adds
/// back, so every closed window that held it read short by it for good. Now (migration 801) the cut gate holds a stream that
/// holds such an event from an origin this service audits until the position fill supplies the position, and names the
/// origin it waits on; the fill makes the held stream due at once. An event a cut already carried without a position is
/// recorded, asked for like a held one, and placed into its window when its position arrives, so the closed window it
/// belongs to answers in full.
/// </summary>
/// <docs>resilience/stream-integrity#a-cut-waits-for-a-received-events-position</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/801_ACutWaitsForAReceivedEventsPosition.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
public class CutWaitsForOriginPositionSqlTests : EFCoreTestBase {
  private const string TYPE = "Whizbang.Tests.PositionWaitEvent, Whizbang.Tests";
  private const int INTEGRITY_EXCLUDED = 256;
  private const int SUPERSEDING = 128;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _recheck = TimeSpan.FromDays(1);

  // ── the gate ─────────────────────────────────────────────────────────

  /// <summary>The issue's acceptance test: fold a closed window holding a received event with no position, archive its
  /// stream, fold again; the two answers are equal. The archive waits for the position, then the answer stays.</summary>
  [Test]
  public async Task Archive_OfAReceivedEventWithNoPosition_FromAnAuditedOrigin_WaitsForIt_AndTheClosedWindowAnswersTheSameAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null]);
    var other = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 4, 5, 6, 7, 8]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, origin, sealedThrough: 100);

    var held = await _archiveAsync(conn, stream);
    var filled = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 3)] },
      _t0, CancellationToken.None);
    var before = await _windowAsync(conn, origin, 0, 4);
    var total = await _typeAnswerAsync(conn, origin);
    var archived = await _archiveAsync(conn, stream);

    await Assert.That(held).IsEqualTo(ArchiveStatus.AWAITING_SEAL)
      .Because("the event has no position yet, and its origin is audited here, so its position will come");
    await Assert.That(filled.Filled).IsEqualTo(1);
    await Assert.That(archived).IsEqualTo("archived").Because("once the position is filled, nothing holds the stream");
    await Assert.That(before).IsEqualTo(await _expectedAsync(conn, ids[0], other[0], ids[1]))
      .Because("the window [0, 4) holds positions 1, 2 and 3");
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(before)
      .Because("a cut of positioned history carries it into its own epoch, so the closed window answers the same");
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total);
  }

  [Test]
  public async Task Archive_OfAReceivedEventWithNoPosition_FromAnOriginNothingAudits_IsNotHeld_AsItsSealIsNotAsync() {
    await using var conn = await _openAsync();
    var unknownOrigin = (Guid)TrackedGuid.New();
    var noAddress = (Guid)TrackedGuid.New();
    var first = (Guid)TrackedGuid.New();
    var second = (Guid)TrackedGuid.New();
    _ = await _receiveAsync(conn, unknownOrigin, first, [null]);
    _ = await _receiveAsync(conn, noAddress, second, [null]);
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', NULL, NOW())
      """, ("o", noAddress));
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");

    await Assert.That(await _archiveAsync(conn, first)).IsEqualTo("archived")
      .Because("this service never heard from that origin, so nothing would ever ask it for the position");
    await Assert.That(await _archiveAsync(conn, second)).IsEqualTo("archived")
      .Because("a known origin with no request address is not asked either (560): waiting would hold the stream forever");
    await Assert.That(await _scalarAsync(conn,
        "SELECT COUNT(*) FROM wh_unplaced_carried_events WHERE stream_id = ANY(@s) AND placed_position IS NULL",
        ("s", new[] { first, second })))
      .IsEqualTo(2L).Because("each is carried and recorded, so it can be placed if its origin is ever audited");
  }

  [Test]
  public async Task Record_OfACutHeldForAPosition_NamesTheOrigin_StaysHeldOnAnUnknownAnswer_AndLetsGoOnceExcludedAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null]);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 3, 4, 5]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, origin, sealedThrough: 100);
    var coordinator = _coordinator();

    var refusals = await coordinator.RecordCutAwaitingSealAsync(stream, "archive", null, _t0);
    var row = await _heldRowAsync(conn, stream);
    var answered = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [ids[1]] },
      _t0, CancellationToken.None);
    var stillHeld = await _archiveAsync(conn, stream);
    var unfilled = (await _store().UnfilledAsync(CancellationToken.None)).Single(u => u.OriginServiceId == origin).Unfilled;
    await _executeAsync(conn, "UPDATE wh_event_store SET flags = COALESCE(flags, 0) | @f WHERE event_id = @id",
      ("f", INTEGRITY_EXCLUDED), ("id", ids[1]));

    await Assert.That(refusals).IsEqualTo(1);
    await Assert.That(row).IsEqualTo(((Guid?)null, (long?)null, (Guid?)origin))
      .Because("no seal holds it; the position of an event from that origin does, and the row names the origin");
    await Assert.That(answered.UnknownRecorded).IsEqualTo(1);
    await Assert.That(stillHeld).IsEqualTo(ArchiveStatus.AWAITING_SEAL)
      .Because("an origin that cannot place the event does not make the position known: the stream stays held");
    await Assert.That(unfilled).IsEqualTo(1L).Because("and stays visible in the count of events waiting for a position");
    await Assert.That(await _archiveAsync(conn, stream)).IsEqualTo("archived")
      .Because("an event an operator excluded from integrity is counted by no digest, so it holds nothing");
  }

  [Test]
  public async Task Fill_OfThePositionAHeldStreamWaitsOn_MakesItDueAtOnce_AndLeavesAStreamTheSealHoldsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var waiting = (Guid)TrackedGuid.New();
    var sealHeld = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, waiting, [1, null]);
    _ = await _receiveAsync(conn, origin, sealHeld, [2, 3, 4, 5]);
    await _sealAsync(conn, width: 2);
    await _auditAsync(conn, origin, sealedThrough: 2);
    var coordinator = _coordinator();
    _ = await coordinator.RecordCutAwaitingSealAsync(waiting, "archive", null, _t0);
    _ = await coordinator.RecordCutAwaitingSealAsync(sealHeld, "archive", null, _t0);
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET disposition_due_at = @d WHERE stream_id = ANY(@s)",
      ("d", _t0.AddDays(1)), ("s", new[] { waiting, sealHeld }));

    _ = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 6)] },
      _t0.AddHours(1), CancellationToken.None);

    await Assert.That(await _dueAsync(conn, waiting)).IsEqualTo(_t0)
      .Because("the position it waited on is filled, so the next run retries it instead of waiting out its backoff");
    await Assert.That(await _dueAsync(conn, sealHeld)).IsEqualTo(_t0.AddDays(1))
      .Because("a stream the seal holds waits for the seal, not for a position");
  }

  // ── events a cut already carried without a position ──────────────────

  [Test]
  public async Task ACutWithTheGateOff_RecordsWhatItCarriesUnplaced_TheAskAsksForIt_AndTheFillPlacesItInItsClosedWindowAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null, null]);
    var other = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 4, 6, 7, 8, 9, 10]);
    await _sealAsync(conn, width: 2);
    var total = await _typeAnswerAsync(conn, origin);

    var archived = await _archiveAsync(conn, stream);
    var short_ = await _windowAsync(conn, origin, 0, 4);
    var waiting = (await _store().UnfilledAsync(CancellationToken.None)).Single(u => u.OriginServiceId == origin).Unfilled;
    var ask = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0, CancellationToken.None);
    var answer = new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 3), new(ids[2], 5)] };
    var filled = await _store().FillAsync(answer, _t0, CancellationToken.None);

    await Assert.That(archived).IsEqualTo("archived").Because("the gate is off: nothing holds a cut");
    await Assert.That(short_).IsEqualTo(await _expectedAsync(conn, ids[0], other[0])).Because("until their positions are known, the two count only in the open window");
    await Assert.That(waiting).IsEqualTo(2L).Because("a carried event still waiting for its position is counted as waiting");
    await Assert.That(ask!.EventIds).IsEquivalentTo([ids[1], ids[2]]).Because("the walk asks for carried events as for held ones");
    await Assert.That(filled.Filled).IsEqualTo(2);
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(await _expectedAsync(conn, ids[0], other[0], ids[1]))
      .Because("the event placed at 3 now counts in the sealed epoch [2, 4), so the closed window answers in full");
    await Assert.That(await _windowAsync(conn, origin, 4, 6)).IsEqualTo(await _expectedAsync(conn, other[1], ids[2]));
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total)
      .Because("placing moves the events from the open window into their epochs: the whole answer never changes");
    await Assert.That((await _store().UnfilledAsync(CancellationToken.None)).Any(u => u.OriginServiceId == origin)).IsFalse();
    await Assert.That((await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0.AddHours(1), CancellationToken.None))!.EventIds).IsEmpty()
      .Because("a placed event is never asked again");
    var again = new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 9)] };
    await Assert.That((await _store().FillAsync(again, _t0, CancellationToken.None)).Filled).IsEqualTo(0).Because("a placed event is never placed twice");
  }

  [Test]
  public async Task ACarriedEventAnsweredUnknown_IsNotAskedAgain_StaysWaiting_AndKeepsCountingInTheOpenWindowAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null]);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 3, 4, 5]);
    await _sealAsync(conn, width: 2);
    _ = await _archiveAsync(conn, stream);
    var total = await _typeAnswerAsync(conn, origin);

    var answered = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [ids[1]] },
      _t0, CancellationToken.None);

    await Assert.That(answered.UnknownRecorded).IsEqualTo(1);
    await Assert.That((await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0, CancellationToken.None))!.EventIds).IsEmpty()
      .Because("an origin that cannot place it is not asked again");
    await Assert.That((await _store().UnfilledAsync(CancellationToken.None)).Single(u => u.OriginServiceId == origin).Unfilled)
      .IsEqualTo(1L).Because("it is still waiting, and visible as such");
    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total).Because("it keeps counting where it did");
  }

  [Test]
  public async Task ACarriedEventAnsweredUnknown_IsAskedAgainAfterTheRecheckInterval_ButNeverByThePreviousReleasesFormAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, stream, [1, null]);
    _ = await _archiveAsync(conn, stream);
    _ = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Unknown = [ids[1]] },
      _t0, CancellationToken.None);

    var previousRelease = await _askIdsAsync(conn, "SELECT event_ids FROM wh_origin_position_ask(10, INTERVAL '30 minutes', @n)",
      _t0.AddDays(2));
    var rechecked = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0.AddDays(3), CancellationToken.None);
    var soonAfter = await _store().AskAsync(10, TimeSpan.FromMinutes(30), _recheck, _t0.AddDays(3).AddHours(1), CancellationToken.None);

    await Assert.That(previousRelease).IsEmpty()
      .Because("the three argument form a previous release calls never asks an unknown answer again (800)");
    await Assert.That(rechecked!.EventIds).IsEquivalentTo([ids[1]])
      .Because("a carried event's unknown answer is rechecked after the interval, as a held one's is (800)");
    await Assert.That(soonAfter!.EventIds).IsEmpty().Because("and then waits the whole interval again");
  }

  [Test]
  public async Task Restore_OfPlacedAndUnplacedCarriedEvents_LeavesTheAnswerAsBeforeTheArchive_AndForgetsTheirRecordsAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var placed = (Guid)TrackedGuid.New();
    var unplaced = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, placed, [1, null]);
    _ = await _receiveAsync(conn, origin, unplaced, [null]);
    _ = await _receiveAsync(conn, origin, (Guid)TrackedGuid.New(), [2, 4, 5, 6]);
    await _sealAsync(conn, width: 2);
    var total = await _typeAnswerAsync(conn, origin);
    var window = await _windowAsync(conn, origin, 0, 4);
    _ = await _archiveAsync(conn, placed);
    _ = await _archiveAsync(conn, unplaced);
    _ = await _store().FillAsync(new OriginPositionsAnswer { OriginServiceId = origin, Positions = [new(ids[1], 3)] },
      _t0, CancellationToken.None);

    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", placed));
    await _executeAsync(conn, "SELECT * FROM wh_restore_archived_stream(@s)", ("s", unplaced));

    await Assert.That(await _typeAnswerAsync(conn, origin)).IsEqualTo(total)
      .Because("each restored event is back in the store without its position, counted in the open window as before");
    await Assert.That(await _windowAsync(conn, origin, 0, 4)).IsEqualTo(window)
      .Because("the epoch the placed event was moved into is refolded without it");
    await Assert.That(await _scalarAsync(conn, "SELECT COUNT(*) FROM wh_unplaced_carried_events WHERE stream_id = ANY(@s)",
      ("s", new[] { placed, unplaced }))).IsEqualTo(0L).Because("a restored event is held again, and asked for as a held one");
  }

  [Test]
  public async Task Backfill_RecordsArchivedUnpositionedEventsACutCarried_NotABucketThatCarriedNothing_NorASupersedingOneAsync() {
    await using var conn = await _openAsync();
    var origin = (Guid)TrackedGuid.New();
    var carried = (Guid)TrackedGuid.New();
    var neverCarried = (Guid)TrackedGuid.New();
    var superseding = (Guid)TrackedGuid.New();
    var ids = await _receiveAsync(conn, origin, carried, [1, null, null]);
    _ = await _receiveAsync(conn, origin, neverCarried, [null]);
    var supersedingIds = await _receiveAsync(conn, origin, superseding, [null]);
    foreach (var stream in new[] { carried, neverCarried, superseding }) {
      _ = await _archiveAsync(conn, stream);
    }
    // As archived before 801: nothing recorded. One bucket as archived before cuts carried (460); one superseding row,
    // whose digest counts its key's slot, which the archive cannot name.
    await _executeAsync(conn, "DELETE FROM wh_unplaced_carried_events");
    await _executeAsync(conn, "UPDATE wh_stream_digests SET carried_count = 0 WHERE stream_id = @s", ("s", neverCarried));
    await _executeAsync(conn, "UPDATE wh_event_archive SET flags = COALESCE(flags, 0) | @f WHERE event_id = @id",
      ("f", SUPERSEDING), ("id", supersedingIds[0]));

    var recorded = await _scalarAsync(conn, "SELECT _wh_backfill_unplaced_carried_events()");

    await Assert.That(recorded).IsEqualTo(2L);
    await Assert.That(await _scalarAsync(conn,
        "SELECT COUNT(*) FROM wh_unplaced_carried_events WHERE event_id = ANY(@ids) AND digest_id = event_id AND origin_service_id = @o",
        ("ids", new[] { ids[1], ids[2] }), ("o", origin)))
      .IsEqualTo(2L);
    await Assert.That(await _scalarAsync(conn, "SELECT _wh_backfill_unplaced_carried_events()")).IsEqualTo(0L)
      .Because("each event is recorded once");
  }

  // ===== helpers =====

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private OriginPositionStore _store() =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  private IWorkCoordinator _coordinator() =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(new WorkCoordinationDbContext(DbContextOptions),
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  /// <summary>Stores events received from an origin through the inbox, each at the given origin position (null: none).</summary>
  private static async Task<Guid[]> _receiveAsync(NpgsqlConnection conn, Guid origin, Guid stream, long?[] sequences) {
    Guid[] ids = [.. Enumerable.Range(0, sequences.Length).Select(_ => (Guid)TrackedGuid.New()).Order()];
    var instance = (Guid)TrackedGuid.New();
    for (var i = 0; i < ids.Length; i++) {
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        SELECT * FROM store_inbox_messages(
          jsonb_build_array(jsonb_build_object(
            'MessageId', @id::text, 'HandlerName', 'WaitHandler', 'MessageType', @type::text,
            'Envelope', jsonb_build_object('MessageId', @id::text, 'Payload', '{}'::jsonb, 'Hops', '[]'::jsonb),
            'EnvelopeType', 'env', 'StreamId', @sid::text, 'IsEvent', true, 'Flags', 0,
            'Metadata', '{}'::jsonb, 'SourceServiceId', @o::text, 'SourceCommitSequence', @seq)),
          @inst, NOW() + INTERVAL '5 minutes', NOW(), 100)
        """;
      cmd.Parameters.AddWithValue("id", ids[i]);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("sid", stream);
      cmd.Parameters.AddWithValue("o", origin);
      cmd.Parameters.Add(new NpgsqlParameter("seq", NpgsqlDbType.Bigint) { Value = (object?)sequences[i] ?? DBNull.Value });
      cmd.Parameters.AddWithValue("inst", (Guid)TrackedGuid.New());
      await using var reader = await cmd.ExecuteReaderAsync();
      while (await reader.ReadAsync()) {
        // Drained.
      }
    }
    await _executeAsync(conn,
      "UPDATE wh_inbox_state SET instance_id = @inst, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE message_id = ANY(@ids)",
      ("inst", instance), ("ids", ids));
    await _executeAsync(conn, "SELECT _emit_event_store_chain_for_inbox(@inst, NOW() + INTERVAL '5 minutes', NOW() - INTERVAL '1 hour', 10)",
      ("inst", instance));
    await _executeAsync(conn, "DELETE FROM wh_inbox_state WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "DELETE FROM wh_inbox WHERE message_id = ANY(@ids)", ("ids", ids));
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await _executeAsync(conn, "UPDATE wh_event_store SET created_at = NOW() - INTERVAL '1 hour' WHERE event_id = ANY(@ids)", ("ids", ids));
    var unpositioned = await _scalarAsync(conn,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND origin_service_id = @o AND origin_commit_sequence IS NULL",
      ("ids", ids), ("o", origin));
    if (unpositioned != sequences.Count(s => s is null)) {
      throw new InvalidOperationException($"the setup stored {unpositioned} events with no origin position");
    }
    return ids;
  }

  private static async Task<Guid[]> _askIdsAsync(NpgsqlConnection conn, string sql, DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("n", now);
    return await cmd.ExecuteScalarAsync() is Guid[] ids ? ids : [];
  }

  private static async Task _sealAsync(NpgsqlConnection conn, int width) {
    await _setAsync(conn, "integrity_epoch_width", width.ToString(CultureInfo.InvariantCulture), "integer");
    await _executeAsync(conn, "UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours'");
    await _executeAsync(conn, "SELECT close_digest_epochs(NOW(), 0, 1000)");
  }

  // A seal at sealedThrough for an origin this service audits: a known origin with a request address, and the gate on.
  private static async Task _auditAsync(NpgsqlConnection conn, Guid origin, long sealedThrough) {
    await _executeAsync(conn,
      "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @t, NOW())",
      ("o", origin), ("t", sealedThrough));
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_known_origins (origin_service_id, origin_service_name, request_topic, last_checkpoint_at)
      VALUES (@o, 'origin-svc', 'origin.requests', NOW())
      """, ("o", origin));
    await _setAsync(conn, "integrity_cut_waits_for_seal", "true", "boolean");
  }

  private static Task _setAsync(NpgsqlConnection conn, string key, string value, string type) =>
    _executeAsync(conn, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES (@k, @v, @t, 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("k", key), ("v", value), ("t", type));

  private static async Task<string> _archiveAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT archive_status FROM wh_archive_stream(@s, NULL, 'test://archive')";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The closed window [since, until) of the origin's lane, as a comparison reads it: count, then both lanes.</summary>
  private static async Task<string> _windowAsync(NpgsqlConnection conn, Guid origin, long since, long until) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(event_count || ':' || digest_lo || ':' || digest_hi, ','), '')
      FROM compute_type_digests_epoch_window(@o, NULL, @f, @u, NOW(), 0)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    cmd.Parameters.AddWithValue("f", since);
    cmd.Parameters.AddWithValue("u", until);
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  /// <summary>The window answer a fold of exactly these events gives, in the form <see cref="_windowAsync"/> reads.</summary>
  private static async Task<string> _expectedAsync(NpgsqlConnection conn, params Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COUNT(*) || ':' || bit_xor(_wh_digest_lane(x, 0)) || ':' || bit_xor(_wh_digest_lane(x, 1))
      FROM unnest(@ids) AS x
      """;
    cmd.Parameters.AddWithValue(nameof(ids), ids);
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  private static async Task<string> _typeAnswerAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(event_type || ':' || digest_lo || ':' || digest_hi || ':' || event_count, ','), '')
      FROM compute_type_digests_epoch(@o, NULL, NOW(), 0)
      """;
    cmd.Parameters.AddWithValue("o", origin);
    return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
  }

  private static async Task<(Guid? Origin, long? HeldThrough, Guid? PositionOrigin)> _heldRowAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT origin_service_id, held_through, position_origin_service_id FROM wh_integrity_cuts_awaiting_seal WHERE stream_id = @s
      """;
    cmd.Parameters.AddWithValue("s", stream);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException($"stream {stream} is not recorded as held");
    }
    return (await reader.IsDBNullAsync(0) ? null : reader.GetGuid(0),
      await reader.IsDBNullAsync(1) ? null : reader.GetInt64(1),
      await reader.IsDBNullAsync(2) ? null : reader.GetGuid(2));
  }

  private static async Task<DateTimeOffset?> _dueAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT disposition_due_at FROM wh_stream_lifecycle WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return await cmd.ExecuteScalarAsync() is DateTime due ? new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc)) : null;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      // Drained: run for its effect, every row read so a failure surfaces.
    }
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }
}
