// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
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
/// The heal paths of #2699 and #2702, against the real ledger. A repair answer that brings nothing new folds the local
/// digest again before marking a row compared over the whole history: when it equals the origin digest the row recorded,
/// the gap had already closed (ordinary delivery, or a checkpoint that overtook data in transit), and the row is removed
/// as healed instead of being marked as one repair cannot change. A type-level comparison that proves the whole consumed
/// surface removes every type-lane row of the origin it covers. A complete re-check answer removes the per-stream rows
/// whose bucket is absent on both sides.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/798_AGapAlreadyClosedIsHealed.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-answer-heals-a-gap-already-closed</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityHealPathsSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.ThingsAppliedCollectiveEvent, Upstream.Contracts";
  private const string CLOSED = "whizbang.stream_integrity.ledger_buckets_closed";
  private const long ORIGIN_LO = 11;
  private const long ORIGIN_HI = 21;
  private static readonly DateTimeOffset _t0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _timeout = TimeSpan.FromHours(3);
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  // ===== #2699: an answer that brings nothing heals a gap already closed =====

  [Test]
  public async Task RecordBundleAnswer_AWholeTypeRowWhoseEventsAreStoredHere_IsHealedByAnAnswerThatBringsNothingAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 2);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, _t0, _timeout);
    // The two events the row says are missing (local 0) are stored here: the local fold equals the origin digest.
    var (e1, s1) = await _storeEventAsync(conn, origin, 150);
    var (_, s2) = await _storeEventAsync(conn, origin, 250);
    await _localDigestAsync(conn, origin, type, s1, 3, 5);
    await _localDigestAsync(conn, origin, type, s2, 3 ^ ORIGIN_LO, 5 ^ ORIGIN_HI);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1], [150], new RedeliveryAnswerWindow(null, null), _t0.AddMinutes(5));

    await Assert.That(answer!.MarkedUnchanged).DoesNotContain(lane)
      .Because("the gap closed before the answer came: nothing repair could not change");
    await Assert.That(answer.Healed).Contains(lane);
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(1L).Because("the removed row was open, so it closes once");
  }

  [Test]
  public async Task RecordBundleAnswer_AWholeTypeAnswerJudgedOnceAllOfItIsIn_HealsTheTypeLaneItSettlesAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 1);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, _t0, _timeout);
    var (e1, s1) = await _storeEventAsync(conn, origin, 150);
    await _localDigestAsync(conn, origin, type, s1, ORIGIN_LO, ORIGIN_HI);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [e1], [150],
      new RedeliveryAnswerWindow(null, null) { Part = new RedeliveryAnswerPart(TrackedGuid.New().Value, 0, 1, true) },
      _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).Contains(lane);
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty)).IsFalse();
  }

  [Test]
  public async Task RecordBundleAnswer_AWholeTypeRowWhoseLocalFoldDiffers_IsStillMarkedAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    await _reportAsync(coordinator, lane, deficit: 2);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, _t0, _timeout);
    var (e1, s1) = await _storeEventAsync(conn, origin, 150);
    await _localDigestAsync(conn, origin, type, s1, 3, 5);   // one of the two: still short

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1], [150], new RedeliveryAnswerWindow(null, null), _t0.AddMinutes(5));

    await Assert.That(answer!.MarkedUnchanged).Contains(lane)
      .Because("the fold still disagrees with the origin, and the answer brought nothing that could change it");
    await Assert.That(answer.Healed).IsEmpty();
  }

  [Test]
  public async Task RecordBundleAnswer_APerStreamRowComparedOverTheWholeHistory_IsHealedWhenItsFoldMatchesAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var (e1, stream) = await _storeEventAsync(conn, origin, 150);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, deficit: 1);
    await _localDigestAsync(conn, origin, type, stream, ORIGIN_LO, ORIGIN_HI);

    // A windowed answer: the equality is proof on its own, whatever window the answer covered.
    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1], [150], new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEquivalentTo([key]);
    await Assert.That(await _rowExistsAsync(conn, origin, stream)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(1L);
  }

  [Test]
  public async Task RecordBundleAnswer_ARowAlreadyMarked_IsHealedWhenItsFoldMatches_WithoutClosingItTwiceAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var (e1, stream) = await _storeEventAsync(conn, origin, 150);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, deficit: 1);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE stream_id = $2", _t0, stream);
    await _localDigestAsync(conn, origin, type, stream, ORIGIN_LO, ORIGIN_HI);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1], [150], new RedeliveryAnswerWindow(null, null), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEquivalentTo([key]);
    await Assert.That(await _rowExistsAsync(conn, origin, stream)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(0L)
      .Because("the mark already closed the bucket; removing it does not close it again");
  }

  [Test]
  public async Task RecordBundleAnswer_ARowWithAWindow_IsNotHealedByTheWholeHistoryFoldAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var (e1, stream) = await _storeEventAsync(conn, origin, 150);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAsync(coordinator, key, deficit: 1);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [key], 101, 201);
    await _localDigestAsync(conn, origin, type, stream, ORIGIN_LO, ORIGIN_HI);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1], [150], new RedeliveryAnswerWindow(100, 200), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEmpty()
      .Because("a windowed row recorded the digest of its window, which the whole-history fold does not measure");
    await Assert.That(answer.MarkedUnchanged).IsEquivalentTo([key]);
  }

  [Test]
  public async Task RecordBundleAnswer_ABucketTheAnswerBroughtAnEventFor_IsNotHealedAtCommitAsync() {
    var (coordinator, _, conn, origin, type) = await _arrangeAsync();
    var (e1, stream) = await _storeEventAsync(conn, origin, 150);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    var lane = key.ToTypeLane();
    await _reportAsync(coordinator, key, deficit: 1);
    await _reportAsync(coordinator, lane, deficit: 1);
    await _localDigestAsync(conn, origin, type, stream, ORIGIN_LO, ORIGIN_HI);
    var brought = TrackedGuid.New().Value;   // not stored: the bundle stores it
    await _inboxAsync(conn, brought, stream);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [e1, brought], [150, 160], new RedeliveryAnswerWindow(null, null), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEmpty()
      .Because("the bucket's fold changes once the brought event is stored; the next comparison judges it");
    await Assert.That(await _rowExistsAsync(conn, origin, stream)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty)).IsTrue();
  }

  [Test]
  public async Task LocalMatchesOrigin_AnOriginDigestOfZero_MatchesNothingAsync() {
    var (_, _, conn, origin, type) = await _arrangeAsync();
    var stream = TrackedGuid.New().Value;

    var zero = await _scalarAsync<bool>(conn,
      "SELECT _wh_integrity_local_matches_origin($1, '', $2, $3, 0::bigint, 0::bigint)", origin, type, stream);
    await _localDigestAsync(conn, origin, type, stream, ORIGIN_LO, ORIGIN_HI);
    var stored = await _scalarAsync<bool>(conn,
      "SELECT _wh_integrity_local_matches_origin($1, '', $2, $3, $4, $5)", origin, type, stream, ORIGIN_LO, ORIGIN_HI);

    await Assert.That(zero).IsFalse()
      .Because("an empty bucket folds to zero, and a zero origin digest records no event, so the equality proves nothing");
    await Assert.That(stored).IsTrue();
  }

  // ===== #2699: a proven surface heals every type lane =====

  [Test]
  public async Task HealTypeLanesThrough_ForgetsTheOriginsTypeLanesTheProofCovers_AndNothingElseAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var other = TrackedGuid.New().Value;
    var below = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    var whole = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-b", type, Guid.Empty);
    var marked = new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.Marked", Guid.Empty);
    var above = new IntegrityRepairLedger.DivergenceKey(origin, null, "Contracts.Above", Guid.Empty);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var elsewhere = new IntegrityRepairLedger.DivergenceKey(other, null, type, Guid.Empty);
    foreach (var key in new[] { below, whole, marked, above, stream, elsewhere }) {
      await _reportAsync(coordinator, key, deficit: 3);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [below, marked, stream], 10, 200);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [above], 250, 400);
    await coordinator.IntegrityStampRepairWindowsAsync(other, [elsewhere], 10, 200);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE event_type = 'Contracts.Marked'", _t0);

    var ages = await ((IWorkCoordinator)coordinator).IntegrityHealTypeLanesThroughAsync(origin, 300);

    await Assert.That(ages).Count().IsEqualTo(3)
      .Because("the type lanes whose window ends at or below 300, and the one with no window, are proven");
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, type)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, "Contracts.Marked")).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, "Contracts.Above")).IsTrue()
      .Because("a window that reaches past the proven watermark may hold a gap the proof did not see");
    await Assert.That(await _rowExistsAsync(conn, origin, stream.StreamId)).IsTrue().Because("a per-stream row is not a type lane");
    await Assert.That(await _rowExistsAsync(conn, other, Guid.Empty)).IsTrue().Because("another origin's proof is its own");
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(2L)
      .Because("the marked row was closed by its mark and is not closed again");
  }

  // ===== #2930: a seal advance heals the per-stream rows below it =====

  [Test]
  public async Task HealStreamRowsThrough_ForgetsTheOriginsStreamRowsBelowTheSeal_AndNothingElseAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    var other = TrackedGuid.New().Value;
    IntegrityRepairLedger.DivergenceKey Key(Guid o) => new(o, null, type, TrackedGuid.New().Value);
    var below = Key(origin);
    var marked = Key(origin);
    var atTheSeal = Key(origin);
    var above = Key(origin);
    var whole = Key(origin);
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    var elsewhere = Key(other);
    foreach (var key in new[] { below, marked, atTheSeal, above, whole, lane, elsewhere }) {
      await _reportAsync(coordinator, key, deficit: 1);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [below, marked, lane], 10, 200);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [atTheSeal], 250, 300);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [above], 250, 301);
    await coordinator.IntegrityStampRepairWindowsAsync(other, [elsewhere], 10, 200);
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE stream_id = $2", _t0, marked.StreamId);

    var ages = await ((IWorkCoordinator)coordinator).IntegrityHealStreamRowsThroughAsync(origin, 300);

    await Assert.That(ages).Count().IsEqualTo(3)
      .Because("the per-stream rows whose window ends at or below the seal's 300 lie in proven history");
    await Assert.That(await _rowExistsAsync(conn, origin, below.StreamId)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, marked.StreamId)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, atTheSeal.StreamId)).IsFalse()
      .Because("the seal's position is exclusive, so a window ending at it is wholly below it");
    await Assert.That(await _rowExistsAsync(conn, origin, above.StreamId)).IsTrue()
      .Because("a window that reaches past the seal may hold a gap the seal did not prove");
    await Assert.That(await _rowExistsAsync(conn, origin, whole.StreamId)).IsTrue()
      .Because("a row with no window was recorded over the whole history, which a seal does not cover");
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty)).IsTrue().Because("a type lane is left to its own heal");
    await Assert.That(await _rowExistsAsync(conn, other, elsewhere.StreamId)).IsTrue().Because("another origin's seal is its own");
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(2L)
      .Because("the marked row was closed by its mark and is not closed again");
  }

  // ===== #2928: a type neither side holds heals its lanes =====

  [Test]
  public async Task HealTypesAbsentOnBothSides_ForgetsOnlyTheRowsOfTypesThisServiceHoldsNothingOfAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    const string HELD = "Contracts.HeldHere";
    const string UNASKED = "Contracts.Unasked";
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var marked = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-b", type, Guid.Empty);
    var heldLane = new IntegrityRepairLedger.DivergenceKey(origin, null, HELD, Guid.Empty);
    var heldStream = new IntegrityRepairLedger.DivergenceKey(origin, null, HELD, TrackedGuid.New().Value);
    var heldElsewhere = new IntegrityRepairLedger.DivergenceKey(origin, null, HELD, TrackedGuid.New().Value);
    var unasked = new IntegrityRepairLedger.DivergenceKey(origin, null, UNASKED, Guid.Empty);
    var elsewhere = new IntegrityRepairLedger.DivergenceKey(TrackedGuid.New().Value, null, type, Guid.Empty);
    foreach (var key in new[] { lane, stream, marked, heldLane, heldStream, heldElsewhere, unasked, elsewhere }) {
      await _reportAsync(coordinator, key, deficit: 1);
    }
    await _execAsync(conn, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE tenant_scope = 'tenant-b'", _t0);
    // This service holds one stream of HELD from the origin: its lane and that stream are not empty here.
    await _localDigestAsync(conn, origin, HELD, heldStream.StreamId, 3, 5);
    await _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, 0, 0, 0)
      """, origin, type, stream.StreamId);

    var ages = await ((IWorkCoordinator)coordinator).IntegrityHealTypesAbsentOnBothSidesAsync(origin, [type, HELD]);

    await Assert.That(ages).Count().IsEqualTo(4)
      .Because("the asked type's lanes and stream (a digest that counts nothing holds nothing), and HELD's other stream");
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, type)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, stream.StreamId)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, heldElsewhere.StreamId)).IsFalse()
      .Because("this service holds nothing of that stream, and the origin nothing of its type");
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, HELD)).IsTrue()
      .Because("this service holds a stream of the type, so the two sides do not agree on it");
    await Assert.That(await _rowExistsAsync(conn, origin, heldStream.StreamId)).IsTrue()
      .Because("this service holds the stream: a surplus, not an agreement");
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty, UNASKED)).IsTrue().Because("a type not asked about is not judged");
    await Assert.That(await _rowExistsAsync(conn, elsewhere.OriginServiceId, Guid.Empty)).IsTrue()
      .Because("another origin's answer is its own");
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(3L)
      .Because("the marked lane was closed by its mark and is not closed again");
  }

  // ===== #2702: a bucket absent on both sides is healed =====

  [Test]
  public async Task HealBucketsAbsentOnBothSides_ForgetsOnlyTheCoveredRowsNeitherSideHoldsAsync() {
    var (coordinator, metrics, conn, origin, type) = await _arrangeAsync();
    IntegrityRepairLedger.DivergenceKey Key(string t) => new(origin, null, t, TrackedGuid.New().Value);
    var ephemeralOnly = Key(type);
    var named = Key(type);
    var heldHere = Key(type);
    var pastTheAnswer = Key(type);
    var otherType = Key("Contracts.Other");
    var wholeHistory = Key(type);
    var lane = new IntegrityRepairLedger.DivergenceKey(origin, null, type, Guid.Empty);
    foreach (var key in new[] { ephemeralOnly, named, heldHere, pastTheAnswer, otherType, wholeHistory, lane }) {
      await _reportAsync(coordinator, key, deficit: 2);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [ephemeralOnly, named, heldHere, otherType, lane], 100, 300);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [pastTheAnswer], 100, 400);
    await _localDigestAsync(conn, origin, type, heldHere.StreamId, 1, 1);

    var windowed = await ((IWorkCoordinator)coordinator).IntegrityHealBucketsAbsentOnBothSidesAsync(
      origin, [type], 100, 300, [named.StreamId]);
    var unwindowed = await ((IWorkCoordinator)coordinator).IntegrityHealBucketsAbsentOnBothSidesAsync(origin, [type], null, null, []);

    await Assert.That(windowed).Count().IsEqualTo(1).Because("only the stream neither the origin nor this service holds");
    await Assert.That(await _rowExistsAsync(conn, origin, ephemeralOnly.StreamId)).IsFalse();
    await Assert.That(await _rowExistsAsync(conn, origin, named.StreamId)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, origin, heldHere.StreamId)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, origin, pastTheAnswer.StreamId)).IsTrue()
      .Because("the answer did not reach the end of the row's window");
    await Assert.That(await _rowExistsAsync(conn, origin, otherType.StreamId)).IsTrue();
    await Assert.That(await _rowExistsAsync(conn, origin, Guid.Empty)).IsTrue().Because("a type lane is not a stream's bucket");
    await Assert.That(unwindowed).Count().IsEqualTo(1)
      .Because("an answer over the whole history covers only the row compared over the whole history");
    await Assert.That(await _rowExistsAsync(conn, origin, wholeHistory.StreamId)).IsFalse();
    await Assert.That(_how(metrics, CLOSED, "healed")).IsEqualTo(2L);
  }

  // ===== helpers =====

  private async Task<(EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator, StreamIntegrityMetrics Metrics,
      NpgsqlConnection Conn, Guid Origin, string Type)> _arrangeAsync() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    var whizbangMetrics = new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
    var metrics = new StreamIntegrityMetrics(whizbangMetrics);
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(),
      metrics: new WorkCoordinatorMetrics(whizbangMetrics, metrics));
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _connections.Add(conn);
    var type = await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);
    return (coordinator, metrics, conn, TrackedGuid.New().Value, type);
  }

  private readonly List<NpgsqlConnection> _connections = [];

  [After(Test)]
  public async Task DisposeAsync() {
    foreach (var conn in _connections) {
      await conn.DisposeAsync();
    }
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static async Task _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, long deficit) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, ORIGIN_LO, ORIGIN_HI, 0, 0, IsDeficit: true, DeficitEvents: deficit)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  // One event of the type on its own stream, stored under this origin with its sequence.
  private static async Task<(Guid EventId, Guid Stream)> _storeEventAsync(NpgsqlConnection conn, Guid origin, long originSequence) {
    var eventId = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), 1, nextval('wh_commit_seq'), 0, NOW(), $4, $5)
      """, eventId, stream, MESSAGE_TYPE, origin, originSequence);
    return (eventId, stream);
  }

  // An event the inbox holds and the store does not yet: the bundle brings it.
  private static Task _inboxAsync(NpgsqlConnection conn, Guid eventId, Guid stream) =>
    _execAsync(conn, """
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      VALUES ($1, 'H', $2, '{"p": {}}', '{}', NOW(), $3, true, 0)
      """, eventId, MESSAGE_TYPE, stream);

  // This service's stored digest of one stream bucket of the origin's lane.
  private static Task _localDigestAsync(NpgsqlConnection conn, Guid origin, string type, Guid stream, long lo, long hi) =>
    _execAsync(conn, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, $4, $5, 1)
      """, origin, type, stream, lo, hi);

  private static async Task<bool> _rowExistsAsync(NpgsqlConnection conn, Guid origin, Guid stream, string? type = null) =>
    await _scalarAsync<bool>(conn,
      "SELECT EXISTS (SELECT 1 FROM wh_integrity_ledger WHERE origin_service_id = $1 AND stream_id = $2 AND ($3 = '' OR event_type = $3))",
      origin, stream, type ?? string.Empty);

  private static long _how(StreamIntegrityMetrics metrics, string instrument, string how) {
    long total = 0;
    using var listener = new MeterListener {
      InstrumentPublished = (i, l) => {
        if (i.Meter == metrics.LedgerBucketsOpened.Meter && i.Name == instrument) {
          l.EnableMeasurementEvents(i);
        }
      },
    };
    listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
      foreach (var tag in tags) {
        if (tag.Key == "how" && Equals(tag.Value, how)) {
          total += value;
        }
      }
    });
    listener.Start();
    listener.RecordObservableInstruments();
    return total;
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
    return (T)(await cmd.ExecuteScalarAsync())!;
  }
}
