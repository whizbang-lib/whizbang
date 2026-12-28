// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A stream restored for the appends waiting on it stays in the hot store until they are replayed (#2802, migration
/// 900). Before, the restore made the stream eligible at once, the archive step of the same maintenance pass took it
/// again, and the dead-letter recovery that would have appended to it ran later on its own schedule: the waiting appends
/// were refused again, a new restore was queued, and every cycle added dead-letter rows for the same messages.
/// </summary>
/// <remarks>
/// One rule decides it, read by every archive, cut and end-of-life path: a stream whose restore request is open
/// (Pending or Restoring), or that has an AwaitingRestore dead letter due or being replayed, is not eligible. A refusal
/// of the same append for the same reason updates the dead letter it already has.
/// </remarks>
/// <docs>fundamentals/events/archive-store#restore-requests</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/900_ARestoredStreamWaitsForItsReplay.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresStreamDispositionLedger.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Lifecycle/StreamDispositionStep.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class RestoredStreamAwaitingReplaySqlTests : EFCoreTestBase {
  private const string EVENT_TYPE = "Probe.Replay.Happened, Probe.Replay";
  private const string STREAM_TYPE = "Probe.Replay.Happened";
  private const int AWAITING_RESTORE = 27;

  private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 6, 0, 0, TimeSpan.Zero);

  // ===== The loop: restore, then the archive step of the same pass =====

  [Test]
  public async Task ARestoredStream_IsNotArchivedAgainInTheSamePass_AndItsWaitingAppendLandsOnTheNextRecoveryAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var control = await _hotStreamAsync(conn);

    await _runRestoreStepAsync();
    await _makeIdleAsync(conn, stream, control);
    await _runDispositionStepAsync(_t0.AddDays(30));

    await Assert.That(await _stateAsync(conn, stream)).IsEqualTo("Active")
      .Because("the stream was restored for the append waiting on it, so it stays hot until that append is replayed");
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L]);
    await Assert.That(await _stateAsync(conn, control)).IsEqualTo("Archived")
      .Because("the control: an idle stream of the same type with no restore request is archived under its policy");

    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.StreamId == stream);
    var recovered = await recovery.RecoverAsync(due.DeadLetterId);

    await Assert.That(recovered).IsTrue();
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L])
      .Because("the next recovery appends the waiting write to the stream it was restored for");
    await Assert.That(await _requestAsync(conn, stream)).IsEqualTo("Restored");
  }

  [Test]
  public async Task ARestoredStream_StaysWhileItsReplayIsInFlight_AndIsArchivedAgainUnderItsPolicyOnceNothingWaitsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    await _runRestoreStepAsync();
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.StreamId == stream);
    await Assert.That(await recovery.RecoverAsync(due.DeadLetterId)).IsTrue();
    await _makeIdleAsync(conn, stream);

    await _runDispositionStepAsync(_t0.AddDays(30));
    var whileInFlight = await _stateAsync(conn, stream);
    await _executeAsync(conn, "SELECT complete_outbox_published(ARRAY[@id]::uuid[], false)", ("id", due.SourceId));
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET disposition_due_at = NULL WHERE stream_id = @s", ("s", stream));
    await _makeIdleAsync(conn, stream);
    await _runDispositionStepAsync(_t0.AddDays(31));

    await Assert.That(whileInFlight).IsEqualTo("Active")
      .Because("the replayed append is stored but not yet published, so its dead letter still reads Recovering");
    await Assert.That(await _deadLetterAsync(conn, stream)).StartsWith("3|")
      .Because("the control: the publish settled the dead letter Recovered");
    await Assert.That(await _stateAsync(conn, stream)).IsEqualTo("Archived")
      .Because("with nothing waiting, the restored stream is the policy's again, like any other");
  }

  // ===== The rule, at every place that archives, cuts or ends a stream =====

  [Test]
  public async Task AnArchiveOrACut_OfAStreamWhoseRestoreRequestIsOpen_IsRefusedAwaitingReplayAsync() {
    await using var conn = await _openAsync();
    var stream = await _hotStreamAsync(conn, events: 3);
    var control = await _hotStreamAsync(conn, events: 3);
    await _executeAsync(conn,
      "INSERT INTO wh_archive_restore_requests (stream_id, state, requested_at, updated_at) VALUES (@s, 'Pending', @at, @at)",
      ("s", stream), ("at", _t0));

    var whole = await _store().WriteAsync(ArchiveBatch.WholeStream(stream));
    var prefix = await _store().WriteAsync(ArchiveBatch.Prefix(stream, 1));
    var cut = await _truncateAsync(conn, stream, 1);
    var controlCut = await _truncateAsync(conn, control, 1);

    await Assert.That(whole.Status).IsEqualTo(ArchiveStatus.AWAITING_REPLAY);
    await Assert.That(prefix.Status).IsEqualTo(ArchiveStatus.AWAITING_REPLAY).Because("a prefix archive cuts through the truncate's guards");
    await Assert.That(cut).IsEqualTo(ArchiveStatus.AWAITING_REPLAY);
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L, 3L]).Because("nothing moved");
    await Assert.That(controlCut).IsEqualTo("truncated").Because("a stream with no restore request is cut as before");
  }

  [Test]
  public async Task ClosingTheBooks_OrASealByPolicy_OfAStreamWhoseRestoreRequestIsOpen_WaitsAwaitingReplay_AndSealsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = await _hotStreamAsync(conn, events: 3);
    var closeControl = await _hotStreamAsync(conn, events: 3);
    var sealControl = await _hotStreamAsync(conn, events: 3);
    await _executeAsync(conn,
      "INSERT INTO wh_archive_restore_requests (stream_id, state, requested_at, updated_at) VALUES (@s, 'Pending', @at, @at)",
      ("s", stream), ("at", _t0));

    var closed = await _closeBooksAsync(conn, stream, 3);
    var sealedByPolicy = await _sealIfUnchangedAsync(conn, stream, 3);
    var controlClosed = await _closeBooksAsync(conn, closeControl, 3);
    var controlSealed = await _sealIfUnchangedAsync(conn, sealControl, 3);

    await Assert.That(closed).IsEqualTo(ArchiveStatus.AWAITING_REPLAY)
      .Because("a seal would refuse the restored stream's waiting appends for another reason than their restore (#2808)");
    await Assert.That(sealedByPolicy).IsFalse().Because("a policy's seal before a purge or compaction reads the same rule");
    await Assert.That(await _stateAsync(conn, stream)).IsEqualTo("Active");
    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = @s AND sealed_at IS NOT NULL", ("s", stream)))
      .IsEqualTo(0L).Because("nothing sealed the stream");
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L, 3L]).Because("no closing summary was appended");
    await Assert.That(controlClosed).IsEqualTo("closed").Because("a stream with no restore request closes its books as before");
    await Assert.That(controlSealed).IsTrue();
  }

  [Test]
  public async Task Readiness_OfAStreamWithAReplayDue_IsAwaitingReplay_AndOfAStreamWithNoneIsReadyAsync() {
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var control = await _hotStreamAsync(conn);
    await _runRestoreStepAsync();
    var sealedWaiting = await _hotStreamAsync(conn);
    await _executeAsync(conn,
      "UPDATE wh_stream_lifecycle SET state = 'Sealed', sealed_at = @at, sealed_reason = 'ended', disposition_due_at = @at WHERE stream_id = @s",
      ("at", _t0), ("s", sealedWaiting));
    await _executeAsync(conn,
      "INSERT INTO wh_archive_restore_requests (stream_id, state, requested_at, updated_at) VALUES (@s, 'Restoring', @at, @at)",
      ("s", sealedWaiting), ("at", _t0));

    var readiness = await _ledger().GetReadinessAsync([stream, control]);
    var due = await _ledger().GetDueAsync(_t0.AddDays(1), 10);

    await Assert.That(readiness[stream]).IsEqualTo(StreamDispositionReadiness.AwaitingReplay).Because("its waiting append is due for replay");
    await Assert.That(readiness[control]).IsEqualTo(StreamDispositionReadiness.Ready);
    await Assert.That(due.Single(d => d.StreamId == sealedWaiting).Readiness).IsEqualTo(StreamDispositionReadiness.AwaitingReplay)
      .Because("a scheduled disposition reads the same rule");
  }

  // ===== A refusal for the same reason updates the dead letter it has =====

  [Test]
  public async Task ARecoveryRefusedAgainForItsRestore_UpdatesItsDeadLetter_AndAddsNoRowAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var first = await _onlyDeadLetterIdAsync(conn, stream);

    // An operator retries the waiting append while its stream is still archived, twice.
    for (var attempt = 0; attempt < 2; attempt++) {
      await _executeAsync(conn,
        "UPDATE wh_dead_letters SET recovery_status = 0, operator_disposition = 0, next_recovery_at = NOW() WHERE stream_id = @s",
        ("s", stream));
      _ = await recovery.RecoverAsync(first);
    }

    await Assert.That(await _scalarAsync(conn, "SELECT count(*) FROM wh_dead_letters WHERE stream_id = @s", ("s", stream))).IsEqualTo(1L)
      .Because("the same append refused for the same reason is one dead letter, however often it is retried");
    await Assert.That(await _onlyDeadLetterIdAsync(conn, stream)).IsEqualTo(first).Because("the row an operator follows keeps its id");
    await Assert.That(await _scalarAsync(conn,
        "SELECT failure_count FROM wh_dead_letters WHERE stream_id = @s AND last_failed_at IS NOT NULL", ("s", stream)))
      .IsEqualTo(3L).Because("the first refusal and the two retries");
    await Assert.That(await _deadLetterAsync(conn, stream)).IsEqualTo($"2|2|{AWAITING_RESTORE}")
      .Because("held by its stream's restore request again, as a first refusal is");
    await Assert.That(await _requestAsync(conn, stream)).IsEqualTo("Pending");
  }

  [Test]
  public async Task ARestore_MakesDueOnlyTheNewestDeadLetterOfEachWaitingAppendAsync() {
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var newest = await _onlyDeadLetterIdAsync(conn, stream);
    // A copy an earlier version left: the same append dead-lettered before, settled for review when it came back.
    var older = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
         attempts_when_dlq, dead_lettered_at, generation, recovery_status, operator_disposition)
      SELECT @older, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
             attempts_when_dlq, dead_lettered_at - INTERVAL '1 hour', generation, 2, 2
      FROM wh_dead_letters WHERE dead_letter_id = @newest
      """, ("older", older), ("newest", newest));

    _ = await _store().RestoreAsync(stream);

    await Assert.That(await _deadLetterStateAsync(conn, newest)).IsEqualTo("0|0").Because("the newest row holds the append");
    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("2|2")
      .Because("an older copy of the same append stays held, so one restore never replays an append twice");
  }

  // ===== A recovered append settles its older held copies (#3082) =====

  /// <summary>
  /// The deployed residue: an append refused for its restore while its first dead letter was held wrote a second row, the
  /// restore made only the newest due, it recovered and the event was stored, and the older row stayed held for review
  /// forever, counted as held work and re-driven by any manual release of the cohort.
  /// </summary>
  [Test]
  public async Task ARecoveredAppend_SettlesItsOlderHeldDeadLettersAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var newest = await _onlyDeadLetterIdAsync(conn, stream);
    var older = await _olderCopyAsync(conn, newest, heldByOperator: false);

    _ = await _store().RestoreAsync(stream);
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    await Assert.That(await recovery.RecoverAsync(newest)).IsTrue();
    // The re-entered outbox row is published, which settles the newest copy Recovered (241).
    await _executeAsync(conn,
      "SELECT complete_outbox_published(ARRAY(SELECT source_id FROM wh_dead_letters WHERE dead_letter_id = @id))",
      ("id", newest));
    await Assert.That(await _deadLetterStateAsync(conn, newest)).IsEqualTo("3|0").Because("the newest copy recovered");

    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L]).Because("the newest copy's append landed");
    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("3|0")
      .Because("the message an older copy holds was stored, so that copy is settled as superseded, not held forever");
    await Assert.That(await _scalarAsync(conn,
        "SELECT count(*) FROM wh_dead_letters WHERE dead_letter_id = @id AND recovered_at IS NOT NULL AND operator_notes LIKE '%' || @newest || '%'",
        ("id", older), ("newest", newest.ToString()))).IsEqualTo(1L)
      .Because("the settled copy names the dead letter whose recovery superseded it");
  }

  [Test]
  public async Task AnOlderCopyAnOperatorHeld_StaysHeld_WhenANewerCopyRecoversAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var newest = await _onlyDeadLetterIdAsync(conn, stream);
    var older = await _olderCopyAsync(conn, newest, heldByOperator: true);

    _ = await _store().RestoreAsync(stream);
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    await Assert.That(await recovery.RecoverAsync(newest)).IsTrue();
    // The re-entered outbox row is published, which settles the newest copy Recovered (241).
    await _executeAsync(conn,
      "SELECT complete_outbox_published(ARRAY(SELECT source_id FROM wh_dead_letters WHERE dead_letter_id = @id))",
      ("id", newest));
    await Assert.That(await _deadLetterStateAsync(conn, newest)).IsEqualTo("3|0").Because("the newest copy recovered");

    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("2|2")
      .Because("nothing automatic overrides an operator's hold (#2860)");
  }

  /// <summary>
  /// Copies a version before 1330 left: the newer copy recovered before anything settled the older ones. The restore step
  /// settles them each cycle, bounded, so the deployed residue clears after an upgrade with no operator step.
  /// </summary>
  [Test]
  public async Task AHeldCopyWhoseNewerCopyRecoveredBeforeThisVersion_IsSettledByTheRestoreStepAsync() {
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var newest = await _onlyDeadLetterIdAsync(conn, stream);
    var older = await _olderCopyAsync(conn, newest, heldByOperator: false);
    // Recovered as a version before 1330 left it, with the older copy still held.
    await _executeAsync(conn, """
      ALTER TABLE wh_dead_letters DISABLE TRIGGER USER;
      UPDATE wh_dead_letters SET recovery_status = 3, recovered_at = NOW(), operator_disposition = 0 WHERE dead_letter_id = @id;
      ALTER TABLE wh_dead_letters ENABLE TRIGGER USER;
      """, ("id", newest));
    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("2|2");

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("3|0");
  }

  [Test]
  public async Task AHeldWaitingAppendWhoseEventIsStored_IsSettledByTheRestoreStep_AndOneWhoseEventIsNotStaysHeldAsync() {
    await using var conn = await _openAsync();
    var landed = await _streamWithAWaitingAppendAsync(conn);
    var landedLetter = await _onlyDeadLetterIdAsync(conn, landed);
    var waiting = await _streamWithAWaitingAppendAsync(conn);
    var waitingLetter = await _onlyDeadLetterIdAsync(conn, waiting);
    // The first append is in the store by another path (an operator's restore and redelivery), its dead letter still held.
    _ = await _store().RestoreAsync(landed);
    await _executeAsync(conn,
      "UPDATE wh_dead_letters SET recovery_status = 2, operator_disposition = 2, next_recovery_at = NULL WHERE dead_letter_id = @id",
      ("id", landedLetter));
    await _executeAsync(conn, """
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at)
      SELECT dl.source_id, dl.stream_id, dl.stream_id, @type, @type,
             (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = dl.stream_id), NOW()
      FROM wh_dead_letters dl WHERE dl.dead_letter_id = @id
      """, ("id", landedLetter), ("type", STREAM_TYPE));

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, landedLetter)).IsEqualTo("3|0")
      .Because("its message is stored, so the dead letter has nothing left to recover");
    await Assert.That(await _deadLetterStateAsync(conn, waitingLetter)).IsNotEqualTo("3|0")
      .Because("an append that has not landed is never settled");
  }

  // ===== A restore starts the waiting append's recovery budget again (#2860) =====

  /// <summary>
  /// The deployed failure: the newest copy of a waiting append carried the recovery attempts of every earlier copy (the
  /// budget is the message's, #518), far above the AfterRestore budget, so the restore made it due and the recovery
  /// worker held it for review before it was ever tried against the restored stream.
  /// </summary>
  [Test]
  public async Task ARestore_StartsTheRecoveryBudgetOfTheDeadLetterItMakesDue_AndItsAppendLandsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET recovery_attempts = 7 WHERE stream_id = @s", ("s", stream));
    var budget = new DeadLetterRecoveryOptions().PolicyByReason[MessageFailureReason.AwaitingRestore].MaxRecoveryAttempts;

    await _runRestoreStepAsync();

    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.StreamId == stream);
    await Assert.That(due.RecoveryAttempts).IsEqualTo(0)
      .Because("the restore is what the append waited for, so its replay against the restored stream starts a budget of its own");
    await Assert.That(due.RecoveryAttempts).IsLessThan(budget)
      .Because("the recovery worker holds a dead letter for review once its attempts reach the budget, before trying it");
    await Assert.That(await recovery.RecoverAsync(due.DeadLetterId)).IsTrue();
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L])
      .Because("the waiting append lands on the stream it was restored for");
  }

  /// <summary>
  /// The reset leaves the loop guard its count: a stream restored its limit of times for the same waiting append is still
  /// held for review, and the dead letter it holds is not made due, so its spent attempts stay as they were.
  /// </summary>
  [Test]
  public async Task ARestoreThatStartsTheBudgetAgain_LeavesTheLoopGuardItsCount_AndAHeldAppendKeepsItsAttemptsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var looping = await _streamWithAWaitingAppendAsync(conn);
    await _refusedAgainAsync(ctx, conn, looping, times: 3);
    var attempts = await _scalarAsync(conn, "SELECT recovery_attempts FROM wh_dead_letters WHERE stream_id = @s", ("s", looping));

    await _runRestoreStepAsync();

    await Assert.That(await _requestAsync(conn, looping)).IsEqualTo("Failed")
      .Because("the guard counts the refusals after each restore (failure_count), which starting the budget again leaves alone");
    await Assert.That(await _deadLetterAsync(conn, looping)).IsEqualTo($"2|0|{AWAITING_RESTORE}");
    await Assert.That(await _scalarAsync(conn, "SELECT recovery_attempts FROM wh_dead_letters WHERE stream_id = @s", ("s", looping)))
      .IsEqualTo(attempts).Because("only a restore that makes a dead letter due starts its budget again");
  }

  /// <summary>
  /// A dead letter a restore made due while its budget was already spent, and the recovery worker then held for review
  /// without trying it (a version before the budget started again), lands with no operator step: the next cycle of the
  /// restore step makes it due again with a fresh budget, once.
  /// </summary>
  [Test]
  public async Task AWaitingAppendHeldBecauseItsBudgetWasSpentBeforeItsRestore_IsDueAgainOnTheNextCycle_AndLandsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var stream = await _streamWithAWaitingAppendAsync(conn);
    await _runRestoreStepAsync();
    var deadLetter = await _onlyDeadLetterIdAsync(conn, stream);
    await _heldAsExhaustedBeforeTheRestoreAsync(conn, deadLetter);

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, deadLetter)).IsEqualTo("0|0")
      .Because("its stream is back and open, and it was held only because a budget spent before the restore ran out");
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.DeadLetterId == deadLetter);
    await Assert.That(due.RecoveryAttempts).IsEqualTo(0);
    await Assert.That(await recovery.RecoverAsync(deadLetter)).IsTrue();
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L])
      .Because("the waiting append lands on the restored stream without a manual step");
  }

  /// <summary>
  /// The revival happens once per restore: a dead letter tried against the restored stream and held again, or held with
  /// budget to spare (an operator's hold), or refused after its limit of restores, or an older copy, or one whose stream is
  /// not back, stays held.
  /// </summary>
  [Test]
  public async Task OnlyAWaitingAppendHeldByABudgetSpentBeforeItsRestore_IsDueAgain_OnceAsync() {
    await using var conn = await _openAsync();
    var triedSince = await _restoredAndHeldAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET last_recovery_at = NOW() + INTERVAL '1 minute' WHERE dead_letter_id = @id",
      ("id", triedSince));
    var operatorHold = await _restoredAndHeldAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET recovery_attempts = 1 WHERE dead_letter_id = @id", ("id", operatorHold));
    var pastTheLimit = await _restoredAndHeldAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET failure_count = 4 WHERE dead_letter_id = @id", ("id", pastTheLimit));
    var notBack = await _streamWithAWaitingAppendAsync(conn);
    var notBackLetter = await _onlyDeadLetterIdAsync(conn, notBack);
    await _executeAsync(conn,
      "UPDATE wh_archive_restore_requests SET state = 'Failed' WHERE stream_id = @s", ("s", notBack));
    await _heldAsExhaustedBeforeTheRestoreAsync(conn, notBackLetter);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET operator_disposition = 0 WHERE dead_letter_id = @id", ("id", notBackLetter));
    var revived = await _restoredAndHeldAsync(conn);
    var older = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
         attempts_when_dlq, dead_lettered_at, generation, recovery_status, operator_disposition, recovery_attempts)
      SELECT @older, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
             attempts_when_dlq, dead_lettered_at - INTERVAL '1 hour', generation, 2, 0, 7
      FROM wh_dead_letters WHERE dead_letter_id = @newest
      """, ("older", older), ("newest", revived));

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, revived)).IsEqualTo("0|0").Because("the control: it is revived");
    await Assert.That(await _deadLetterStateAsync(conn, triedSince)).IsEqualTo("2|0")
      .Because("tried against the restored stream and held again: its budget was spent on the restore it waited for");
    await Assert.That(await _deadLetterStateAsync(conn, operatorHold)).IsEqualTo("2|0")
      .Because("held with budget to spare, so not by the budget: an operator's hold is left alone");
    await Assert.That(await _deadLetterStateAsync(conn, pastTheLimit)).IsEqualTo("2|0")
      .Because("refused again after its limit of restores: the loop guard's count still holds it");
    await Assert.That(await _deadLetterStateAsync(conn, notBackLetter)).IsEqualTo("2|0")
      .Because("its stream was not restored, so nothing it waited for has happened");
    await Assert.That(await _deadLetterStateAsync(conn, older)).IsEqualTo("2|0")
      .Because("an older copy of the same append stays held, so an append is never replayed twice");

    // Tried and held again by the worker after the revival (its replay refused, so its event was not stored): the next
    // cycle leaves it held. A replay that stored the event would settle it instead (#3082).
    await _executeAsync(conn, """
      UPDATE wh_dead_letters SET recovered_at = NULL, recovery_status = 2, next_recovery_at = NULL, recovery_attempts = 3,
                                 last_recovery_at = NOW() + INTERVAL '1 minute'
      WHERE dead_letter_id = @id
      """, ("id", revived));
    await _runRestoreStepAsync();
    await Assert.That(await _deadLetterStateAsync(conn, revived)).IsEqualTo("2|0")
      .Because("revived once per restore: an attempt since the restore spent the fresh budget");
  }

  /// <summary>
  /// The budget is the host's: with recovery options that give AwaitingRestore no rule of its own, the worker applies the
  /// Unknown rule, so a waiting append held after spending that budget is held by the budget and is revived.
  /// </summary>
  [Test]
  public async Task WithTheHostsRecoveryOptions_TheBudgetTheWorkerAppliesDecidesWhatIsHeldByTheBudgetAsync() {
    await using var conn = await _openAsync();
    var deadLetter = await _restoredAndHeldAsync(conn);
    await _executeAsync(conn, "UPDATE wh_dead_letters SET recovery_attempts = 1 WHERE dead_letter_id = @id", ("id", deadLetter));
    var recovery = new DeadLetterRecoveryOptions();
    _ = recovery.PolicyByReason.Remove(MessageFailureReason.AwaitingRestore);
    recovery.PolicyByReason[MessageFailureReason.Unknown] = new RecoveryPolicy("OneShotThenHold", 1, TimeSpan.FromHours(1), HoldForReviewAfterExhaustion: true);

    await _runRestoreStepAsync(NullLogger<ArchiveRestoreRequestStep>.Instance, lifecycle: null, recovery);

    await Assert.That(await _deadLetterStateAsync(conn, deadLetter)).IsEqualTo("0|0")
      .Because("one attempt spends the one-attempt budget the worker applies, so it was held by the budget");
  }

  /// <summary>
  /// An operator's hold is never overridden by the revival: a waiting append an operator held through the recovery
  /// service's operator hold (the hold endpoint) stays held, while the same row held by the recovery worker is revived.
  /// </summary>
  [Test]
  public async Task AWaitingAppendAnOperatorHeld_IsNeverRevived_AndOneTheWorkerHeldIsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    IDeadLetterRecoveryService recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var byOperator = await _restoredAndHeldAsync(conn);
    await recovery.MarkHeldByOperatorAsync(byOperator);
    var byWorker = await _restoredAndHeldAsync(conn);
    await recovery.MarkHoldingAsync(byWorker);

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, byOperator)).IsEqualTo("2|0")
      .Because("an operator held it, and nothing automatic overrides an operator's hold");
    await Assert.That(await _deadLetterStateAsync(conn, byWorker)).IsEqualTo("0|0")
      .Because("the control: the same row held by the recovery worker's budget is revived");
  }

  /// <summary>
  /// The revival does not depend on the restore request surviving its retention: with the request rolled off, the
  /// stream's ledger says when it was restored, and a waiting append held since is still revived. A stream that is not
  /// back (archived again) is still left alone.
  /// </summary>
  [Test]
  public async Task AWaitingAppendWhoseRestoreRequestRolledOff_IsStillRevived_FromItsStreamsRestoreAsync() {
    await using var conn = await _openAsync();
    var rolledOff = await _restoredAndHeldAsync(conn);
    var rolledOffStream = await _streamOfAsync(conn, rolledOff);
    await _executeAsync(conn, "DELETE FROM wh_archive_restore_requests WHERE stream_id = @s", ("s", rolledOffStream));
    var archivedAgain = await _restoredAndHeldAsync(conn);
    var archivedAgainStream = await _streamOfAsync(conn, archivedAgain);
    await _executeAsync(conn, "DELETE FROM wh_archive_restore_requests WHERE stream_id = @s", ("s", archivedAgainStream));
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET state = 'Archived' WHERE stream_id = @s", ("s", archivedAgainStream));

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, rolledOff)).IsEqualTo("0|0")
      .Because("its stream is Active and its ledger says it was restored after the append was last tried");
    await Assert.That(await _deadLetterStateAsync(conn, archivedAgain)).IsEqualTo("2|0")
      .Because("its stream is not back, so nothing it waited for has happened");
  }

  /// <summary>
  /// A stream restored by a version before the ledger kept the restore's time has none; its restore request, while it
  /// lasts, says when, so the waiting appends such a restore left held are revived on the first cycle after an upgrade.
  /// </summary>
  [Test]
  public async Task AWaitingAppendRestoredBeforeTheLedgerKeptTheRestoreTime_IsRevivedFromItsRestoreRequestAsync() {
    await using var conn = await _openAsync();
    var deadLetter = await _restoredAndHeldAsync(conn);
    var stream = await _streamOfAsync(conn, deadLetter);
    await _executeAsync(conn, "UPDATE wh_stream_lifecycle SET restored_at = NULL WHERE stream_id = @s", ("s", stream));

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, deadLetter)).IsEqualTo("0|0");
  }

  /// <summary>
  /// The restore respects an operator's hold too: a waiting append an operator held while its stream was archived stays
  /// held for review when the restore makes the others due. The restore still releases it from the request's hold (and
  /// starts its budget), so the operator's retry is picked up by the recovery worker and lands.
  /// </summary>
  [Test]
  public async Task ARestore_LeavesAWaitingAppendAnOperatorHeld_Held_AndTheOperatorsRetryLandsAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    IDeadLetterRecoveryService recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var stream = await _streamWithAWaitingAppendAsync(conn);
    var deadLetter = await _onlyDeadLetterIdAsync(conn, stream);
    await recovery.MarkHeldByOperatorAsync(deadLetter);
    var control = await _streamWithAWaitingAppendAsync(conn);
    var controlLetter = await _onlyDeadLetterIdAsync(conn, control);

    await _runRestoreStepAsync();

    await Assert.That(await _deadLetterStateAsync(conn, deadLetter)).IsEqualTo("2|0")
      .Because("an operator held it, so the restore leaves it held for review, no longer held by the request");
    await Assert.That(await _deadLetterStateAsync(conn, controlLetter)).IsEqualTo("0|0")
      .Because("the control: a waiting append nobody held is made due by its restore");
    await Assert.That((await recovery.FetchDueAsync(100)).Any(e => e.DeadLetterId == deadLetter)).IsFalse();

    // Due by the database's clock, which FetchDueAsync compares against, never the host's.
    await recovery.ScheduleNextAttemptAsync(deadLetter, await _databaseNowAsync(conn) - TimeSpan.FromHours(1));
    var due = (await recovery.FetchDueAsync(100)).Single(e => e.DeadLetterId == deadLetter);
    await Assert.That(due.RecoveryAttempts).IsEqualTo(0).Because("the restore it waited for started its budget");
    await Assert.That(await recovery.RecoverAsync(deadLetter)).IsTrue();
    await Assert.That(await _hotVersionsAsync(conn, stream)).IsEquivalentTo([1L, 2L])
      .Because("the operator's retry lands on the restored stream");
  }

  // ===== The loop guard =====

  [Test]
  public async Task AStreamRestoredItsLimitOfTimesForTheSameWaitingAppend_IsHeldForReview_NotRestoredAgainAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var looping = await _streamWithAWaitingAppendAsync(conn);
    var within = await _streamWithAWaitingAppendAsync(conn);
    await _refusedAgainAsync(ctx, conn, looping, times: 2);
    await _refusedAgainAsync(ctx, conn, within, times: 1);
    var logger = new CapturingStepLogger();
    var lifecycle = new StreamLifecycleOptions { MaxRestoresForWaitingAppends = 2 };

    await _runRestoreStepAsync(logger, lifecycle);

    await Assert.That(await _requestAsync(conn, looping)).IsEqualTo("Failed")
      .Because("its waiting append was refused again after two restores, the limit, so a third is not attempted");
    await Assert.That(await _requestErrorAsync(conn, looping)).Contains("restored 2 times for the same waiting appends");
    await Assert.That(await _deadLetterAsync(conn, looping)).IsEqualTo($"2|0|{AWAITING_RESTORE}")
      .Because("held for review, no longer held by the request: an operator decides");
    await Assert.That(await _scalarAsync(conn,
        "SELECT count(*) FROM wh_dead_letters WHERE stream_id = @s AND operator_notes LIKE '%restored 2 times%'", ("s", looping)))
      .IsEqualTo(1L).Because("the dead letter carries the reason an operator reads");
    await Assert.That(await _stateAsync(conn, looping)).IsEqualTo("Archived");
    await Assert.That(logger.Messages.Count(m => m.Contains(looping.ToString(), StringComparison.Ordinal)
        && m.Contains("held for review", StringComparison.Ordinal))).IsEqualTo(1);
    await Assert.That(await _requestAsync(conn, within)).IsEqualTo("Restored")
      .Because("the control: restored once so far, within the limit, so it is restored again");
    await Assert.That(await _stateAsync(conn, within)).IsEqualTo("Active");
  }

  [Test]
  public async Task WithNoLifecycleOptionsRegistered_TheLimitIsThreeRestoresAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    var looping = await _streamWithAWaitingAppendAsync(conn);
    var within = await _streamWithAWaitingAppendAsync(conn);
    await _refusedAgainAsync(ctx, conn, looping, times: 3);
    await _refusedAgainAsync(ctx, conn, within, times: 2);

    await _runRestoreStepAsync();

    await Assert.That(await _requestAsync(conn, looping)).IsEqualTo("Failed");
    await Assert.That(await _requestAsync(conn, within)).IsEqualTo("Restored");
  }

  // ===== Helpers =====

  // An instance declares its runs before anything is offered to a policy (#3359); this one has none.
  [Before(Test)]
  public Task DeclareNoRunsAsync() => _ledger().DeclareRunStreamsAsync([], [], 500, _t0);

  private PostgresStreamDispositionLedger _ledger() =>
    new(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));

  private PostgresTableArchiveStore _store() => new(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);

  private Task _runRestoreStepAsync() => _runRestoreStepAsync(NullLogger<ArchiveRestoreRequestStep>.Instance, lifecycle: null);

  // One cycle of the restore step; with the host's lifecycle and recovery options when given, as a host that registers
  // them hands them.
  private async Task _runRestoreStepAsync(
      Microsoft.Extensions.Logging.ILogger<ArchiveRestoreRequestStep> logger, StreamLifecycleOptions? lifecycle,
      DeadLetterRecoveryOptions? recovery = null) {
    var services = new ServiceCollection();
    services.AddSingleton(new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null));
    services.AddSingleton<IArchiveStore>(_store());
    if (lifecycle is not null) {
      services.AddSingleton(Options.Create(lifecycle));
    }
    if (recovery is not null) {
      services.AddSingleton(Options.Create(recovery));
    }
    await using var provider = services.BuildServiceProvider();
    var step = new ArchiveRestoreRequestStep(new FakeTimeProvider(_t0.AddHours(2)), logger);
    await step.RunAsync(provider, CancellationToken.None);
  }

  // The waiting append retried by an operator while its stream is still archived, and refused again each time.
  private static async Task _refusedAgainAsync(WorkCoordinationDbContext ctx, NpgsqlConnection conn, Guid stream, int times) {
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(ctx);
    var deadLetter = await _onlyDeadLetterIdAsync(conn, stream);
    for (var attempt = 0; attempt < times; attempt++) {
      await _executeAsync(conn,
        "UPDATE wh_dead_letters SET recovery_status = 0, operator_disposition = 0, next_recovery_at = NOW() WHERE stream_id = @s",
        ("s", stream));
      _ = await recovery.RecoverAsync(deadLetter);
    }
  }

  // A copy of the same waiting append an earlier refusal left, an hour older, held for review by the restore request (or
  // by an operator), as a refusal while the first row was held wrote it.
  private static async Task<Guid> _olderCopyAsync(NpgsqlConnection conn, Guid newest, bool heldByOperator) {
    var older = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_dead_letters
        (dead_letter_id, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
         attempts_when_dlq, dead_lettered_at, generation, recovery_status, operator_disposition, held_by_operator)
      SELECT @older, source_table, source_id, stream_id, message_type, envelope, failure_reason, error_text,
             attempts_when_dlq, dead_lettered_at - INTERVAL '1 hour', generation, 2, 2, @op
      FROM wh_dead_letters WHERE dead_letter_id = @newest
      """, ("older", older), ("newest", newest), ("op", heldByOperator));
    return older;
  }

  private static async Task<DateTimeOffset> _databaseNowAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT NOW()";
    return new DateTimeOffset((DateTime)(await cmd.ExecuteScalarAsync())!, TimeSpan.Zero);
  }

  private static async Task<Guid> _streamOfAsync(NpgsqlConnection conn, Guid deadLetter) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stream_id FROM wh_dead_letters WHERE dead_letter_id = @id";
    cmd.Parameters.AddWithValue("id", deadLetter);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  // A restored stream whose waiting append was then held for review as an exhausted budget leaves it.
  private async Task<Guid> _restoredAndHeldAsync(NpgsqlConnection conn) {
    var stream = await _streamWithAWaitingAppendAsync(conn);
    _ = await _store().RestoreAsync(stream);
    var deadLetter = await _onlyDeadLetterIdAsync(conn, stream);
    await _heldAsExhaustedBeforeTheRestoreAsync(conn, deadLetter);
    return deadLetter;
  }

  // What a version before #2860 left: the restore made the dead letter due with the attempts of every earlier copy, and
  // the recovery worker held it for review (mark_dead_letter_holding) before trying it; its last attempt predates the restore.
  private static Task _heldAsExhaustedBeforeTheRestoreAsync(NpgsqlConnection conn, Guid deadLetter) =>
    _executeAsync(conn, """
      UPDATE wh_dead_letters
      SET recovery_status = 2, next_recovery_at = NULL, recovery_attempts = 7, last_recovery_at = NOW() - INTERVAL '1 day'
      WHERE dead_letter_id = @id
      """, ("id", deadLetter));

  private static async Task<string> _requestErrorAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(error, '<none>') FROM wh_archive_restore_requests WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  // Records each message the step logs.
  private sealed class CapturingStepLogger : Microsoft.Extensions.Logging.ILogger<ArchiveRestoreRequestStep> {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
  }

  // The end-of-life step with the probe type idle after a day and archived at its end of life.
  private async Task _runDispositionStepAsync(DateTimeOffset now) {
    var lifecycle = new StreamLifecycleOptions { Enabled = true };
    lifecycle.Types[STREAM_TYPE] = new StreamTypeLifecycleOptions {
      AppendToArchived = AppendToArchivedPolicy.AutoRestore,
      IdleTtl = TimeSpan.FromDays(1),
      Action = StreamLifecycleAction.Archive,
    };
    await using var provider = new ServiceCollection()
      .AddSingleton<IStreamDispositionLedger>(_ledger())
      .AddSingleton<IArchiveStore>(_store())
      .AddSingleton(Options.Create(lifecycle))
      .AddSingleton(Options.Create(new MaintenanceWorkerOptions()))
      .BuildServiceProvider();
    var step = new StreamDispositionStep(new FakeTimeProvider(now), NullLogger<StreamDispositionStep>.Instance);
    await step.RunAsync(provider, CancellationToken.None);
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  // A stream of the probe type that restores on append, archived whole, with one background append refused and waiting
  // for its restore: dead-lettered AwaitingRestore, held by the stream's Pending restore request.
  private async Task<Guid> _streamWithAWaitingAppendAsync(NpgsqlConnection conn) {
    await _syncAsync(conn, [STREAM_TYPE], ["AutoRestore"]);
    var stream = await _hotStreamAsync(conn);
    await Assert.That((await _store().WriteAsync(ArchiveBatch.WholeStream(stream))).Status).IsEqualTo(ArchiveStatus.ARCHIVED);
    _ = await _emitOutboxAsync(conn, _t0.AddMinutes(1), stream, [(Guid)TrackedGuid.New()]);
    await Assert.That(await _requestAsync(conn, stream)).IsEqualTo("Pending");
    await Assert.That(await _deadLetterAsync(conn, stream)).IsEqualTo($"2|2|{AWAITING_RESTORE}");
    return stream;
  }

  private static async Task<Guid> _hotStreamAsync(NpgsqlConnection conn, int events = 1) {
    var stream = (Guid)TrackedGuid.New();
    _ = await _emitOutboxAsync(conn, _t0, stream, [.. Enumerable.Range(0, events).Select(_ => (Guid)TrackedGuid.New())]);
    return stream;
  }

  // Each stream's ledger row idle and old as of _t0.
  private static async Task _makeIdleAsync(NpgsqlConnection conn, params Guid[] streams) {
    foreach (var stream in streams) {
      await _executeAsync(conn,
        "UPDATE wh_stream_lifecycle SET first_appended_at = @t, last_appended_bucket = @t WHERE stream_id = @s",
        ("t", _t0), ("s", stream));
    }
  }

  private static async Task<string> _truncateAsync(NpgsqlConnection conn, Guid stream, long through) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT truncate_status FROM wh_truncate_stream_prefix(@s, @through, FALSE)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue(nameof(through), through);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  // wh_close_books for the stream at its newest version, with a closing summary and an opening balance of the probe type.
  private static async Task<string> _closeBooksAsync(NpgsqlConnection conn, Guid stream, long expected) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT close_status FROM wh_close_books(@p, @v, @ce, @t, @tt, '{}'::jsonb, '{}'::jsonb, NULL, 0, @succ, @oe, @t, @tt,
        '{}'::jsonb, '{}'::jsonb, NULL, 0, 'closed', @now)
      """;
    cmd.Parameters.AddWithValue("p", stream);
    cmd.Parameters.AddWithValue("v", expected);
    cmd.Parameters.AddWithValue("ce", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("t", STREAM_TYPE);
    cmd.Parameters.AddWithValue("tt", EVENT_TYPE);
    cmd.Parameters.AddWithValue("succ", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("oe", (Guid)TrackedGuid.New());
    cmd.Parameters.AddWithValue("now", _t0);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<bool> _sealIfUnchangedAsync(NpgsqlConnection conn, Guid stream, long lastVersion) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_seal_stream_if_unchanged(@s, @v, 'policy', @now)";
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("v", lastVersion);
    cmd.Parameters.AddWithValue("now", _t0);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _stateAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT state FROM wh_stream_lifecycle WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _requestAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT state FROM wh_archive_restore_requests WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  // The stream's one dead letter as recovery_status|operator_disposition|failure_reason.
  private static async Task<string> _deadLetterAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT recovery_status || '|' || operator_disposition || '|' || failure_reason FROM wh_dead_letters WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<string> _deadLetterStateAsync(NpgsqlConnection conn, Guid deadLetterId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT recovery_status || '|' || operator_disposition FROM wh_dead_letters WHERE dead_letter_id = @id";
    cmd.Parameters.AddWithValue("id", deadLetterId);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<Guid> _onlyDeadLetterIdAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT dead_letter_id FROM wh_dead_letters WHERE stream_id = @s";
    cmd.Parameters.AddWithValue("s", stream);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _syncAsync(NpgsqlConnection conn, string[] types, string[] policies) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_sync_stream_type_policies(@t, @p)";
    cmd.Parameters.AddWithValue("t", NpgsqlDbType.Array | NpgsqlDbType.Text, types);
    cmd.Parameters.AddWithValue("p", NpgsqlDbType.Array | NpgsqlDbType.Text, policies);
    _ = await cmd.ExecuteScalarAsync();
  }

  // Queues one event per id on the stream, then runs the outbox emit chain over them, as store_outbox_messages does.
  private static async Task<Guid[]> _emitOutboxAsync(NpgsqlConnection conn, DateTimeOffset now, Guid stream, Guid[] ids) {
    var instanceId = (Guid)TrackedGuid.New();
    foreach (var id in ids) {
      await _executeAsync(conn, """
        INSERT INTO wh_outbox
          (message_id, destination, message_type, envelope_type, event_data, metadata, scope,
           status, attempts, instance_id, lease_expiry, partition_number, stream_id, is_event, flags, created_at)
        VALUES
          (@id, 'replay-topic', @type, 'env', jsonb_build_object('p', jsonb_build_object('n', 1)),
           '{}'::jsonb, NULL, 1, 0, @inst, @lease, 0, @sid, true, 0, @now)
        """,
        ("id", id), ("type", EVENT_TYPE), ("inst", instanceId), ("lease", now.AddMinutes(5)), ("sid", stream), ("now", now));
    }
    await using var emit = conn.CreateCommand();
    emit.CommandText = "SELECT _emit_event_store_chain(@ids, @inst, @lease, @now, 10000)";
    emit.Parameters.AddWithValue(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids);
    emit.Parameters.AddWithValue("inst", instanceId);
    emit.Parameters.AddWithValue("lease", now.AddMinutes(5));
    emit.Parameters.AddWithValue(nameof(now), now);
    _ = await emit.ExecuteScalarAsync();
    return ids;
  }

  private static async Task<List<long>> _hotVersionsAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT version FROM wh_event_store WHERE stream_id = @s ORDER BY version";
    cmd.Parameters.AddWithValue("s", stream);
    var rows = new List<long>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      rows.Add(reader.GetInt64(0));
    }
    return rows;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
