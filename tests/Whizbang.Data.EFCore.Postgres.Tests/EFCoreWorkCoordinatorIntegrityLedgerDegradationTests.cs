// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the integrity ledger surface does when its SQL is unavailable. Every one of these calls
/// wraps its command in a catch that degrades instead of throwing, and each degrades DIFFERENTLY
/// and deliberately — those directions are the contract, and none of them was exercised.
/// <para>
/// The pairing that matters most: reporting a divergence fails OPEN (a ledger outage must not
/// stop a service from reporting what it found) while beginning a repair fails CLOSED (a service
/// that cannot consult the ledger must not repair blind, or two pods repair the same bucket at
/// once). Flip either one and the failure only shows up during an actual outage, which is the
/// worst possible moment to discover it.
/// </para>
/// </summary>
/// <remarks>
/// The outage is produced by dropping the function the call depends on. <c>EFCoreTestBase</c>
/// builds a fresh database per test, so a dropped function is invisible to everything else — and
/// it is a truer fault than a mocked connection, because it exercises the real Npgsql exception
/// the catch was written against.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
public class EFCoreWorkCoordinatorIntegrityLedgerDegradationTests : EFCoreTestBase {
  // A fixed instant: these tests pass "now" explicitly, so it never needs the real clock.
  private static readonly DateTimeOffset _fixedNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);


  private static readonly Guid _originId = Guid.Parse("33333333-3333-3333-3333-333333333333");

  private CapturingLogger _log = null!;

  private EFCoreWorkCoordinator<WorkCoordinationDbContext> _build(WorkCoordinationDbContext ctx) {
    _log = new CapturingLogger();
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, JsonContextRegistry.CreateCombinedOptions(), _log);
  }

  /// <summary>
  /// Every degradation here is also a LOG. Asserting it is what separates "the call degraded"
  /// from "the call happened to return the same value it returns on a healthy ledger" — several
  /// of these returns (false, empty, the empty snapshot) are indistinguishable from a normal
  /// quiet result, so without this the test would pass with the fault removed.
  /// </summary>
  private async Task _assertDegradedLoudlyAsync() =>
    await Assert.That(_log.MessagesFor(LogLevel.Warning)).IsNotEmpty()
      .Because("a ledger failure that degrades silently is how a broken ledger masquerades as a "
             + "working one — and it is how this test would pass without the fault");

  private static IntegrityRepairLedger.DivergenceKey _key() =>
    new(_originId, "tenant-1", "OrderCreated", Guid.Parse("44444444-4444-4444-4444-444444444444"));

  /// <summary>Removes a function so the next call to it raises a real Postgres error.</summary>
  private async Task _dropFunctionAsync(string name) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    // Signature-agnostic: drop every overload the schema happens to carry.
    cmd.CommandText = $"""
      DO $$
      DECLARE r record;
      BEGIN
        FOR r IN SELECT oid::regprocedure AS sig FROM pg_proc WHERE proname = '{name}'
        LOOP EXECUTE 'DROP FUNCTION ' || r.sig || ' CASCADE'; END LOOP;
      END $$;
      """;
    await cmd.ExecuteNonQueryAsync();
  }

  // ── The fail-open / fail-closed pair ────────────────────────────────────

  [Test]
  public async Task IntegrityTryBeginReport_WithTheLedgerUnavailable_FailsOpenAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_report_outcome");

    var began = await _build(ctx).IntegrityTryBeginReportAsync(
      _key(), originLo: 1, originHi: 10, localLo: 1, localHi: 5,
      DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));

    await Assert.That(began).IsTrue()
      .Because("a ledger outage must not stop a service reporting a divergence it has already "
             + "found — the cooldown the ledger provides is an optimization, not a gate");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityTryBeginRepair_WithTheLedgerUnavailable_FailsClosedAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_repair_outcome");

    var began = await _build(ctx).IntegrityTryBeginRepairAsync(
      _key(), DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30), maxAttempts: 5);

    await Assert.That(began).IsFalse()
      .Because("the ledger is what serializes repair across pods and enforces the attempt cap; "
             + "repairing without it means repairing blind, in parallel, forever");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityMarkHealed_WithTheLedgerUnavailable_DoesNotThrowAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_heal_counted");

    // The caller is a completion path — throwing here would fail work that actually succeeded.
    await _build(ctx).IntegrityMarkHealedAsync(_key());
    await _assertDegradedLoudlyAsync();
  }

  // ── Batch calls: null means "fall back", not "nothing to do" ────────────

  [Test]
  public async Task IntegrityTryBeginReportBatch_WithTheBatchFunctionMissing_ReturnsNullSoTheCallerFallsBackAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_report_divergences_counted");

    var results = await _build(ctx).IntegrityTryBeginReportBatchAsync(
      _originId,
      [new IntegrityReportObservation(_key(), 1, 10, 1, 5, IsDeficit: true)],
      DateTimeOffset.UtcNow,
      TimeSpan.FromMinutes(5));

    await Assert.That(results).IsNull()
      .Because("null is the signal to retry this chunk one key at a time; an empty list would "
             + "read as 'no key may proceed' and silently drop every report in the batch");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityMarkHealedBatchWithAges_WithTheBatchFunctionMissing_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_heal_batch_counted");

    var ages = await _build(ctx).IntegrityMarkHealedBatchWithAgesAsync(_originId, [_key()]);

    await Assert.That(ages).IsNull()
      .Because("the same fallback signal — these buckets are healed and must still be marked, "
             + "one key at a time");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityMarkHealedBatch_WithTheBatchFunctionMissing_ReportsFailureAsync() {
    await using var ctx = CreateDbContext();
    // 399 (#2256): the function the coordinator calls.
    await _dropFunctionAsync("wh_integrity_heal_batch_counted");

    var marked = await _build(ctx).IntegrityMarkHealedBatchAsync(_originId, [_key()]);

    await Assert.That(marked).IsFalse()
      .Because("the bool overload folds the null into 'did not happen', which is what makes the "
             + "caller fall back rather than believe the buckets were marked");
    await _assertDegradedLoudlyAsync();
  }

  // ── Drain, stamping, and gauges ─────────────────────────────────────────

  [Test]
  public async Task IntegrityClaimRepairDrain_WithTheLedgerUnavailable_DispatchesNothingThisPassAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_claim_repair_drain");

    var items = await _build(ctx).IntegrityClaimRepairDrainAsync(
      [_originId], DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30), maxAttempts: 5, limit: 10);

    await Assert.That(items).IsEmpty()
      .Because("an empty claim is a pass that dispatched nothing, which the drain retries next "
             + "tick — throwing would take the maintenance loop down with the ledger");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityStampRepairWindows_WithTheLedgerUnavailable_DoesNotThrowAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_stamp_repair_window_digests");

    // Stamping is an optimization: without it the drain derives a coarser range per origin, so
    // the work still happens. Failing the caller would turn a slower repair into no repair.
    await _build(ctx).IntegrityStampRepairWindowsAsync(_originId, [_key()], windowFrom: 1, windowUntil: 10);
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityMarkAnswerPending_WithTheLedgerUnavailable_MarksNothing_AndDoesNotThrowAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_mark_answer_pending");

    // The request already left: failing the caller now would not unsend it. Unmarked, the bucket waits out its
    // backoff instead of its answer, which is today's behavior.
    var marked = await _build(ctx).IntegrityMarkAnswerPendingAsync(
      _originId, [_key()], null, null, _fixedNow, TimeSpan.FromMinutes(5));

    await Assert.That(marked).IsEqualTo(0);
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityMarkAnswerPending_NoKeys_IsANoOpAsync() {
    await using var ctx = CreateDbContext();

    var marked = await _build(ctx).IntegrityMarkAnswerPendingAsync(
      _originId, [], null, null, _fixedNow, TimeSpan.FromMinutes(5));

    await Assert.That(marked).IsEqualTo(0);
  }

  [Test]
  public async Task IntegrityWithdrawAnswerPending_WithTheLedgerUnavailable_WithdrawsNothing_AndDoesNotThrowAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_withdraw_answer_pending");

    // #2223: the send already failed and the drain moves on to its next group. Not withdrawn, the bucket waits out its
    // answer timeout instead of its backoff, and the attempt stays spent.
    var withdrawn = await ((IWorkCoordinator)_build(ctx)).IntegrityWithdrawAnswerPendingAsync(_originId, [_key()], _fixedNow, TimeSpan.FromMinutes(5));

    await Assert.That(withdrawn).IsEqualTo(0);
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityWithdrawAnswerPending_CanceledByShutdown_ThrowsAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityWithdrawAnswerPendingAsync(
        _originId, [_key()], _fixedNow, TimeSpan.FromMinutes(5), stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("a stopping host is not a ledger failure, so it is not logged as one");
  }

  [Test]
  public async Task IntegrityWithdrawAnswerPending_NoKeys_IsANoOpAsync() {
    await using var ctx = CreateDbContext();

    var withdrawn = await ((IWorkCoordinator)_build(ctx)).IntegrityWithdrawAnswerPendingAsync(_originId, [], _fixedNow, TimeSpan.FromMinutes(5));

    await Assert.That(withdrawn).IsEqualTo(0);
    await Assert.That(_log.MessagesFor(LogLevel.Warning)).IsEmpty().Because("nothing to withdraw is not a failure");
  }

  [Test]
  public async Task IntegrityRecordBundleAnswer_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_record_bundle_answer_with_heals");

    var answer = await _build(ctx).IntegrityRecordBundleAnswerAsync(
      _originId, [Guid.Parse("55555555-5555-5555-5555-555555555555")], [3], _fixedNow);

    await Assert.That(answer).IsNull()
      .Because("null leaves the reconcile to judge the bundle as it did before, never a bundle judged on no evidence");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityHealTypeLanesThrough_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_heal_type_lanes_through");

    var ages = await ((IWorkCoordinator)_build(ctx)).IntegrityHealTypeLanesThroughAsync(_originId, 300);

    await Assert.That(ages).IsNull().Because("a failed heal forgets nothing; the next proof asks again");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityHealTypeLanesThrough_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityHealTypeLanesThroughAsync(_originId, 300, stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityHealStreamRowsThrough_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_heal_stream_rows_through");

    var ages = await ((IWorkCoordinator)_build(ctx)).IntegrityHealStreamRowsThroughAsync(_originId, 300);

    await Assert.That(ages).IsNull().Because("a failed heal forgets nothing; the next seal advance asks again");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityHealStreamRowsThrough_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityHealStreamRowsThroughAsync(_originId, 300, stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityHealTypesAbsentOnBothSides_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_heal_types_absent_on_both_sides");

    var ages = await ((IWorkCoordinator)_build(ctx)).IntegrityHealTypesAbsentOnBothSidesAsync(_originId, ["Contracts.T"]);

    await Assert.That(ages).IsNull().Because("a failed heal forgets nothing; the next re-check asks again");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityHealTypesAbsentOnBothSides_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityHealTypesAbsentOnBothSidesAsync(
      _originId, ["Contracts.T"], stopping.Token)).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task ComputeCutPrefixDigests_WithTheFoldUnavailable_LeavesNothingOutAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("_wh_digest_lane");

    var prefix = await ((IWorkCoordinator)_build(ctx)).ComputeCutPrefixDigestsAsync(
      _originId, [new StreamCutFloor(Guid.NewGuid(), 5)], 0, 100, TimeSpan.Zero);

    await Assert.That(prefix).IsNull().Because("a fold that fails leaves nothing out, so the surplus stays visible");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task ComputeCutPrefixDigests_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).ComputeCutPrefixDigestsAsync(
      _originId, [new StreamCutFloor(Guid.NewGuid(), 5)], 0, 100, TimeSpan.Zero, stopping.Token)).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityUncarriedCutFloors_WithTheLedgerUnavailable_AnnouncesNoneAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_uncarried_cut_floors");

    var floors = await ((IWorkCoordinator)_build(ctx)).IntegrityUncarriedCutFloorsAsync(null, 10);

    await Assert.That(floors).IsEmpty().Because("an answer that cannot read its cuts announces none, as before 1033");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task GetIntegrityEpochGrid_WithTheFrontiersUnavailable_AnswersTheExactWindowAsync() {
    await using var ctx = CreateDbContext();
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "DROP TABLE wh_digest_epoch_frontiers CASCADE";
      await cmd.ExecuteNonQueryAsync();
    }

    var grid = await ((IWorkCoordinator)_build(ctx)).GetIntegrityEpochGridAsync();

    await Assert.That(grid).IsNull().Because("an origin that cannot read its epoch grid answers the window asked, as before #2927");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task GetIntegrityEpochGrid_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).GetIntegrityEpochGridAsync(stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task StreamStarts_WithTheirFunctionsUnavailable_AskAnswerAndSettleNothing_LoudlyAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_claim_stream_start_questions");
    await _dropFunctionAsync("wh_integrity_stream_starts");
    await _dropFunctionAsync("wh_integrity_settle_stream_starts");
    var coordinator = (IWorkCoordinator)_build(ctx);

    var asked = await coordinator.IntegrityClaimStreamStartQuestionsAsync(_originId, Guid.NewGuid(), DateTimeOffset.UnixEpoch, TimeSpan.FromDays(7), 500);
    var answered = await coordinator.IntegrityStreamStartsAsync([Guid.NewGuid()]);
    var settled = await coordinator.IntegritySettleStreamStartsAsync(_originId, Guid.NewGuid(), [new StreamStartAnswer(Guid.NewGuid(), 1, null)], DateTimeOffset.UnixEpoch);

    await Assert.That(asked).IsEmpty().Because("an ask that cannot claim its questions carries none; they are asked on a later audit");
    await Assert.That(answered).IsEmpty().Because("an answer that cannot read its starts names none, and its asker never guesses");
    await Assert.That(settled).IsEmpty().Because("the starts stay open and are asked about again");
    await Assert.That(_log.MessagesFor(LogLevel.Warning).Count(m => m.Contains("stream start", StringComparison.OrdinalIgnoreCase)))
      .IsEqualTo(3).Because("each of the three failures is logged, never silent");
  }

  [Test]
  public async Task StreamStarts_WhenTheHostStops_PropagateTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();
    var coordinator = (IWorkCoordinator)_build(ctx);

    await Assert.That(async () => await coordinator.IntegrityClaimStreamStartQuestionsAsync(
      _originId, Guid.NewGuid(), DateTimeOffset.UnixEpoch, TimeSpan.FromDays(7), 500, stopping.Token)).Throws<OperationCanceledException>();
    await Assert.That(async () => await coordinator.IntegrityStreamStartsAsync([Guid.NewGuid()], stopping.Token))
      .Throws<OperationCanceledException>();
    await Assert.That(async () => await coordinator.IntegritySettleStreamStartsAsync(
      _originId, Guid.NewGuid(), null, DateTimeOffset.UnixEpoch, stopping.Token)).Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityUncarriedCutFloors_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityUncarriedCutFloorsAsync(null, 10, stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityStoredDigestsMatch_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_stored_digests_match");

    var flags = await ((IWorkCoordinator)_build(ctx)).IntegrityStoredDigestsMatchAsync(_originId, [_storedDigest()]);

    await Assert.That(flags).IsNull().Because("a failed read proves nothing; the rows stay for the next re-check");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityStoredDigestsMatch_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityStoredDigestsMatchAsync(_originId, [_storedDigest()], stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityRearmTypeLanesForWindow_WithTheLedgerUnavailable_ReArmsNothingAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_rearm_type_lanes_for_window");

    var rearmed = await ((IWorkCoordinator)_build(ctx)).IntegrityRearmTypeLanesForWindowAsync(
      _originId, [new IntegrityRepairLedger.DivergenceKey(_originId, null, "OrderCreated", Guid.Empty)], 0, 300, 8, _fixedNow);

    await Assert.That(rearmed).IsEqualTo(0).Because("the row keeps its window until the next comparison reports the other one");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityRearmTypeLanesForWindow_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityRearmTypeLanesForWindowAsync(
        _originId, [new IntegrityRepairLedger.DivergenceKey(_originId, null, "OrderCreated", Guid.Empty)], 0, 300, 8,
        _fixedNow, stopping.Token))
      .Throws<OperationCanceledException>();
  }

  private static StreamDigest _storedDigest() => new() {
    TenantScope = "tenant-a",
    EventType = "OrderCreated",
    StreamId = TrackedGuid.New().Value,
    DigestLo = 1,
    DigestHi = 2,
    EventCount = 1,
  };

  [Test]
  public async Task IntegrityHealBucketsAbsentOnBothSides_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_heal_absent_buckets");

    var ages = await ((IWorkCoordinator)_build(ctx)).IntegrityHealBucketsAbsentOnBothSidesAsync(_originId, ["OrderCreated"], 0, 300, []);

    await Assert.That(ages).IsNull().Because("a failed heal forgets nothing; the next re-check asks again");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityHealBucketsAbsentOnBothSides_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityHealBucketsAbsentOnBothSidesAsync(
        _originId, ["OrderCreated"], null, null, [], stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityProveRecheckWindow_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_prove_recheck_window");

    var outcome = await ((IWorkCoordinator)_build(ctx)).IntegrityProveRecheckWindowAsync(
      new IntegrityRecheckWindowProof { OriginServiceId = _originId, Since = 0, Through = 300 });

    await Assert.That(outcome).IsNull().Because("a failed proof moves nothing; the next re-check asks again");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityProveRecheckWindow_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityProveRecheckWindowAsync(
        new IntegrityRecheckWindowProof { OriginServiceId = _originId, Since = 0, Through = 300 }, stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityForgetUndecidedWithinWindow_WithTheLedgerUnavailable_ReturnsNullAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_forget_undecided_within_window");

    var ages = await ((IWorkCoordinator)_build(ctx)).IntegrityForgetUndecidedWithinWindowAsync(_originId, 0, 300, [_key()]);

    await Assert.That(ages).IsNull().Because("null tells the comparison to forget its undecided keys as before");
    await _assertDegradedLoudlyAsync();
  }

  [Test]
  public async Task IntegrityForgetUndecidedWithinWindow_WhenTheHostStops_PropagatesTheCancellationAsync() {
    await using var ctx = CreateDbContext();
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await ((IWorkCoordinator)_build(ctx)).IntegrityForgetUndecidedWithinWindowAsync(
        _originId, 0, 300, [_key()], stopping.Token))
      .Throws<OperationCanceledException>();
  }

  [Test]
  public async Task IntegrityRecordBundleAnswer_MismatchedArrays_AreRefusedAsync() {
    await using var ctx = CreateDbContext();

    await Assert.That(async () => await _build(ctx).IntegrityRecordBundleAnswerAsync(
        _originId, [Guid.Parse("55555555-5555-5555-5555-555555555555")], [], _fixedNow))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task GetIntegrityLedgerSummary_WithTheLedgerUnavailable_ReturnsTheEmptySnapshotAsync() {
    await using var ctx = CreateDbContext();
    await _dropFunctionAsync("wh_integrity_ledger_gauges");

    var snapshot = await _build(ctx).GetIntegrityLedgerSummaryAsync(maxRepairAttempts: 5);

    await Assert.That(snapshot).IsEqualTo(LedgerGaugeSnapshot.Empty)
      .Because("the gauges fall back to the empty snapshot rather than failing the metrics pass — "
             + "which is exactly why the failure is logged, since convergence then reads as "
             + "healthy while the ledger is broken");
    await _assertDegradedLoudlyAsync();
  }

  private sealed class CapturingLogger : ILogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>> {
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    private readonly Lock _lock = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) {
      lock (_lock) {
        _entries.Add((logLevel, formatter(state, exception)));
      }
    }

    public List<string> MessagesFor(LogLevel level) {
      lock (_lock) {
        return [.. _entries.Where(e => e.Level == level).Select(e => e.Message)];
      }
    }
  }
}
