// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2658: a whole-type ask (the type lane: a bulk backfill or a confirmed checkpoint gap, the ledger row with the empty
/// stream id) whose answer never came is asked again by the paced drain, on the same attempt budget as a per-stream
/// row, until it is answered and healed, exhausted or marked unhealable. Before, only a fresh type-level comparison of
/// the same window could ask again; once that comparison stopped recurring, the row was never asked again, and never
/// classified either.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/791_AnUnansweredWholeTypeAskIsAskedAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/998_ACheckpointGapsUnansweredAskIsAskedAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityTypeLaneRetrySqlTests : EFCoreTestBase {
  private const int MAX_ATTEMPTS = 8;
  private const string TYPE = "Contracts.TypeLaneRetryProbe";

  // Fixed instants, not the host clock: every function under test takes the caller's clock.
  private static readonly DateTimeOffset _t0 = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _backoff = TimeSpan.FromSeconds(300);
  private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(60);
  private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(180);

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task Claim_AWholeTypeAskWhoseAnswerNeverCame_IsAskedAgainOverItsWindow_OnceTheWaitLapsesAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0, window: (100, 500));

    await Assert.That((await _claimAsync(coordinator, origin, _t0.AddHours(1))).Count).IsEqualTo(0)
      .Because("the answer to the ask is still on its way");

    var claimed = await _claimAsync(coordinator, origin, _t0 + _answerTimeout);

    await Assert.That(claimed.Count).IsEqualTo(1).Because("an answer that never came is asked for again once its wait lapses");
    await Assert.That(claimed[0].StreamId).IsEqualTo(Guid.Empty).Because("it is the type lane that is asked again");
    await Assert.That(claimed[0].WindowFrom).IsEqualTo(100L).Because("the retry asks over the window the first ask did");
    await Assert.That(claimed[0].WindowUntil).IsEqualTo(500L);
    await using var conn = await _openAsync();
    await Assert.That(await _attemptsAsync(conn, origin)).IsEqualTo(2).Because("the retry spends an attempt of the budget");
  }

  [Test]
  public async Task Claim_AWholeTypeAskThatNeverLeft_IsAskedAgainOverWholeHistory_AfterItsBackoffAsync() {
    // The shape left behind by a grant whose send was skipped: one attempt, no answer pending, no window recorded.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0, window: null, markPending: false);

    await Assert.That((await _claimAsync(coordinator, origin, _t0.AddSeconds(10))).Count).IsEqualTo(0)
      .Because("the retry waits out the attempt's backoff");

    var claimed = await _claimAsync(coordinator, origin, _t0 + _backoff);

    await Assert.That(claimed.Count).IsEqualTo(1).Because("an ask that never left is asked again after its backoff");
    await Assert.That(claimed[0].StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(claimed[0].WindowFrom).IsNull().Because("no window was recorded, so the ask covers the whole history");
    await Assert.That(claimed[0].WindowUntil).IsNull();
  }

  [Test]
  public async Task Claim_WholeHistoryAsks_AreOnePerOriginAtATime_WindowedOnesAreNotHeldAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    var first = _lane(origin, "tenant-a");
    var second = _lane(origin, "tenant-b");
    var windowed = _lane(origin, "tenant-c");
    var elsewhere = _lane(other, "tenant-a");
    foreach (var lane in new[] { first, second, elsewhere }) {
      await _askAsync(coordinator, lane, _t0, window: null, markPending: false);
    }
    await _askAsync(coordinator, windowed, _t0, window: (100, 500), markPending: false);

    var claimed = await coordinator.IntegrityClaimRepairDrainAsync([origin, other], _t0 + _backoff, _backoff, MAX_ATTEMPTS, limit: 10);

    await Assert.That(claimed.Count(c => c.OriginServiceId == origin && c.WindowFrom is null)).IsEqualTo(1)
      .Because("a whole-history ask re-ships a whole type, so an origin is asked for one at a time");
    await Assert.That(claimed.Count(c => c.OriginServiceId == other)).IsEqualTo(1)
      .Because("the one-at-a-time rule is per origin");
    await Assert.That(claimed.Any(c => c.TenantScope == "tenant-c" && c.WindowFrom == 100)).IsTrue()
      .Because("a windowed ask is bounded by its window and is not held behind a whole-history one");

    var taken = claimed.Single(c => c.OriginServiceId == origin && c.WindowFrom is null);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [_lane(origin, taken.TenantScope!)], null, null, _t0 + _backoff, _answerTimeout);

    await Assert.That((await _claimAsync(coordinator, origin, _t0 + _backoff + TimeSpan.FromMinutes(1))).Count).IsEqualTo(0)
      .Because("while the origin's whole-history ask awaits its answer, its other one waits");
    var next = await _claimAsync(coordinator, origin, _t0 + _backoff + _answerTimeout);
    await Assert.That(next.Count(c => c.WindowFrom is null)).IsEqualTo(1)
      .Because("the next whole-history ask goes once that wait lapses, whichever lane it is");
  }

  [Test]
  public async Task Claim_AWholeTypeAskThatWasNeverMade_OrIsNotADeficit_IsLeftToTheComparisonAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var neverAsked = _lane(origin, "tenant-a");
    var surplus = _lane(origin, "tenant-b");
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin, [_observation(neverAsked)], _t0, _cooldown);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin,
      [new IntegrityReportObservation(surplus, 11, 21, 31, 41, IsDeficit: false, DeficitEvents: -1)], _t0, _cooldown);
    _ = await coordinator.IntegrityTryBeginRepairBatchAsync(origin, [surplus], _t0, _backoff, MAX_ATTEMPTS, 1);

    await Assert.That((await _claimAsync(coordinator, origin, _t0.AddDays(1))).Count).IsEqualTo(0)
      .Because("the drain only asks again: the first whole-type ask is the comparison's, and a surplus is never asked for");
  }

  [Test]
  public async Task Claim_AWholeTypeAsk_StandsDown_WhilePerStreamAsksOfItsTypeAwaitTheirAnswersAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    var stream = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, TrackedGuid.New().Value);
    await _askAsync(coordinator, lane, _t0, window: null, markPending: false);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin, [_observation(stream)], _t0, _cooldown);
    var at = _t0 + _backoff;
    _ = await _claimAsync(coordinator, origin, at.AddSeconds(-1));
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [stream], null, null, at.AddSeconds(-1), _answerTimeout);

    var claimed = await _claimAsync(coordinator, origin, at);

    await Assert.That(claimed.Any(c => c.StreamId == Guid.Empty)).IsFalse()
      .Because("the per-stream asks of the type already re-ship its events");
  }

  [Test]
  public async Task Claim_AnAnsweredWholeTypeAsk_IsAskedAgainAfterItsBackoff_UntilTheBudgetEndsItAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0, window: (100, 500));
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET answer_pending_until = NULL, answered_at = $2 WHERE origin_service_id = $1",
      origin, _t0.AddMinutes(5));

    var at = _t0;
    for (var attempt = 2; attempt <= MAX_ATTEMPTS; attempt++) {
      at += TimeSpan.FromDays(1);
      var claimed = await _claimAsync(coordinator, origin, at);
      await Assert.That(claimed.Count).IsEqualTo(1)
        .Because($"attempt {attempt}: an answer that left the bucket short is asked again, a comparison may never come");
      await Assert.That(await _scalarAsync<bool>(conn,
        "SELECT answered_at IS NULL FROM wh_integrity_ledger WHERE origin_service_id = $1", origin)).IsTrue()
        .Because("the new ask is waiting for its own answer");
    }

    await Assert.That((await _claimAsync(coordinator, origin, at + TimeSpan.FromDays(30))).Count).IsEqualTo(0)
      .Because("the budget is spent");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT exhausted_at IS NOT NULL FROM wh_integrity_ledger WHERE origin_service_id = $1", origin)).IsTrue()
      .Because("the row ends exhausted, not waiting forever");
  }

  [Test]
  public async Task Claim_AnUnhealableOrExhaustedWholeTypeAsk_IsNotAskedAgainAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var unhealable = _lane(origin, "tenant-a");
    var exhausted = _lane(origin, "tenant-b");
    await _askAsync(coordinator, unhealable, _t0, window: (100, 500), markPending: false);
    await _askAsync(coordinator, exhausted, _t0, window: (100, 500), markPending: false);
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET unhealable_at = $2 WHERE origin_service_id = $1 AND tenant_scope = 'tenant-a'", origin, _t0);
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET repair_attempts = 8, exhausted_at = $2 WHERE origin_service_id = $1 AND tenant_scope = 'tenant-b'",
      origin, _t0);

    await Assert.That((await _claimAsync(coordinator, origin, _t0.AddDays(1))).Count).IsEqualTo(0)
      .Because("a terminal row stays terminal until its bucket changes");
  }

  // ===== #2907: a checkpoint gap's type lane, which reports no deficit =====

  [Test]
  public async Task Claim_ACheckpointGapsTypeLaneWhoseAnswerNeverCame_IsAskedAgainOnceItsWaitLapses_NotBeforeAsync() {
    // #2907: the checkpoint path opens the type lane with a grant and a pending answer and reports no deficit. An answer
    // that never comes (a silent origin, a lost request, a restart) left the row reached by no path.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _openCheckpointGapAsync(coordinator, lane, _t0, window: (100, 500));

    var withinTheWait = await _claimAsync(coordinator, origin, _t0.AddHours(1));
    var afterTheWait = await _claimAsync(coordinator, origin, _t0 + _answerTimeout);

    await Assert.That(withinTheWait.Count).IsEqualTo(0).Because("the answer to the gap's ask is still on its way");
    await Assert.That(afterTheWait.Count).IsEqualTo(1).Because("an answer that never came is asked for again once its wait lapses");
    await Assert.That(afterTheWait[0].StreamId).IsEqualTo(Guid.Empty).Because("it is the type lane that is asked again");
    await Assert.That(afterTheWait[0].WindowFrom).IsEqualTo(100L).Because("over the gap's window");
    await Assert.That(afterTheWait[0].WindowUntil).IsEqualTo(500L);
    await using var conn = await _openAsync();
    await Assert.That(await _attemptsAsync(conn, origin)).IsEqualTo(2).Because("the re-ask spends an attempt of the budget");
  }

  [Test]
  public async Task Claim_ACheckpointGapsTypeLaneASilentOriginNeverAnswers_IsGivenUpOnceItsBudgetIsSpent_NeverAskedForeverAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _openCheckpointGapAsync(coordinator, lane, _t0, window: (100, 500));
    await using var conn = await _openAsync();

    var at = _t0;
    for (var attempt = 2; attempt <= MAX_ATTEMPTS; attempt++) {
      at += _answerTimeout + TimeSpan.FromDays(1);   // past the wait and the back-off, which doubles to at most 2^6 x 300 s
      var claimed = await _claimAsync(coordinator, origin, at);
      await Assert.That(claimed.Count).IsEqualTo(1).Because($"attempt {attempt}: the origin never answered, so it is asked again");
      // The drain records the ask it sends, as it does for every type lane.
      _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], 100, 500, at, _answerTimeout);
    }
    var afterTheBudget = await _claimAsync(coordinator, origin, at + TimeSpan.FromDays(30));

    await Assert.That(afterTheBudget.Count).IsEqualTo(0).Because("the budget is spent: a silent origin is not asked forever");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT exhausted_at IS NOT NULL FROM wh_integrity_ledger WHERE origin_service_id = $1", origin)).IsTrue()
      .Because("the row is given up, and is left to the given-up re-check's back-off");
  }

  [Test]
  public async Task Claim_ACheckpointGapsTypeLaneThatWasAnswered_IsLeftToTheRecheck_NotAskedAgainAsync() {
    // #2905: an answered type lane is compared by the idle re-check, which heals it or reports it again. Asking the
    // origin again here would re-ship events the answer already brought.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _openCheckpointGapAsync(coordinator, lane, _t0, window: (100, 500));
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET answer_pending_until = NULL, answered_at = $2 WHERE origin_service_id = $1",
      origin, _t0.AddMinutes(5));

    await Assert.That((await _claimAsync(coordinator, origin, _t0.AddDays(1))).Count).IsEqualTo(0);
  }

  // ── helpers ──────────────────────────────────────────────────────────────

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

  private static IntegrityRepairLedger.DivergenceKey _lane(Guid origin, string tenant = "tenant-a") =>
    new(origin, tenant, TYPE, Guid.Empty);

  private static IntegrityReportObservation _observation(IntegrityRepairLedger.DivergenceKey key) =>
    new(key, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 5000);

  // The comparison's whole-type ask, as the bulk escalation makes it: the report, the grant, and (when the ask left)
  // the record that its answer is on the way, with the requested window in the ledger's units.
  private static async Task _askAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey lane, DateTimeOffset at,
      (long From, long Until)? window, bool markPending = true) {
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(lane.OriginServiceId, [_observation(lane)], at, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");
    var granted = await coordinator.IntegrityTryBeginRepairBatchAsync(lane.OriginServiceId, [lane], at, _backoff, MAX_ATTEMPTS, 1);
    if (granted is not [true]) {
      throw new InvalidOperationException("precondition: the comparison's ask is granted");
    }
    if (markPending) {
      _ = await coordinator.IntegrityMarkAnswerPendingAsync(
        lane.OriginServiceId, [lane], window?.From, window?.Until, at, _answerTimeout);
    } else if (window is { } w) {
      _ = await coordinator.IntegrityMarkAnswerPendingAsync(lane.OriginServiceId, [lane], w.From, w.Until, at, TimeSpan.Zero);
    }
  }

  // A confirmed checkpoint gap, as IntegrityCheckpointReceptor asks for it: the grant and the pending answer over the
  // gap's window, and no report, so the row records no deficit.
  private static async Task _openCheckpointGapAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, IntegrityRepairLedger.DivergenceKey lane, DateTimeOffset at,
      (long From, long Until) window) {
    if (!await coordinator.IntegrityTryBeginRepairAsync(lane, at, _backoff, MAX_ATTEMPTS)) {
      throw new InvalidOperationException("precondition: the checkpoint gap's ask is granted");
    }
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(lane.OriginServiceId, [lane], window.From, window.Until, at, _answerTimeout);
  }

  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      EFCoreWorkCoordinator<WorkCoordinationDbContext> coordinator, Guid origin, DateTimeOffset at) =>
    coordinator.IntegrityClaimRepairDrainAsync([origin], at, _backoff, MAX_ATTEMPTS, limit: 10);

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private static async Task<int> _attemptsAsync(NpgsqlConnection conn, Guid origin) =>
    await _scalarAsync<int>(conn, "SELECT repair_attempts FROM wh_integrity_ledger WHERE origin_service_id = $1", origin);

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    _ = await cmd.ExecuteNonQueryAsync();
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
