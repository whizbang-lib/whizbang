// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3413: what a schedule that missed fires does, and what the management API does to a running one, through a service
/// started the way a consumer starts it: the misfire policies (coalesce, catch up with and without a lookback, skip),
/// a pause across a gap and the resume after it, an extra fire asked for now, an update of the payload and the scope,
/// an end time and a maximum number of occurrences. The host's own schedule worker fires and its outbox drain delivers;
/// nothing here calls the claim or the receptor.
/// </summary>
/// <remarks>
/// Every schedule here is daily, and its fires are set whole and half days from the database's now, so which fires were
/// missed does not depend on how long the test takes. A count of deliveries is asserted with the schedule's stored
/// state, which is written with each fire: a schedule whose next fire is still to come, or that is completed, cannot
/// have fired more than its stored count. See <see cref="TemporalEngineHost"/> for what the tests wait on.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleManager.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleClaimer.cs</code-under-test>
/// <docs>fundamentals/temporal/temporal-engine</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedScheduleMisfireAndManagementTests {
  private static readonly TimeSpan _day = TimeSpan.FromDays(1);

  [Test]
  [Timeout(300_000)]
  public async Task Coalesce_FiresOnceForEveryMissedFire_AndReturnsToItsCadenceAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("misscoalesce", TemporalHostSetup.None, async (engine, cancellationToken) => {
      // Four fires missed: 3.5, 2.5, 1.5 and 0.5 days ago.
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(-3.5);
      var coalesced = TemporalEngineHost.Definition("coalesced", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        MisfirePolicy = MisfirePolicy.Coalesce,
      };

      var calls = await _deliveriesAsync(engine, coalesced, 1, cancellationToken);

      await _assertFiredAsync(engine, coalesced, calls, expected: 1, TemporalEngineHost.ACTIVE, firstFire + (4 * _day), cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task CatchUp_FiresEachMissedFireAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("misscatchup", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(-3.5);
      var caughtUp = TemporalEngineHost.Definition("caught-up", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        MisfirePolicy = MisfirePolicy.CatchUp,
      };

      var calls = await _deliveriesAsync(engine, caughtUp, 4, cancellationToken);

      await _assertFiredAsync(engine, caughtUp, calls, expected: 4, TemporalEngineHost.ACTIVE, firstFire + (4 * _day), cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task CatchUp_WithALookback_FiresOnlyTheMissedFiresInsideItAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("misslookback", TemporalHostSetup.None, async (engine, cancellationToken) => {
      // Of the four missed fires, two are inside the two days looked back: 1.5 and 0.5 days ago.
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(-3.5);
      var bounded = TemporalEngineHost.Definition("bounded", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        MisfirePolicy = MisfirePolicy.CatchUp,
        CatchUpLookback = TimeSpan.FromDays(2),
      };

      var calls = await _deliveriesAsync(engine, bounded, 2, cancellationToken);

      await _assertFiredAsync(engine, bounded, calls, expected: 2, TemporalEngineHost.ACTIVE, firstFire + (4 * _day), cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task Skip_FiresNothingForTheMissedFires_RecordsTheSkip_AndASingleLateFireStillFiresAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("missskip", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var now = await engine.DatabaseNowAsync(cancellationToken);
      var skipped = TemporalEngineHost.Definition("skipped", RecurrenceKind.Interval) with {
        StartAt = now.AddDays(-3.5),
        MisfirePolicy = MisfirePolicy.Skip,
      };
      // One fire late, and the one after it still to come: late, not a misfire.
      var late = TemporalEngineHost.Definition("late", RecurrenceKind.Interval) with {
        StartAt = now.AddDays(-0.5),
        MisfirePolicy = MisfirePolicy.Skip,
      };
      var id = skipped.ScheduleId!.Value;

      _ = await engine.Schedules.CreateAsync(skipped, cancellationToken);
      var lateCalls = await _deliveriesAsync(engine, late, 1, cancellationToken);

      // The sentinel in _deliveriesAsync fired on a claim made after the skipped schedule was stored.
      await Assert.That(engine.Probe.CallsOf("skipped")).IsEmpty().Because("a skipped misfire delivers nothing");
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.Occurrences).IsEqualTo(0L).Because("a skipped fire is not an occurrence");
      await Assert.That(stored.LastFireAt).IsNull();
      await Assert.That(stored.NextFireAt).IsEqualTo(skipped.StartAt!.Value + (4 * _day)).Because("the schedule is back on its cadence");
      await Assert.That(stored.Status).IsEqualTo(TemporalEngineHost.ACTIVE);
      await Assert.That((await engine.RunsAsync(id, cancellationToken)).Select(r => r.Status)).IsEquivalentTo([TemporalEngineHost.RUN_SKIPPED])
        .Because("the run history records the skip, and nothing else");
      await Assert.That(await engine.ScalarAsync<long>(
        "SELECT count(*) FROM wh_outbox WHERE metadata->>'scheduleId' = $1", cancellationToken, id.ToString())).IsEqualTo(0L);
      await _assertFiredAsync(engine, late, lateCalls, expected: 1, TemporalEngineHost.ACTIVE, late.StartAt!.Value + _day, cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task APausedSchedule_FiresNothingAcrossAGap_AndFiresByItsMisfirePolicyWhenResumedAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("pausegap", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var now = await engine.DatabaseNowAsync(cancellationToken);
      var paused = TemporalEngineHost.Definition("paused", RecurrenceKind.Interval) with { StartAt = now.AddDays(10) };
      var id = paused.ScheduleId!.Value;
      _ = await engine.Schedules.CreateAsync(paused, cancellationToken);

      await Assert.That(await engine.Schedules.PauseAsync(id, cancellationToken: cancellationToken)).IsTrue();
      // The gap: the paused schedule's next fire is now 3.5 days ago on the database's clock, four fires missed.
      var overdue = now.AddDays(-3.5);
      await Assert.That(await engine.ExecuteAsync(
        "UPDATE wh_schedules SET next_fire_at = $2 WHERE schedule_id = $1", cancellationToken, id, overdue)).IsEqualTo(1);
      await engine.SentinelAsync(cancellationToken);

      await Assert.That(engine.Probe.CallsOf("paused")).IsEmpty().Because("the claim that fired the sentinel left the paused, overdue schedule");
      var whilePaused = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(whilePaused.Status).IsEqualTo(TemporalEngineHost.PAUSED);
      await Assert.That(whilePaused.Occurrences).IsEqualTo(0L);
      await Assert.That(whilePaused.NextFireAt).IsEqualTo(overdue);

      engine.Step("resuming the schedule and waiting for its occurrence");
      await Assert.That(await engine.Schedules.ResumeAsync(id, cancellationToken: cancellationToken)).IsTrue();
      var call = await engine.Probe.CallAsync("paused", 1).WaitAsync(cancellationToken);
      await engine.SentinelAsync(cancellationToken);

      await _assertFiredAsync(engine, paused, [call], expected: 1, TemporalEngineHost.ACTIVE, overdue + (4 * _day), cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task TriggerNow_FiresAnExtraOccurrence_WithoutTouchingTheCadence_AndNotOnceCanceledAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("triggernow", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(10);
      var triggered = TemporalEngineHost.Definition("triggered", RecurrenceKind.Interval) with { StartAt = firstFire, MaxOccurrences = 5 };
      var id = triggered.ScheduleId!.Value;
      _ = await engine.Schedules.CreateAsync(triggered, cancellationToken);

      engine.Step("triggering the schedule and waiting for the extra occurrence");
      var first = await engine.Schedules.TriggerNowAsync(id, cancellationToken);
      var firstCall = await engine.Probe.CallAsync("triggered", 1).WaitAsync(cancellationToken);
      engine.Step("triggering the paused schedule and waiting for the extra occurrence");
      await Assert.That(await engine.Schedules.PauseAsync(id, cancellationToken: cancellationToken)).IsTrue();
      var second = await engine.Schedules.TriggerNowAsync(id, cancellationToken);
      var secondCall = await engine.Probe.CallAsync("triggered", 2).WaitAsync(cancellationToken);

      await Assert.That(first.HasValue).IsTrue();
      await Assert.That(second.HasValue).IsTrue().Because("a paused schedule can still be fired by hand");
      Guid?[] delivered = [firstCall.MessageId, secondCall.MessageId];
      await Assert.That(delivered).IsEquivalentTo(
        [first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("each trigger's occurrence is the one delivered");
      await Assert.That(first).IsNotEqualTo(second);
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.NextFireAt).IsEqualTo(firstFire).Because("an extra fire leaves the cadence where it was");
      await Assert.That(stored.Occurrences).IsEqualTo(0L).Because("an extra fire uses none of the schedule's occurrences");
      await Assert.That(stored.LastFireAt).IsNull();
      await Assert.That(stored.Status).IsEqualTo(TemporalEngineHost.PAUSED);
      await engine.WhenAsync("waiting for the outcome of each extra fire to be recorded",
        async () => (await engine.RunsAsync(id, cancellationToken)).Count(r => r.Status == TemporalEngineHost.RUN_SUCCEEDED) == 2, cancellationToken);
      await Assert.That((await engine.RunsAsync(id, cancellationToken)).Select(r => (r.OccurrenceId, r.Status))).IsEquivalentTo(
        [(first!.Value, TemporalEngineHost.RUN_SUCCEEDED), (second!.Value, TemporalEngineHost.RUN_SUCCEEDED)])
        .Because("the run history has one row for each extra fire, which says it was delivered");

      await Assert.That(await engine.Schedules.CancelAsync(id, cancellationToken: cancellationToken)).IsTrue();
      await Assert.That(await engine.Schedules.TriggerNowAsync(id, cancellationToken)).IsNull().Because("a canceled schedule is terminal");
      await engine.SentinelAsync(cancellationToken);
      await Assert.That(engine.Probe.CallsOf("triggered").Count).IsEqualTo(2);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task Update_ChangesThePayloadAndTheScopeTheNextOccurrenceCarries_AndMovesTheNextFireAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("updatedata", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var now = await engine.DatabaseNowAsync(cancellationToken);
      var updated = TemporalEngineHost.Definition("updated-before", RecurrenceKind.Interval) with {
        StartAt = now.AddDays(10),
        ScopeJson = _tenant("tenant-before"),
      };
      var id = updated.ScheduleId!.Value;
      _ = await engine.Schedules.CreateAsync(updated, cancellationToken);
      var before = await engine.ScheduleAsync(id, cancellationToken);
      var update = new ScheduleUpdate {
        Kind = RecurrenceKind.Interval,
        Interval = _day,
        StartAt = now.AddDays(-0.5),
        EventDataJson = TemporalEngineHost.EventData(updated.StreamId, "updated-after"),
        ScopeJson = _tenant("tenant-after"),
      };

      await Assert.That(await engine.Schedules.UpdateAsync(id, update, expectedVersion: before.Version + 100, cancellationToken)).IsNull()
        .Because("an update against a version the schedule is not at is refused");
      await Assert.That(await engine.ScheduleAsync(id, cancellationToken)).IsEqualTo(before).Because("a refused update changes nothing");

      engine.Step("updating the schedule and waiting for its occurrence");
      var result = await engine.Schedules.UpdateAsync(id, update, expectedVersion: before.Version, cancellationToken);
      var call = await engine.Probe.CallAsync("updated-after", 1).WaitAsync(cancellationToken);
      await engine.SentinelAsync(cancellationToken);

      await Assert.That(result).IsEqualTo(new ScheduleUpdateResult(now.AddDays(-0.5), before.Version + 1));
      await Assert.That(call.StreamId).IsEqualTo(updated.StreamId);
      await Assert.That(call.TenantId).IsEqualTo("tenant-after").Because("the occurrence runs in the tenant of the updated scope");
      await Assert.That(call.UserId).IsEqualTo(updated.AuthorityPrincipalId.ToString()).Because("an update does not change the principal");
      await Assert.That(engine.Probe.CallsOf("updated-before")).IsEmpty().Because("no occurrence carries the payload the update replaced");
      await Assert.That(engine.Probe.CallsOf("updated-after").Count).IsEqualTo(1);
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.Occurrences).IsEqualTo(1L);
      await Assert.That(stored.NextFireAt).IsEqualTo(now.AddDays(0.5));
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task Update_OfAPausedSchedule_LeavesItPaused_AndItFiresAsUpdatedOnceResumedAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("updatepaused", TemporalHostSetup.None, async (engine, cancellationToken) => {
      var now = await engine.DatabaseNowAsync(cancellationToken);
      var held = TemporalEngineHost.Definition("held-before", RecurrenceKind.Interval) with { StartAt = now.AddDays(10) };
      var id = held.ScheduleId!.Value;
      _ = await engine.Schedules.CreateAsync(held, cancellationToken);
      await Assert.That(await engine.Schedules.PauseAsync(id, cancellationToken: cancellationToken)).IsTrue();

      // The update makes the paused schedule overdue: an Active one would fire on the claim the sentinel proves.
      var result = await engine.Schedules.UpdateAsync(id, new ScheduleUpdate {
        Kind = RecurrenceKind.Interval,
        Interval = _day,
        StartAt = now.AddDays(-0.5),
        EventDataJson = TemporalEngineHost.EventData(held.StreamId, "held-after"),
      }, cancellationToken: cancellationToken);
      await engine.SentinelAsync(cancellationToken);

      await Assert.That(result.HasValue).IsTrue().Because("a paused schedule can be updated");
      await Assert.That(engine.Probe.CallsOf("held-before").Concat(engine.Probe.CallsOf("held-after"))).IsEmpty()
        .Because("an update does not resume a paused schedule");
      var whilePaused = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(whilePaused.Status).IsEqualTo(TemporalEngineHost.PAUSED);
      await Assert.That(whilePaused.Occurrences).IsEqualTo(0L);

      engine.Step("resuming the schedule and waiting for its occurrence");
      await Assert.That(await engine.Schedules.ResumeAsync(id, cancellationToken: cancellationToken)).IsTrue();
      var call = await engine.Probe.CallAsync("held-after", 1).WaitAsync(cancellationToken);
      await engine.SentinelAsync(cancellationToken);

      await Assert.That(call.StreamId).IsEqualTo(held.StreamId);
      await Assert.That(engine.Probe.CallsOf("held-before")).IsEmpty();
      await Assert.That(engine.Probe.CallsOf("held-after").Count).IsEqualTo(1);
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.Status).IsEqualTo(TemporalEngineHost.ACTIVE);
      await Assert.That(stored.Occurrences).IsEqualTo(1L);
      await Assert.That(stored.NextFireAt).IsEqualTo(now.AddDays(0.5));
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task UntilAt_CompletesTheScheduleAtTheLastFireBeforeItAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("untilat", TemporalHostSetup.None, async (engine, cancellationToken) => {
      // Fires 1.5 and 0.5 days ago; the one after them, in half a day, is past the end.
      var now = await engine.DatabaseNowAsync(cancellationToken);
      var ending = TemporalEngineHost.Definition("ending", RecurrenceKind.Interval) with {
        StartAt = now.AddDays(-1.5),
        UntilAt = now.AddDays(0.25),
        MisfirePolicy = MisfirePolicy.CatchUp,
      };

      var calls = await _deliveriesAsync(engine, ending, 2, cancellationToken);

      await _assertFiredAsync(engine, ending, calls, expected: 2, TemporalEngineHost.COMPLETED, now.AddDays(-0.5), cancellationToken);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task MaxOccurrences_CompletesTheScheduleAtItsLastOccurrenceAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("maxoccurrences", TemporalHostSetup.None, async (engine, cancellationToken) => {
      // Six fires missed, of which the schedule may make three.
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(-5.5);
      var capped = TemporalEngineHost.Definition("capped", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        MaxOccurrences = 3,
        MisfirePolicy = MisfirePolicy.CatchUp,
      };

      var calls = await _deliveriesAsync(engine, capped, 3, cancellationToken);

      await _assertFiredAsync(engine, capped, calls, expected: 3, TemporalEngineHost.COMPLETED, firstFire + (2 * _day), cancellationToken);
    }, testToken);

  private static string _tenant(string tenant) => $$"""{"TenantId":"{{tenant}}"}""";

  // Creates the schedule, waits for its first `count` occurrences at the receptor, then for a sentinel: a claim and a
  // delivery made after the last of them, so an occurrence too many would be stored by the time this returns.
  private static async Task<IReadOnlyList<OccurrenceCall>> _deliveriesAsync(
      TemporalEngineHost engine, ScheduleDefinition definition, int count, CancellationToken cancellationToken) {
    _ = await engine.Schedules.CreateAsync(definition, cancellationToken);
    var calls = new List<OccurrenceCall>();
    for (var number = 1; number <= count; number++) {
      engine.Step($"waiting for occurrence {number} of {count} of '{definition.Key}'");
      calls.Add(await engine.Probe.CallAsync(definition.Key!, number).WaitAsync(cancellationToken));
    }
    await engine.SentinelAsync(cancellationToken);
    return calls;
  }

  // The schedule fired exactly `expected` occurrences, each delivered once, and is left in the state given.
  private static async Task _assertFiredAsync(
      TemporalEngineHost engine, ScheduleDefinition definition, IReadOnlyList<OccurrenceCall> calls, int expected, short status,
      DateTimeOffset nextFireAt, CancellationToken cancellationToken) {
    var id = definition.ScheduleId!.Value;
    var stored = await engine.ScheduleAsync(id, cancellationToken);
    await Assert.That(stored.Occurrences).IsEqualTo((long)expected).Because("the schedule's own count of the occurrences it fired");
    await Assert.That(stored.Status).IsEqualTo(status);
    await Assert.That(stored.NextFireAt).IsEqualTo(nextFireAt)
      .Because("an Active schedule's next fire is still to come, and a completed one keeps the last fire it made");
    await Assert.That(stored.LastFireAt.HasValue).IsTrue();
    await Assert.That(engine.Probe.CallsOf(definition.Key!).Count).IsEqualTo(expected).Because("each occurrence is delivered once, and no other");
    await Assert.That(calls.Select(c => c.MessageId).Distinct().Count()).IsEqualTo(expected).Because("each delivery is a different occurrence");
    await Assert.That(calls.All(c => c.StreamId == definition.StreamId && c.UserId == definition.AuthorityPrincipalId.ToString())).IsTrue()
      .Because("each occurrence carries the schedule's payload and runs as its principal");
    await engine.WhenAsync($"waiting for the outcome of each occurrence of '{definition.Key}' to be recorded",
      async () => (await engine.RunsAsync(id, cancellationToken)).Count(r => r.Status == TemporalEngineHost.RUN_SUCCEEDED) == expected, cancellationToken);
    await Assert.That((await engine.RunsAsync(id, cancellationToken)).Select(r => (r.OccurrenceId, r.Status)))
      .IsEquivalentTo(calls.Select(c => (c.MessageId!.Value, TemporalEngineHost.RUN_SUCCEEDED)))
      .Because("the run history has one row for each occurrence that fired, which says it was delivered, and no other");
  }
}
