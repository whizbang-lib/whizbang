// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #3421: a row whose attempt failed stays held until its failure is stored, so the drain that fetches it meanwhile does
/// not queue it again. It is let go when the failure lands, or, should it never land, by the lease sweep, which does not
/// renew the lease of a row nobody is handling.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/InboxChannelWriter.cs</code-under-test>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#held-rows</docs>
[Category("Messaging")]
public sealed class InboxChannelWriterFailurePendingTests {
  private static readonly TimeSpan _renewAfter = TimeSpan.FromSeconds(150);

  private static async Task<(FakeTimeProvider Clock, InboxChannelWriter Writer, Guid Id)> _dispatchingAsync() {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    var writer = new InboxChannelWriter(clock);
    var id = await _dispatchAsync(writer, (Guid)TrackedGuid.New());
    return (clock, writer, id);
  }

  private static async Task<Guid> _dispatchAsync(InboxChannelWriter writer, Guid id) {
    await writer.WriteAsync(new InboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Inbox },
      },
      MessageType = "Contracts.Orders.OrderPlaced, Contracts",
    });
    _ = writer.TryBeginDispatch(id);
    return id;
  }

  [Test]
  public async Task AFailedRow_StaysHeld_PastItsDispatch_UntilItsFailureLandsAsync() {
    var (_, writer, id) = await _dispatchingAsync();

    var held = writer.HoldUntilFailureLands(id);
    writer.EndDispatch(id);
    var heldAfterTheDispatch = writer.IsInFlight(id);
    var dispatchedAgain = writer.TryBeginDispatch(id);
    writer.ReleaseLandedFailure(id);

    await Assert.That(held).IsTrue();
    await Assert.That(heldAfterTheDispatch).IsTrue();
    await Assert.That(dispatchedAgain).IsFalse();
    await Assert.That(writer.IsInFlight(id)).IsFalse();
    await Assert.That(writer.HeldPayloadBytes).IsEqualTo(0L);
  }

  [Test]
  public async Task AFailureThatNeverLands_LetsTheRowGoAtTheNextSweep_WithNoRenewalAsync() {
    var (clock, writer, id) = await _dispatchingAsync();
    clock.Advance(_renewAfter - TimeSpan.FromSeconds(1));
    _ = writer.HoldUntilFailureLands(id);

    clock.Advance(TimeSpan.FromSeconds(1));
    var tooSoon = writer.SweepLeases(_renewAfter, maxRenewals: 6);
    clock.Advance(_renewAfter);
    var due = writer.SweepLeases(_renewAfter, maxRenewals: 6);

    await Assert.That(tooSoon).IsEqualTo(InboxLeaseSweep.Empty).Because("the wait is timed from the failure, not from the row's arrival");
    await Assert.That(due.Renew).IsEmpty().Because("no lease is renewed for a row nobody is handling");
    await Assert.That(due.Lapsed).IsEquivalentTo([new LapsedInboxLease(id, "Contracts.Orders.OrderPlaced, Contracts", InboxHoldState.FailurePending, 0)]);
    await Assert.That(writer.IsInFlight(id)).IsFalse();
  }

  [Test]
  public async Task AnOldFailureThatLandsLate_LeavesTheNextAttemptAloneAsync() {
    var (_, writer, id) = await _dispatchingAsync();
    _ = writer.HoldUntilFailureLands(id);
    writer.RemoveInFlight(id);
    await _dispatchAsync(writer, id);

    writer.ReleaseLandedFailure(id);
    var dispatching = writer.IsInFlight(id);
    writer.MarkCommitPending(id);
    writer.ReleaseLandedFailure(id);

    await Assert.That(dispatching).IsTrue();
    await Assert.That(writer.IsInFlight(id)).IsTrue();
  }

  [Test]
  public async Task ARowThatIsNotHeld_IsNotHeldForItsFailure_AndReleasingItDoesNothingAsync() {
    var (_, writer, _) = await _dispatchingAsync();
    var other = (Guid)TrackedGuid.New();

    writer.ReleaseLandedFailure(other);

    await Assert.That(writer.HoldUntilFailureLands(other)).IsFalse();
    await Assert.That(writer.IsInFlight(other)).IsFalse();
  }

  [Test]
  public async Task AWriterThatTracksNoRows_HoldsNoneAsync() {
    IInboxChannelWriter writer = new Untracked();

    await Assert.That(writer.HoldUntilFailureLands((Guid)TrackedGuid.New())).IsFalse();
    await Assert.That(() => writer.ReleaseLandedFailure((Guid)TrackedGuid.New())).ThrowsNothing();
  }

  private sealed class Untracked : IInboxChannelWriter {
    public System.Threading.Channels.ChannelReader<InboxWork> Reader => throw new NotSupportedException();
    public ValueTask WriteAsync(InboxWork work, CancellationToken ct = default) => throw new NotSupportedException();
    public bool TryWrite(InboxWork work) => throw new NotSupportedException();
    public bool IsInFlight(Guid messageId) => throw new NotSupportedException();
    public void RemoveInFlight(Guid messageId) => throw new NotSupportedException();
    public bool ShouldRenewLease(Guid messageId) => throw new NotSupportedException();
    public void Complete() => throw new NotSupportedException();
    public event Action? OnNewInboxWorkAvailable { add { } remove { } }
    public void SignalNewInboxWorkAvailable() => throw new NotSupportedException();
  }
}
