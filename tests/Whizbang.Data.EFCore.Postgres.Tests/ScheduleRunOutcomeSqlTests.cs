// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// 1833 (#3406): the schedule run history records what became of each occurrence, on one row. The row written when the
/// schedule fires says Fired; the statement that completes or fails the occurrence's outbox row gives that same row the
/// outcome (status, duration, attempts, instance, and on a failure its message and stack trace). A completion that names
/// no occurrence touches no run row. How much is kept is the service's setting (<c>schedule_run_history</c>).
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1833_ARunRecordsWhatBecameOfItsOccurrence.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1833_ARunRecordsWhatBecameOfItsOccurrence.down.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class ScheduleRunOutcomeSqlTests : TemporalEngineTestBase {
  private const string MIGRATION = "1833_ARunRecordsWhatBecameOfItsOccurrence";
  private const string STACK = "   at Sample.Receptor.HandleAsync()\n   at Sample.Pipeline.RunAsync()";

  private sealed record Run(long Id, short Status, int? Duration, int? Attempts, Guid? Instance, string? Error, string? Stack);

  private static short _n(ScheduleRunStatus status) => (short)status;

  [Test]
  public async Task ACompletion_GivesTheOccurrencesRunRowItsOutcome_AndAddsNoRowAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    var fired = (await _runsAsync(occurrence)).Single();
    var attempts = await ScalarAsync<int>("SELECT attempts FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

    await _completeAsync(occurrence, ScheduleRunStatus.Succeeded, durationMs: 37, instance);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(fired.Status).IsEqualTo(_n(ScheduleRunStatus.Fired)).Because("the row written at the fire says fired, not succeeded");
    await Assert.That(fired.Duration).IsNull();
    await Assert.That(run.Id).IsEqualTo(fired.Id).Because("the outcome is recorded on the row the fire wrote");
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Succeeded));
    await Assert.That(run.Duration).IsEqualTo(37);
    await Assert.That(run.Attempts).IsEqualTo(attempts + 1).Because("the first attempt, which the lease it was stored under does not count");
    await Assert.That(run.Attempts).IsEqualTo(1);
    await Assert.That(run.Instance).IsEqualTo(instance);
    await Assert.That(run.Error).IsNull();
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
  }

  [Test]
  public async Task ACompletionThatNamesNoOccurrence_LeavesTheRunHistoryAloneAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, earlierRelease) = await FireOneAsync(instance);
    var (_, notCompleted) = await FireOneAsync(instance);
    var (_, completedElsewhere) = await FireOneAsync(instance);

    // An instance of an earlier release completes with four arguments.
    await ExecuteAsync("SELECT wh_complete_outbox_published_as_sent(ARRAY[@id], FALSE, NULL, NULL)", ("id", earlierRelease));
    // An outcome is recorded only for an occurrence the same statement completed.
    await ExecuteAsync("""
      SELECT wh_complete_outbox_published_with_outcomes(ARRAY[@done], FALSE, NULL, NULL,
        jsonb_build_array(jsonb_build_object('id', @other, 's', 4, 'd', 5)))
      """, ("done", completedElsewhere), ("other", notCompleted));

    await Assert.That(await OutboxRowsAsync(earlierRelease)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(earlierRelease)).IsEqualTo("0").Because("nothing named it, so its run row was not read");
    await Assert.That(await RunStatusesAsync(notCompleted)).IsEqualTo("0").Because("its outbox row is still open");
    await Assert.That(await OutboxRowsAsync(notCompleted)).IsEqualTo(1L);
    await Assert.That(await RunStatusesAsync(completedElsewhere)).IsEqualTo("0");
  }

  [Test]
  public async Task ARetryThatSucceeds_IsRecordedOnTheSameRow_WithItsAttemptsAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    await FailAsync(occurrence, "first attempt failed");
    var failed = (await _runsAsync(occurrence)).Single();
    await ExecuteAsync("UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = @id", ("id", occurrence));
    await Assert.That(await ScalarAsync<long>(
      "SELECT count(*) FROM claim_orphaned_outbox(@instance, 0, 1, NOW() + INTERVAL '5 minutes', NOW(), 10000, NOW() - INTERVAL '10 minutes')",
      (nameof(instance), instance))).IsEqualTo(1L);
    var attempts = await ScalarAsync<int>("SELECT attempts FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

    await _completeAsync(occurrence, ScheduleRunStatus.Succeeded, durationMs: 12, instance);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(failed.Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
    await Assert.That(run.Id).IsEqualTo(failed.Id);
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Succeeded)).Because("a retry that succeeds is the occurrence's outcome");
    await Assert.That(failed.Attempts).IsEqualTo(1);
    await Assert.That(run.Attempts).IsEqualTo(attempts + 1);
    await Assert.That(run.Attempts).IsEqualTo(2).Because("it succeeded at the second attempt");
    await Assert.That(run.Error).IsEqualTo("first attempt failed").Because("the last failure stays readable beside the attempts");
  }

  [Test]
  public async Task AnOccurrenceAHookSkipped_IsRecordedSkipped_WithItsNoteAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);

    await _completeAsync(occurrence, ScheduleRunStatus.Skipped, durationMs: null, instance, note: "skipped by pre-fire hook");

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Skipped));
    await Assert.That(run.Error).IsEqualTo("skipped by pre-fire hook");
    await Assert.That(run.Duration).IsNull();
  }

  [Test]
  public async Task InDebugMode_TheCompletionRecordsTheOutcomeTooAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);

    await _completeAsync(occurrence, ScheduleRunStatus.Succeeded, durationMs: 4, instance, debugMode: true);

    await Assert.That(await ScalarAsync<bool>("SELECT processed_at IS NOT NULL FROM wh_outbox WHERE message_id = @id", ("id", occurrence))).IsTrue();
    await Assert.That((await _runsAsync(occurrence)).Single().Status).IsEqualTo(_n(ScheduleRunStatus.Succeeded));
  }

  [Test]
  public async Task AFailure_IsRecordedOnTheOccurrencesOwnRow_WithItsMessageAndStackTraceAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    var fired = (await _runsAsync(occurrence)).Single();
    var attempts = await ScalarAsync<int>("SELECT attempts FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

    await _failAsync(occurrence, "the receptor threw", STACK, durationMs: 250);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Id).IsEqualTo(fired.Id).Because("a failure does not add a second row");
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
    await Assert.That(run.Error).IsEqualTo("the receptor threw");
    await Assert.That(run.Stack).IsEqualTo(STACK);
    await Assert.That(run.Duration).IsEqualTo(250);
    await Assert.That(run.Attempts).IsEqualTo(attempts + 1);
    await Assert.That(run.Instance).IsEqualTo(instance).Because("the instance that held it when it failed");
    await Assert.That(await ScalarAsync<bool>("SELECT scheduled_for > NOW() FROM wh_outbox WHERE message_id = @id", ("id", occurrence))).IsTrue()
      .Because("an at-least-once occurrence is retried");
  }

  [Test]
  public async Task ACancel_ReachesAnOccurrenceWaitingOnItsRetry_WhoseOneRowSaysFailedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await _failAsync(occurrence, "first attempt failed", STACK, durationMs: 5);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo("1");

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L).Because("the retry is not made after the cancel");
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Canceled));
    await Assert.That(run.Error).IsEqualTo("first attempt failed").Because("the failure it had stays on the row");
  }

  [Test]
  public async Task AFailure_OfAnOccurrenceWhoseRunRowIsGone_StillRecordsItAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExecuteAsync("DELETE FROM wh_schedule_runs WHERE occurrence_id = @id", ("id", occurrence));

    await _failAsync(occurrence, "late failure", STACK, durationMs: 9);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
    await Assert.That(run.Error).IsEqualTo("late failure");
    await Assert.That(run.Stack).IsEqualTo(STACK);
    await Assert.That(await ScalarAsync<Guid>("SELECT schedule_id FROM wh_schedule_runs WHERE occurrence_id = @id", ("id", occurrence))).IsEqualTo(schedule);
  }

  [Test]
  public async Task AnAtMostOnceFailure_IsRecordedFailed_AndParkedAsync() {
    var instance = await RegisterInstanceAsync();
    var manager = ManagerOf(instance);
    var handle = await manager.CreateAsync(Hourly(NewKey()) with { DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce });
    var occurrence = (await manager.TriggerNowAsync(handle.ScheduleId))!.Value;
    await Assert.That(await ScalarAsync<bool>("SELECT wh_take_up_occurrence(@id, @instance)", ("id", occurrence), (nameof(instance), instance)))
      .IsTrue().Because("the instance's drain took the occurrence up and is delivering it (#3410)");
    // Even with its schedule canceled meanwhile: an at-most-once failure is a failure, and is parked as one.
    await Assert.That(await manager.CancelAsync(handle.ScheduleId)).IsTrue();

    await _failAsync(occurrence, "never again", STACK, durationMs: 1);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
    await Assert.That(await ScalarAsync<bool>("SELECT scheduled_for = 'infinity' FROM wh_outbox WHERE message_id = @id", ("id", occurrence))).IsTrue();
  }

  [Test]
  public async Task AFailure_OfAnOccurrenceWhoseScheduleWasCanceled_IsNotRetried_AndIsRecordedCanceledAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);     // an instance holds it
    await Assert.That(await ScalarAsync<bool>("SELECT wh_take_up_occurrence(@id, @instance)", ("id", occurrence), (nameof(instance), instance)))
      .IsTrue().Because("the instance's drain took the occurrence up and is delivering it (#3410)");
    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo("0").Because("the cancel left the occurrence in flight alone");

    await _failAsync(occurrence, "failed after the cancel", STACK, durationMs: 3);

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L).Because("nothing is left to retry it for");
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Canceled));
    await Assert.That(run.Error).IsEqualTo("failed after the cancel").Because("the failure it ended on stays on the row");
    await Assert.That(run.Stack).IsEqualTo(STACK);
  }

  [Test]
  public async Task AFailure_OfACanceledSchedulesOccurrence_InDebugMode_KeepsTheRowMarkedProcessedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    await Assert.That(await ScalarAsync<bool>("SELECT wh_take_up_occurrence(@id, @instance)", ("id", occurrence), (nameof(instance), instance)))
      .IsTrue().Because("the instance's drain took the occurrence up and is delivering it (#3410)");
    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();
    await ExecuteAsync("UPDATE wh_settings SET setting_value = 'true' WHERE setting_key = 'debug_mode'");

    await _failAsync(occurrence, "failed after the cancel", STACK, durationMs: 3);

    await Assert.That(await ScalarAsync<bool>(
      "SELECT processed_at IS NOT NULL AND instance_id IS NULL AND error = 'failed after the cancel' AND (status & 32768) <> 0 FROM wh_outbox WHERE message_id = @id",
      ("id", occurrence))).IsTrue();
    await Assert.That((await _runsAsync(occurrence)).Single().Status).IsEqualTo(_n(ScheduleRunStatus.Canceled));
  }

  [Test]
  public async Task AFailure_OfAMessageThatIsNoOccurrence_TouchesNoRunRowAsync() {
    var instance = await RegisterInstanceAsync();
    var message = NewId();
    await ExecuteAsync("""
      SELECT count(*) FROM store_outbox_messages(jsonb_build_array(jsonb_build_object(
        'MessageId', @id, 'Destination', 'out-topic', 'MessageType', 'PlainMessage',
        'Envelope', jsonb_build_object('p', '{}'::jsonb, 'id', @id, 'h', '[]'::jsonb), 'Metadata', '{}'::jsonb,
        'StreamId', @stream, 'IsEvent', false)), @instance, NOW() + INTERVAL '5 minutes', NOW(), 10000)
      """, ("id", message), ("stream", NewId()), (nameof(instance), instance));

    await _failAsync(message, "plain failure", STACK, durationMs: 1);
    var deadLetter = NewId();
    await ExecuteAsync("SELECT move_to_dead_letters(@dl, 'wh_outbox', @id, 3, 'gave up', @instance, 'test')",
      ("dl", deadLetter), ("id", message), (nameof(instance), instance));

    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_schedule_runs")).IsEqualTo(0L);
    await Assert.That(await ScalarAsync<long>("SELECT count(*) FROM wh_dead_letters WHERE dead_letter_id = @dl", ("dl", deadLetter))).IsEqualTo(1L);
  }

  [Test]
  public async Task ADeadLetteredOccurrence_IsRecordedDeadLettered_OnItsOwnRowAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    var fired = (await _runsAsync(occurrence)).Single();
    var attempts = await ScalarAsync<int>("SELECT attempts FROM wh_outbox WHERE message_id = @id", ("id", occurrence));

    await ExecuteAsync("SELECT move_to_dead_letters(@dl, 'wh_outbox', @id, 3, 'attempts exceeded', @instance, 'test')",
      ("dl", NewId()), ("id", occurrence), (nameof(instance), instance));

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Id).IsEqualTo(fired.Id);
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.DeadLettered));
    await Assert.That(run.Error).IsEqualTo("attempts exceeded");
    await Assert.That(run.Attempts).IsEqualTo(attempts);
    await Assert.That(run.Instance).IsEqualTo(instance);
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
  }

  [Test]
  public async Task LoggingAnOutcome_UpdatesTheOccurrencesOwnRow_AndAddsOneOnlyWhenThereIsNoneAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, occurrence) = await FireOneAsync(instance);
    var fired = (await _runsAsync(occurrence)).Single();
    var unknown = NewId();

    await OccurrenceStore().LogRunAsync(schedule, occurrence, _n(ScheduleRunStatus.Skipped), "skipped by pre-fire hook");
    await OccurrenceStore().LogRunAsync(schedule, unknown, _n(ScheduleRunStatus.Skipped), "no row yet");

    var run = (await _runsAsync(occurrence)).Single();
    await Assert.That(run.Id).IsEqualTo(fired.Id);
    await Assert.That(run.Status).IsEqualTo(_n(ScheduleRunStatus.Skipped));
    await Assert.That(run.Error).IsEqualTo("skipped by pre-fire hook");
    await Assert.That((await _runsAsync(unknown)).Single().Error).IsEqualTo("no row yet");
  }

  [Test]
  public async Task FailuresOnly_KeepsNoRowOfAnOccurrenceThatSucceededAsync() {
    var instance = await RegisterInstanceAsync();
    await _keepAsync(ScheduleRunHistory.FailuresOnly);
    var (_, succeeded) = await FireOneAsync(instance);
    var (_, failed) = await FireOneAsync(instance);

    await _completeAsync(succeeded, ScheduleRunStatus.Succeeded, durationMs: 2, instance);
    await _failAsync(failed, "kept", STACK, durationMs: 2);

    await Assert.That(await _runsAsync(succeeded)).IsEmpty().Because("only failures are kept");
    await Assert.That((await _runsAsync(failed)).Single().Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
  }

  [Test]
  public async Task FailuresOnly_KeepsNoRowOfAnOccurrenceTheCancelCascadedToAsync() {
    var instance = await RegisterInstanceAsync();
    await _keepAsync(ScheduleRunHistory.FailuresOnly);
    var (schedule, occurrence) = await FireOneAsync(instance);
    await ExpireLeaseAsync(occurrence);

    await Assert.That(await ManagerOf(instance).CancelAsync(schedule)).IsTrue();

    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await _runsAsync(occurrence)).IsEmpty();
  }

  [Test]
  public async Task None_KeepsNoRowOfAnOccurrenceThatFailedAsync() {
    var instance = await RegisterInstanceAsync();
    await _keepAsync(ScheduleRunHistory.None);
    var (_, failed) = await FireOneAsync(instance);
    var (_, succeeded) = await FireOneAsync(instance);
    await Assert.That(await RunStatusesAsync(failed)).IsEqualTo("0").Because("the fire's row exists while the occurrence is in flight");

    await _failAsync(failed, "not kept", STACK, durationMs: 2);
    await _completeAsync(succeeded, ScheduleRunStatus.Succeeded, durationMs: 2, instance);

    await Assert.That(await _runsAsync(failed)).IsEmpty();
    await Assert.That(await _runsAsync(succeeded)).IsEmpty();
  }

  [Test]
  public async Task None_KeepsNoRowOfAnOccurrenceThatWasDeadLetteredAsync() {
    var instance = await RegisterInstanceAsync();
    await _keepAsync(ScheduleRunHistory.None);
    var (_, occurrence) = await FireOneAsync(instance);

    await ExecuteAsync("SELECT move_to_dead_letters(@dl, 'wh_outbox', @id, 3, 'attempts exceeded', @instance, 'test')",
      ("dl", NewId()), ("id", occurrence), (nameof(instance), instance));

    await Assert.That(await _runsAsync(occurrence)).IsEmpty();
  }

  [Test]
  public async Task LoggingAnOutcomeTheServiceKeepsNoHistoryFor_RemovesTheRowAsync() {
    var instance = await RegisterInstanceAsync();
    await _keepAsync(ScheduleRunHistory.FailuresOnly);
    var (schedule, occurrence) = await FireOneAsync(instance);

    await OccurrenceStore().LogRunAsync(schedule, occurrence, _n(ScheduleRunStatus.Skipped), "skipped by pre-fire hook");

    await Assert.That(await _runsAsync(occurrence)).IsEmpty();
  }

  [Test]
  [Arguments(null, "0,1,2,3,4,5,6")]
  [Arguments(0, "0,1,2,3,4,5,6")]
  [Arguments(1, "1,5")]
  [Arguments(2, "")]
  public async Task TheHistorySetting_DecidesWhichOutcomesAreKeptAsync(int? setting, string kept) {
    if (setting is { } value) {
      await _keepAsync((ScheduleRunHistory)value);
    }

    var answer = await ScalarAsync<string>(
      "SELECT COALESCE(string_agg(s::text, ',' ORDER BY s) FILTER (WHERE _wh_schedule_run_kept(s::smallint)), '') FROM generate_series(0, 6) AS s");

    await Assert.That(answer).IsEqualTo(kept);
  }

  [Test]
  public async Task TheOutcome_ChangesNoIndexedColumn_AndIsAHeapOnlyUpdateAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, occurrence) = await FireOneAsync(instance);
    const string counters = """
      SELECT pg_stat_get_xact_tuples_updated('wh_schedule_runs'::regclass) || ',' || pg_stat_get_xact_tuples_hot_updated('wh_schedule_runs'::regclass)
      """;
    await using var connection = await OpenAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    // The transaction's own counters, read before and after the completion inside it: nothing else's updates are in the
    // difference, and nothing is timed.
    var (updatedBefore, hotBefore) = await _countersAsync(connection, transaction, counters);
    await using (var complete = Command(connection, """
        SELECT wh_complete_outbox_published_with_outcomes(ARRAY[@id], FALSE, NULL, NULL,
          jsonb_build_array(jsonb_build_object('id', @id, 's', 4, 'd', 5, 'i', @instance)))
        """, ("id", occurrence), (nameof(instance), instance))) {
      complete.Transaction = transaction;
      _ = await complete.ExecuteScalarAsync();
    }
    var (updatedAfter, hotAfter) = await _countersAsync(connection, transaction, counters);
    await transaction.CommitAsync();
    var updated = $"{updatedAfter - updatedBefore},{hotAfter - hotBefore}";

    await Assert.That(updated).IsEqualTo("1,1").Because("the one update of the run row was heap-only: it wrote no index");
    await Assert.That(await ScalarAsync<string>("""
      SELECT string_agg(DISTINCT a.attname, ',' ORDER BY a.attname)
      FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
      WHERE i.indrelid = 'wh_schedule_runs'::regclass
      """)).IsEqualTo("fired_at,occurrence_id,run_id,schedule_id")
      .Because("an index on status, duration_ms, attempts, instance_id or an error column would end the heap-only update");
    await Assert.That(await ScalarAsync<bool>("""
      SELECT 'fillfactor=80' = ANY(reloptions) AND NOT EXISTS (
        SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND (i.indpred IS NOT NULL OR i.indexprs IS NOT NULL))
      FROM pg_class c WHERE c.oid = 'wh_schedule_runs'::regclass
      """)).IsTrue().Because("each page leaves room for the outcome, and no index has a predicate or an expression over another column");
  }

  [Test]
  public async Task TheCoordinator_CompletesWithTheOutcomes_AndReportsAFailureWithItsStackTraceAsync() {
    var instance = await RegisterInstanceAsync();
    var (_, succeeded) = await FireOneAsync(instance);
    var (_, failed) = await FireOneAsync(instance);
    await using var dbContext = CreateDbContext();
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());

    var completed = await coordinator.CompleteOutboxPublishedAsync([succeeded], epochs: null, sentWithoutPosition: null,
      [new OccurrenceOutcome(succeeded, ScheduleRunStatus.Succeeded, 41, instance, Note: null)], debugMode: false);
    await coordinator.ReportFailuresAsync(WorkCategory.Outbox, [new MessageFailure {
      MessageId = failed, CompletedStatus = MessageProcessingStatus.Stored, Error = "it \"threw\"", StackTrace = STACK, DurationMilliseconds = 8,
    }]);
    // The overloads that name no outcome complete as before.
    var (_, plain) = await FireOneAsync(instance);
    var plainCompleted = await coordinator.CompleteOutboxPublishedAsync([plain], epochs: null, sentWithoutPosition: null, debugMode: false);

    var ok = (await _runsAsync(succeeded)).Single();
    var bad = (await _runsAsync(failed)).Single();
    await Assert.That(completed).IsEqualTo(1);
    await Assert.That(ok.Status).IsEqualTo(_n(ScheduleRunStatus.Succeeded));
    await Assert.That(ok.Duration).IsEqualTo(41);
    await Assert.That(ok.Instance).IsEqualTo(instance);
    await Assert.That(bad.Status).IsEqualTo(_n(ScheduleRunStatus.Failed));
    await Assert.That(bad.Error).IsEqualTo("it \"threw\"");
    await Assert.That(bad.Stack).IsEqualTo(STACK);
    await Assert.That(bad.Duration).IsEqualTo(8);
    await Assert.That(plainCompleted).IsEqualTo(1);
    await Assert.That(await RunStatusesAsync(plain)).IsEqualTo("0");
  }

  [Test]
  public async Task TheReverseScript_PutsBackTheEarlierHistory_AndAppliedAgainTheOutcomeIsRecordedAsync() {
    var instance = await RegisterInstanceAsync();
    var (schedule, reversed) = await FireOneAsync(instance);
    var (_, appliedAgain) = await FireOneAsync(instance);

    await ExecuteAsync(Script($"MigrationReversals.{MIGRATION}.down.sql"));
    await Assert.That(await ScalarAsync<long>("""
      SELECT (SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'wh_schedule_runs' AND column_name = 'attempts')
           + (SELECT count(*) FROM pg_indexes WHERE schemaname = 'public' AND indexname = 'idx_wh_schedule_runs_by_occurrence')
           + (SELECT count(*) FROM pg_proc WHERE proname IN ('_wh_schedule_run_kept', 'wh_complete_outbox_published_with_outcomes'))
           + (SELECT count(*) FROM pg_class WHERE oid = 'wh_schedule_runs'::regclass AND reloptions IS NOT NULL)
      """)).IsEqualTo(0L);
    await FailAsync(reversed, "as before");
    await OccurrenceStore().LogRunAsync(schedule, reversed, _n(ScheduleRunStatus.Skipped), "as before");
    await Assert.That(await RunStatusesAsync(reversed)).IsEqualTo("0,1,2").Because("the release before 1833 adds a row per outcome");
    await ExecuteAsync("SELECT wh_complete_outbox_published_as_sent(ARRAY[@id], FALSE, NULL, NULL)", ("id", reversed));

    await ExecuteAsync(Script($"Migrations.{MIGRATION}.sql"));
    await _completeAsync(appliedAgain, ScheduleRunStatus.Succeeded, durationMs: 6, instance);

    await Assert.That(await RunStatusesAsync(appliedAgain)).IsEqualTo("4");
  }

  private static async Task<(long Updated, long HotUpdated)> _countersAsync(
      Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, string sql) {
    await using var command = Command(connection, sql);
    command.Transaction = transaction;
    var parts = ((string)(await command.ExecuteScalarAsync())!).Split(',');
    return (long.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
  }

  private async Task<List<Run>> _runsAsync(Guid occurrence) {
    await using var connection = await OpenAsync();
    await using var command = Command(connection, """
      SELECT run_id, status, duration_ms, attempts, instance_id, error_message, error_stacktrace
      FROM wh_schedule_runs WHERE occurrence_id = @id ORDER BY run_id
      """, ("id", occurrence));
    var runs = new List<Run>();
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync()) {
      runs.Add(new Run(
        reader.GetInt64(0), reader.GetInt16(1),
        reader.IsDBNull(2) ? null : reader.GetInt32(2),
        reader.IsDBNull(3) ? null : reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6)));
    }
    return runs;
  }

  // The completion statement, with the outcome a worker names for the occurrence.
  private async Task _completeAsync(
      Guid occurrence, ScheduleRunStatus status, int? durationMs, Guid instance, string? note = null, bool debugMode = false) {
    await using var connection = await OpenAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = """
      SELECT wh_complete_outbox_published_with_outcomes(ARRAY[@id], @debug, NULL, NULL,
        jsonb_build_array(jsonb_build_object('id', @id, 's', @status, 'd', @duration::int, 'i', @instance, 'n', @note::text)))
      """;
    command.Parameters.AddWithValue("id", occurrence);
    command.Parameters.AddWithValue("debug", debugMode);
    command.Parameters.AddWithValue(nameof(status), (short)status);
    command.Parameters.Add(new Npgsql.NpgsqlParameter("duration", NpgsqlTypes.NpgsqlDbType.Integer) { Value = (object?)durationMs ?? DBNull.Value });
    command.Parameters.AddWithValue(nameof(instance), instance);
    command.Parameters.Add(new Npgsql.NpgsqlParameter(nameof(note), NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)note ?? DBNull.Value });
    _ = await command.ExecuteScalarAsync();
  }

  // The failure function, with what a worker adds for an occurrence.
  private Task _failAsync(Guid messageId, string error, string stackTrace, int durationMs) =>
    ExecuteAsync("""
      SELECT process_outbox_failures(jsonb_build_array(jsonb_build_object(
        'MessageId', @id, 'CompletedStatus', 0, 'Error', @error, 'Reason', 0, 'StackTrace', @stack, 'DurationMilliseconds', @duration)), NOW())
      """, ("id", messageId), (nameof(error), error), ("stack", stackTrace), ("duration", durationMs));

  private Task _keepAsync(ScheduleRunHistory history) =>
    ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('schedule_run_history', @value, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, ("value", ((int)history).ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
