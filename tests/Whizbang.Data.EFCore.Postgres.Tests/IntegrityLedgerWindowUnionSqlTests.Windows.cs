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
/// #2861: each window a ledger row joins keeps its own state. A report for one window is judged against that window's
/// last digests, so a bucket short in two windows whose comparisons report them in turn neither resets the repair
/// ladder nor reports again; only a change in one window's own local digest does. A window an answer covered is given up
/// on by itself, and the row is given up on only when every window it holds has been.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/979_EachWindowOfARowKeepsItsOwnState.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/980_ARowIsGivenUpOnlyWhenEveryWindowIs.sql</code-under-test>
/// <docs>resilience/stream-integrity#each-window-keeps-its-own-state</docs>
public partial class IntegrityLedgerWindowUnionSqlTests {
  private static readonly IntegrityGivenUpRearm _rearmNow = new(10, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

  // ===== the report =====

  [Test]
  public async Task Report_AlternatingWindowsOfABucketShortInTwo_NeitherResetTheLadderNorReportAgain_AndAWindowsOwnChangeDoesAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    var first = new IntegrityReportObservation(key, 1, 2, 3, 4, IsDeficit: true, DeficitEvents: 1);
    var second = new IntegrityReportObservation(key, 5, 6, 7, 8, IsDeficit: true, DeficitEvents: 1);
    await _reportAndStampAsync(coordinator, first, 100, 200, _t0);
    await _reportAndStampAsync(coordinator, second, 500, 600, _t0);
    await _execAsync(conn, null,
      "UPDATE wh_integrity_ledger SET repair_attempts = 4, last_repair_at = $1, exhausted_at = $1 WHERE stream_id = $2", _t0, key.StreamId);

    var firstAgain = await _reportAndStampAsync(coordinator, first, 100, 200, _t0.AddMinutes(10));
    var secondAgain = await _reportAndStampAsync(coordinator, second, 500, 600, _t0.AddMinutes(20));
    var ladderAfterAlternating = await _ladderAsync(conn, key.StreamId);
    var changed = await _reportAndStampAsync(coordinator, first with { LocalLo = 3, LocalHi = 9 }, 100, 200, _t0.AddMinutes(30));
    var ladderAfterChange = await _ladderAsync(conn, key.StreamId);

    await Assert.That((firstAgain, secondAgain)).IsEqualTo((false, false))
      .Because("each window's divergence is the one already reported, inside the cooldown");
    await Assert.That(ladderAfterAlternating).IsEqualTo((4, true))
      .Because("neither window changed on this side; the comparisons only took turns");
    await Assert.That(changed).IsTrue();
    await Assert.That(ladderAfterChange).IsEqualTo((0, false))
      .Because("the first window's own local digest changed: a fresh incident for repair");
  }

  // ===== the mark =====

  [Test]
  public async Task RecordBundleAnswer_AnAnswerCoveringOneWindow_MarksThatWindow_AndTheRowWhenTheOtherIsProvenAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var stream = TrackedGuid.New().Value;
    var stored = await _storeOnStreamAsync(conn, origin, stream, 550);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, 1, 2, 0, 0, true, 1), 101, 201, _t0);
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, 5, 6, 0, 0, true, 1), 501, 601, _t0);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [stored], [550], new RedeliveryAnswerWindow(500, 600), _t0.AddMinutes(5));
    var afterAnswer = await _givenUpAsync(conn, stream);
    _ = await ((IWorkCoordinator)coordinator).IntegrityProveRecheckWindowAsync(new IntegrityRecheckWindowProof {
      OriginServiceId = origin,
      Since = 101,
      Through = 201,
      Matched = [key],
      UnnamedTypes = [],
      PresentStreams = [stream],
    });
    var afterProof = await _givenUpAsync(conn, stream);

    await Assert.That(answer!.MarkedUnchanged).IsEmpty().Because("the row is still short in [101, 201), which repair can fill");
    await Assert.That(afterAnswer).IsEqualTo((false, 1)).Because("the window the answer covered is given up on by itself");
    await Assert.That(afterProof).IsEqualTo((true, 1))
      .Because("the other window is proven, and every window the row still holds has been given up on");
  }

  [Test]
  public async Task RecordBundleAnswer_OneWindowHealsWhileTheOtherIsMarked_InOneAnswerAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var stream = TrackedGuid.New().Value;
    var early = await _storeOnStreamAsync(conn, origin, stream, 150);
    var late = await _storeOnStreamAsync(conn, origin, stream, 550);
    var (lo, hi) = await _digestOfAsync(conn, early);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    // [101, 201): the gap closed by ordinary delivery (this service's fold equals the origin's). [501, 601): still short.
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, lo, hi, 0, 0, true, 1), 101, 201, _t0);
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, 5, 6, 0, 0, true, 2), 501, 601, _t0);

    var answer = await coordinator.IntegrityRecordBundleAnswerAsync(
      origin, [early, late], [150, 550], new RedeliveryAnswerWindow(100, 600), _t0.AddMinutes(5));

    await Assert.That(answer!.MarkedUnchanged).IsEquivalentTo([key])
      .Because("the one window left is short, and the answer covered it and brought nothing");
    await Assert.That(await _windowAsync(conn, origin, stream)).IsEqualTo((501L, 601L))
      .Because("the healed window leaves the row");
    await Assert.That(await _deficitAsync(conn, stream)).IsEqualTo(2L);
  }

  // ===== the re-arm =====

  [Test]
  public async Task ClaimLedgerRecheck_ReArmingAGivenUpRow_ClearsEveryWindowsMarkAsync() {
    var (coordinator, conn, origin, type) = await _arrangeAsync();
    var stream = TrackedGuid.New().Value;
    var stored = await _storeOnStreamAsync(conn, origin, stream, 550);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, stream);
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, 1, 2, 0, 0, true, 1), 101, 201, _t0);
    await _reportAndStampAsync(coordinator, new IntegrityReportObservation(key, 5, 6, 0, 0, true, 1), 501, 601, _t0);
    _ = await coordinator.IntegrityRecordBundleAnswerAsync(origin, [stored], [550], new RedeliveryAnswerWindow(500, 600), _t0);
    await _execAsync(conn, null, "UPDATE wh_integrity_ledger SET unhealable_at = $1 WHERE stream_id = $2", _t0, stream);

    var claimNow = _t0.AddDays(1);
    _ = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], claimNow, claimNow, 50, _rearmNow);

    await Assert.That(await _givenUpAsync(conn, stream)).IsEqualTo((false, 0))
      .Because("a re-armed row is asked again over every window, with a fresh ladder for each");
  }

  // ===== helpers =====

  private static async Task<bool> _reportAndStampAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityReportObservation observation,
      long from, long until, DateTimeOffset now) {
    var flags = await coordinator.IntegrityTryBeginReportBatchAsync(
      observation.Key.OriginServiceId, [observation], now, TimeSpan.FromMinutes(60))
      ?? throw new InvalidOperationException("the report batch failed");
    await ((IWorkCoordinator)coordinator).IntegrityStampRepairWindowDigestsAsync(
      observation.Key.OriginServiceId, [observation], from, until, now);
    return flags[0];
  }

  private static async Task<Guid> _storeOnStreamAsync(NpgsqlConnection conn, Guid origin, Guid stream, long originSequence) {
    var eventId = TrackedGuid.New().Value;
    await _execAsync(conn, null, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, nextval('wh_commit_seq'), 0, NOW(), $5, $4)
      """, eventId, stream, MESSAGE_TYPE, originSequence, origin);
    return eventId;
  }

  private static async Task<(int Attempts, bool Exhausted)> _ladderAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT repair_attempts, exhausted_at IS NOT NULL FROM wh_integrity_ledger WHERE stream_id = $1";
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetInt32(0), reader.GetBoolean(1));
  }

  // Whether the row is given up on (unhealable), and how many of its windows are.
  private static async Task<(bool Row, int Windows)> _givenUpAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT l.unhealable_at IS NOT NULL,
             (SELECT count(*) FROM unnest(l.window_parts_unhealable_at) AS m(at) WHERE m.at IS NOT NULL)::int
      FROM wh_integrity_ledger l WHERE l.stream_id = $1
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = stream });
    await using var reader = await cmd.ExecuteReaderAsync();
    await reader.ReadAsync();
    return (reader.GetBoolean(0), reader.GetInt32(1));
  }
}
