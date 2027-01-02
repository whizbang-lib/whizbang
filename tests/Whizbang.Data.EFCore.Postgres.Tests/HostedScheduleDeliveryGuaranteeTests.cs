// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3413: a schedule's delivery guarantee when its receptor fails, through a service started the way a consumer starts
/// it. The host's schedule worker fires the schedule, its outbox drain hands the occurrence to a receptor that throws,
/// and the host's own failure flush records the failure: an at-least-once occurrence is kept for a retry at a later
/// time and its retry runs the receptor again (#3364), an at-most-once occurrence is parked for good and its receptor is
/// never called for it again. Nothing here calls the claim, the receptor or <c>process_outbox_failures</c>; see
/// <see cref="TemporalEngineHost"/> for how the tests control time and what they wait on.
/// </summary>
/// <remarks>
/// The hosts hand a failure to the failure flush and go on once it is written
/// (<see cref="TemporalHostSetup.OutcomesLandInTheDrain"/>), so what a failure leaves behind does not depend on whether
/// the failed occurrence's stream is drained again before the flush lands.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/FailureFlushWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/FailedDeliveryMemo.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/ReceptorInvoker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleDeliveryGuarantee.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedScheduleDeliveryGuaranteeTests {
  private const string FAILURE = "the receptor failed on purpose";

  // The one clock here is the engine's own: a failed at-least-once occurrence is retried no sooner than thirty seconds
  // after its failure, and its row is read on the failure flush's report, long before that.
  [Test]
  [Timeout(300_000)]
  public async Task AtLeastOnce_AFailedOccurrence_IsRecorded_AndKeptForARetryAtALaterTimeAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("deliveralo", TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var (id, occurrence) = await _failOnceAsync(engine, cancellationToken);

      var failed = (await engine.PendingOccurrencesAsync(id, cancellationToken)).Single();
      await Assert.That(failed.MessageId).IsEqualTo(occurrence);
      await Assert.That(failed.Failed).IsTrue();
      await Assert.That(failed.Error!).Contains(FAILURE).Because("the outbox row carries the receptor's failure");
      await Assert.That(await _isKeptForARetryAsync(engine, occurrence, cancellationToken)).IsTrue()
        .Because("an at-least-once occurrence is released and rescheduled for a retry, later than its failure and not never");
      var run = (await engine.RunsAsync(id, cancellationToken)).Single();
      await Assert.That((run.OccurrenceId, run.Status)).IsEqualTo((occurrence, TemporalEngineHost.RUN_FAILED))
        .Because("the occurrence's one row, written when it fired, is the one that says it failed");
      await Assert.That(run.Note!).Contains(FAILURE).Because("the run history records the failed run with its error");
      await Assert.That(await _attemptsOnTheRunRowAsync(engine, occurrence, cancellationToken)).IsEqualTo(1)
        .Because("it failed at its first attempt");
      await Assert.That(engine.Probe.CallsOf("retried").Count).IsEqualTo(1);
      await Assert.That((await engine.ScheduleAsync(id, cancellationToken)).Occurrences).IsEqualTo(1L)
        .Because("the retry is the same occurrence: the schedule fires no other for it");
    }, testToken);

  // The retry is the next claim's: the failed attempt is never rerun (the drain remembers it until its failure has
  // landed), and the claim that takes the row once its time has come runs the receptor, whose failed stage gave its claim
  // back (#3364). The occurrence's one run row then says what became of it.
  [Test]
  [Timeout(300_000)]
  public async Task AtLeastOnce_AFailedOccurrence_IsRetriedWhenItsTimeComes_AndSucceedsAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("deliverretry", TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var (id, occurrence) = await _failOnceAsync(engine, cancellationToken);
      await Assert.That(engine.Probe.CallsOf("retried").Count).IsEqualTo(1)
        .Because("the failure is recorded, and the attempt that failed was not run a second time meanwhile");

      engine.Step("making the retry due on the database's clock");
      // Whatever the backoff gave it; a retry whose time has already come is taken all the same.
      await Assert.That(await engine.ExecuteAsync(
        "UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = $1 AND instance_id IS NULL",
        cancellationToken, occurrence)).IsEqualTo(1).Because("the failed occurrence waits, released, for its retry");
      // The retried occurrence leaves the outbox when its completion lands: it is waited for there, so a retry that
      // completes the occurrence without running the receptor fails the count below instead of hanging.
      await engine.WhenAsync("waiting for the retried occurrence's completion to land",
        async () => (await engine.PendingOccurrencesAsync(id, cancellationToken)).Count == 0, cancellationToken);

      var calls = engine.Probe.CallsOf("retried");
      await Assert.That(calls.Select(c => c.MessageId)).IsEquivalentTo([(Guid?)occurrence, occurrence])
        .Because("the retry runs the receptor again, for the same occurrence, before the occurrence is completed: two calls, not one and not three");
      var run = (await engine.RunsAsync(id, cancellationToken)).Single();
      await Assert.That((run.OccurrenceId, run.Status)).IsEqualTo((occurrence, TemporalEngineHost.RUN_SUCCEEDED))
        .Because("the occurrence has one run row, and the retry that succeeded is its outcome: no second row is written");
      await Assert.That(await _attemptsOnTheRunRowAsync(engine, occurrence, cancellationToken)).IsEqualTo(2)
        .Because("it succeeded at its second attempt");
      await Assert.That(run.Note!).Contains(FAILURE).Because("the last failure stays readable beside the attempts");
      await Assert.That((await engine.ScheduleAsync(id, cancellationToken)).Occurrences).IsEqualTo(1L)
        .Because("the retry is the same occurrence: the schedule fired no other for it");
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task AtMostOnce_AFailedOccurrence_IsRecorded_Parked_AndItsReceptorIsNeverCalledForItAgainAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("deliveramo", TemporalHostSetup.Hook | TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddHours(-12);
      var once = TemporalEngineHost.Definition("once", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce,
      };
      var id = once.ScheduleId!.Value;
      engine.Probe.FailWhen("once", call => call == 1 ? new InvalidOperationException(FAILURE) : null);

      engine.Step("waiting for the receptor to be called and fail");
      _ = await engine.Schedules.CreateAsync(once, cancellationToken);
      var failedCall = await engine.Probe.CallAsync("once", 1).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the failure flush to record the failure",
        async () => (await engine.PendingOccurrencesAsync(id, cancellationToken)) is [{ Failed: true, Leased: false }], cancellationToken);

      var parked = (await engine.PendingOccurrencesAsync(id, cancellationToken)).Single();
      await Assert.That(parked.MessageId).IsEqualTo(failedCall.MessageId!.Value);
      await Assert.That(parked.ScheduledFor).IsEqualTo("infinity").Because("an at-most-once occurrence that failed is parked for good");
      await Assert.That(parked.Error!).Contains(FAILURE);
      var failedRun = (await engine.RunsAsync(id, cancellationToken)).Single();
      await Assert.That((failedRun.OccurrenceId, failedRun.Status)).IsEqualTo((parked.MessageId, TemporalEngineHost.RUN_FAILED))
        .Because("the occurrence's one row, written when it fired, is the one that says it failed");
      await Assert.That(failedRun.Note!).Contains(FAILURE)
        .Because("the failure is recorded in the run history, which is what makes not retrying it safe");
      await Assert.That(await _attemptsOnTheRunRowAsync(engine, parked.MessageId, cancellationToken)).IsEqualTo(1);

      // A claim pass that takes a released row that is due, made after the occurrence was parked: it left the parked one.
      await engine.ClaimPassSentinelAsync(cancellationToken);
      await Assert.That(engine.Probe.CallsOf("once").Count).IsEqualTo(1)
        .Because("the claim pass that took a due row left the parked occurrence");
      await Assert.That(engine.Hook!.AsksOf(id).Count).IsEqualTo(1)
        .Because("the parked occurrence was not offered again, so the hook was not asked about it again");

      engine.Step("firing the schedule's next occurrence, on the same stream, and waiting for it to be delivered");
      var next = await engine.Schedules.TriggerNowAsync(id, cancellationToken);
      var nextCall = await engine.Probe.CallAsync("once", 2).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the next occurrence's completion to land",
        async () => (await engine.PendingOccurrencesAsync(id, cancellationToken)).Count == 1, cancellationToken);

      await Assert.That(nextCall.MessageId).IsEqualTo(next).Because("the parked occurrence does not hold its stream: the next one is delivered");
      await Assert.That(engine.Probe.CallsOf("once").Select(c => c.MessageId)).IsEquivalentTo(
        [(Guid?)parked.MessageId, next], TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("draining the stream again delivers the new occurrence only; the failed one is never run again");
      await Assert.That((await engine.PendingOccurrencesAsync(id, cancellationToken)).Single()).IsEqualTo(parked)
        .Because("the parked occurrence is as the failure flush left it: not leased, not attempted again");
      await Assert.That((await engine.RunsAsync(id, cancellationToken)).Select(r => (r.OccurrenceId, r.Status))).IsEquivalentTo(
        [(parked.MessageId, TemporalEngineHost.RUN_FAILED), (next!.Value, TemporalEngineHost.RUN_SUCCEEDED)], TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("each occurrence has one row: the parked one still says failed, and the next one says it was delivered");
      await Assert.That(await _attemptsOnTheRunRowAsync(engine, parked.MessageId, cancellationToken)).IsEqualTo(1)
        .Because("the parked occurrence was attempted once, and never again");
    }, testToken);

  // Fires an at-least-once one-shot whose receptor fails its first call, and returns its occurrence once the host's
  // failure flush has recorded the failure: the occurrence's run row says failed, which is written with the outbox row's.
  private static async Task<(Guid ScheduleId, Guid OccurrenceId)> _failOnceAsync(TemporalEngineHost engine, CancellationToken cancellationToken) {
    var retried = TemporalEngineHost.Definition("retried") with {
      StartAt = TemporalEngineHost.AlreadyDue,
      DeliveryGuarantee = ScheduleDeliveryGuarantee.AtLeastOnce,
    };
    var id = retried.ScheduleId!.Value;
    engine.Probe.FailWhen("retried", call => call == 1 ? new InvalidOperationException(FAILURE) : null);

    engine.Step("waiting for the receptor to be called and fail");
    _ = await engine.Schedules.CreateAsync(retried, cancellationToken);
    var first = await engine.Probe.CallAsync("retried", 1).WaitAsync(cancellationToken);
    await engine.WhenAsync("waiting for the failure flush to record the failure",
      async () => (await engine.RunsAsync(id, cancellationToken)).Any(r => r.Status == TemporalEngineHost.RUN_FAILED), cancellationToken);
    return (id, first.MessageId!.Value);
  }

  // The attempt number the occurrence's run row was given with its outcome (#3406).
  private static Task<int> _attemptsOnTheRunRowAsync(TemporalEngineHost engine, Guid occurrenceId, CancellationToken cancellationToken) =>
    engine.ScalarAsync<int>("SELECT attempts FROM wh_schedule_runs WHERE occurrence_id = $1", cancellationToken, occurrenceId);

  // Whether the occurrence's outbox row waits, released, for a retry no sooner than the engine's first backoff (thirty
  // seconds) after the occurrence fired, and not for "never". The run row keeps the time it fired at (#3406: the
  // failure is recorded on that row, not on a second one), and the failure came after it. Both times are stored, so the
  // answer does not depend on when it is asked.
  private static Task<bool> _isKeptForARetryAsync(TemporalEngineHost engine, Guid occurrenceId, CancellationToken cancellationToken) =>
    engine.ScalarAsync<bool>("""
      SELECT EXISTS (SELECT 1 FROM wh_outbox o
                     JOIN wh_schedule_runs r ON r.occurrence_id = o.message_id AND r.status = 1
                     WHERE o.message_id = $1 AND o.scheduled_for >= r.fired_at + INTERVAL '30 seconds' AND o.scheduled_for < 'infinity'
                       AND o.instance_id IS NULL)
      """, cancellationToken, occurrenceId);
}
