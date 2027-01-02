// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3412: <see cref="SagaDeadlineScheduler"/> against Postgres, through the real <c>PgScheduleManager</c> and the
/// engine's own claim. A deadline is a keyed one-shot schedule on the saga's stream: setting it again moves it, it can
/// be canceled by name, and when it is due it fires once as an occurrence on the saga's stream carrying its event. A
/// deadline canceled after it fired and before it was delivered does not reach the saga (#3410).
/// </summary>
/// <remarks>Every time is an offset of the database's <c>NOW()</c>, so the host's clock decides nothing.</remarks>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/SagaDeadlineScheduler.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class SagaDeadlineSchedulerPostgresTests : TemporalEngineTestBase {
  private const string DEADLINE = "payment-timeout";
  private const string DEADLINE_EVENT = "PaymentTimedOut";
  private const short ACTIVE = 0;
  private const short COMPLETED = 2;
  private const short CANCELED = 3;

  private SagaDeadlineScheduler _scheduler(Guid instance) => new(ManagerOf(instance));

  private async Task<DateTimeOffset> _fromNowAsync(string offset) =>
    new(DateTime.SpecifyKind(await ScalarAsync<DateTime>("SELECT NOW() + @offset::interval", (nameof(offset), offset)), DateTimeKind.Utc));

  private Task<long> _claimAsync(Guid instance) =>
    ScalarAsync<long>("SELECT count(*) FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));

  [Test]
  public async Task SetDeadline_StoresAKeyedOneShotOnTheSagasStream_AndSettingItAgainMovesItAsync() {
    var instance = await RegisterInstanceAsync();
    var scheduler = _scheduler(instance);
    var saga = NewId();
    var first = await _fromNowAsync("1 hour");
    var moved = await _fromNowAsync("2 hours");

    var armed = await scheduler.SetDeadlineAsync(saga, DEADLINE, first, DEADLINE_EVENT, NewId(), eventDataJson: """{"order": 7}""");
    var again = await scheduler.SetDeadlineAsync(saga, DEADLINE, moved, DEADLINE_EVENT, NewId(), eventDataJson: """{"order": 7}""");

    await Assert.That(armed.ScheduleId).IsEqualTo(scheduler.DeadlineScheduleId(saga, DEADLINE));
    await Assert.That(armed.WasCreated).IsTrue();
    await Assert.That(again.ScheduleId).IsEqualTo(armed.ScheduleId).Because("the same saga and name are the same deadline");
    await Assert.That(again.WasCreated).IsFalse();
    await Assert.That(await ScalarAsync<string>("""
      SELECT count(*) || '|' || min(recurrence_kind) || '|' || min(status) || '|' || bool_and(stream_id = @saga) || '|' || min(event_type)
             || '|' || bool_and(next_fire_at = @moved) || '|' || min(event_data::text)
      FROM wh_schedules WHERE schedule_key = @key
      """, (nameof(saga), saga), (nameof(moved), moved), ("key", $"saga:{saga:N}:{DEADLINE}")))
      .IsEqualTo($$"""1|0|{{ACTIVE}}|true|{{DEADLINE_EVENT}}|true|{"order": 7}""")
      .Because("one one-shot schedule on the saga's stream, at the time it was moved to");
    await Assert.That(await _claimAsync(instance)).IsEqualTo(0L).Because("neither the first time nor the new one is due");
  }

  [Test]
  public async Task CancelDeadline_StopsItByName_AndSettingItAgainArmsItAgainAsync() {
    var instance = await RegisterInstanceAsync();
    var scheduler = _scheduler(instance);
    var saga = NewId();
    var handle = await scheduler.SetDeadlineAsync(saga, DEADLINE, await _fromNowAsync("1 hour"), DEADLINE_EVENT, NewId());

    var canceled = await scheduler.CancelDeadlineAsync(saga, DEADLINE);
    var canceledAgain = await scheduler.CancelDeadlineAsync(saga, DEADLINE);
    var unknown = await scheduler.CancelDeadlineAsync(saga, "another-deadline");
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", handle.ScheduleId));
    var firedWhileCanceled = await _claimAsync(instance);
    var statusWhileCanceled = await ScheduleStatusAsync(handle.ScheduleId);
    _ = await scheduler.SetDeadlineAsync(saga, DEADLINE, await _fromNowAsync("1 hour"), DEADLINE_EVENT, NewId());

    await Assert.That(canceled).IsTrue();
    await Assert.That(canceledAgain).IsFalse().Because("it was no longer cancellable");
    await Assert.That(unknown).IsFalse();
    await Assert.That(statusWhileCanceled).IsEqualTo(CANCELED);
    await Assert.That(firedWhileCanceled).IsEqualTo(0L).Because("a canceled deadline does not fire, even past its time");
    await Assert.That(await ScheduleStatusAsync(handle.ScheduleId)).IsEqualTo(ACTIVE).Because("setting it again arms it again");
  }

  [Test]
  public async Task ADueDeadline_FiresOnce_AsAnOccurrenceOnTheSagasStreamCarryingItsEventAsync() {
    var instance = await RegisterInstanceAsync();
    var scheduler = _scheduler(instance);
    var saga = NewId();
    var handle = await scheduler.SetDeadlineAsync(saga, DEADLINE, await _fromNowAsync("1 hour"), DEADLINE_EVENT, NewId(), eventDataJson: """{"order": 7}""");
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", handle.ScheduleId));

    var fired = await _claimAsync(instance);
    var firedAgain = await _claimAsync(instance);

    await Assert.That(fired).IsEqualTo(1L);
    await Assert.That(firedAgain).IsEqualTo(0L).Because("a one-shot fires once");
    await Assert.That(await ScheduleStatusAsync(handle.ScheduleId)).IsEqualTo(COMPLETED);
    await Assert.That(await ScalarAsync<string>("""
      SELECT count(*) || '|' || min(message_type) || '|' || min(event_data::jsonb -> 'p' ->> 'order')
             || '|' || bool_and((metadata ->> 'scheduleId')::uuid = @id)
      FROM wh_outbox WHERE stream_id = @saga
      """, ("id", handle.ScheduleId), (nameof(saga), saga)))
      .IsEqualTo($"1|{DEADLINE_EVENT}|7|true").Because("the deadline's event is in the outbox, on the saga's stream, with its payload");
  }

  [Test]
  public async Task ADeadlineCanceledAfterItFired_AndBeforeItWasDelivered_DoesNotReachTheSagaAsync() {
    var instance = await RegisterInstanceAsync();
    var scheduler = _scheduler(instance);
    var saga = NewId();
    var handle = await scheduler.SetDeadlineAsync(saga, DEADLINE, await _fromNowAsync("1 hour"), DEADLINE_EVENT, NewId());
    await ExecuteAsync("UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = @id", ("id", handle.ScheduleId));
    var occurrence = await ScalarAsync<Guid>(
      "SELECT o_occurrence_id FROM wh_claim_due_schedules(@instance, NOW() + INTERVAL '5 minutes', 10000)", (nameof(instance), instance));
    await ExpireLeaseAsync(occurrence);   // nobody holds it: it waits to be picked up

    var canceled = await scheduler.CancelDeadlineAsync(saga, DEADLINE);

    await Assert.That(canceled).IsTrue().Because("its occurrence was still to be delivered");
    await Assert.That(await OutboxRowsAsync(occurrence)).IsEqualTo(0L);
    await Assert.That(await RunStatusesAsync(occurrence)).IsEqualTo(((short)ScheduleRunStatus.Canceled).ToString(System.Globalization.CultureInfo.InvariantCulture));
  }
}
