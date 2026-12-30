// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// 1832 (#3410): canceling a schedule cancels, in the same transaction, the occurrences it already fired that have not
/// been delivered yet (waiting to be picked up, deferred by a pre-fire hook, waiting on a retry), and each is recorded
/// in the run history as canceled. An occurrence an instance holds (an unexpired lease, or a row a claim has locked) is
/// not interrupted: it stays in the outbox, its run row is untouched, and it finishes. The cascade never waits for an
/// outbox row, so it cannot deadlock with a claim in progress.
/// <para>
/// 1850 (#3410): an occurrence that was just fired is leased to the instance that fired it, and that lease alone does
/// not make it in flight. Until that instance's drain takes it up (<c>wh_take_up_occurrence</c>, one statement before
/// its first delivery) a cancel removes it as it removes one nobody holds. The take-up and the cancel meet on the
/// occurrence's outbox row: whichever takes the row first decides, so an occurrence is never both recorded as canceled
/// and delivered.
/// </para>
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#canceling-a-schedule</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1832_ACanceledScheduleCancelsItsUndeliveredOccurrences.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1832_ACanceledScheduleCancelsItsUndeliveredOccurrences.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleManager.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class ScheduleCancelCascadeTests : TemporalEngineTestBase {
  private const short PAUSED = 1;
  private const short COMPLETED = 2;
  private const short CANCELED = 3;
  private const string MIGRATION = "1832_ACanceledScheduleCancelsItsUndeliveredOccurrences";
  private const string TAKE_UP_MIGRATION = "1850_AFiredOccurrenceNoDrainHasTakenUpIsCanceledWithItsSchedule";
  private const string TAKE_UP = "SELECT wh_take_up_occurrence(@id, @instance)";
  private const string TAKEN_UP = "SELECT (status & 8) <> 0 FROM wh_outbox WHERE message_id = @id";   // MessageProcessingStatus.DeliveryStarted
  private const string CLAIM_OUTBOX =
    "SELECT count(*) FROM claim_orphaned_outbox(@instance, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '10 minutes')";

  private static string _text(ScheduleRunStatus status) => ((short)status).ToString(System.Globalization.CultureInfo.InvariantCulture);

  [Test]
  public async Task Cancel_AnOccurrenceWaitingToBePickedUp_RemovesIt_AndRecordsItCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);

    var canceled = await ManagerOf(instance).CancelAsync(schedule);

    await Assert.That(canceled).IsTrue();
    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L).Because("an occurrence nobody holds is not delivered after its schedule is canceled");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled))
      .Because("the row written when it fired says what became of it: one row per occurrence");
  }

  [Test]
  public async Task Cancel_AnOccurrenceAPreFireHookDeferred_RemovesIt_AndRecordsItCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    var until = await ScalarAsync<DateTime>("SELECT NOW() + INTERVAL '30 days'");
    await OccurrenceStore().DeferAsync(occurrence, new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)));

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L).Because("a deferred occurrence would otherwise run a month after its schedule was canceled");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task Cancel_AnOccurrenceWaitingOnARetry_RemovesIt_AndRecordsItCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await FailAsync(occurrence);
    await Assert.That(await ScalarAsync<bool>("SELECT scheduled_for > NOW() AND instance_id IS NULL FROM wh_outbox WHERE message_id = @id", ("id", occurrence)))
      .IsTrue().Because("the failed occurrence waits, unleased, for its retry");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await ScalarAsync<long>(
        "SELECT count(*) FROM wh_schedule_runs WHERE occurrence_id = @id AND status = @canceled", ("id", occurrence), ("canceled", (short)ScheduleRunStatus.Canceled)))
      .IsEqualTo(1L);
    await Assert.That(await ScalarAsync<long>(
        "SELECT count(*) FROM wh_schedule_runs WHERE occurrence_id = @id AND status IN (0, 3)", ("id", occurrence)))
      .IsEqualTo(0L).Because("nothing of the occurrence still reads as fired and waiting");
  }

  [Test]
  public async Task Cancel_AManuallyTriggeredOccurrence_IsCanceledTooAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var handle = await manager.CreateAsync(Hourly(NewKey()));
    var occurrence = (await manager.TriggerNowAsync(handle.ScheduleId))!.Value;
    await ExpireLeaseAsync(occurrence);

    await Assert.That(await manager.CancelAsync(handle.ScheduleId)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task CancelByKey_CancelsTheUndeliveredOccurrencesTooAsync() {
    var instance = await RegisterInstanceAsync();
    var key = NewKey();
    var (schedule, occurrence) = await FireOneAsync(instance, key);
    await ExpireLeaseAsync(occurrence);

    await Assert.That(await ManagerOf(instance).CancelByKeyAsync(key)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task Cancel_AnOccurrenceAnInstanceHolds_LeavesItToFinishAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);   // leased to the instance for five minutes
    await Assert.That(await _takeUpAsync(occurrence, instance)).IsTrue().Because("the instance's drain takes it up before it delivers it");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await ScalarAsync<bool>("SELECT instance_id = @instance AND processed_at IS NULL FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence), (nameof(instance), instance))).IsTrue().Because("an occurrence an instance holds is not interrupted");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));

    // It finishes: its holder completes it as any delivered message.
    await ExecuteAsync("SELECT wh_complete_outbox_published_as_sent(ARRAY[@id], FALSE, NULL, NULL)", ("id", occurrence));
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).DoesNotContain(_text(ScheduleRunStatus.Canceled))
      .Because("it was delivered, so its history never says canceled");
  }

  [Test]
  [Timeout(120_000)]
  public async Task Cancel_WhileAClaimHoldsTheOccurrence_DoesNotWait_AndLeavesItToItsClaimerAsync(CancellationToken cancellationToken) {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);
    await using var claimer = await OpenAsync();
    await using var claim = await claimer.BeginTransactionAsync(cancellationToken);
    await using (var take = Command(claimer, CLAIM_OUTBOX, (nameof(instance), instance))) {
      take.Transaction = claim;
      await Assert.That((long)(await take.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(1L)
        .Because("the claim leases the occurrence and holds its row until it commits");
    }

    // The claim's transaction is still open. A cascade that waited for the row would not return before the commit below.
    var canceled = await ManagerOf(instance).CancelAsync(schedule, expectedVersion: null, cancellationToken);
    await claim.CommitAsync(cancellationToken);

    await Assert.That(canceled).IsTrue();
    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await ScalarAsync<bool>("SELECT instance_id = @instance AND lease_expiry > NOW() FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence), (nameof(instance), instance))).IsTrue().Because("the claimer took it: it is in flight");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  [Timeout(120_000)]
  public async Task AClaim_WhileACancelHoldsTheOccurrence_NeverDeadlocks_AndTakesNothingAsync(CancellationToken cancellationToken) {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);
    await using var canceler = await OpenAsync();
    await using var cancel = await canceler.BeginTransactionAsync(cancellationToken);
    await using (var transition = Command(canceler, "SELECT o_updated FROM wh_transition_schedule(@id, 3::smallint, NULL)", ("id", schedule))) {
      transition.Transaction = cancel;
      await Assert.That((bool)(await transition.ExecuteScalarAsync(cancellationToken))!).IsTrue();
    }

    // The cancel holds the occurrence's row. The claim runs against it on its own connection; the test goes on once the
    // claim has either answered or is waiting on a lock, which is read from the server, not timed.
    await using var claimer = await OpenAsync();
    var claimerPid = await _backendPidAsync(claimer, cancellationToken);
    await using var take = Command(claimer, CLAIM_OUTBOX, (nameof(instance), instance));
    var claim = take.ExecuteScalarAsync(cancellationToken);
    while (!claim.IsCompleted && !await _waitsOnALockAsync(claimerPid)) {
      await Task.Yield();
    }
    await cancel.CommitAsync(cancellationToken);

    await Assert.That((long)(await claim)!).IsEqualTo(0L).Because("the canceled occurrence is gone: there is nothing to lease, and no deadlock");
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task Pause_LeavesTheOccurrencesAloneAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);

    await Assert.That(await ManagerOf(instance).PauseAsync(schedule)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(PAUSED);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(1L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  public async Task Cancel_OfAScheduleThatAlreadyFiredItsLastOccurrence_CancelsWhatIsLeft_AndKeepsItCompletedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await _fireOneShotAsync(instance);
    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(COMPLETED);
    await ExpireLeaseAsync(occurrence);
    var version = await ScalarAsync<long>("SELECT version FROM wh_schedules WHERE schedule_id = @id", ("id", schedule));

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue()
      .Because("its one occurrence was still to be delivered, and the cancel stopped it");

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(COMPLETED).Because("that the schedule fired is not forgotten");
    await Assert.That(await ScalarAsync<long>("SELECT version FROM wh_schedules WHERE schedule_id = @id", ("id", schedule))).IsEqualTo(version);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task Cancel_OfACompletedScheduleWithNothingLeft_OrUnderAStaleVersion_ChangesNothingAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var (held, heldOccurrence) = await _fireOneShotAsync(instance);        // its occurrence is leased and taken up: in flight
    await Assert.That(await _takeUpAsync(heldOccurrence, instance)).IsTrue();
    var (stale, staleOccurrence) = await _fireOneShotAsync(instance);
    await ExpireLeaseAsync(staleOccurrence);
    var version = await ScalarAsync<long>("SELECT version FROM wh_schedules WHERE schedule_id = @id", ("id", stale));

    await Assert.That(await manager.CancelAsync(held)).IsFalse().Because("nothing of it was left to cancel");
    await Assert.That(await manager.CancelAsync(stale, expectedVersion: version + 1)).IsFalse().Because("the caller read another version");
    await Assert.That(await manager.CancelAsync(NewId())).IsFalse().Because("there is no such schedule");

    await Assert.That(await OutboxRowsAsync(heldOccurrence)).IsEqualTo(1L);
    await Assert.That(await OutboxRowsAsync(staleOccurrence)).IsEqualTo(1L);
    await Assert.That(await RunStatusesAsync(staleOccurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
    await Assert.That(await manager.CancelAsync(stale, expectedVersion: version)).IsTrue();
    await Assert.That(await OutboxRowsAsync(staleOccurrence)).IsEqualTo(0L);
  }

  [Test]
  public async Task Cancel_LeavesAnAtMostOnceOccurrenceThatFailed_AndAnotherSchedulesOccurrencesAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var handle = await manager.CreateAsync(Hourly(NewKey()) with { DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce });
    var failed = (await manager.TriggerNowAsync(handle.ScheduleId))!.Value;
    await FailAsync(failed);   // parked for good: delivered once, never retried
    var (_, others) = await FireOneAsync(instance);
    await ExpireLeaseAsync(others);

    await Assert.That(await manager.CancelAsync(handle.ScheduleId)).IsTrue();

    await Assert.That(await OutboxRowsAsync(failed)).IsEqualTo(1L).Because("it was delivered and failed; that is its outcome, not a cancellation");
    await Assert.That(await RunStatusesAsync(failed)).DoesNotContain(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await OutboxRowsAsync(others)).IsEqualTo(1L).Because("another schedule's occurrence is not this schedule's");
    await Assert.That(await RunStatusesAsync(others)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  public async Task Cancel_InDebugMode_KeepsTheOutboxRowMarkedProcessedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);
    await ExecuteAsync("UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await ScalarAsync<bool>(
      "SELECT processed_at IS NOT NULL AND published_at IS NULL AND instance_id IS NULL AND lease_expiry IS NULL FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence))).IsTrue().Because("debug mode keeps finished rows; this one is finished and was never published");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await ScalarAsync<long>(CLAIM_OUTBOX, (nameof(instance), instance))).IsEqualTo(0L).Because("a processed row is never claimed");
  }

  [Test]
  public async Task Cancel_AnOccurrenceRecoveredFromADeadLetter_PutsTheDeadLetterBackForReviewAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);
    var deadLetter = NewId();
    await ExecuteAsync("""
      INSERT INTO wh_dead_letters (dead_letter_id, source_table, source_id, message_type, envelope, failure_reason, attempts_when_dlq,
                                   recovery_status, generation)
      VALUES (@dl, 'wh_outbox', @id, 'TemporalEngineTick', '{}'::jsonb, 0, 1, 1, 'test');
      UPDATE wh_outbox SET recovered_from_dead_letter_id = @dl WHERE message_id = @id;
      """, ("dl", deadLetter), ("id", occurrence));

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await ScalarAsync<int>("SELECT recovery_status FROM wh_dead_letters WHERE dead_letter_id = @dl", ("dl", deadLetter)))
      .IsEqualTo(2).Because("the re-driven occurrence was not delivered, so its dead letter is held for review, not left recovering");
  }

  [Test]
  public async Task TheReverseScript_CancelsTheScheduleOnly_AndAppliedAgainTheCascadeIsBackAsync() {
    var instance = await RegisterInstanceAsync();
    var (reversed, left) = await FireOneAsync(instance);
    var (appliedAgain, removed) = await FireOneAsync(instance);
    await ExpireLeaseAsync(left);
    await ExpireLeaseAsync(removed);

    await ExecuteAsync(Script($"MigrationReversals.{MIGRATION}.down.sql"));
    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM pg_proc WHERE proname = '_wh_cancel_schedule_occurrences'")).IsEqualTo(0L);
    await Assert.That(await ManagerOf(instance).CancelAsync(reversed)).IsTrue();
    await ExecuteAsync(Script($"Migrations.{MIGRATION}.sql"));
    await Assert.That(await ManagerOf(instance).CancelAsync(appliedAgain)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(reversed)).IsEqualTo(CANCELED);
    await Assert.That(await OutboxRowsAsync(left)).IsEqualTo(1L).Because("the release before 1832 cancels the schedule only");
    await Assert.That(await OutboxRowsAsync(removed)).IsEqualTo(0L);
  }

  [Test]
  public async Task Cancel_AnOccurrenceJustFired_ThatNoDrainHasTakenUp_RemovesIt_AndRecordsItCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await Assert.That(await ScalarAsync<bool>(
      "SELECT instance_id = @instance AND lease_expiry > NOW() + INTERVAL '4 minutes' AND attempts = 0 FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence), (nameof(instance), instance))).IsTrue().Because("the fire leased it to the instance that fired it, and no drain has taken it up");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L)
      .Because("the lease its fire gave it is not a delivery: it would otherwise run up to five minutes after its schedule was canceled");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await _takeUpAsync(occurrence, instance)).IsFalse()
      .Because("the drain that was offered it asks before it delivers, and is told it is no longer its row");
  }

  [Test]
  public async Task Cancel_OfACompletedOneShot_WhoseOccurrenceNoDrainHasTakenUp_CancelsIt_AndKeepsItCompletedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await _fireOneShotAsync(instance);

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(COMPLETED);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task Cancel_AJustFiredOccurrence_InDebugMode_KeepsTheRowMarkedProcessed_AndReleasesItsLeaseAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExecuteAsync("UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await ScalarAsync<bool>(
      "SELECT processed_at IS NOT NULL AND published_at IS NULL AND instance_id IS NULL AND lease_expiry IS NULL FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence))).IsTrue();
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await _takeUpAsync(occurrence, instance)).IsFalse().Because("a finished row is nobody's to deliver");
    await Assert.That(await ScalarAsync<bool>(TAKEN_UP, ("id", occurrence))).IsFalse();
  }

  [Test]
  public async Task Cancel_AnOccurrenceAClaimLeased_LeavesItToFinishAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);
    await Assert.That(await ScalarAsync<long>(CLAIM_OUTBOX, (nameof(instance), instance))).IsEqualTo(1L);
    await Assert.That(await ScalarAsync<bool>("SELECT attempts > 0 FROM wh_outbox WHERE message_id = @id", ("id", occurrence)))
      .IsTrue().Because("a claim counts the attempt it leases a row for, which the lease a fire gives does not");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(1L).Because("a claim took it up: it is in flight, with no mark of a take-up");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  public async Task Cancel_AnOccurrenceTakenUp_ThatFailedAndWaitsOnItsRetry_RemovesItAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await Assert.That(await _takeUpAsync(occurrence, instance)).IsTrue();
    await FailAsync(occurrence);

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L)
      .Because("the take-up says a delivery began, not that one is under way: with its lease released the occurrence is nobody's");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task TakeUp_OfAnOccurrenceTheInstanceHolds_MarksIt_AndAnswersTrue_HoweverOftenAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    await Assert.That(await ScalarAsync<bool>(TAKEN_UP, ("id", occurrence))).IsFalse();
    var before = await ScalarAsync<string>(
      "SELECT concat_ws('|', instance_id, lease_expiry, attempts, scheduled_for, status & ~8) FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

    await Assert.That(await _takeUpAsync(occurrence, instance)).IsTrue();
    await Assert.That(await _takeUpAsync(occurrence, instance)).IsTrue().Because("a row fetched again under the same lease is still its holder's");

    await Assert.That(await ScalarAsync<bool>(TAKEN_UP, ("id", occurrence))).IsTrue();
    await Assert.That(await ScalarAsync<string>(
      "SELECT concat_ws('|', instance_id, lease_expiry, attempts, scheduled_for, status & ~8) FROM wh_outbox WHERE message_id = @id", ("id", occurrence)))
      .IsEqualTo(before).Because("the take-up sets its mark and nothing else: the lease, the attempts and the other flags are as they were");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired)).Because("it writes no run outcome");
  }

  [Test]
  public async Task TakeUp_OfAnOccurrenceThatIsNotTheInstancesToDeliver_AnswersFalse_AndMarksNothingAsync() {
    var instance = await RegisterInstanceAsync();
    var another = await RegisterInstanceAsync();
    var (_, heldByAnother) = await FireOneAsync(another);
    var (_, lapsed) = await FireOneAsync(instance);
    await ExpireLeaseAsync(lapsed);
    var (_, released) = await FireOneAsync(instance);
    await ExecuteAsync("UPDATE wh_outbox SET instance_id = NULL, lease_expiry = NULL WHERE message_id = @id", ("id", released));

    await Assert.That(await _takeUpAsync(NewId(), instance)).IsFalse().Because("there is no such row");
    await Assert.That(await _takeUpAsync(heldByAnother, instance)).IsFalse().Because("another instance holds it");
    await Assert.That(await _takeUpAsync(lapsed, instance)).IsFalse().Because("its lease ran out: a claim may take it, and a cancel removes it");
    await Assert.That(await _takeUpAsync(released, instance)).IsFalse().Because("nobody holds it");

    await Assert.That(await ScalarAsync<long>(
      "SELECT count(*) FROM wh_outbox WHERE message_id = ANY(@ids) AND (status & 8) <> 0", ("ids", new[] { heldByAnother, lapsed, released })))
      .IsEqualTo(0L);
    await Assert.That(await ScalarAsync<long>(
      "SELECT count(*) FROM wh_outbox WHERE message_id = ANY(@ids)", ("ids", new[] { heldByAnother, lapsed, released }))).IsEqualTo(3L);
  }

  /// <summary>
  /// The race, drain first. The drain's take-up holds the occurrence's row; the cancel does not wait for it and passes
  /// the row over, so the occurrence is in flight: delivered, and never recorded as canceled.
  /// </summary>
  [Test]
  [Timeout(120_000)]
  public async Task Cancel_WhileADrainTakesUpTheOccurrence_DoesNotWait_AndLeavesItToFinishAsync(CancellationToken cancellationToken) {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await using var drain = await OpenAsync();
    await using var takeUp = await drain.BeginTransactionAsync(cancellationToken);
    await using (var take = Command(drain, TAKE_UP, ("id", occurrence), (nameof(instance), instance))) {
      take.Transaction = takeUp;
      await Assert.That((bool)(await take.ExecuteScalarAsync(cancellationToken))!).IsTrue()
        .Because("the take-up marks the row and holds it until it commits");
    }

    // The take-up's transaction is still open. A cascade that waited for the row would not return before the commit below.
    var canceled = await ManagerOf(instance).CancelAsync(schedule, expectedVersion: null, cancellationToken);
    await takeUp.CommitAsync(cancellationToken);

    await Assert.That(canceled).IsTrue();
    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo(CANCELED);
    await Assert.That(await ScalarAsync<bool>("SELECT instance_id = @instance AND lease_expiry > NOW() FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence), (nameof(instance), instance))).IsTrue().Because("the drain took it up first: it is in flight");
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));

    // A second cancel finds it taken up and leaves it again; then it finishes as a delivered occurrence.
    await Assert.That(await ScalarAsync<int>("SELECT _wh_cancel_schedule_occurrences(@id)", ("id", schedule))).IsEqualTo(0);
    await ExecuteAsync("SELECT wh_complete_outbox_published_as_sent(ARRAY[@id], FALSE, NULL, NULL)", ("id", occurrence));
    await Assert.That(await RunStatusesAsync(occurrence)).DoesNotContain(_text(ScheduleRunStatus.Canceled))
      .Because("it was delivered, so its history never says canceled");
  }

  /// <summary>
  /// The race, cancel first. The cancel holds the occurrence's row; the drain's take-up waits for the cancel (one row,
  /// one statement, nothing else held, so no cycle), then finds the row gone and answers false: nothing is delivered,
  /// and the history says canceled.
  /// </summary>
  [Test]
  [Timeout(120_000)]
  public async Task ATakeUp_WhileACancelHoldsTheOccurrence_WaitsForIt_AndIsRefused_SoNothingIsDeliveredAsync(CancellationToken cancellationToken) {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await using var canceler = await OpenAsync();
    await using var cancel = await canceler.BeginTransactionAsync(cancellationToken);
    await using (var transition = Command(canceler, "SELECT o_updated FROM wh_transition_schedule(@id, 3::smallint, NULL)", ("id", schedule))) {
      transition.Transaction = cancel;
      await Assert.That((bool)(await transition.ExecuteScalarAsync(cancellationToken))!).IsTrue();
    }

    // The cancel holds the row it removed. The take-up runs against it on its own connection; the test goes on once the
    // server shows it waiting on that lock, which is read from the server, not timed.
    await using var drain = await OpenAsync();
    var drainPid = await _backendPidAsync(drain, cancellationToken);
    await using var take = Command(drain, TAKE_UP, ("id", occurrence), (nameof(instance), instance));
    var takeUp = take.ExecuteScalarAsync(cancellationToken);
    while (!takeUp.IsCompleted && !await _waitsOnALockAsync(drainPid)) {
      await Task.Yield();
    }
    await Assert.That(takeUp.IsCompleted).IsFalse().Because("the take-up cannot answer while the cancel that holds the row is undecided");
    await cancel.CommitAsync(cancellationToken);

    await Assert.That((bool)(await takeUp)!).IsFalse().Because("the canceled occurrence is gone: the drain is told not to deliver it");
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
  }

  /// <summary>The same race when the cancel does not commit: the take-up that waited for it takes the occurrence up.</summary>
  [Test]
  [Timeout(120_000)]
  public async Task ATakeUp_WhileACancelThatIsRolledBackHoldsTheOccurrence_TakesItUpAsync(CancellationToken cancellationToken) {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await using var canceler = await OpenAsync();
    await using var cancel = await canceler.BeginTransactionAsync(cancellationToken);
    await using (var transition = Command(canceler, "SELECT o_updated FROM wh_transition_schedule(@id, 3::smallint, NULL)", ("id", schedule))) {
      transition.Transaction = cancel;
      await Assert.That((bool)(await transition.ExecuteScalarAsync(cancellationToken))!).IsTrue();
    }
    await using var drain = await OpenAsync();
    var drainPid = await _backendPidAsync(drain, cancellationToken);
    await using var take = Command(drain, TAKE_UP, ("id", occurrence), (nameof(instance), instance));
    var takeUp = take.ExecuteScalarAsync(cancellationToken);
    while (!takeUp.IsCompleted && !await _waitsOnALockAsync(drainPid)) {
      await Task.Yield();
    }
    await cancel.RollbackAsync(cancellationToken);

    await Assert.That((bool)(await takeUp)!).IsTrue();
    await Assert.That(await ScheduleStatusAsync(schedule)).IsEqualTo((short)0).Because("the cancel never happened");
    await Assert.That(await ScalarAsync<bool>(TAKEN_UP, ("id", occurrence))).IsTrue();
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(_text(ScheduleRunStatus.Fired));
  }

  [Test]
  public async Task TheReverseScriptOf1850_LeavesAJustFiredOccurrenceToItsLease_AndAppliedAgainItIsCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (reversed, left) = await FireOneAsync(instance);
    var (appliedAgain, removed) = await FireOneAsync(instance);

    await ExecuteAsync(Script($"MigrationReversals.{TAKE_UP_MIGRATION}.down.sql"));
    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM pg_proc WHERE proname = 'wh_take_up_occurrence'")).IsEqualTo(0L);
    await Assert.That(await ManagerOf(instance).CancelAsync(reversed)).IsTrue();
    await ExecuteAsync(Script($"Migrations.{TAKE_UP_MIGRATION}.sql"));
    await Assert.That(await ManagerOf(instance).CancelAsync(appliedAgain)).IsTrue();

    await Assert.That(await OutboxRowsAsync(left)).IsEqualTo(1L).Because("before 1850 a lease that has not run out is taken for a delivery");
    await Assert.That(await RunStatusesAsync(left)).IsEqualTo(_text(ScheduleRunStatus.Fired));
    await Assert.That(await OutboxRowsAsync(removed)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(removed)).IsEqualTo(_text(ScheduleRunStatus.Canceled));
    await Assert.That(await _takeUpAsync(left, instance)).IsTrue();
  }

  // A one-shot due now, fired: the schedule is Completed and its one occurrence is in the outbox, leased to the instance.
  private async Task<(Guid Schedule, Guid Occurrence)> _fireOneShotAsync(Guid instance) {
    var handle = await ManagerOf(instance).CreateAsync(Hourly(NewKey()) with { Kind = RecurrenceKind.OneShot, Interval = null });
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", handle.ScheduleId));
    var occurrence = await ScalarAsync<Guid>(
      "SELECT o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));
    return (handle.ScheduleId, occurrence);
  }

  // What the outbox drain asks before it first delivers an occurrence its instance was leased at the fire.
  private Task<bool> _takeUpAsync(Guid occurrence, Guid instance) =>
    ScalarAsync<bool>(TAKE_UP, ("id", occurrence), (nameof(instance), instance));

  private static async Task<int> _backendPidAsync(Npgsql.NpgsqlConnection connection, CancellationToken cancellationToken) {
    await using var command = Command(connection, "SELECT pg_backend_pid()");
    return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
  }

  private Task<bool> _waitsOnALockAsync(int pid) =>
    ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = 'Lock')", (nameof(pid), pid));
}
