// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3412: an addressed occurrence on a started service. The host's own schedule worker fires the schedule, the outbox
/// drain asks the pre-fire hook, gives the occurrence its run-as context and sends it over the transport; it is received
/// into the inbox and dispatched to the receptor that listens there, the stage a saga's deadline receptor listens at.
/// The service refuses messages with no security context, so every stage the occurrence passes has one. Nothing here
/// calls a claim, a drain, a flush or a receptor.
/// </summary>
/// <remarks>
/// Deadlines are armed with the saga deadline scheduler, as a saga's emitter arms them: addressed to this service and run
/// as the system for all tenants. See <see cref="TemporalEngineHost"/> for how the tests wait and why none depends on time.
/// </remarks>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/SagaDeadlineScheduler.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class HostedAddressedOccurrenceTests {
  private const TemporalHostSetup STRICT_WITH_A_HOOK = TemporalHostSetup.Hook | TemporalHostSetup.StrictSecurity;

  // A deadline of a saga whose stream is new, as the saga's emitter arms one.
  private static SagaDeadline _deadline(TemporalEngineHost engine, string label, DateTimeOffset at) {
    var address = ((ISelfAddressResolver)engine.Dispatcher).ResolveSelfAddress(typeof(HostedTemporalOccurrence))
      ?? throw new InvalidOperationException("The hosted service cannot name itself, so it has no address.");
    var saga = (Guid)TrackedGuid.New();
    return new SagaDeadline {
      SagaStreamId = saga,
      Name = label,
      At = at,
      EventType = TypeNameFormatter.Format(typeof(HostedTemporalOccurrence)),
      EventDataJson = TemporalEngineHost.EventData(saga, label),
      RunAs = ScheduleRunAs.SystemForAllTenants,
      Destination = address.Destination,
      Target = address.Target,
    };
  }

  // Proves the whole path ran after this call began: a deadline due now is armed and awaited where the inbox dispatches it.
  private static async Task _sentinelAsync(
      TemporalEngineHost engine, ISagaDeadlineScheduler deadlines, OccurrenceProbe<HostedTemporalOccurrence> atTheInbox, CancellationToken cancellationToken) {
    var label = "sentinel-" + TrackedGuid.New().Value.ToString("N");
    engine.Step($"waiting for the sentinel deadline {label} to reach the inbox receptor");
    _ = await deadlines.SetDeadlineAsync(_deadline(engine, label, TemporalEngineHost.AlreadyDue), cancellationToken);
    _ = await atTheInbox.CallAsync(label, 1).WaitAsync(cancellationToken);
  }

  [Test]
  [Timeout(300_000)]
  public async Task ADueDeadline_IsSent_ReceivedIntoTheInbox_AndReachesTheReceptorThere_Once_AsTheSystem_UnderAStrictPolicyAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hostedaddressed", STRICT_WITH_A_HOOK, async (engine, cancellationToken) => {
      var deadlines = engine.Services.GetRequiredService<ISagaDeadlineScheduler>();
      var atTheInbox = engine.ListenAt(LifecycleStage.PreInboxInline);
      var deadline = _deadline(engine, "due", TemporalEngineHost.AlreadyDue);

      engine.Step("arming a deadline that is due and waiting for it at the inbox receptor");
      var handle = await deadlines.SetDeadlineAsync(deadline, cancellationToken);
      var received = await atTheInbox.CallAsync("due", 1).WaitAsync(cancellationToken);
      await engine.WhenAsync("waiting for the occurrence's run to be recorded succeeded",
        async () => (await engine.RunsAsync(handle.ScheduleId, cancellationToken)).All(r => r.Status == TemporalEngineHost.RUN_SUCCEEDED), cancellationToken);
      await _sentinelAsync(engine, deadlines, atTheInbox, cancellationToken);

      await Assert.That((received.UserId, received.TenantId)).IsEqualTo(("SYSTEM", TenantConstants.AllTenants))
        .Because("the receptor runs as the system for all tenants, as it does for a deadline published with no context");
      await Assert.That(received.StreamId).IsEqualTo(deadline.SagaStreamId);
      await Assert.That(atTheInbox.CallsOf("due").Count).IsEqualTo(1).Because("a later deadline went the same way, and this one was not delivered again");
      var asked = engine.Hook!.AsksOf(handle.ScheduleId).Single();
      await Assert.That(asked.RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants).Because("the pre-fire hook is asked before the occurrence is sent, and told it runs as the system");
      await Assert.That(asked.AuthorityPrincipalId).IsEqualTo(Guid.Empty);
      var run = (await engine.RunsAsync(handle.ScheduleId, cancellationToken)).Single();
      await Assert.That(run.OccurrenceId).IsEqualTo(received.MessageId!.Value).Because("the message the inbox received is the occurrence the schedule fired");
      await Assert.That(run.Status).IsEqualTo(TemporalEngineHost.RUN_SUCCEEDED).Because("for an occurrence that is sent, succeeded means published");
      await Assert.That((await engine.ScheduleAsync(handle.ScheduleId, cancellationToken)).Status).IsEqualTo(TemporalEngineHost.COMPLETED);
      await Assert.That(await engine.ScalarAsync<long>(
          "SELECT count(*) FROM wh_dead_letters", cancellationToken)).IsEqualTo(0L).Because("no stage refused it for having no context");
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task ADeadlineMovedBeforeItFires_FiresOnce_AtItsNewTimeAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hostedmoved", STRICT_WITH_A_HOOK, async (engine, cancellationToken) => {
      var deadlines = engine.Services.GetRequiredService<ISagaDeadlineScheduler>();
      var atTheInbox = engine.ListenAt(LifecycleStage.PreInboxInline);
      var later = (await engine.DatabaseNowAsync(cancellationToken)).AddDays(10);
      var deadline = _deadline(engine, "moved", later);

      engine.Step("arming a deadline ten days out, then a pass that leaves it alone");
      var first = await deadlines.SetDeadlineAsync(deadline, cancellationToken);
      await _sentinelAsync(engine, deadlines, atTheInbox, cancellationToken);
      var deliveredBeforeTheMove = atTheInbox.CallsOf("moved").Count;
      engine.Step("moving the deadline to a time already past and waiting for it at the inbox receptor");
      var moved = await deadlines.SetDeadlineAsync(deadline with { At = TemporalEngineHost.AlreadyDue }, cancellationToken);
      _ = await atTheInbox.CallAsync("moved", 1).WaitAsync(cancellationToken);
      await _sentinelAsync(engine, deadlines, atTheInbox, cancellationToken);

      await Assert.That(moved.ScheduleId).IsEqualTo(first.ScheduleId).Because("the same saga and name are one deadline");
      await Assert.That(moved.WasCreated).IsFalse();
      await Assert.That(deliveredBeforeTheMove).IsEqualTo(0).Because("its first time had not come");
      await Assert.That(atTheInbox.CallsOf("moved").Count).IsEqualTo(1).Because("it fired once, at the time it was moved to");
      var stored = await engine.ScheduleAsync(first.ScheduleId, cancellationToken);
      await Assert.That((stored.Status, stored.Occurrences)).IsEqualTo((TemporalEngineHost.COMPLETED, 1L));
      await Assert.That((await engine.RunsAsync(first.ScheduleId, cancellationToken)).Count).IsEqualTo(1);
    }, testToken);

  [Test]
  [Timeout(300_000)]
  public async Task ACanceledDeadline_NeverReachesTheReceptor_EvenPastItsTimeAsync(CancellationToken testToken) =>
    await TemporalEngineHost.RunAsync("hostedcanceled", STRICT_WITH_A_HOOK, async (engine, cancellationToken) => {
      var deadlines = engine.Services.GetRequiredService<ISagaDeadlineScheduler>();
      var atTheInbox = engine.ListenAt(LifecycleStage.PreInboxInline);
      var deadline = _deadline(engine, "canceled", (await engine.DatabaseNowAsync(cancellationToken)).AddDays(10));

      engine.Step("arming a deadline, canceling it by name, and letting its time pass");
      var handle = await deadlines.SetDeadlineAsync(deadline, cancellationToken);
      var canceled = await deadlines.CancelDeadlineAsync(deadline.SagaStreamId, deadline.Name, cancellationToken);
      _ = await engine.ExecuteAsync("UPDATE wh_schedules SET next_fire_at = $1 WHERE schedule_id = $2", cancellationToken,
        TemporalEngineHost.AlreadyDue, handle.ScheduleId);
      await _sentinelAsync(engine, deadlines, atTheInbox, cancellationToken);

      await Assert.That(canceled).IsTrue();
      await Assert.That(atTheInbox.CallsOf("canceled")).IsEmpty()
        .Because("a deadline armed after it, and due like it, was fired and delivered; the canceled one was not");
      await Assert.That(engine.Probe.CallsOf("canceled")).IsEmpty();
      await Assert.That(engine.Hook!.AsksOf(handle.ScheduleId)).IsEmpty().Because("it never fired, so there was nothing to ask about");
      await Assert.That((await engine.ScheduleAsync(handle.ScheduleId, cancellationToken)).Status).IsEqualTo(TemporalEngineHost.CANCELED);
      await Assert.That(await engine.RunsAsync(handle.ScheduleId, cancellationToken)).IsEmpty();
    }, testToken);
}
