// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2861, the rest of the same class: every decision that ends or sizes a ledger row is held to the row's whole window.
/// A window that cannot decide a bucket forgets only a row recorded inside it; a stored whole-stream digest heals an
/// archived stream's row only against the digest of the row's whole window; the row's deficit counts every window it
/// joins; and a row a whole-history comparison recorded keeps its whole history when a windowed comparison stamps it.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/934_ALedgerRowCoversEveryWindowItDivergedIn.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/942_EveryRowDecisionCoversItsWholeWindow.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-row-covers-every-window-it-diverged-in</docs>
public partial class IntegrityLedgerWindowUnionSqlTests {
  private const long ARCHIVED_LO = 0x2861;
  private const long ARCHIVED_HI = 0x1682;

  // ===== an undecided window forgets only what it covered =====

  [Test]
  public async Task ForgetUndecided_RemovesOnlyARowRecordedInsideTheWindow_AndCountsItAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    IntegrityRepairLedger.DivergenceKey Key() => new(origin, null, type, TrackedGuid.New().Value);
    var (inside, joined, earlier, whole, untouched) = (Key(), Key(), Key(), Key(), Key());
    foreach (var key in new[] { inside, joined, earlier, whole, untouched }) {
      await _reportAsync(coordinator, key);
    }
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [inside, untouched], 100, 200);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [joined], 100, 200);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [joined], 500, 600);
    await coordinator.IntegrityStampRepairWindowsAsync(origin, [earlier], 50, 200);

    var ages = await ((IWorkCoordinator)coordinator).IntegrityForgetUndecidedWithinWindowAsync(
      origin, 100, 300, [inside, joined, earlier, whole]);

    await Assert.That(ages).IsNotNull().Because("the store decides the undecided keys by each row's window");
    await Assert.That(ages).Count().IsEqualTo(1);
    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo(
      [joined.StreamId, earlier.StreamId, whole.StreamId, untouched.StreamId])
      .Because("a window that cannot decide a bucket says nothing of a gap the row holds outside it");
  }

  // ===== an archived stream heals only against its whole window's digest =====

  [Test]
  public async Task ClaimLedgerRecheck_AnArchivedRowWhoseWindowJoinsTwo_IsNotHealedByTheLatestWindowsDigestAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (joined, single) = (new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value),
      new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value));
    foreach (var key in new[] { joined, single }) {
      await _reportAsync(coordinator, key, ARCHIVED_LO, ARCHIVED_HI);
      await _archivedWithStoredDigestAsync(conn, key);
    }
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, 5, 7)], 101, 201);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, ARCHIVED_LO, ARCHIVED_HI)], 501, 601);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(single, ARCHIVED_LO, ARCHIVED_HI)], 501, 601);
    await _execAsync(conn, null, "UPDATE wh_integrity_ledger SET exhausted_at = $1, repair_attempts = 10 WHERE origin_service_id = $2",
      _t0, origin);

    var claimNow = _t0.AddMinutes(30);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50,
      IntegrityGivenUpRearm.From(new StreamIntegrityOptions()));

    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([joined.StreamId])
      .Because("the stored digest equals the latest window's, and the row is also short in [101, 201)");
  }

  [Test]
  public async Task RecordBundleAnswer_AnArchivedRefusal_DoesNotHealARowWhoseWindowJoinsTwoAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var (joined, single) = (new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value),
      new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value));
    var children = new List<Guid>();
    foreach (var key in new[] { joined, single }) {
      await _reportAsync(coordinator, key, ARCHIVED_LO, ARCHIVED_HI);
      await _archivedWithStoredDigestAsync(conn, key);
      children.Add(await _refusedAsArchivedAsync(conn, key.StreamId));
    }
    IWorkCoordinator work = coordinator;
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, 5, 7)], 101, 201);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(joined, ARCHIVED_LO, ARCHIVED_HI)], 501, 601);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(single, ARCHIVED_LO, ARCHIVED_HI)], 501, 601);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, children, [550L, 551L], new RedeliveryAnswerWindow(500, 600), _t0.AddMinutes(5));

    await Assert.That(answer!.Healed).IsEquivalentTo([single]);
    await Assert.That(await _streamsLeftAsync(conn, origin)).IsEquivalentTo([joined.StreamId]);
  }

  // ===== the deficit counts every window the row joins =====

  [Test]
  public async Task Stamp_TheDeficitOfARowShortInTwoWindows_CountsBoth_AndAProvenWindowDropsItsShareAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    IWorkCoordinator work = coordinator;

    await _reportDeficitAsync(coordinator, key, 5);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, 5, 7, deficit: 5)], 100, 200);
    await _reportDeficitAsync(coordinator, key, 2);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, 5, 7, deficit: 2)], 500, 600);
    var joined = await _deficitAsync(conn, key.StreamId);
    await _reportDeficitAsync(coordinator, key, 4);
    await work.IntegrityStampRepairWindowDigestsAsync(origin, [_observation(key, 5, 7, deficit: 4)], 100, 200);
    var resighted = await _deficitAsync(conn, key.StreamId);
    _ = await work.IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 100,
      Through = 300,
      Matched = [key],
      UnnamedTypes = [],
      PresentStreams = [key.StreamId],
    });
    var proven = await _deficitAsync(conn, key.StreamId);

    await Assert.That(joined).IsEqualTo(7L).Because("five missing in [100, 200) and two in [500, 600)");
    await Assert.That(resighted).IsEqualTo(6L).Because("the first window's count is replaced, not added again");
    await Assert.That(proven).IsEqualTo(2L).Because("the slice proved [100, 300): only the second window's two are left");
  }

  // ===== a whole-history row keeps its whole history =====

  [Test]
  public async Task Stamp_ARowAWholeHistoryComparisonRecorded_KeepsItsWholeHistory_AndAFreshRowTakesTheWindowAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var whole = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var fresh = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    await _reportAtAsync(coordinator, whole, _t0);   // a whole-history comparison: reported, never stamped
    var windowedNow = _t0.AddHours(1);
    await _reportAtAsync(coordinator, whole, windowedNow);
    await _reportAtAsync(coordinator, fresh, windowedNow);

    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(
      origin, [_observation(whole, 5, 7), _observation(fresh, 5, 7)], 100, 200, windowedNow);

    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT window_from IS NULL AND window_until IS NULL FROM wh_integrity_ledger WHERE stream_id = $1", whole.StreamId))
      .IsTrue().Because("the whole-history deficit may lie anywhere; one window does not narrow it");
    await Assert.That(await _windowAsync(conn, origin, fresh.StreamId)).IsEqualTo((100L, 200L))
      .Because("this comparison recorded the row, so its window is the row's");
  }

  // ===== helpers =====

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key, long lo, long hi, long deficit) =>
    new(key, lo, hi, 0, 0, IsDeficit: true, DeficitEvents: deficit);

  private static async Task _reportDeficitAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, long deficit) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, 5, 7, 0, 0, IsDeficit: true, DeficitEvents: deficit)],
      _t0, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  private static async Task _reportAtAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset now) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, 5, 7, 0, 0, IsDeficit: true, DeficitEvents: 1)],
      now, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");

  // The stream is archived here, and this service's stored digest of the whole stream is ARCHIVED_LO/HI.
  private static async Task _archivedWithStoredDigestAsync(NpgsqlConnection conn, IntegrityRepairLedger.DivergenceKey key) {
    await _execAsync(conn, null, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'TestAggregate', $2, $2, 1, 'Archived')
      """, key.StreamId, _t0);
    await _execAsync(conn, null, """
      INSERT INTO wh_stream_digests (origin_service_id, scope_tenant, event_type, stream_id, digest_lo, digest_hi, event_count)
      VALUES ($1, '', $2, $3, $4, $5, 1)
      """, key.OriginServiceId, key.EventType, key.StreamId, ARCHIVED_LO, ARCHIVED_HI);
  }

  // A redelivered child the receive refused because the stream is archived here.
  private static async Task<Guid> _refusedAsArchivedAsync(NpgsqlConnection conn, Guid stream) {
    var id = TrackedGuid.New().Value;
    await _execAsync(conn, null, """
      INSERT INTO wh_inbox (message_id, handler_name, message_type, event_data, metadata, received_at, stream_id, is_event, priority)
      VALUES ($1, 'H', $2, '{"p": {}}', '{}', NOW(), $3, true, 0)
      """, id, MESSAGE_TYPE, stream);
    await _execAsync(conn, null, """
      INSERT INTO wh_inbox_state
        (message_id, stream_id, received_at, priority, is_event, status, attempts, partition_number, error, failure_reason)
      VALUES ($1, $2, NOW(), 0, true, 1, 0, 0, 'repair refused: stream archived', 99)
      """, id, stream);
    return id;
  }

  private static async Task<long> _deficitAsync(NpgsqlConnection conn, Guid stream) =>
    await _scalarAsync<long>(conn, "SELECT deficit_events FROM wh_integrity_ledger WHERE stream_id = $1", stream);

  private static async Task<List<Guid>> _streamsLeftAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_integrity_ledger WHERE origin_service_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = origin });
    var left = new List<Guid>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      left.Add(reader.GetGuid(0));
    }
    return left;
  }
}
