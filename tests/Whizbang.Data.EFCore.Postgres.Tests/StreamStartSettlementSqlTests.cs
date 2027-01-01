// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3044: a consumer stream whose lowest stored version is above 1 is truncated only when a cut floor explains the missing
/// prefix, against the real functions. Cuts since 460 record their floor; cuts before it recorded none, so the upgrade
/// classifies each such stream once from local evidence (a cut's floor, or its start UNKNOWN), the origin settles an
/// UNKNOWN start through the integrity exchange, and an operator settles what neither side can. All three record their
/// decision through one function, <c>wh_settle_stream_start</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1263_AStreamsLostStartIsToldFromACut.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1264_ARepairIsRefusedOnlyBelowARecordedCut.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-lost-first-event-is-told-from-a-cut</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamStartSettlementSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.OrderPlaced, Upstream.Contracts";
  private const string REFUSED_TRUNCATED = "repair refused: stream prefix truncated";
  private const int EPHEMERAL = 8;

  // ===== the store: a repair is refused only below a recorded cut =====

  [Test]
  public async Task ARepair_OfAStreamThatLostItsFirstEvent_WithNoCutRecorded_IsRestoredAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 2, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 2, floor: null);
    var lost = await _rememberedAsync(conn);

    await _storeAsync(_message(lost, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _refusalAsync(conn, lost)).IsNull()
      .Because("since 460 every cut records its floor, so a missing first event with none recorded was lost, not cut");
    await Assert.That(await _scalarAsync<bool>(conn, "SELECT EXISTS (SELECT 1 FROM wh_inbox i JOIN wh_inbox_state st ON st.message_id = i.message_id WHERE i.message_id = $1 AND st.processed_at IS NULL)", lost))
      .IsTrue().Because("the repair is stored again as work, state only, as any remembered event the store lost is");
  }

  [Test]
  public async Task ARepair_OfAStreamWhoseStartIsUnknown_IsRefusedUntilSettledAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 3, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 3, floor: null);
    await _execAsync(conn, "INSERT INTO wh_stream_starts (stream_id, origin_service_id, lowest_version, marked_at) VALUES ($1, $2, 3, NOW())",
      stream, origin);
    var lost = await _rememberedAsync(conn);

    await _storeAsync(_message(lost, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _refusalAsync(conn, lost)).IsEqualTo(REFUSED_TRUNCATED)
      .Because("a start the upgrade could not settle is never guessed: the repair waits for the origin or an operator");
  }

  [Test]
  [Arguments(2L, 3, true)]    // the floor accounts for every missing version below the lowest held
  [Arguments(1L, 4, false)]   // versions 2 and 3 are missing above the floor: lost, not cut
  [Arguments(0L, 3, false)]   // settled not truncated
  public async Task ARepair_IsRefusedOnlyWhenTheRecordedFloorExplainsTheMissingPrefixAsync(long floor, int lowest, bool refused) {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, lowest, origin);
    await _lifecycleAsync(conn, stream, lastVersion: lowest, floor: floor);
    var lost = await _rememberedAsync(conn);

    await _storeAsync(_message(lost, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _refusalAsync(conn, lost)).IsEqualTo(refused ? REFUSED_TRUNCATED : null)
      .Because($"floor {floor} with the lowest held version {lowest}: the cut explains the gap below it only up to floor + 1");
  }

  [Test]
  public async Task ARepair_OfAStreamSettledByAnOperatorWithoutALedgerRow_ReadsTheSettledFloorAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 3, origin);
    await _settleAsync(conn, stream, 2, "operator");
    var lost = await _rememberedAsync(conn);

    await _storeAsync(_message(lost, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _refusalAsync(conn, lost)).IsEqualTo(REFUSED_TRUNCATED)
      .Because("a stream with no lifecycle row keeps the operator's floor on its start record");
  }

  // ===== the upgrade: one classification from local evidence =====

  [Test]
  public async Task Classify_AReceivedStreamWhosePrefixACutArchived_RecordsTheArchivedFloorAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    await _archiveEventAsync(conn, stream, 1, origin);
    await _archiveEventAsync(conn, stream, 2, origin);
    _ = await _storeEventAsync(conn, stream, 3, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 3, floor: null);

    var (truncated, unknown) = await _classifyAsync(conn);

    await Assert.That((truncated, unknown)).IsEqualTo((1, 0));
    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(2L).Because("the archive holds the cut through version 2");
    await Assert.That(await _settledByAsync(conn, stream)).IsEqualTo("local_evidence");
  }

  [Test]
  public async Task Classify_AReceivedStreamWithAnArchiveManifest_RecordsTheManifestsFloorAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 5, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 5, floor: null);
    await _execAsync(conn, """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation, archived_at)
      VALUES ($1, 1, 4, 4, 'archive/' || $1::text, 10, 'x', 1, NOW())
      """, stream);

    _ = await _classifyAsync(conn);

    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(4L).Because("the object archive holds versions 1 to 4");
  }

  [Test]
  public async Task Classify_AStreamWhoseFirstEventTheEngineRemoved_RecordsTheFloorBelowWhatItHoldsAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 4, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 4, floor: null);
    await _execAsync(conn, "UPDATE wh_stream_lifecycle SET first_event_at = NOW() WHERE stream_id = $1", stream);

    _ = await _classifyAsync(conn);

    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(3L)
      .Because("first_event_at is written only when the engine removes a stream's first event (a truncate or a superseding reap)");
  }

  [Test]
  public async Task Classify_AStreamWithACarriedCutOrAnUncarriedCutRecord_IsTruncatedAsync() {
    var origin = TrackedGuid.New().Value;
    var (carried, uncarried) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    var held = await _storeEventAsync(conn, carried, 3, origin);
    _ = await _storeEventAsync(conn, uncarried, 6, origin);
    await _lifecycleAsync(conn, carried, lastVersion: 3, floor: null);
    await _lifecycleAsync(conn, uncarried, lastVersion: 6, floor: null);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count, carried_count, carried_at)
      VALUES ($1, '', normalize_event_type($2), $3, 1, 1, 1, 2, NOW())
      """, origin, MESSAGE_TYPE, carried);
    await _execAsync(conn, "INSERT INTO wh_integrity_uncarried_cuts (stream_id, through_version) VALUES ($1, 5)", uncarried);

    _ = await _classifyAsync(conn);

    await Assert.That(await _floorAsync(conn, carried)).IsEqualTo(2L).Because("a carried bucket is a cut since 460 that left no floor");
    await Assert.That(await _floorAsync(conn, uncarried)).IsEqualTo(5L).Because("the uncarried cut record names the version it reached");
    await Assert.That(held).IsNotEqualTo(Guid.Empty);
  }

  [Test]
  public async Task Classify_AReceivedStreamWithNoTraceOfACut_IsMarkedUnknown_UnderItsOriginAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 3, origin);
    _ = await _storeEventAsync(conn, stream, 4, origin);
    await _lifecycleAsync(conn, stream, lastVersion: 4, floor: null);

    var (truncated, unknown) = await _classifyAsync(conn);

    await Assert.That((truncated, unknown)).IsEqualTo((0, 1));
    await Assert.That(await _floorAsync(conn, stream)).IsNull().Because("nothing says it was cut, so no floor is recorded");
    await Assert.That(await _scalarAsync<Guid>(conn,
      "SELECT origin_service_id FROM wh_stream_starts WHERE stream_id = $1 AND lowest_version = 3 AND settled_at IS NULL", stream))
      .IsEqualTo(origin).Because("the origin of its lowest received event is the one asked");
  }

  [Test]
  public async Task Classify_LeavesAloneEveryStreamItHasNoQuestionAboutAsync() {
    var origin = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var local = TrackedGuid.New().Value;          // this service's own stream: it is its own origin
    _ = await _storeEventAsync(conn, local, 3, origin: null);
    await _lifecycleAsync(conn, local, 3, null);
    var ephemeral = TrackedGuid.New().Value;      // only ephemeral events, reaped by their time to live
    _ = await _storeEventAsync(conn, ephemeral, 3, origin, EPHEMERAL);
    await _lifecycleAsync(conn, ephemeral, 3, null);
    var floored = TrackedGuid.New().Value;        // a cut since 460 recorded its floor
    _ = await _storeEventAsync(conn, floored, 3, origin);
    await _lifecycleAsync(conn, floored, 3, 2);
    var whole = TrackedGuid.New().Value;          // holds its first event
    _ = await _storeEventAsync(conn, whole, 1, origin);
    await _lifecycleAsync(conn, whole, 1, null);
    var purged = TrackedGuid.New().Value;         // purged: its tombstone decides
    _ = await _storeEventAsync(conn, purged, 3, origin);
    await _lifecycleAsync(conn, purged, 3, null);
    await _execAsync(conn, "INSERT INTO wh_stream_purge_markers (stream_id, perspective_name, purged_at, purge_id) VALUES ($1, '*', NOW(), $1)", purged);
    var noLedger = TrackedGuid.New().Value;       // no lifecycle row: no floor can be recorded for it
    _ = await _storeEventAsync(conn, noLedger, 3, origin);

    var (truncated, unknown) = await _classifyAsync(conn);

    await Assert.That((truncated, unknown)).IsEqualTo((0, 0));
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_starts")).IsEqualTo(0L);
    await Assert.That(await _floorAsync(conn, floored)).IsEqualTo(2L).Because("a recorded floor is never rewritten");
  }

  [Test]
  public async Task Classify_RunTwice_ClassifiesEachStreamOnceAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 3, origin);
    await _lifecycleAsync(conn, stream, 3, null);

    var first = await _classifyAsync(conn);
    var second = await _classifyAsync(conn);

    await Assert.That((first, second)).IsEqualTo(((0, 1), (0, 0)));
  }

  [Test]
  public async Task TheUpgrade_RecordsItsCounts_AndRunsOnceAsync() {
    await using var conn = await _openAsync();

    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT setting_value FROM wh_settings WHERE setting_key = 'integrity_stream_starts_classified_version'")).IsEqualTo("1");
    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT setting_value FROM wh_settings WHERE setting_key = 'integrity_stream_starts_unknown_at_upgrade'")).IsEqualTo("0")
      .Because("a fresh store has no stream to classify; the count says how many an upgrade left for the origin to settle");
  }

  // ===== one path for every decision =====

  [Test]
  public async Task Settle_NotTruncated_RecordsFloorZero_ClosesTheQuestion_AndGivesTheStreamsGivenUpRepairAFreshLadderAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 2, origin);
    await _lifecycleAsync(conn, stream, 2, null);
    await _unknownAsync(conn, stream, origin, 2);
    await _execAsync(conn, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
                                       repair_attempts, last_repair_at, unhealable_at)
      VALUES ($1, '', 'T', $2, 1, 1, 0, 0, 5, NOW(), NOW())
      """, origin, stream);

    var outcome = await _settleAsync(conn, stream, 0, "operator", "the origin restored its backup");

    await Assert.That(outcome).IsEqualTo("settled");
    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(0L).Because("floor 0 is the record of a start known whole");
    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT settled_by || ':' || settled_through || ':' || settled_reason FROM wh_stream_starts WHERE stream_id = $1 AND settled_at IS NOT NULL", stream))
      .IsEqualTo("operator:0:the origin restored its backup");
    await Assert.That(await _scalarAsync<string>(conn,
      "SELECT repair_attempts || ':' || (unhealable_at IS NULL) || ':' || given_up_rearms FROM wh_integrity_ledger WHERE stream_id = $1", stream))
      .IsEqualTo("0:true:1").Because("a start settled whole is repaired now, not after the given-up back-off");
  }

  [Test]
  public async Task Settle_ByAnOperator_SetsTheFloorExactly_AndRecordsAStreamTheUpgradeNeverMarkedAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 9, origin);
    await _lifecycleAsync(conn, stream, 9, 8);

    _ = await _settleAsync(conn, stream, 3, "operator");

    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(3L).Because("an operator's floor is the decision, lower or not");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT settled_through FROM wh_stream_starts WHERE stream_id = $1", stream)).IsEqualTo(3L);
  }

  [Test]
  public async Task Settle_ByTheOrigin_OfAStreamWhoseStartIsNotUnknown_ChangesNothingAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    _ = await _storeEventAsync(conn, stream, 4, origin);
    await _lifecycleAsync(conn, stream, 4, 3);

    var outcome = await _settleAsync(conn, stream, 0, "origin");

    await Assert.That(outcome).IsEqualTo("not_unknown");
    await Assert.That(await _floorAsync(conn, stream)).IsEqualTo(3L);
  }

  [Test]
  public async Task Settle_WithAnUnknownDecider_OrANegativeFloor_IsRefusedAsync() {
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();

    await Assert.That(async () => await _settleAsync(conn, stream, 0, "someone")).Throws<PostgresException>();
    await Assert.That(async () => await _settleAsync(conn, stream, -1, "operator")).Throws<PostgresException>();
  }

  // ===== the origin answers =====

  [Test]
  public async Task Starts_AnswerWhereTheOriginHoldsEachStreamFrom_LiveOrArchived_AndItsCutAsync() {
    await using var conn = await _openAsync();
    var live = TrackedGuid.New().Value;
    _ = await _storeEventAsync(conn, live, 1, origin: null);
    var archived = TrackedGuid.New().Value;
    await _archiveEventAsync(conn, archived, 1, null);
    _ = await _storeEventAsync(conn, archived, 2, origin: null);
    await _lifecycleAsync(conn, archived, 2, 1);
    var manifest = TrackedGuid.New().Value;
    await _lifecycleAsync(conn, manifest, 4, 4);
    await _execAsync(conn, """
      INSERT INTO wh_archive_manifest (stream_id, first_version, last_version, event_count, locator, byte_length, sha256, origin_generation, archived_at)
      VALUES ($1, 1, 4, 4, 'archive/' || $1::text, 10, 'x', 1, NOW())
      """, manifest);
    var cut = TrackedGuid.New().Value;
    _ = await _storeEventAsync(conn, cut, 6, origin: null);
    await _lifecycleAsync(conn, cut, 6, 5);
    var uncarried = TrackedGuid.New().Value;
    _ = await _storeEventAsync(conn, uncarried, 8, origin: null);
    await _execAsync(conn, "INSERT INTO wh_integrity_uncarried_cuts (stream_id, through_version) VALUES ($1, 7)", uncarried);
    var unknown = TrackedGuid.New().Value;

    var rows = await _rowsAsync(conn, "SELECT stream_id, held_from, cut_through FROM wh_integrity_stream_starts($1) ORDER BY stream_id",
      [live, archived, manifest, cut, uncarried, unknown]);

    await Assert.That(rows).IsEquivalentTo([
      (live, (long?)1L, (long?)null), (archived, 1L, 1L), (manifest, 1L, 4L), (cut, 6L, 5L), (uncarried, 8L, 7L),
      (unknown, null, null)]);
  }

  [Test]
  public async Task Starts_ThroughTheCoordinator_AnswerEveryStreamAsked_HeldOrNotAsync() {
    await using var conn = await _openAsync();
    var (held, absent) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    _ = await _storeEventAsync(conn, held, 3, origin: null);
    await _lifecycleAsync(conn, held, 3, 2);
    var ctx = CreateDbContext();
    _contexts.Add(ctx);

    var answers = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
      .IntegrityStreamStartsAsync([held, absent]);

    await Assert.That(answers).IsEquivalentTo([new StreamStartAnswer(held, 3, 2), new StreamStartAnswer(absent, null, null)]);
  }

  // ===== the consumer asks, and records the answer =====

  [Test]
  public async Task Questions_ClaimTheOriginsUnsettledStartsDueAnAsk_AndStampThemWithTheRequestAsync() {
    var (origin, other) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await using var conn = await _openAsync();
    var now = await DatabaseClock.NowAsync(conn);
    var (due, recent, settled, othersStream) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _unknownAsync(conn, due, origin, 2);
    await _unknownAsync(conn, recent, origin, 2);
    await _execAsync(conn, "UPDATE wh_stream_starts SET asked_at = $2 WHERE stream_id = $1", recent, now.AddHours(-1));
    await _unknownAsync(conn, settled, origin, 2);
    await _execAsync(conn, "UPDATE wh_stream_starts SET settled_at = $2, settled_by = 'operator', settled_through = 0 WHERE stream_id = $1", settled, now);
    await _unknownAsync(conn, othersStream, other, 2);
    var request = TrackedGuid.New().Value;

    var asked = await _idsAsync(conn, "SELECT stream_id FROM wh_integrity_claim_stream_start_questions($1, $2, $3, interval '1 day', 500)",
      origin, request, now);

    await Assert.That(asked).IsEquivalentTo([due]);
    await Assert.That(await _scalarAsync<Guid>(conn, "SELECT asked_request_id FROM wh_stream_starts WHERE stream_id = $1", due)).IsEqualTo(request);
    var later = await _idsAsync(conn, "SELECT stream_id FROM wh_integrity_claim_stream_start_questions($1, $2, $3, interval '1 day', 500)",
      origin, TrackedGuid.New().Value, now.AddDays(2));
    await Assert.That(later).IsEquivalentTo([due, recent]).Because("an unsettled start is asked again once a day has passed");
  }

  [Test]
  public async Task SettleAnswers_RecordsEachOriginAnswer_AndReportsWhatNoneCanSettleOnceAsync() {
    var origin = TrackedGuid.New().Value;
    var request = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var now = await DatabaseClock.NowAsync(conn);
    var (held, cut, lacks, unasked) = (TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value, TrackedGuid.New().Value);
    foreach (var s in new[] { held, cut, lacks }) {
      _ = await _storeEventAsync(conn, s, 3, origin);
      await _lifecycleAsync(conn, s, 3, null);
      await _unknownAsync(conn, s, origin, 3, request);
    }
    await _unknownAsync(conn, unasked, origin, 3);

    var first = await _settleAnswersAsync(conn, origin, request, [held, cut, lacks], [1, 4, 3], [null, 2, null], answered: true, now);
    var second = await _settleAnswersAsync(conn, origin, request, [lacks], [3], [null], answered: true, now);

    await Assert.That(first).IsEquivalentTo([(held, "not_truncated", (long?)0L), (cut, "truncated", 2L), (lacks, "origin_lacks_it_too", null)]);
    await Assert.That(second).IsEmpty().Because("what neither side can settle is reported once");
    await Assert.That(await _floorAsync(conn, held)).IsEqualTo(0L).Because("the origin still holds version 1: it was lost, not cut");
    await Assert.That(await _floorAsync(conn, cut)).IsEqualTo(2L).Because("the origin cut it too, through version 2");
    await Assert.That(await _scalarAsync<string>(conn, "SELECT settled_by FROM wh_stream_starts WHERE stream_id = $1", held)).IsEqualTo("origin");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT settled_at IS NULL AND reported_at IS NOT NULL AND unsettled_reason = 'origin_lacks_it_too' FROM wh_stream_starts WHERE stream_id = $1", lacks))
      .IsTrue();
    await Assert.That(await _scalarAsync<bool>(conn, "SELECT reported_at IS NULL FROM wh_stream_starts WHERE stream_id = $1", unasked))
      .IsTrue().Because("only the streams this request asked about are judged by its answer");
  }

  [Test]
  public async Task SettleAnswers_FromAnOriginThatCannotAnswer_LeavesTheStartsUnknown_AndReportsThemOnceAsync() {
    var origin = TrackedGuid.New().Value;
    var request = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var stream = TrackedGuid.New().Value;
    await _unknownAsync(conn, stream, origin, 3, request);

    var now = await DatabaseClock.NowAsync(conn);

    var first = await _settleAnswersAsync(conn, origin, request, [], [], [], answered: false, now);
    var second = await _settleAnswersAsync(conn, origin, request, [], [], [], answered: false, now);

    await Assert.That(first).IsEquivalentTo([(stream, "origin_cannot_answer", (long?)null)]);
    await Assert.That(second).IsEmpty();
    await Assert.That(await _scalarAsync<bool>(conn, "SELECT settled_at IS NULL FROM wh_stream_starts WHERE stream_id = $1", stream))
      .IsTrue().Because("an older origin is never guessed for");
  }

  [Test]
  public async Task Unsettled_ListsEveryStartStillOpen_ForTheOperatorAsync() {
    var origin = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var (open, closed) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    await _unknownAsync(conn, open, origin, 4);
    await _unknownAsync(conn, closed, origin, 4);
    await _execAsync(conn, "UPDATE wh_stream_starts SET settled_at = NOW(), settled_by = 'operator', settled_through = 3 WHERE stream_id = $1", closed);

    var listed = await _idsAsync(conn, "SELECT stream_id FROM wh_unsettled_stream_starts(100)");

    await Assert.That(listed).IsEquivalentTo([open]);
  }

  // ===== Helpers =====

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private async Task _storeAsync(params InboxMessage[] messages) {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
      .StoreInboxMessagesAsync(messages, partitionCount: 100);
  }

  private static InboxMessage _message(Guid messageId, Guid streamId, Guid origin) => new() {
    MessageId = messageId,
    HandlerName = "OrderPlacedHandler",
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"reference":"R-1"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    EnvelopeType = EnvelopeTypeNameHelper.Format(MESSAGE_TYPE),
    StreamId = streamId,
    IsEvent = true,
    Flags = EventFlags.None,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    MessageType = MESSAGE_TYPE,
    SourceServiceId = origin,
    SourceCommitSequence = 1,
    Priority = 250,
  };

  /// <summary>An id deduplication remembers and the store does not hold: an event the consumer lost.</summary>
  private static async Task<Guid> _rememberedAsync(NpgsqlConnection conn) {
    var id = TrackedGuid.New().Value;
    await _execAsync(conn, "INSERT INTO wh_message_deduplication (message_id, first_seen_at, observation_count) VALUES ($1, NOW(), 1)", id);
    return id;
  }

  private static async Task<string?> _refusalAsync(NpgsqlConnection conn, Guid messageId) =>
    await _scalarAsync<string?>(conn, "SELECT error FROM wh_inbox_state WHERE message_id = $1", messageId);

  private static async Task<Guid> _storeEventAsync(NpgsqlConnection conn, Guid stream, int version, Guid? origin, int flags = 0) {
    var eventId = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, nextval('wh_commit_seq'), $6, NOW(), $5, CASE WHEN $5::uuid IS NULL THEN NULL ELSE $4 END)
      """, eventId, stream, MESSAGE_TYPE, version, (object?)origin ?? DBNull.Value, flags);
    return eventId;
  }

  private static Task _archiveEventAsync(NpgsqlConnection conn, Guid stream, int version, Guid? origin) => _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, origin_service_id)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, NOW(), $5)
      """, TrackedGuid.New().Value, stream, MESSAGE_TYPE, version, (object?)origin ?? DBNull.Value);

  private static Task _lifecycleAsync(NpgsqlConnection conn, Guid stream, long lastVersion, long? floor) => _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, truncated_through_version)
      VALUES ($1, 'Upstream', NOW(), date_trunc('hour', NOW()), $2, $3)
      """, stream, lastVersion, (object?)floor ?? DBNull.Value);

  private static Task _unknownAsync(NpgsqlConnection conn, Guid stream, Guid origin, long lowest, Guid? request = null) => _execAsync(conn, """
      INSERT INTO wh_stream_starts (stream_id, origin_service_id, lowest_version, marked_at, asked_at, asked_request_id)
      VALUES ($1, $2, $3, NOW(), CASE WHEN $4::uuid IS NULL THEN NULL ELSE NOW() END, $4)
      """, stream, origin, lowest, (object?)request ?? DBNull.Value);

  private static async Task<long?> _floorAsync(NpgsqlConnection conn, Guid stream) =>
    await _scalarAsync<long?>(conn, "SELECT truncated_through_version FROM wh_stream_lifecycle WHERE stream_id = $1", stream);

  private static async Task<string?> _settledByAsync(NpgsqlConnection conn, Guid stream) =>
    await _scalarAsync<string?>(conn, "SELECT settled_by FROM wh_stream_starts WHERE stream_id = $1 AND settled_at IS NOT NULL", stream);

  private static async Task<(int Truncated, int Unknown)> _classifyAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT truncated, unknown FROM wh_classify_stream_starts()";
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetInt32(1));
  }

  private static async Task<string> _settleAsync(NpgsqlConnection conn, Guid stream, long through, string by, string reason = "test") =>
    await _scalarAsync<string>(conn, "SELECT wh_settle_stream_start($1, $2, $3, $4, NOW())", stream, through, by, reason);

  private static async Task<List<(Guid Stream, string Outcome, long? Through)>> _settleAnswersAsync(
      NpgsqlConnection conn, Guid origin, Guid request, Guid[] streams, long?[] heldFrom, long?[] cutThrough, bool answered,
      DateTimeOffset now) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id, outcome, truncated_through FROM wh_integrity_settle_stream_starts($1, $2, $3, $4, $5, $6, $7)";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    cmd.Parameters.Add(new NpgsqlParameter { Value = request });
    cmd.Parameters.Add(new NpgsqlParameter { Value = streams });
    cmd.Parameters.Add(new NpgsqlParameter { Value = heldFrom.Select(h => (object?)h ?? DBNull.Value).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint });
    cmd.Parameters.Add(new NpgsqlParameter { Value = cutThrough.Select(c => (object?)c ?? DBNull.Value).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Bigint });
    cmd.Parameters.Add(new NpgsqlParameter { Value = answered });
    cmd.Parameters.Add(new NpgsqlParameter { Value = now });
    var rows = new List<(Guid, string, long?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
    }
    return rows;
  }

  private static async Task<List<(Guid Stream, long? HeldFrom, long? CutThrough)>> _rowsAsync(NpgsqlConnection conn, string sql, Guid[] streams) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.Add(new NpgsqlParameter { Value = streams });
    var rows = new List<(Guid, long?, long?)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2)));
    }
    return rows;
  }

  private static async Task<List<Guid>> _idsAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    var ids = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      ids.Add(reader.GetGuid(0));
    }
    return ids;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    var value = await cmd.ExecuteScalarAsync();
    return value is DBNull or null ? default! : (T)value;
  }
}
