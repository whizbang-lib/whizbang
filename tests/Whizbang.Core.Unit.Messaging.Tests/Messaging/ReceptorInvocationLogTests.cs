// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2769 / #2771: one envelope's invocation list is created, read, appended and copied from more than one flow of
/// control, because a Detached lifecycle stage runs its receptors on a task of its own while the pipeline goes on
/// against the same envelope. <see cref="ReceptorInvocationLog"/> owns every one of those accesses.
/// </summary>
/// <remarks>
/// Each interleaving is forced in one flow of control. Creation takes the list's factory, so a test can create the
/// list again from inside it: the second writer then wins by construction. Every other access runs
/// <see cref="ReceptorInvocationLog.WhileHeld"/> at the moment it touches the list, so a test asserts that the list's
/// lock is held right then, which is what keeps a concurrent append from exposing a counted but unwritten slot.
/// </remarks>
/// <docs>fundamentals/receptors/exactly-once-firing</docs>
[NotInParallel(nameof(ReceptorInvocationLog))]
public class ReceptorInvocationLogTests {
  private sealed record TestMessage(string Value) : IMessage;

  private sealed class Slot {
    public List<ReceptorInvocationRecord>? List;
  }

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

  /// <summary>Runs <paramref name="act"/> with a hook that records whether each list it was handed was held.</summary>
  private static async Task<List<bool>> _heldStatesDuringAsync(Func<Task> act) {
    var held = new List<bool>();
    ReceptorInvocationLog.WhileHeld = list => held.Add(Monitor.IsEntered(list));
    try {
      await act();
    } finally {
      ReceptorInvocationLog.WhileHeld = null;
    }
    return held;
  }

  [Test]
  public async Task ObserveWhileHeld_WhenAnInnerObservationEnds_PutsBackTheOuterOneAsync() {
    // Ending an observation restores the hook that was in place, so a nested observation never leaves its outer one
    // blind, and the last one to end leaves no hook behind.
    var outer = new List<string>();
    var inner = new List<string>();
    var list = new List<ReceptorInvocationRecord>();

    using (ReceptorInvocationLog.ObserveWhileHeld(_ => outer.Add("outer"))) {
      using (ReceptorInvocationLog.ObserveWhileHeld(_ => inner.Add("inner"))) {
        ReceptorInvocationLog.Append(list, _record("A"));
      }
      ReceptorInvocationLog.Append(list, _record("B"));
    }
    ReceptorInvocationLog.Append(list, _record("C"));

    await Assert.That(inner).IsEquivalentTo(["inner"])
      .Because("the inner observation sees only the append made while it was in place");
    await Assert.That(outer).IsEquivalentTo(["outer"])
      .Because("ending the inner observation must put back the outer one, and ending the outer one must leave none");
  }

  [Test]
  public async Task GetOrCreate_WhenAnotherWriterCreatesTheListFirst_ReturnsThatListAsync() {
    // Two first records at once: both writers see no list and both create one. The second writer to publish must take
    // the first writer's list, or the first writer's record goes into a list nothing holds any more.
    var slot = new Slot();
    var record = _record("DetachedReceptor");
    List<ReceptorInvocationRecord>? firstWritersList = null;

    var secondWritersList = ReceptorInvocationLog.GetOrCreate(ref slot.List, () => {
      firstWritersList = ReceptorInvocationLog.GetOrCreate(ref slot.List, static () => []);
      firstWritersList.Add(record);
      return [];
    });

    await Assert.That(secondWritersList).IsSameReferenceAs(firstWritersList)
      .Because("the writer that lost the race to publish must use the list that won, not overwrite it");
    await Assert.That(slot.List).IsSameReferenceAs(firstWritersList);
    await Assert.That(slot.List).Contains(record)
      .Because("a record appended to the list that won is the envelope's record, never lost");
  }

  [Test]
  public async Task GetOrCreate_ReturnsTheListAlreadyThere_AndCreatesOneOnlyWhenThereIsNoneAsync() {
    var slot = new Slot();
    var created = ReceptorInvocationLog.GetOrCreate(ref slot.List, static () => []);
    var again = ReceptorInvocationLog.GetOrCreate(ref slot.List, static () => throw new InvalidOperationException("must not create"));

    await Assert.That(slot.List).IsSameReferenceAs(created);
    await Assert.That(again).IsSameReferenceAs(created);
  }

  [Test]
  public async Task Envelope_GetOrCreateReceptorInvocations_KeepsOneListAsync() {
    var envelope = _newEnvelope();
    var first = envelope.GetOrCreateReceptorInvocations();

    await Assert.That(envelope.GetOrCreateReceptorInvocations()).IsSameReferenceAs(first);
    await Assert.That(envelope.ReceptorInvocations).IsSameReferenceAs(first);
  }

  [Test]
  public async Task Snapshot_CopiesTheListWhileHoldingItAsync() {
    var list = new List<ReceptorInvocationRecord> { _record("A") };
    List<ReceptorInvocationRecord>? copy = null;

    var held = await _heldStatesDuringAsync(() => {
      copy = ReceptorInvocationLog.Snapshot(list);
      return Task.CompletedTask;
    });

    await Assert.That(held).IsEquivalentTo([true])
      .Because("a copy taken while another flow appends can copy a counted slot whose record is not yet written");
    await Assert.That(copy).IsNotSameReferenceAs(list);
    await Assert.That(copy).IsEquivalentTo(list);
  }

  [Test]
  public async Task Snapshot_OfNoList_IsNoListAsync() {
    await Assert.That(ReceptorInvocationLog.Snapshot(null)).IsNull();
  }

  [Test]
  public async Task DedupStore_ReadsAndAppendsOnlyWhileHoldingTheListAsync() {
    // Replaces the thread-state spin of the #2769 component tests: the hook runs where the store touches the list.
    var store = new EnvelopeReceptorDedupStore();
    var envelope = _newEnvelope();
    var record = _record("PostAllPerspectivesReceptor");
    ReceptorInvocationRecord? seen = null;

    var held = await _heldStatesDuringAsync(async () => {
      await store.RecordInvocationAsync(envelope, record, CancellationToken.None);
      seen = await store.TryGetPriorInvocationAsync(envelope, record.ReceptorId, CancellationToken.None);
    });

    await Assert.That(held).IsEquivalentTo([true, true])
      .Because("an unsynchronized walk read a null record while a Detached stage appended, and failed the stage (#2769)");
    await Assert.That(seen).IsSameReferenceAs(record);
  }
}
