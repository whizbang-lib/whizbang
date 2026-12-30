// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3282: a recurring schedule with <see cref="ScheduleDefinition.SkipWhilePending"/> does not fire while its previous
/// occurrence is still pending, so a slow receptor finds one tick waiting and not a queue of them. Pending ends when the
/// occurrence is completed, dead-lettered, given up on or lost: none of those may stop the schedule for good.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#skipping-a-fire-while-the-last-one-is-pending</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1611_AScheduleCanSkipAFireWhileItsLastOneIsPending.sql</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class ScheduleSkipWhilePendingTests : ScheduleEngineTestBase {
  private const short SKIPPED = 2;
  private readonly string _key = "skip-" + NewId().ToString("N");
  private readonly Guid _instance = NewId();

  [Test]
  public async Task ADueFire_WhileTheLastOccurrenceIsPending_IsSkipped_Recorded_AndNotMadeUpForAsync() {
    await _fireOnceAsync(_skipping());
    var fired = await ReadAsync(_key);

    await MakeDueAsync(_key);
    await Assert.That(await ClaimAsync(_instance)).IsEqualTo(1L).Because("the schedule was taken, and moved on");

    var after = await ReadAsync(_key);
    await Assert.That(await _waitingAsync()).IsEqualTo(1L).Because("the first tick is still waiting, so no second one is stored");
    await Assert.That(await _isInTheFutureAsync()).IsTrue();
    await Assert.That(after.Occurrences).IsEqualTo(fired.Occurrences).Because("a skipped fire uses up no occurrence");
    await Assert.That(after.LastFireAt).IsEqualTo(fired.LastFireAt);
    await Assert.That(after.Status).IsEqualTo(ACTIVE);
    await Assert.That(await _runsAsync(SKIPPED)).IsEqualTo(1L);
    await Assert.That(await ScalarAsync<string>(
        "SELECT r.error_message FROM wh_schedule_runs r JOIN wh_schedules s USING (schedule_id) WHERE s.schedule_key = @key AND r.status = 2",
        ("key", _key)))
      .Contains("still pending").Because("the run history says why nothing fired");
  }

  [Test]
  public async Task WithoutTheOption_EveryDueFireIsStoredAsync() {
    await _fireOnceAsync(Hourly(_key));

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(2L).Because("the option is off by default");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task OnceTheLastOccurrenceIsCompleted_TheNextFireIsStoredAsync(bool rowsAreRetained) {
    await _fireOnceAsync(_skipping());
    await ExecuteAsync("SELECT complete_outbox_published(ARRAY[@id]::uuid[], @rowsAreRetained)",
      ("id", await _lastOccurrenceAsync()), (nameof(rowsAreRetained), rowsAreRetained));

    await _claimAgainAndExpectAFireAsync("a completed occurrence is not pending, whether its row is deleted or kept for debugging");
  }

  [Test]
  public async Task OnceTheLastOccurrenceIsDeadLettered_TheNextFireIsStoredAsync() {
    await _fireOnceAsync(_skipping());
    await ExecuteAsync("SELECT move_to_dead_letters(gen_random_uuid(), 'wh_outbox', @id, 1, 'gave up', @instance, 'g1')",
      ("id", await _lastOccurrenceAsync()), ("instance", _instance));

    await _claimAgainAndExpectAFireAsync("a dead letter is an operator's to handle and must not stop the schedule");
  }

  [Test]
  public async Task WhenTheLastOccurrenceIsLost_TheNextFireIsStoredAsync() {
    await _fireOnceAsync(_skipping());
    await ExecuteAsync("DELETE FROM wh_outbox WHERE message_id = @id", ("id", await _lastOccurrenceAsync()));

    await _claimAgainAndExpectAFireAsync("an occurrence that is nowhere will never complete");
  }

  [Test]
  public async Task WhenAnAtMostOnceOccurrenceFailed_TheNextFireIsStoredAsync() {
    // Its row is parked for good, neither completed nor dead-lettered: waiting for it would wait forever.
    await _fireOnceAsync(_skipping() with { DeliveryGuarantee = ScheduleDeliveryGuarantee.AtMostOnce });
    await _failTheLastOccurrenceAsync();

    await _claimAgainAndExpectAFireAsync("an at-most-once occurrence that failed is never tried again");
  }

  [Test]
  public async Task WhileAFailedOccurrenceWaitsForItsRetry_FiresAreSkippedAsync() {
    await _fireOnceAsync(_skipping());
    await _failTheLastOccurrenceAsync();

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(1L).Because("it will be tried again, so it is still pending");
    await Assert.That(await _runsAsync(SKIPPED)).IsEqualTo(1L);
  }

  [Test]
  [Arguments(MisfirePolicy.Coalesce)]
  [Arguments(MisfirePolicy.CatchUp)]
  [Arguments(MisfirePolicy.Skip)]
  public async Task FiresMissedWhilePending_AreSkippedInOneStep_UnderEveryMisfirePolicyAsync(MisfirePolicy policy) {
    await _fireOnceAsync(_skipping() with { MisfirePolicy = policy });

    await MakeDueAsync(_key, "10 hours");
    await Assert.That(await ClaimAsync(_instance)).IsEqualTo(1L);

    await Assert.That(await _isInTheFutureAsync()).IsTrue();
    await Assert.That(await _waitingAsync()).IsEqualTo(1L);
    await Assert.That(await _runsAsync(SKIPPED)).IsEqualTo(1L).Because("ten missed hours are one skip, not ten rows");
  }

  [Test]
  public async Task ASkipThatReachesTheEndBound_CompletesTheScheduleAsync() {
    await _fireOnceAsync(_skipping());
    await ExecuteAsync("UPDATE wh_schedules SET until_at = NOW() + INTERVAL '1 minute' WHERE schedule_key = @key", ("key", _key));

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That((await ReadAsync(_key)).Status).IsEqualTo(COMPLETED);
    await Assert.That(await _waitingAsync()).IsEqualTo(1L);
  }

  [Test]
  public async Task AOneShot_ArmedAgainWhileItsLastOccurrenceIsPending_StillFiresAsync() {
    var once = _skipping() with { Kind = RecurrenceKind.OneShot, Interval = null, StartAt = DateTimeOffset.UnixEpoch };
    await ManagerOf(_instance).CreateAsync(once);
    await ClaimAsync(_instance);

    await ManagerOf(_instance).CreateAsync(once);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(2L)
      .Because("a one-shot's fire is the only one it has: skipping it would complete the schedule with nothing done");
  }

  [Test]
  public async Task ATriggeredOccurrence_IsExtra_AndTheNextFireDoesNotWaitForItAsync() {
    var handle = await ManagerOf(_instance).CreateAsync(_skipping());
    await ManagerOf(_instance).TriggerNowAsync(handle.ScheduleId);

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(2L).Because("a manual fire leaves the cadence as it was");
  }

  [Test]
  public async Task AScheduleFiredByTheEarlierRelease_NamesNoLastOccurrence_AndFiresAsync() {
    await RegisterAsTheEarlierReleaseAsync(_skipping());
    await MakeDueAsync(_key);
    await ClaimAsync(_instance);
    await ManagerOf(_instance).CreateAsync(_skipping());
    await ExecuteAsync("UPDATE wh_schedules SET last_occurrence_id = NULL WHERE schedule_key = @key", ("key", _key));

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(2L).Because("what the last occurrence was is not known, so nothing is waited for");
  }

  [Test]
  public async Task DuringARollingDeploy_TheEarlierReleasesRegistration_LeavesTheOptionOnAsync() {
    var definition = _skipping();
    await _fireOnceAsync(definition);
    await RegisterAsTheEarlierReleaseAsync(definition);

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That(await _waitingAsync()).IsEqualTo(1L).Because("that release does not know the option, so it does not turn it off");
  }

  [Test]
  public async Task ANewRegistration_TurnsTheOptionOff_WithoutMovingTheNextFireAsync() {
    var definition = _skipping();
    await _fireOnceAsync(definition);
    var before = await ReadAsync(_key);

    await ManagerOf(_instance).CreateAsync(definition with { SkipWhilePending = false });
    await Assert.That((await ReadAsync(_key)).NextFireAt).IsEqualTo(before.NextFireAt);

    await MakeDueAsync(_key);
    await ClaimAsync(_instance);
    await Assert.That(await _waitingAsync()).IsEqualTo(2L);
  }

  [Test]
  public async Task AnUpdate_TurnsItOnOrOff_AndLeavesItAloneWhenNotNamedAsync() {
    var handle = await ManagerOf(_instance).CreateAsync(Hourly(_key));
    var update = new ScheduleUpdate { Kind = RecurrenceKind.Interval, Interval = TimeSpan.FromHours(1) };

    await ManagerOf(_instance).UpdateAsync(handle.ScheduleId, update with { SkipWhilePending = true });
    await Assert.That(await _skipsAsync()).IsTrue();
    await ManagerOf(_instance).UpdateAsync(handle.ScheduleId, update);
    await Assert.That(await _skipsAsync()).IsTrue();
    await ManagerOf(_instance).UpdateAsync(handle.ScheduleId, update with { SkipWhilePending = false });
    await Assert.That(await _skipsAsync()).IsFalse();
  }

  [Test]
  public async Task WhetherTheLastOccurrenceIsPending_IsReadThroughTheOutboxPrimaryKeyAsync() {
    // The claim is a hot path. The probe's own body is explained, over an outbox big enough that a scan would cost more.
    await ExecuteAsync("""
      INSERT INTO wh_outbox (message_id, message_type, event_data, metadata, status, attempts, created_at, is_event)
      SELECT gen_random_uuid(), 'Filler', '{}', '{}', 1, 0, NOW(), false FROM generate_series(1, 5000)
      """);
    await ExecuteAsync("ANALYZE wh_outbox");
    var body = await ScalarAsync<string>("SELECT prosrc FROM pg_proc WHERE proname = '_wh_occurrence_pending'");

    var plan = await ScalarAsync<string>(
      "EXPLAIN (FORMAT JSON) " + body.Replace("p_occurrence_id", $"'{NewId()}'::uuid", StringComparison.Ordinal));

    Console.WriteLine(plan);
    await Assert.That(plan).Contains("\"Index Scan\"").And.Contains("(message_id = ").And.DoesNotContain("Seq Scan");
  }

  // ── helpers ──────────────────────────────────────────────────────────────────────────────

  private ScheduleDefinition _skipping() => Hourly(_key) with { SkipWhilePending = true };

  private async Task _fireOnceAsync(ScheduleDefinition definition) {
    await ManagerOf(_instance).CreateAsync(definition);
    await MakeDueAsync(_key);
    if (await ClaimAsync(_instance) != 1L || await _waitingAsync() != 1L) {
      throw new InvalidOperationException("precondition: the first fire stored no occurrence");
    }
  }

  private async Task _claimAgainAndExpectAFireAsync(string because) {
    var before = await ReadAsync(_key);
    await MakeDueAsync(_key);
    await ClaimAsync(_instance);

    await Assert.That((await ReadAsync(_key)).Occurrences).IsEqualTo(before.Occurrences + 1).Because(because);
    await Assert.That(await _runsAsync(SKIPPED)).IsEqualTo(0L);
  }

  private Task _failTheLastOccurrenceAsync() => _failAsync(_lastOccurrenceAsync());

  private async Task _failAsync(Task<Guid> occurrence) =>
    await ExecuteAsync("""
      SELECT process_outbox_failures(
        jsonb_build_array(jsonb_build_object('MessageId', @id, 'CompletedStatus', 0, 'Error', 'the receptor threw', 'Reason', 0)), NOW())
      """, ("id", await occurrence));

  /// <summary>The newest occurrence the schedule fired, by its run history.</summary>
  private Task<Guid> _lastOccurrenceAsync() => ScalarAsync<Guid>("""
    SELECT r.occurrence_id FROM wh_schedule_runs r JOIN wh_schedules s USING (schedule_id)
    WHERE s.schedule_key = @key AND r.status = 0 ORDER BY r.run_id DESC LIMIT 1
    """, ("key", _key));

  private Task<long> _waitingAsync() =>
    ScalarAsync<long>("SELECT count(*) FROM wh_outbox WHERE message_type = 'ScheduleEngineTick' AND processed_at IS NULL");

  private Task<long> _runsAsync(short status) => ScalarAsync<long>(
    "SELECT count(*) FROM wh_schedule_runs r JOIN wh_schedules s USING (schedule_id) WHERE s.schedule_key = @key AND r.status = @status",
    ("key", _key), (nameof(status), status));

  private Task<bool> _isInTheFutureAsync() =>
    ScalarAsync<bool>("SELECT next_fire_at > NOW() FROM wh_schedules WHERE schedule_key = @key", ("key", _key));

  private Task<bool> _skipsAsync() =>
    ScalarAsync<bool>("SELECT skip_while_pending FROM wh_schedules WHERE schedule_key = @key", ("key", _key));
}
