// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A drain pair completes only its own perspective's rows of the events it handled. The pairs of a drain lap are formed
/// from every perspective that applies the fetched events, and they run in parallel, so a pair that completed every row
/// of an event completed another perspective's row too: a flagged rewind's trigger row was completed by a pair that
/// applied the event live, before the rewind it waits on ran, and a row of a perspective whose own pair then failed was
/// completed without being applied.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveWorker.cs</code-under-test>
public class PerspectiveWorkerDrainCompletionWorkIdsTests {
  private const string MINE = "Orders+Projection";
  private const string OTHER = "Invoices+Projection";

  private sealed record Probe(string Data) : IEvent;

  private static StreamEventData _row(Guid streamId, Guid eventId, string? perspective) => new() {
    StreamId = streamId,
    EventId = eventId,
    EventType = "Probe.Event, Probe",
    EventData = "{}",
    EventWorkId = Guid.CreateVersion7(),
    PerspectiveName = perspective,
  };

  private static MessageEnvelope<IEvent> _envelope(Guid eventId) => new() {
    MessageId = new MessageId(eventId),
    Payload = new Probe("p"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  [Test]
  public async Task CompletionWorkIds_AreThePairsOwnRowsOfItsEvents_AndARowThatNamesNoPerspectiveAsync() {
    var stream = Guid.CreateVersion7();
    var (handled, notHandled) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var mine = _row(stream, handled, MINE);
    var others = _row(stream, handled, OTHER);
    var unnamed = _row(stream, handled, null);
    var mineNotHandled = _row(stream, notHandled, MINE);
    var rawByEventId = new[] { mine, others, unnamed, mineNotHandled }.ToLookup(r => r.EventId);

    var completed = PerspectiveWorker.DrainCompletionWorkIds(MINE, [_envelope(handled)], rawByEventId);

    await Assert.That(completed).IsEquivalentTo([mine.EventWorkId, unnamed.EventWorkId])
      .Because("another perspective's row of the same event is that perspective's pair's to complete");
  }

  [Test]
  public async Task CompletionWorkIds_OfAPairWithNoRowOfItsOwn_AreNoneAsync() {
    var stream = Guid.CreateVersion7();
    var handled = Guid.CreateVersion7();
    var rawByEventId = new[] { _row(stream, handled, OTHER) }.ToLookup(r => r.EventId);

    var completed = PerspectiveWorker.DrainCompletionWorkIds(MINE, [_envelope(handled)], rawByEventId);

    await Assert.That(completed).IsEmpty()
      .Because("a perspective that applies the event but holds no row for it completes nothing");
  }
}
