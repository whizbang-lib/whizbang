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
/// #2664: a type-lane ask with no recorded window covers the type's whole history, and the origin answers at most its
/// per-request event cap of it. Asked again from the start, every attempt re-shipped the same first events, so a gap
/// larger than the cap ended exhausted. The ask is now one step of a walk: the step's window answer says where the
/// origin stopped, the row keeps it, and the next claim asks from there. #2665: and the one-whole-history-ask-per-origin
/// rule counts an ask whose answer is still pending even after it spent the last attempt of its budget.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/793_AWholeHistoryAskWalksTheHistory.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
/// <docs>resilience/stream-integrity#an-unanswered-whole-type-ask-is-asked-again</docs>
[Category("Integration")]
[Category("Shard5")]
public class IntegrityTypeLaneWalkSqlTests : EFCoreTestBase {
  private const int MAX_ATTEMPTS = 8;
  private const string TYPE = "Contracts.TypeLaneWalkProbe";

  // Fixed instants, not the host clock: every function under test takes the caller's clock.
  private static readonly DateTimeOffset _t0 = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly TimeSpan _backoff = TimeSpan.FromSeconds(300);
  private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(60);
  private static readonly TimeSpan _answerTimeout = TimeSpan.FromMinutes(180);
  // #2742: a back-off no claim here reaches, so the claim's re-check is seen alone.
  private static readonly IntegrityGivenUpRearm _neverRearm = new(MAX_ATTEMPTS, TimeSpan.FromDays(3650), TimeSpan.FromDays(3650));

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [Test]
  public async Task Walk_AnAnswerThatStoppedAtTheOriginsCap_IsWhereTheNextAskStartsAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0);
    var at = _t0 + _backoff;
    var first = await _claimAsync(coordinator, origin, at);
    await Assert.That(first.Single().WalkAfter).IsNull().Because("precondition: the first walk starts at the beginning");
    var step = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, step, at, _answerTimeout);

    var taken = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, step, stoppedAt: 40, hasMore: true), at);
    await _answeredAsync(origin, at.AddMinutes(1));

    await Assert.That(taken).IsTrue().Because("the walk step was awaiting exactly this answer");
    var next = await _claimAsync(coordinator, origin, at + TimeSpan.FromDays(1));
    await Assert.That(next.Single().WalkAfter).IsEqualTo(40L)
      .Because("the origin stopped at its cap after 40, so the next ask continues after it instead of from the head");
    await Assert.That(next.Single().WindowFrom).IsNull().Because("the row is still a whole-history ask, held one per origin");
  }

  /// <summary>
  /// #3073 (owner's decision): an answer that says more remains, and moved the walk, is asked on at once, within the
  /// drain's own per-cycle budget, instead of waiting out the backoff and the answer timeout; and the step that moved the
  /// walk does not spend an attempt, so a long history is walked to its end rather than given up on half-way.
  /// </summary>
  [Test]
  public async Task Walk_AnAnswerWithMoreRemaining_IsAskedOnAtOnce_WithoutSpendingAnAttemptAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0);
    var at = _t0 + _backoff;
    _ = await _claimAsync(coordinator, origin, at);
    var step = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, step, at, _answerTimeout);
    await using var conn = await _openAsync();
    var attempts = await _scalarAsync<int>(conn, "SELECT repair_attempts FROM wh_integrity_ledger WHERE origin_service_id = $1", origin);

    _ = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, step, stoppedAt: 40, hasMore: true), at);
    var next = await _claimAsync(coordinator, origin, at.AddSeconds(1));

    await Assert.That(next.Count).IsEqualTo(1).Because("more remains and the walk moved: the next window is asked at once");
    await Assert.That(next.Single().WalkAfter).IsEqualTo(40L);
    await Assert.That(await _scalarAsync<int>(conn, "SELECT repair_attempts FROM wh_integrity_ledger WHERE origin_service_id = $1", origin))
      .IsEqualTo(attempts).Because("the step that moved the walk gave its attempt back; the claim that asked on took one");

    // An answer that says more remains but moved nothing waits as any repeated ask does.
    var again = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, again, at.AddSeconds(1), _answerTimeout);
    _ = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, again, stoppedAt: 40, hasMore: true), at.AddSeconds(2));
    await Assert.That(await _claimAsync(coordinator, origin, at.AddSeconds(3))).IsEmpty()
      .Because("a step that moved nothing is no reason to ask at once: it waits its backoff and its answer timeout");
  }

  [Test]
  public async Task Walk_UnderTheCoordinatorGate_RecordsWhereTheNextAskStarts_AsWithoutItAsync() {
    // The gate a host may set bounds the coordinator's concurrent statements; recording a walk step takes it.
    using var gate = new WorkCoordinatorGate(maxConcurrent: 1,
      logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkCoordinatorGate>.Instance);
    var coordinator = _coordinator(gate);
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0);
    var at = _t0 + _backoff;
    _ = await _claimAsync(coordinator, origin, at);
    var step = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, step, at, _answerTimeout);

    var taken = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, step, stoppedAt: 40, hasMore: true), at);
    await _answeredAsync(origin, at.AddMinutes(1));

    await Assert.That(taken).IsTrue().Because("the gated call records the step exactly as the ungated one does");
    var next = await _claimAsync(coordinator, origin, at + TimeSpan.FromDays(1));
    await Assert.That(next.Single().WalkAfter).IsEqualTo(40L);
  }

  [Test]
  public async Task Walk_AnAnswerThatReachedTheHead_StartsTheNextWalkFromTheBeginningAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    await _askAsync(coordinator, lane, _t0);
    var at = _t0 + _backoff;
    _ = await _claimAsync(coordinator, origin, at);
    var step = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, step, at, _answerTimeout);
    _ = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, step, stoppedAt: 40, hasMore: true), at);
    await _answeredAsync(origin, at.AddMinutes(1));
    var later = at + TimeSpan.FromDays(1);
    _ = await _claimAsync(coordinator, origin, later);
    var last = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, last, later, _answerTimeout);

    var taken = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, last, stoppedAt: 55, hasMore: false), later);
    await _answeredAsync(origin, later.AddMinutes(1));

    await Assert.That(taken).IsTrue();
    var next = await _claimAsync(coordinator, origin, later + TimeSpan.FromDays(2));
    await Assert.That(next.Single().WalkAfter).IsNull()
      .Because("the walk reached the origin's head; a deficit still open after it is walked again from the beginning");
  }

  [Test]
  public async Task Walk_AnAnswerToAStepNoLongerAwaited_MovesNothingAsync() {
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var lane = _lane(origin);
    var otherLane = _lane(origin, "tenant-b");
    await _askAsync(coordinator, lane, _t0);
    await _askAsync(coordinator, otherLane, _t0.AddSeconds(1));
    var at = _t0 + _backoff;
    var superseded = TrackedGuid.New().Value;
    var current = TrackedGuid.New().Value;
    var cleared = TrackedGuid.New().Value;
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, superseded, at, _answerTimeout);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [lane], null, null, current, at.AddMinutes(1), _answerTimeout);
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [otherLane], null, null, cleared, at, _answerTimeout);
    // The other lane is then asked another way (a comparison's bulk ask over a window), which awaits no walk step.
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [otherLane], 10, 20, null, at.AddMinutes(1), _answerTimeout);

    var late = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, superseded, stoppedAt: 40, hasMore: true), at);
    var asked = await coordinator.IntegrityRecordTypeLaneWalkAsync(_answer(origin, cleared, stoppedAt: 40, hasMore: true), at);
    var stranger = await coordinator.IntegrityRecordTypeLaneWalkAsync(
      _answer(TrackedGuid.New().Value, current, stoppedAt: 40, hasMore: true), at);

    await Assert.That(late).IsFalse().Because("a later step replaced the one this answer is for");
    await Assert.That(asked).IsFalse().Because("the lane was since asked another way, which no walk answer moves");
    await Assert.That(stranger).IsFalse().Because("only the origin the step was asked of can answer it");
    await using var conn = await _openAsync();
    await Assert.That(await _scalarAsync<long>(conn,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = $1 AND walk_after IS NOT NULL", origin)).IsEqualTo(0L)
      .Because("no walk moved");
  }

  [Test]
  public async Task Claim_AnExhaustedWholeHistoryAsk_StillAwaitingItsAnswer_HoldsTheOriginsNextOneUntilItsTimeoutAsync() {
    // #2665: the last attempt of a budget still leaves on the wire; while its answer is on its way the origin is answering
    // a whole type, and a second whole-history ask beside it doubles that load.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var spent = _lane(origin, "tenant-a");
    var waiting = _lane(origin, "tenant-b");
    await _askAsync(coordinator, spent, _t0);
    await _askAsync(coordinator, waiting, _t0.AddSeconds(1));
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET repair_attempts = $2, last_repair_at = $3 WHERE origin_service_id = $1 AND tenant_scope = 'tenant-a'",
      origin, MAX_ATTEMPTS - 1, _t0.AddDays(-30));
    var at = _t0 + _backoff + TimeSpan.FromHours(1);
    var last = await _claimAsync(coordinator, origin, at);
    await Assert.That(last.Single().TenantScope).IsEqualTo("tenant-a").Because("precondition: the older lane goes first");
    await Assert.That(await _scalarAsync<bool>(conn,
      "SELECT exhausted_at IS NOT NULL FROM wh_integrity_ledger WHERE origin_service_id = $1 AND tenant_scope = 'tenant-a'",
      origin)).IsTrue().Because("precondition: that claim spent the last attempt");
    _ = await coordinator.IntegrityMarkAnswerPendingAsync(origin, [spent], null, null, TrackedGuid.New().Value, at, _answerTimeout);

    var meanwhile = await _claimAsync(coordinator, origin, at.AddMinutes(1));

    await Assert.That(meanwhile.Count).IsEqualTo(0)
      .Because("the exhausted lane's whole-history ask is still being answered, so the origin's next one waits");
    var after = await _claimAsync(coordinator, origin, at + _answerTimeout);
    await Assert.That(after.Select(c => c.TenantScope ?? "")).IsEquivalentTo(["tenant-b"])
      .Because("once that answer's timeout passes, the next whole-history ask goes");
  }

  [Test]
  public async Task Recheck_ASurplusBucketWhoseProofNeverCame_IsReCheckedOnTheNormalScheduleAsync() {
    // #2665: a re-check that named a surplus bucket's candidates and got no answer leaves the bucket where the next
    // re-check finds it once its threshold passes again; nothing marks it done.
    var coordinator = _coordinator();
    var origin = TrackedGuid.New().Value;
    var bucket = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", TYPE, TrackedGuid.New().Value);
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(origin,
      [new IntegrityReportObservation(bucket, 11, 21, 31, 41, IsDeficit: false, DeficitEvents: -1)], _t0, _cooldown);
    var threshold = TimeSpan.FromHours(6);
    var first = _t0 + threshold + TimeSpan.FromMinutes(1);

    var asked = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], first - threshold, first, 10, _neverRearm);
    var soon = await coordinator.IntegrityClaimLedgerRecheckAsync([origin], first.AddHours(1) - threshold, first.AddHours(1), 10, _neverRearm);
    var again = await coordinator.IntegrityClaimLedgerRecheckAsync(
      [origin], first + threshold + TimeSpan.FromMinutes(1) - threshold, first + threshold + TimeSpan.FromMinutes(1), 10, _neverRearm);

    await Assert.That(asked.Select(c => c.StreamId)).IsEquivalentTo([bucket.StreamId]).Because("precondition: re-checked once");
    await Assert.That(soon.Count).IsEqualTo(0).Because("a re-check just asked waits out its threshold");
    await Assert.That(again.Select(c => c.StreamId)).IsEquivalentTo([bucket.StreamId])
      .Because("an unanswered re-check leaves the bucket to the next one on the normal schedule");
  }

  // ── helpers ──────────────────────────────────────────────────────────────

  private IWorkCoordinator _coordinator(WorkCoordinatorGate? gate = null) {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions(), gate: gate);
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private static IntegrityRepairLedger.DivergenceKey _lane(Guid origin, string tenant = "tenant-a") =>
    new(origin, tenant, TYPE, Guid.Empty);

  private static BackfillWindowAnswer _answer(Guid origin, Guid step, long stoppedAt, bool hasMore) => new() {
    BackfillId = step,
    Window = 1,
    OriginServiceId = origin,
    OriginServiceName = "origin-svc",
    EventCount = 3,
    StoppedAtCommitSequence = stoppedAt,
    HasMore = hasMore,
  };

  // The comparison's whole-type ask whose send was skipped: one attempt, no window, no wait.
  private static async Task _askAsync(
      IWorkCoordinator coordinator, IntegrityRepairLedger.DivergenceKey lane, DateTimeOffset at) {
    _ = await coordinator.IntegrityTryBeginReportBatchAsync(lane.OriginServiceId,
      [new IntegrityReportObservation(lane, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 5000)], at, _cooldown)
      ?? throw new InvalidOperationException("the report batch failed");
    var granted = await coordinator.IntegrityTryBeginRepairBatchAsync(lane.OriginServiceId, [lane], at, _backoff, MAX_ATTEMPTS, 1);
    if (granted is not [true]) {
      throw new InvalidOperationException("precondition: the comparison's ask is granted");
    }
  }

  // The step's bundles landed: the type lane stops waiting, as wh_integrity_record_bundle_answer records it.
  private async Task _answeredAsync(Guid origin, DateTimeOffset at) {
    await using var conn = await _openAsync();
    await _executeAsync(conn,
      "UPDATE wh_integrity_ledger SET answer_pending_until = NULL, answered_at = $2 WHERE origin_service_id = $1", origin, at);
  }

  private static Task<IReadOnlyList<IntegrityRepairDrainItem>> _claimAsync(
      IWorkCoordinator coordinator, Guid origin, DateTimeOffset at) =>
    coordinator.IntegrityClaimRepairDrainAsync([origin], at, _backoff, MAX_ATTEMPTS, limit: 10);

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
