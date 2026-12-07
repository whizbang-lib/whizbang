// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2259: a ledger row whose repair was answered is re-checked on the next re-check pass, ahead of rows that carry no new
/// information. The answer stores the redelivered events and stamps the row answered; until the bucket is compared again
/// the row stays open, so the re-check claims a row answered and not re-checked since before any other, whatever its
/// report's age and however recently it was last re-checked before the answer. Once re-checked after the answer it waits
/// like any other row, unless that re-check's answer is never compared: then it is asked again once the answer wait has
/// passed while its answer is younger than the threshold (#2903).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/404_AnsweredRowsAreRecheckedFirst.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/996_AnAnswerNeverComparedIsAskedAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#idle-ledger-recheck</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityAnsweredRecheckSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.OrderPlaced, Upstream.Contracts";
  // Fixed instants, not the host clock: every function under test takes the caller's clock.
  private static readonly DateTimeOffset _t0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(60);
  private static readonly TimeSpan _threshold = TimeSpan.FromMinutes(120);
  private static readonly TimeSpan _answerWait = TimeSpan.FromMinutes(10);
  private static readonly IntegrityGivenUpRearm _rearm = new(8, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));
  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task Claim_ARecentlyReportedRowWhoseRepairWasAnswered_IsClaimedBeforeOlderStaleRowsAsync() {
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    _ = await _reportAsync(coordinator, conn, origin, _t0);                  // stale, and older than the answered row
    _ = await _reportAsync(coordinator, conn, origin, _t0.AddMinutes(10));   // stale
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));   // reported recently: not stale
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));

    var claimed = await _claimAsync(coordinator, origin, now, 1);

    await Assert.That(claimed.Select(c => c.StreamId).ToList()).IsEquivalentTo([answered.StreamId])
      .Because("an answered bucket may already be healed, so it is compared before rows with no new information");
  }

  [Test]
  public async Task Claim_ARowReCheckedBeforeItsAnswer_IsClaimedAgainOnTheNextPassAsync() {
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var answered = await _reportAsync(coordinator, conn, origin, _t0);
    var firstPass = _t0.AddDays(1);
    _ = await _claimAsync(coordinator, origin, firstPass, 10);               // re-checked once, before any answer
    var waiting = await _reportAsync(coordinator, conn, origin, _t0.AddMinutes(1));   // stale and never re-checked
    await _answerAsync(coordinator, conn, answered, firstPass.AddMinutes(10));

    var nextPass = firstPass.AddMinutes(20);   // well inside the threshold since the first re-check
    var claimed = await _claimAsync(coordinator, origin, nextPass, 1);

    await Assert.That(claimed.Select(c => c.StreamId).ToList()).IsEquivalentTo([answered.StreamId])
      .Because("the answer arrived after its last re-check, so that re-check no longer describes the bucket");
    var rest = await _claimAsync(coordinator, origin, nextPass, 10);
    await Assert.That(rest.Select(c => c.StreamId).ToList()).IsEquivalentTo([waiting.StreamId])
      .Because("the pass then fills its bound with the stale rows, oldest report first");
  }

  [Test]
  public async Task Claim_AnAnsweredRowReCheckedSinceItsAnswer_WaitsLikeAnyOtherRowAsync() {
    // #2903 corrected this test: it said "the answer has been compared once", but no comparison runs here; the claim only
    // sent the ask. What holds is that a row just asked about is not asked again on the next ticks: its answer may still
    // come. Whether it is asked again once the answer wait passes is the next test.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));
    _ = await _claimAsync(coordinator, origin, now, 10);

    var soon = await _claimAsync(coordinator, origin, now + _answerWait - TimeSpan.FromSeconds(1), 10);

    await Assert.That(soon).IsEmpty()
      .Because("the ask was just sent and its answer may still come; a row asked about again every tick would flood its origin");
  }

  [Test]
  public async Task Claim_AnAnsweredRowAskedSinceItsAnswer_WaitsTheAnswerWait_ThenIsAskedAgainWithNoComparisonInBetweenAsync() {
    // #2903: the claim stamps the row when the ask is sent, not when its answer is compared. An answer that is never
    // compared (refused by the compare gate or the pair guard, dropped by the generation guard, never sent by a silent
    // origin, lost to a restart) leaves the row answered, and the row is asked again once the answer wait has passed.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));

    var first = await _claimAsync(coordinator, origin, now, 10);
    var justBefore = await _claimAsync(coordinator, origin, now + _answerWait - TimeSpan.FromSeconds(1), 10);
    var atTheWait = await _claimAsync(coordinator, origin, now + _answerWait, 10);

    await Assert.That(first.Select(c => c.StreamId).ToList()).IsEquivalentTo([answered.StreamId]);
    await Assert.That(justBefore).IsEmpty()
      .Because("the ask just sent may still be answered: a row asked about again every tick would flood its origin");
    await Assert.That(atTheWait.Select(c => c.StreamId).ToList()).IsEquivalentTo([answered.StreamId])
      .Because("no comparison judged the answer, so the row is still answered and is asked again once the wait has passed");
  }

  [Test]
  public async Task Claim_AnAnsweredRowWhoseReAskIsAnswered_IsHealed_AndNotClaimedAgainAsync() {
    // #2903: the answer to the second ask is compared, the bucket matches, and the row is removed as healed.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));
    _ = await _claimAsync(coordinator, origin, now, 10);
    var reAsked = await _claimAsync(coordinator, origin, now + _answerWait, 10);

    var healed = await coordinator.IntegrityMarkHealedBatchAsync(origin, [answered]);
    var later = await _claimAsync(coordinator, origin, now + _answerWait + _answerWait, 10);

    await Assert.That(reAsked).Count().IsEqualTo(1).Because("precondition: the row was asked again");
    await Assert.That(healed).IsTrue();
    await Assert.That(await _rowCountAsync(conn, answered.StreamId)).IsEqualTo(0L);
    await Assert.That(later).IsEmpty();
  }

  [Test]
  public async Task Claim_AnAnsweredRowAComparisonJudged_IsNotAskedAgainAfterTheAnswerWaitAsync() {
    // #2903: a judged answer deletes the row, moves its window, or clears answered_at; a comparison that still finds the
    // bucket divergent reports it again, and the row then waits like any other reported row.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));
    _ = await _claimAsync(coordinator, origin, now, 10);

    await _reportAgainAsync(coordinator, answered, now.AddMinutes(1));
    var afterTheWait = await _claimAsync(coordinator, origin, now + _answerWait, 10);

    await Assert.That(await _scalarAsync<bool>(conn, "SELECT answered_at IS NULL FROM wh_integrity_ledger WHERE stream_id = $1",
      answered.StreamId)).IsTrue().Because("precondition: the comparison judged the answer");
    await Assert.That(afterTheWait).IsEmpty()
      .Because("the answer was compared; the row waits for its report to grow stale, as every reported row does");
  }

  [Test]
  public async Task Claim_AnAnsweredRowOlderThanTheThreshold_IsLeftToTheStaleLaneAsync() {
    // #2903: the answer wait re-asks only an answer younger than LedgerRecheckAfterMinutes; an older one is the stale
    // lane's, which asks again once the row's last look is older than the threshold.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));
    _ = await _claimAsync(coordinator, origin, now, 10);

    var pastTheWaitButAnsweredLongAgo = await _claimAsync(coordinator, origin, now.AddMinutes(-5) + _threshold, 10);
    var stale = await _claimAsync(coordinator, origin, now + _threshold + TimeSpan.FromSeconds(1), 10);

    await Assert.That(pastTheWaitButAnsweredLongAgo).IsEmpty()
      .Because("an answer as old as the threshold is no longer the answered lane's, and its last look is not stale yet");
    await Assert.That(stale.Select(c => c.StreamId).ToList()).IsEquivalentTo([answered.StreamId])
      .Because("the stale lane asks again once the row's last look is older than the threshold");
  }

  [Test]
  public async Task Claim_WithoutAnAnswerWait_AsAnOlderReleaseCallsIt_AnAnsweredRowAskedSinceItsAnswer_IsNotAskedAgainAsync() {
    // #2903: the claim keeps its older signature's meaning, so a release still running during a rolling deploy claims as
    // it did.
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var answered = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, answered, now.AddMinutes(-5));
    _ = await _claimAsync(coordinator, origin, now, 10);

    var later = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], now + _answerWait - _threshold, now + _answerWait, 10, _rearm);

    await Assert.That(later).IsEmpty();
  }

  [Test]
  public async Task Claim_AnsweredRows_ComeOldestAnswerFirst_AndOnlyForTheOriginsAskedAsync() {
    var coordinator = _coordinator();
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var now = _t0.AddDays(1);
    var later = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-40));
    var earlier = await _reportAsync(coordinator, conn, origin, now.AddMinutes(-30));
    var otherOrigin = await _reportAsync(coordinator, conn, other, now.AddMinutes(-30));
    await _answerAsync(coordinator, conn, earlier, now.AddMinutes(-20));
    await _answerAsync(coordinator, conn, later, now.AddMinutes(-10));
    await _answerAsync(coordinator, conn, otherOrigin, now.AddMinutes(-25));

    var first = await _claimAsync(coordinator, origin, now, 1);
    var second = await _claimAsync(coordinator, origin, now, 10);

    await Assert.That(first.Single().StreamId).IsEqualTo(earlier.StreamId).Because("the longest-waiting answer is compared first");
    await Assert.That(second.Select(c => c.StreamId).ToList()).IsEquivalentTo([later.StreamId])
      .Because("an origin the re-check cannot ask is never claimed, answered or not");
  }

  [Test]
  public async Task Claim_TheAnsweredLane_UsesItsIndex_OnAWideLedgerAsync() {
    // The answered-first lane is read on every pass; on a wide ledger it must reach the rows through the partial index,
    // not by scanning every row of the origin.
    await using var conn = await _openAsync();
    var origin = TrackedGuid.New().Value;
    await _executeAsync(conn, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         first_seen_at, last_reported_at, last_touched, is_deficit)
      SELECT $1, '', 'Contracts.Wide', gen_random_uuid(), 11, 21, 0, 0, $2, $2, $2, true
      FROM generate_series(1, 20000)
      """, origin, _t0);
    await _executeAsync(conn, "ANALYZE wh_integrity_ledger");

    var plan = await _planAsync(conn, origin);

    await Assert.That(plan).Contains("idx_integrity_ledger_answered")
      .Because($"the answered lane is found through its index over answered rows (plan: {plan})");
  }

  // ===== helpers =====

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  // Through the interface, as the re-check worker calls it.
  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      IWorkCoordinator coordinator, Guid origin, DateTimeOffset now, int limit) =>
    coordinator.IntegrityClaimLedgerRecheckAsync([origin], now - _threshold, now - _answerWait, now, limit, _rearm);

  /// <summary>Reports one deficit bucket of a new stream at <paramref name="reportedAt"/> and returns its key.</summary>
  private static async Task<IntegrityRepairLedger.DivergenceKey> _reportAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn, Guid origin, DateTimeOffset reportedAt) {
    var type = await _scalarAsync<string>(conn, "SELECT normalize_event_type($1)", MESSAGE_TYPE);
    var key = new IntegrityRepairLedger.DivergenceKey(origin, null, type, TrackedGuid.New().Value);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      origin, [new IntegrityReportObservation(key, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 1)], reportedAt, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");
    return key;
  }

  /// <summary>A comparison that still finds the bucket divergent, reported at <paramref name="at"/>.</summary>
  private static async Task _reportAgainAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey key, DateTimeOffset at) =>
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(
      key.OriginServiceId, [new IntegrityReportObservation(key, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 1)], at, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");

  private static Task<long> _rowCountAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync<long>(conn, "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = $1", stream);

  /// <summary>Stores a redelivered event of the bucket's stream and records the bundle that carried it, as the repair
  /// answer path does: the row is stamped answered at <paramref name="at"/>.</summary>
  private static async Task _answerAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, NpgsqlConnection conn,
      IntegrityRepairLedger.DivergenceKey key, DateTimeOffset at) {
    var eventId = TrackedGuid.New().Value;
    await _executeAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), 1, nextval('wh_commit_seq'), 0, NOW(), $4, 15)
      """, eventId, key.StreamId, MESSAGE_TYPE, key.OriginServiceId);
    _ = await coordinator.IntegrityRecordBundleAnswerAsync(
      key.OriginServiceId, [eventId], [15], new RedeliveryAnswerWindow(10, 20), at)
      ?? throw new InvalidOperationException("the bundle answer was not recorded");
    var stamped = await _scalarAsync<bool>(conn,
      "SELECT answered_at = $2 FROM wh_integrity_ledger WHERE stream_id = $1", key.StreamId, at);
    if (!stamped) {
      throw new InvalidOperationException($"precondition: the answer stamps the row answered at {at}");
    }
  }

  private static async Task<string> _planAsync(NpgsqlConnection conn, Guid origin) {
    await using var cmd = conn.CreateCommand();
    // The answered lane's query as the claim function runs it, planned on its own.
    cmd.CommandText = """
      EXPLAIN SELECT l.origin_service_id, l.tenant_scope, l.event_type, l.stream_id
      FROM wh_integrity_ledger l
      WHERE l.origin_service_id = ANY($1)
        AND l.stream_id <> '00000000-0000-0000-0000-000000000000'::uuid
        AND l.answered_at IS NOT NULL
        AND (l.rechecked_at IS NULL OR l.rechecked_at < l.answered_at
             OR (l.rechecked_at <= $2 AND l.answered_at > $3))
      ORDER BY l.answered_at ASC, l.first_seen_at ASC
      LIMIT 100
      """;
    cmd.Parameters.Add(new NpgsqlParameter { Value = new[] { origin }, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _t0.AddDays(1) - _answerWait, NpgsqlDbType = NpgsqlDbType.TimestampTz });
    cmd.Parameters.Add(new NpgsqlParameter { Value = _t0.AddDays(1) - _threshold, NpgsqlDbType = NpgsqlDbType.TimestampTz });
    var lines = new List<string>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      lines.Add(reader.GetString(0));
    }
    return string.Join("\n", lines);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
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
