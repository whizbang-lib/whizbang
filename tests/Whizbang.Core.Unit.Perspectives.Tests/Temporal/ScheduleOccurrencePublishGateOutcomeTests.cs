// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #3406: the pre-fire gate is where an occurrence's attempt begins, so it writes the occurrence ledger the completion
/// and failure flushes read. What a hook decides for an occurrence it drops goes to the ledger, and the completion of
/// the dropped row records it; with no ledger registered the store writes it at once, as before.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleOccurrencePublishGate.cs</code-under-test>
[Category("Unit")]
public class ScheduleOccurrencePublishGateOutcomeTests {
  // A fixed time to defer to: the gate passes it to the store unread, so no test here depends on the clock.
  private static readonly DateTimeOffset _later = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private static readonly Guid _schedule = Guid.Parse("11111111-1111-1111-1111-111111111111");

  private sealed class Hook(FireDecision decision) : IScheduleFireHook {
    public ValueTask<FireDecision> OnBeforeFireAsync(ScheduleFireContext context, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(decision);
  }

  private sealed class Store : IScheduleOccurrenceStore {
    public int Logged { get; private set; }
    public Guid? Deferred { get; private set; }
    public Task DeferAsync(Guid occurrenceId, DateTimeOffset until, CancellationToken cancellationToken = default) {
      Deferred = occurrenceId;
      return Task.CompletedTask;
    }
    public Task LogRunAsync(Guid scheduleId, Guid occurrenceId, short status, string? note, CancellationToken cancellationToken = default) {
      Logged++;
      return Task.CompletedTask;
    }
    public Task RefreshAuthorityClaimsAsync(Guid scheduleId, string claimsJson, CancellationToken cancellationToken = default) => Task.CompletedTask;
  }

  private static OutboxWork _work(Guid id, bool occurrence = true) => new() {
    MessageId = id,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(id),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = [],
      Payload = JsonElement.Parse("{}"),
    },
    EnvelopeType = "env",
    MessageType = "PaymentTimedOut",
    Attempts = 0,
    Status = MessageProcessingStatus.Stored,
    Flags = WorkBatchOptions.None,
    MetadataJson = occurrence ? $$"""{"scheduleId":"{{_schedule}}","occurrence":7,"deliveryGuarantee":0}""" : "{}",
  };

  private static ScheduleOccurrencePublishGate _gate(IScheduleFireHook? hook, OccurrenceRunLedger? ledger, Store? store) {
    var services = new ServiceCollection();
    if (hook is not null) {
      services.AddSingleton(hook);
    }
    if (ledger is not null) {
      services.AddSingleton(ledger);
    }
    if (store is not null) {
      services.AddSingleton<IScheduleOccurrenceStore>(store);
    }
    return new ScheduleOccurrencePublishGate(
      services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduleOccurrencePublishGate>.Instance);
  }

  [Test]
  public async Task AnOccurrence_BeginsItsAttempt_WhetherOrNotAHookIsRegisteredAsync() {
    var clock = new FakeTimeProvider();
    var ledger = new OccurrenceRunLedger(clock);
    var noHook = TrackedGuid.New().Value;
    var proceeds = TrackedGuid.New().Value;

    var first = await _gate(hook: null, ledger, new Store()).EvaluateAsync(_work(noHook));
    var second = await _gate(new Hook(FireDecision.Proceed()), ledger, new Store()).EvaluateAsync(_work(proceeds));
    clock.Advance(TimeSpan.FromMilliseconds(30));

    await Assert.That(first).IsEqualTo(OccurrencePublishDecision.Proceed);
    await Assert.That(second).IsEqualTo(OccurrencePublishDecision.Proceed);
    await Assert.That(ledger.TryRead(noHook, out var attempt)).IsTrue().Because("the flush must know this message is an occurrence");
    await Assert.That(attempt).IsEqualTo(new OccurrenceAttempt(null, 30, null));
    await Assert.That(ledger.TryRead(proceeds, out _)).IsTrue();
  }

  [Test]
  public async Task AMessageThatIsNoOccurrence_NeverEntersTheLedgerAsync() {
    var ledger = new OccurrenceRunLedger();

    var decision = await _gate(new Hook(FireDecision.Skip()), ledger, new Store()).EvaluateAsync(_work(TrackedGuid.New().Value, occurrence: false));

    await Assert.That(decision).IsEqualTo(OccurrencePublishDecision.Proceed);
    await Assert.That(ledger.IsEmpty).IsTrue().Because("a completion of a plain message then names no outcome and reads no run row");
  }

  [Test]
  [Arguments(false, ScheduleRunStatus.Skipped, "skipped by pre-fire hook")]
  [Arguments(true, ScheduleRunStatus.Canceled, "schedule canceled by pre-fire hook")]
  public async Task ADroppedOccurrence_IsDecidedInTheLedger_AndNothingIsWrittenNowAsync(bool cancel, ScheduleRunStatus status, string note) {
    var ledger = new OccurrenceRunLedger();
    var store = new Store();
    var occurrence = TrackedGuid.New().Value;

    var decision = await _gate(new Hook(cancel ? FireDecision.Cancel() : FireDecision.Skip()), ledger, store).EvaluateAsync(_work(occurrence));

    await Assert.That(decision).IsEqualTo(OccurrencePublishDecision.Drop);
    await Assert.That(ledger.TryRead(occurrence, out var attempt)).IsTrue();
    await Assert.That(attempt).IsEqualTo(new OccurrenceAttempt(status, null, note));
    await Assert.That(store.Logged).IsEqualTo(0).Because("the completion of the dropped row records the outcome: no round trip of its own");
  }

  [Test]
  public async Task ADeferredOccurrence_IsForgotten_SoItStaysFiredAsync() {
    var ledger = new OccurrenceRunLedger();
    var store = new Store();
    var occurrence = TrackedGuid.New().Value;

    var decision = await _gate(new Hook(FireDecision.Defer(_later)), ledger, store).EvaluateAsync(_work(occurrence));

    await Assert.That(decision).IsEqualTo(OccurrencePublishDecision.Deferred);
    await Assert.That(store.Deferred).IsEqualTo(occurrence);
    await Assert.That(ledger.IsEmpty).IsTrue().Because("nothing became of it yet");
  }

  [Test]
  public async Task WithNoLedgerAndNoStore_ADroppedOccurrenceIsStillDropped_AndADeferralProceedsAsync() {
    var skipped = await _gate(new Hook(FireDecision.Skip()), ledger: null, store: null).EvaluateAsync(_work(TrackedGuid.New().Value));
    var deferred = await _gate(new Hook(FireDecision.Defer(_later)), ledger: null, store: null)
      .EvaluateAsync(_work(TrackedGuid.New().Value));
    var deferredWithoutALedger = await _gate(new Hook(FireDecision.Defer(_later)), ledger: null, new Store())
      .EvaluateAsync(_work(TrackedGuid.New().Value));

    await Assert.That(skipped).IsEqualTo(OccurrencePublishDecision.Drop);
    await Assert.That(deferred).IsEqualTo(OccurrencePublishDecision.Proceed).Because("with no store it cannot be deferred, so it runs rather than being lost");
    await Assert.That(deferredWithoutALedger).IsEqualTo(OccurrencePublishDecision.Deferred);
  }
}
