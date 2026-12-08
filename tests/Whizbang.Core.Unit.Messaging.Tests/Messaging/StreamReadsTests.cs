// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The unit of work carries the stream version it read (#2659): the open work's first event on a stream it read names
/// that version, whether the event was held before the read, emitted after it, or returned and cascaded once the body
/// ends, so the store appends the work only if the stream has not moved. Nothing for the receptor to remember.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamReads.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/DispatchOutboxCollector.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/StreamVersionExpectation.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency#how-the-version-travels</docs>
public class StreamReadsTests {
  private static readonly Guid _stream = TrackedGuid.New().Value;

  [Test]
  public async Task Current_OutsideAHandling_IsNullAsync() {
    await Assert.That(StreamReads.Current).IsNull();
  }

  [Test]
  public async Task Begin_OpensReads_AndDisposingClosesThemAsync() {
    using (StreamReads.Begin()) {
      await Assert.That(StreamReads.Current).IsNotNull();
    }

    await Assert.That(StreamReads.Current).IsNull();
  }

  [Test]
  public async Task Begin_InsideOpenReads_JoinsThem_AndLeavesThemOpenWhenDisposedAsync() {
    using var outer = StreamReads.Begin();
    var open = StreamReads.Current;

    using (StreamReads.Begin()) {
      await Assert.That(StreamReads.Current).IsSameReferenceAs(open);
    }

    await Assert.That(StreamReads.Current).IsSameReferenceAs(open)
      .Because("a receptor invoked locally from inside another is part of the same open work");
  }

  [Test]
  public async Task Stamp_TheFirstEventOnAStreamTheWorkRead_NamesTheVersionReadAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);

    var stamped = StreamReads.Current.Stamp(_event(_stream));

    await Assert.That(stamped.ExpectedStreamVersion).IsEqualTo(4L);
  }

  [Test]
  public async Task Stamp_TheWorksLaterEventsOnTheStream_NameNoVersion_TheyFollowTheCheckedOneAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);

    _ = StreamReads.Current.Stamp(_event(_stream));
    var later = StreamReads.Current.Stamp(_event(_stream));

    await Assert.That(later.ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Stamp_AnEventOfAnotherStream_ACommand_OrAStreamlessEvent_IsLeftAsItIsAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    var other = _event(TrackedGuid.New().Value);
    var command = _event(_stream) with { IsEvent = false };
    var streamless = _event(_stream) with { StreamId = null };

    await Assert.That(StreamReads.Current.Stamp(other)).IsSameReferenceAs(other);
    await Assert.That(StreamReads.Current.Stamp(command)).IsSameReferenceAs(command);
    await Assert.That(StreamReads.Current.Stamp(streamless)).IsSameReferenceAs(streamless);
    await Assert.That(StreamReads.Current.Stamp(_event(_stream)).ExpectedStreamVersion).IsEqualTo(4L)
      .Because("none of them used up the read");
  }

  [Test]
  public async Task Stamp_AStreamTheWorkNeverRead_IsLeftAsItIsAsync() {
    using var reads = StreamReads.Begin();
    var message = _event(_stream);

    await Assert.That(StreamReads.Current!.Stamp(message)).IsSameReferenceAs(message);
  }

  [Test]
  public async Task Stamp_AnEventAlreadyNamingAVersion_KeepsIt_AndChecksTheStreamAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    var named = _event(_stream) with { ExpectedStreamVersion = 9 };

    var kept = StreamReads.Current.Stamp(named);
    var later = StreamReads.Current.Stamp(_event(_stream));

    await Assert.That(kept).IsSameReferenceAs(named);
    await Assert.That(later.ExpectedStreamVersion).IsNull()
      .Because("the stream's first event in the work is already checked; a second check would count it as a move");
  }

  [Test]
  public async Task Observe_TheFirstReadOfTheOpenWorkWins_OverALaterReadAsync() {
    using var reads = StreamReads.Begin();

    StreamReads.Current!.Observe(_stream, 4);
    StreamReads.Current.Observe(_stream, 7);

    await Assert.That(StreamReads.Current.Stamp(_event(_stream)).ExpectedStreamVersion).IsEqualTo(4L);
  }

  [Test]
  public async Task Observe_AfterTheStreamWasChecked_RecordsNothingAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    _ = StreamReads.Current.Stamp(_event(_stream));

    StreamReads.Current.Observe(_stream, 5);

    await Assert.That(StreamReads.Current.Stamp(_event(_stream)).ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Observe_AfterTheWorkHeldAnEventOnTheStream_NamesItOnThatEventAsync() {
    // A receptor that publishes and then reads its stream: the held event is the work's first on the stream.
    using var reads = StreamReads.Begin();
    using var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(_stream));
    unit.Collector.Add(_event(_stream));

    StreamReads.Current!.Observe(_stream, 4);

    await Assert.That(unit.Collector.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
    await Assert.That(unit.Collector.Collected[1].ExpectedStreamVersion).IsNull();
    await Assert.That(StreamReads.Current.Stamp(_event(_stream)).ExpectedStreamVersion).IsNull()
      .Because("the held event checks the stream; what the work returns follows it");
  }

  [Test]
  public async Task Stamped_InWorkThatOutlivedTheHandling_NamesNoVersionTheHandlingReadAsync(CancellationToken cancellationToken) {
    // #2944: work a receptor started carries the handling's reads after the handling ended; a write it makes later is
    // not the handling's first event on the stream, so it must not expect the version the handling read.
    var handlingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    var detached = Task.Run(async () => {
      await handlingEnded.Task;
      return StreamReads.Stamped(_event(_stream));
    }, CancellationToken.None);
    reads.Dispose();
    handlingEnded.SetResult();

    var stamped = await detached.WaitAsync(cancellationToken);

    await Assert.That(stamped.ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Current_InWorkThatOutlivedTheHandling_IsNoneAndBeginOpensItsOwnAsync(CancellationToken cancellationToken) {
    var handlingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var reads = StreamReads.Begin();
    var ended = StreamReads.Current;
    var detached = Task.Run(async () => {
      await handlingEnded.Task;
      var current = StreamReads.Current;
      using (StreamReads.Begin()) {
        return (Current: current, Opened: StreamReads.Current);
      }
    }, CancellationToken.None);
    reads.Dispose();
    handlingEnded.SetResult();

    var (current, opened) = await detached.WaitAsync(cancellationToken);

    await Assert.That(current).IsNull().Because("the handling is over, so nothing carries a read to an append");
    await Assert.That(opened).IsNotNull();
    await Assert.That(opened).IsNotSameReferenceAs(ended).Because("a handling in that work opens its own reads, never joins the ended ones");
  }

  [Test]
  public async Task Observe_InAUnitNestedInAReleasedOne_NamesTheOpenUnitsEventNotTheReleasedOneAsync(CancellationToken cancellationToken) {
    // #2944: the released unit's event was already written; only what the open work still holds can name the read
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var nestedOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_event(_stream));
    DispatchOutboxCollector? nestedCollector = null;
    var detached = Task.Run(async () => {
      using var reads = StreamReads.Begin();
      using var nested = DispatchOutboxCollector.BeginCollecting();
      nestedCollector = nested.Collector;
      nested.Collector.Add(_event(_stream));
      nestedOpen.SetResult();
      await released.Task;
      StreamReads.Current!.Observe(_stream, 4);
    }, CancellationToken.None);
    await nestedOpen.Task.WaitAsync(cancellationToken);
    outer.Dispose();
    released.SetResult();
    await detached.WaitAsync(cancellationToken);

    await Assert.That(outer.Collector.Collected[0].ExpectedStreamVersion).IsNull();
    await Assert.That(nestedCollector!.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
  }

  [Test]
  public async Task Observe_AnEventHeldByAnOuterUnit_IsTheOneThatNamesItAsync() {
    using var reads = StreamReads.Begin();
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_event(_stream));
    using var inner = DispatchOutboxCollector.BeginCollecting();
    inner.Collector.Add(_event(_stream));

    StreamReads.Current!.Observe(_stream, 4);

    await Assert.That(outer.Collector.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
    await Assert.That(inner.Collector.Collected[0].ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Observe_AnEventHeldOnlyByTheNestedUnit_IsTheOneThatNamesItAsync() {
    using var reads = StreamReads.Begin();
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_event(TrackedGuid.New().Value));
    using var inner = DispatchOutboxCollector.BeginCollecting();
    inner.Collector.Add(_event(_stream));

    StreamReads.Current!.Observe(_stream, 4);

    await Assert.That(inner.Collector.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
  }

  [Test]
  public async Task Observe_AHeldEventAlreadyNamingAVersion_ChecksTheStreamAndKeepsItAsync() {
    using var reads = StreamReads.Begin();
    using var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(_stream) with { ExpectedStreamVersion = 9 });

    StreamReads.Current!.Observe(_stream, 4);

    await Assert.That(unit.Collector.Collected[0].ExpectedStreamVersion).IsEqualTo(9L);
    await Assert.That(StreamReads.Current.Stamp(_event(_stream)).ExpectedStreamVersion).IsNull();
  }

  [Test]
  public async Task Add_InOpenReads_StampsTheHeldEventAsync() {
    using var reads = StreamReads.Begin();
    StreamReads.Current!.Observe(_stream, 4);
    using var unit = DispatchOutboxCollector.BeginCollecting();

    unit.Collector.Add(_event(_stream));

    await Assert.That(unit.Collector.Collected[0].ExpectedStreamVersion).IsEqualTo(4L);
  }

  [Test]
  public async Task Add_OutsideAnyReads_HoldsTheEventAsItIsAsync() {
    using var unit = DispatchOutboxCollector.BeginCollecting();
    var message = _event(_stream);

    unit.Collector.Add(message);

    await Assert.That(unit.Collector.Collected[0]).IsSameReferenceAs(message);
  }

  [Test]
  public async Task TryNameVersionOnFirstHeldEvent_WithNothingHeldOnTheStream_IsFalseAsync() {
    using var unit = DispatchOutboxCollector.BeginCollecting();
    unit.Collector.Add(_event(TrackedGuid.New().Value));
    unit.Collector.Add(_event(_stream) with { IsEvent = false });
    unit.Collector.Add(_event(_stream) with { StreamId = null });

    await Assert.That(unit.Collector.TryNameVersionOnFirstHeldEvent(_stream, 4)).IsFalse();
  }

  [Test]
  public async Task Expect_RecordsTheVersionOnTheOpenWorkAsync() {
    using var reads = StreamReads.Begin();

    StreamVersionExpectation.Expect(_stream, 0);

    await Assert.That(StreamReads.Current!.Stamp(_event(_stream)).ExpectedStreamVersion).IsEqualTo(0L)
      .Because("version 0 is a stream with no events: the append creates it, or is refused when someone else did");
  }

  [Test]
  public async Task Expect_WithNoUnitOfWorkOpen_RefusesAsync() {
    var refused = await Assert.That(() => StreamVersionExpectation.Expect(_stream, 3)).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("unit of work");
  }

  [Test]
  public async Task Expect_ANegativeVersion_RefusesAsync() {
    using var reads = StreamReads.Begin();

    await Assert.That(() => StreamVersionExpectation.Expect(_stream, -1)).Throws<ArgumentOutOfRangeException>();
  }

  private static OutboxMessage _event(Guid streamId) => new() {
    MessageId = (Guid)TrackedGuid.New(),
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.E, TestApp]], Whizbang.Core",
    MessageType = "TestApp.E, TestApp",
    StreamId = streamId,
    IsEvent = true,
  };
}
