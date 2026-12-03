// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2769: one envelope's invocation list is read and appended from more than one flow of control,
/// because a Detached lifecycle stage runs its receptors on a task of its own while the pipeline goes
/// on to the next stage against the same envelope. <see cref="List{T}.Add"/> counts a slot before it
/// writes it, so an unsynchronized reader saw a null record and failed the Detached stage. The store
/// therefore reads and appends only while it holds the list.
/// </summary>
/// <remarks>
/// Each test holds the list on a thread of its own, in the state a concurrent append or read leaves it,
/// and lets the store's call go only once that call has either finished or is waiting for the list. The
/// wait spins on the calling thread's state, the exact transition being asserted, never on a clock.
/// </remarks>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
public class EnvelopeReceptorDedupStoreConcurrencyTests {
  private sealed record TestMessage(string Value) : IMessage;

  private static MessageEnvelope<TestMessage> _newEnvelope() => new() {
    MessageId = MessageId.From(TrackedGuid.New()),
    Payload = new TestMessage("test"),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
  };

  private static ReceptorInvocationRecord _record(string receptorId) => new() {
    ReceptorId = receptorId,
    Stage = LifecycleStage.PostAllPerspectivesInline,
    CompletedAt = DateTimeOffset.UnixEpoch,
    Duration = TimeSpan.Zero,
    ServiceName = "test-service"
  };

  /// <summary>Returns once <paramref name="thread"/> has finished or is blocked, waiting for a lock.</summary>
  private static void _waitUntilFinishedOrBlocked(Thread thread) {
    var spin = new SpinWait();
    while ((thread.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) == 0) {
      spin.SpinOnce(sleep1Threshold: -1);
    }
  }

  [Test]
  public async Task TryGetPriorInvocation_WhileAnAppendIsWritingItsSlot_WaitsForTheRecordAsync() {
    var store = new EnvelopeReceptorDedupStore();
    var envelope = _newEnvelope();
    var list = envelope.GetOrCreateReceptorInvocations();
    var record = _record("PostAllPerspectivesReceptor");
    using var slotCounted = new ManualResetEventSlim();
    using var writeSlot = new ManualResetEventSlim();

    // An append in progress: the slot is counted, its record not yet written.
    var appender = new Thread(() => {
      lock (list) {
        list.Add(null!);
        slotCounted.Set();
        writeSlot.Wait();
        list[0] = record;
      }
    });
    appender.Start();
    slotCounted.Wait();

    ReceptorInvocationRecord? seen = null;
    Exception? failure = null;
    var reader = new Thread(() => {
      try {
        seen = store.TryGetPriorInvocationAsync(envelope, record.ReceptorId, CancellationToken.None).AsTask().Result;
      } catch (Exception ex) {
        failure = ex;
      }
    });
    reader.Start();
    _waitUntilFinishedOrBlocked(reader);
    writeSlot.Set();
    reader.Join();
    appender.Join();

    await Assert.That(failure).IsNull()
      .Because("a reader that walks the list while an append is writing its slot reads a null record and fails the stage");
    await Assert.That(seen).IsSameReferenceAs(record)
      .Because("the reader waits for the append, so it sees the record the append wrote");
  }

  [Test]
  public async Task RecordInvocation_WhileAReaderIsWalkingTheList_WaitsForTheReaderAsync() {
    var store = new EnvelopeReceptorDedupStore();
    var envelope = _newEnvelope();
    var list = envelope.GetOrCreateReceptorInvocations();
    using var readerHolds = new ManualResetEventSlim();
    using var readerDone = new ManualResetEventSlim();
    var countWhileReading = -1;

    // A walk in progress: the reader holds the list and must see it unchanged until it lets go.
    var walker = new Thread(() => {
      lock (list) {
        readerHolds.Set();
        readerDone.Wait();
        countWhileReading = list.Count;
      }
    });
    walker.Start();
    readerHolds.Wait();

    var appender = new Thread(() =>
      store.RecordInvocationAsync(envelope, _record("PostLifecycleReceptor"), CancellationToken.None).AsTask().Wait());
    appender.Start();
    _waitUntilFinishedOrBlocked(appender);
    readerDone.Set();
    appender.Join();
    walker.Join();

    await Assert.That(countWhileReading).IsEqualTo(0)
      .Because("an append that does not wait for a reader can grow or reallocate the list under its walk");
    await Assert.That(list.Count).IsEqualTo(1)
      .Because("the append completes once the reader lets go");
  }
}
