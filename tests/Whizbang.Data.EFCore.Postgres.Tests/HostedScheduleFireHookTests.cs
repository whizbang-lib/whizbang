// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3413: the pre-fire hook's answers through a service started the way a consumer starts it. The host's own schedule
/// worker fires the schedule, its outbox drain asks the application's hook about the occurrence, and what the hook
/// answers happens: a deferred occurrence waits for its time, a canceled schedule fires no more and its occurrence is
/// dropped, and claims the hook refreshed are what the next fire carries. Nothing here calls the gate, the claim or the
/// receptor; see <see cref="TemporalEngineHost"/> for how the tests control time and what they wait on.
/// </summary>
/// <remarks>
/// The hosts hand each occurrence's outcome over once it is written (<see cref="TemporalHostSetup.OutcomesLandInTheDrain"/>),
/// so how often the hook is asked about an occurrence does not depend on whether its stream is drained again before its
/// completion lands.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleOccurrencePublishGate.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/OutboxDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgScheduleOccurrenceStore.cs</code-under-test>
/// <docs>fundamentals/temporal/pre-fire-hook</docs>
[Category("Integration")]
[Category("Shard4")]
public class HostedScheduleFireHookTests {
  [Test]
  [Timeout(300_000)]
  public async Task ADeferredOccurrence_IsLeftByTheClaimUntilItsTime_AndThenRunsOnceAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hookdefer", TemporalHostSetup.Hook | TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var hook = engine.Hook!;
      var until = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(30);
      var deferred = TemporalEngineHost.Definition("deferred") with { StartAt = TemporalEngineHost.AlreadyDue };
      var id = deferred.ScheduleId!.Value;
      hook.Script(id, (ask, _) => ask == 1 ? FireDecision.Defer(until) : FireDecision.Proceed());

      engine.Step("waiting for the hook to be asked about the occurrence");
      _ = await engine.Schedules.CreateAsync(deferred, cancellationToken);
      var asked = await hook.AskAsync(id, 1).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the deferral to be stored", () => _isWaitingUntilAsync(engine, asked.OccurrenceId, until, cancellationToken), cancellationToken);
      await Assert.That(await engine.ScalarAsync<int>("SELECT status & 8 FROM wh_outbox WHERE message_id = $1", cancellationToken, asked.OccurrenceId))
        .IsEqualTo((int)Whizbang.Core.Messaging.MessageProcessingStatus.DeliveryStarted)
        .Because("the host's drain took the just-fired occurrence up before it asked the hook about it: from then a cancel leaves it to its holder (#3410)");

      // A claim pass that takes a due row made after the deferral: it read the deferred row and left it.
      await engine.ClaimPassSentinelAsync(cancellationToken);
      await Assert.That(engine.Probe.CallsOf("deferred")).IsEmpty().Because("a deferred occurrence does not run now");
      await Assert.That(hook.AsksOf(id).Count).IsEqualTo(1)
        .Because("the claim pass that took a due row left the deferred one, so the hook was not asked about it again");
      await Assert.That(await _isWaitingUntilAsync(engine, asked.OccurrenceId, until, cancellationToken)).IsTrue()
        .Because("the same occurrence is kept for its deferred time, released by this instance");

      engine.Step("making the deferred time pass on the database's clock and waiting for the occurrence to run");
      await Assert.That(await engine.ExecuteAsync(
        "UPDATE wh_outbox SET scheduled_for = NOW() - INTERVAL '1 second' WHERE message_id = $1 AND scheduled_for = $2",
        cancellationToken, asked.OccurrenceId, until)).IsEqualTo(1);
      var call = await engine.Probe.CallAsync("deferred", 1).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the occurrence's completion to land",
        async () => (await engine.PendingOccurrencesAsync(id, cancellationToken)).Count == 0, cancellationToken);

      await Assert.That(call.MessageId).IsEqualTo(asked.OccurrenceId).Because("the occurrence that was deferred is the one that runs");
      await Assert.That(hook.AsksOf(id).Select(a => a.OccurrenceId)).IsEquivalentTo([asked.OccurrenceId, asked.OccurrenceId], TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("the hook is asked again when the deferred occurrence comes due, about the same occurrence");
      await Assert.That(engine.Probe.CallsOf("deferred").Count).IsEqualTo(1).Because("it runs once, and is completed");
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.Occurrences).IsEqualTo(1L).Because("a deferral creates no second occurrence");
      await Assert.That(await engine.RunsAsync(id, cancellationToken))
        .IsEquivalentTo([new TemporalEngineHost.StoredRun(asked.OccurrenceId, TemporalEngineHost.RUN_SUCCEEDED, null)])
        .Because("the run history has one row for the occurrence: a deferral records nothing, and the delivery is its outcome");
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task ACanceledSchedule_DropsTheOccurrence_FiresNoMore_AndItsRunHistorySaysSoAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hookcancel", TemporalHostSetup.Hook | TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var hook = engine.Hook!;
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddHours(-12);
      var canceled = TemporalEngineHost.Definition("canceled", RecurrenceKind.Interval) with { StartAt = firstFire };
      var id = canceled.ScheduleId!.Value;
      hook.Script(id, (_, _) => FireDecision.Cancel());

      engine.Step("waiting for the hook to be asked about the occurrence");
      _ = await engine.Schedules.CreateAsync(canceled, cancellationToken);
      var asked = await hook.AskAsync(id, 1).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the schedule to be canceled and the dropped occurrence to be completed", async () =>
        (await engine.ScheduleAsync(id, cancellationToken)).Status == TemporalEngineHost.CANCELED
        && (await engine.RunsAsync(id, cancellationToken)).Any(r => r.OccurrenceId == asked.OccurrenceId && r.Status == TemporalEngineHost.RUN_CANCELED)
        && (await engine.PendingOccurrencesAsync(id, cancellationToken)).Count == 0, cancellationToken);

      // The schedule's next fire is put in the past: a schedule that could still fire would, on the claim the sentinel
      // proves.
      await Assert.That(await engine.ExecuteAsync(
        "UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = $1", cancellationToken, id)).IsEqualTo(1);
      await engine.SentinelAsync(cancellationToken);

      await Assert.That(engine.Probe.CallsOf("canceled")).IsEmpty().Because("the occurrence the hook canceled is dropped, never delivered");
      await Assert.That(hook.AsksOf(id).Count).IsEqualTo(1)
        .Because("the hook is asked once about the occurrence it canceled, and a canceled schedule fires no other to ask about");
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(stored.Status).IsEqualTo(TemporalEngineHost.CANCELED);
      await Assert.That(stored.Occurrences).IsEqualTo(1L).Because("the overdue canceled schedule was not claimed again");
      await Assert.That(await engine.RunsAsync(id, cancellationToken))
        .IsEquivalentTo([new TemporalEngineHost.StoredRun(asked.OccurrenceId, TemporalEngineHost.RUN_CANCELED, "schedule canceled by pre-fire hook")])
        .Because("the occurrence's one row, written when it fired, says it was canceled and why it did not run");
      await Assert.That(await engine.Schedules.TriggerNowAsync(id, cancellationToken)).IsNull().Because("a canceled schedule is terminal");
      await Assert.That(await engine.Schedules.ResumeAsync(id, cancellationToken: cancellationToken)).IsFalse();
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task ClaimsTheHookRefreshed_AreStored_AndAreWhatTheNextFireCarriesAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hookrefresh", TemporalHostSetup.Hook | TemporalHostSetup.OutcomesLandInTheDrain, async (engine, cancellationToken) => {
      var hook = engine.Hook!;
      var firstFire = (await engine.DatabaseNowAsync(cancellationToken)).AddHours(-12);
      var refreshed = TemporalEngineHost.Definition("refreshed", RecurrenceKind.Interval) with {
        StartAt = firstFire,
        AuthorityClaimsJson = _claims("stale"),
      };
      var id = refreshed.ScheduleId!.Value;
      hook.Script(id, (ask, _) => FireDecision.Proceed(_claims($"fresh-{ask}")));

      engine.Step("waiting for the first occurrence to be delivered");
      _ = await engine.Schedules.CreateAsync(refreshed, cancellationToken);
      var first = await engine.Probe.CallAsync("refreshed", 1).WaitAsync(cancellationToken);
      // The gate stores the refreshed claims before it lets the occurrence through, so they are stored by now.
      await Assert.That(_role((await engine.ScheduleAsync(id, cancellationToken)).AuthorityClaims)).IsEqualTo("fresh-1")
        .Because("the claims the hook refreshed are written back to the schedule before the occurrence runs");

      engine.Step("making the next fire due on the database's clock and waiting for it to be delivered");
      await Assert.That(await engine.ExecuteAsync(
        "UPDATE wh_schedules SET next_fire_at = NOW() - INTERVAL '1 second' WHERE schedule_id = $1", cancellationToken, id)).IsEqualTo(1);
      var second = await engine.Probe.CallAsync("refreshed", 2).WaitAsync(cancellationToken);

      var asks = hook.AsksOf(id);
      await Assert.That(asks.Count).IsEqualTo(2);
      await Assert.That(asks.Select(a => _role(a.AuthorityClaimsJson))).IsEquivalentTo(["stale", "fresh-1"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("the first fire carries the claims the schedule was created with, and the next one the claims the hook refreshed");
      await Assert.That(asks.Select(a => a.OccurrenceNumber)).IsEquivalentTo([0L, 1L], TUnit.Assertions.Enums.CollectionOrdering.Matching);
      await Assert.That(asks.All(a => a.AuthorityPrincipalId == refreshed.AuthorityPrincipalId)).IsTrue()
        .Because("refreshing the claims does not change the principal");
      Guid?[] delivered = [first.MessageId, second.MessageId];
      await Assert.That(delivered).IsEquivalentTo(asks.Select(a => (Guid?)a.OccurrenceId), TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("each occurrence the hook let through is delivered once, in order");
      await Assert.That(first.UserId).IsEqualTo(refreshed.AuthorityPrincipalId.ToString()).Because("each occurrence runs as the schedule's principal");
      await Assert.That(second.UserId).IsEqualTo(refreshed.AuthorityPrincipalId.ToString());
      var stored = await engine.ScheduleAsync(id, cancellationToken);
      await Assert.That(_role(stored.AuthorityClaims)).IsEqualTo("fresh-2");
      await Assert.That(stored.Occurrences).IsEqualTo(2L);
    }, testToken);

  private static string _claims(string role) => $$"""{"roles":["{{role}}"]}""";

  // The one role of a claims snapshot written by _claims, however the database formatted it; empty for no snapshot.
  private static string _role(string? claimsJson) {
    if (claimsJson is null) {
      return string.Empty;
    }
    using var document = JsonDocument.Parse(claimsJson);
    return document.RootElement.GetProperty("roles")[0].GetString() ?? string.Empty;
  }

  // Whether the occurrence's outbox row is kept, released, for exactly the deferred time.
  private static Task<bool> _isWaitingUntilAsync(
      TemporalEngineHost engine, Guid occurrenceId, DateTimeOffset until, CancellationToken cancellationToken) =>
    engine.ScalarAsync<bool>("""
      SELECT EXISTS (SELECT 1 FROM wh_outbox
                     WHERE message_id = $1 AND scheduled_for = $2 AND instance_id IS NULL AND processed_at IS NULL AND published_at IS NULL)
      """, cancellationToken, occurrenceId, until);
}
