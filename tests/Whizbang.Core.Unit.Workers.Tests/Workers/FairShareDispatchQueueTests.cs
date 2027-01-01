// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

#pragma warning disable CA1707, IDE1006

/// <summary>
/// #3007 (defect B): the inbox dispatch's slots are shared by two classes, fresh work and re-taken work (a row claimed
/// again after its lease lapsed or its attempt failed). While both have work each is guaranteed its minimum share of the
/// slots; when one is idle the other uses them, except that re-taken work never takes the slots reserved for fresh work, so
/// a fresh row never waits behind a slow re-taken one. A stream's rows run one at a time, in the order they arrived.
/// </summary>
/// <docs>fundamentals/work-coordinator/inbox-dispatch#fresh-and-re-taken-work</docs>
public class FairShareDispatchQueueTests {
  private sealed record Row(string Name, Guid Stream, bool Retaken);

  private static FairShareDispatchQueue<Row> _queue(int slots, double share = 0.25) =>
    new(slots, share, r => r.Stream, r => r.Retaken);

  private static Row _fresh(string name, Guid? stream = null) => new(name, stream ?? Guid.NewGuid(), false);
  private static Row _retaken(string name, Guid? stream = null) => new(name, stream ?? Guid.NewGuid(), true);

  private static List<Row> _takeAll(FairShareDispatchQueue<Row> queue) {
    var taken = new List<Row>();
    while (queue.TryTake(out var row)) {
      taken.Add(row);
    }
    return taken;
  }

  [Test]
  public async Task ReTakenWorkIdle_FreshWorkUsesEverySlotAsync() {
    var queue = _queue(slots: 4);
    for (var i = 0; i < 6; i++) {
      queue.Enqueue(_fresh($"f{i}"));
    }

    var taken = _takeAll(queue);

    await Assert.That(taken.Select(r => r.Name)).IsEquivalentTo(["f0", "f1", "f2", "f3"])
      .Because("with no re-taken work waiting, fresh work may use the whole bound, in arrival order");
    await Assert.That(queue.Running).IsEqualTo(4);
  }

  [Test]
  public async Task FreshWorkIdle_ReTakenWorkUsesEverySlotButTheFreshReserveAsync() {
    var queue = _queue(slots: 8);
    for (var i = 0; i < 10; i++) {
      queue.Enqueue(_retaken($"h{i}"));
    }

    var taken = _takeAll(queue);

    await Assert.That(queue.Reserved).IsEqualTo(2).Because("a quarter of eight slots");
    await Assert.That(taken.Count).IsEqualTo(6)
      .Because("re-taken work uses every slot but the two reserved for fresh work, so a fresh row arriving next is never "
        + "behind a slow re-taken one");
  }

  [Test]
  public async Task AFreshRowArrivingWhileReTakenWorkHoldsItsCap_TakesAReservedSlotAtOnceAsync() {
    var queue = _queue(slots: 4);
    for (var i = 0; i < 5; i++) {
      queue.Enqueue(_retaken($"h{i}"));
    }
    _ = _takeAll(queue);
    queue.Enqueue(_fresh("command"));

    var tookFresh = queue.TryTake(out var row);

    await Assert.That(tookFresh).IsTrue().Because("the reserved slot is free whatever the re-taken rows are doing");
    await Assert.That(row!.Name).IsEqualTo("command");
  }

  [Test]
  public async Task BothBusy_EachClassGetsAtLeastItsMinimum_TheRestInArrivalOrderAsync() {
    var queue = _queue(slots: 8);
    for (var i = 0; i < 10; i++) {
      queue.Enqueue(_fresh($"f{i}"));
    }
    for (var i = 0; i < 10; i++) {
      queue.Enqueue(_retaken($"h{i}"));
    }

    var taken = _takeAll(queue);

    await Assert.That(taken.Count(r => r.Retaken)).IsEqualTo(2)
      .Because("re-taken work gets its minimum (a quarter of eight) even though every fresh row arrived first");
    await Assert.That(taken.Count(r => !r.Retaken)).IsEqualTo(6)
      .Because("beyond the minimums the slots go in arrival order, and the fresh rows arrived first");
  }

  [Test]
  public async Task BothBusy_OlderReTakenWork_StillLeavesFreshWorkItsMinimumAsync() {
    var queue = _queue(slots: 8);
    for (var i = 0; i < 10; i++) {
      queue.Enqueue(_retaken($"h{i}"));
    }
    for (var i = 0; i < 10; i++) {
      queue.Enqueue(_fresh($"f{i}"));
    }

    var taken = _takeAll(queue);

    await Assert.That(taken.Count(r => !r.Retaken)).IsEqualTo(2).Because("fresh work keeps its reserved quarter");
    await Assert.That(taken.Count(r => r.Retaken)).IsEqualTo(6).Because("the older re-taken rows take the rest, up to their cap");
  }

  [Test]
  public async Task AFreedSlot_GoesToTheClassBelowItsMinimumAsync() {
    var queue = _queue(slots: 4);
    for (var i = 0; i < 4; i++) {
      queue.Enqueue(_fresh($"f{i}"));
    }
    var running = _takeAll(queue);
    queue.Enqueue(_fresh("f-late"));
    queue.Enqueue(_retaken("h0"));

    queue.Complete(running[0]);
    var took = queue.TryTake(out var next);

    await Assert.That(took).IsTrue();
    await Assert.That(next!.Name).IsEqualTo("h0")
      .Because("re-taken work holds none of the slots and is below its minimum, so it takes the first one freed, ahead of "
        + "the fresh row that arrived before it");
  }

  [Test]
  public async Task AStreamsRows_RunOneAtATime_InArrivalOrderAsync() {
    var queue = _queue(slots: 4);
    var stream = Guid.NewGuid();
    queue.Enqueue(_fresh("a1", stream));

    var first = _takeAll(queue);
    queue.Enqueue(_fresh("a2", stream));
    var whileRunning = _takeAll(queue);
    queue.Complete(first[0]);
    var second = _takeAll(queue);

    await Assert.That(first.Select(r => r.Name)).IsEquivalentTo(["a1"]);
    await Assert.That(whileRunning).IsEmpty()
      .Because("a stream's second row waits while its first runs, however many slots are free");
    await Assert.That(second.Select(r => r.Name)).IsEquivalentTo(["a2"]);
  }

  [Test]
  public async Task AStream_IsClassedByTheRowItRunsNext_EachTimeItsTurnComesAsync() {
    var queue = _queue(slots: 8);
    var stream = Guid.NewGuid();
    queue.Enqueue(_fresh("a1", stream));
    queue.Enqueue(_retaken("a2", stream));

    var a1 = _takeAll(queue).Single();
    var freshWhileA1Runs = queue.RunningRetaken;
    queue.Complete(a1);
    var a2 = _takeAll(queue).Single();

    await Assert.That(freshWhileA1Runs).IsEqualTo(0);
    await Assert.That(a2.Name).IsEqualTo("a2");
    await Assert.That(queue.RunningRetaken).IsEqualTo(1)
      .Because("a stream that is always busy must not keep its first row's class: its re-taken rows would then run as "
        + "fresh work and could fill the slots reserved for it");
  }

  [Test]
  public async Task AStreamWithNothingLeft_IsClassifiedAfreshByItsNextRowAsync() {
    var queue = _queue(slots: 8);
    var stream = Guid.NewGuid();
    queue.Enqueue(_fresh("a1", stream));
    queue.Complete(_takeAll(queue).Single());

    queue.Enqueue(_retaken("a2", stream));
    _ = _takeAll(queue);

    await Assert.That(queue.RunningRetaken).IsEqualTo(1);
    await Assert.That(queue.HasQueued).IsFalse();
  }

  [Test]
  public async Task ACompletedStreamsNextRow_KeepsItsArrivalPlaceAmongOtherStreamsAsync() {
    var queue = _queue(slots: 1);
    var a = Guid.NewGuid();
    queue.Enqueue(_fresh("a1", a));
    queue.Enqueue(_fresh("b1"));
    queue.Enqueue(_fresh("a2", a));

    var order = new List<string>();
    while (queue.TryTake(out var row)) {
      order.Add(row.Name);
      queue.Complete(row);
    }

    await Assert.That(order).IsEquivalentTo(["a1", "b1", "a2"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("rows are dispatched in the order they arrived, across streams as within one");
  }

  [Test]
  public async Task OneSlot_ReservesNothing_AndReTakenWorkMayUseItAsync() {
    var queue = _queue(slots: 1);
    queue.Enqueue(_retaken("h0"));

    var took = queue.TryTake(out var row);

    await Assert.That(queue.Reserved).IsEqualTo(0).Because("one consumer cannot be split between two classes");
    await Assert.That(took).IsTrue();
    await Assert.That(row!.Name).IsEqualTo("h0");
  }

  [Test]
  public async Task AnEmptyQueue_TakesNothing_AndHasNothingQueuedAsync() {
    var queue = _queue(slots: 2);

    await Assert.That(queue.TryTake(out _)).IsFalse();
    await Assert.That(queue.HasQueued).IsFalse();
  }

  [Test]
  public async Task Next_TakesARowThatMayRun_OtherwiseWaits_WhileTheInputIsOpenAsync() {
    var queue = _queue(slots: 1);
    queue.Enqueue(_fresh("a1"));

    var first = queue.Next(out var row);
    var second = queue.Next(out var none);

    await Assert.That(first).IsEqualTo(DispatchStep.Take);
    await Assert.That(row!.Name).IsEqualTo("a1");
    await Assert.That(second).IsEqualTo(DispatchStep.Wait).Because("nothing is queued, but more may arrive");
    await Assert.That(none).IsNull();
  }

  [Test]
  public async Task Next_AfterTheInputEnds_WaitsForARowStillQueued_ThenFinishesAsync() {
    var queue = _queue(slots: 2);
    var stream = Guid.NewGuid();
    queue.Enqueue(_fresh("a1", stream));
    queue.Enqueue(_fresh("a2", stream));
    queue.EndInput();

    _ = queue.Next(out var a1);
    var blocked = queue.Next(out _);
    queue.Complete(a1!);
    _ = queue.Next(out var a2);
    var drained = queue.Next(out _);

    await Assert.That(blocked).IsEqualTo(DispatchStep.Wait)
      .Because("a2 is still queued behind a1, which is running: the consumer waits for it, it does not stop");
    await Assert.That(a2!.Name).IsEqualTo("a2");
    await Assert.That(drained).IsEqualTo(DispatchStep.Finished)
      .Because("the input has ended and nothing is left queued, so no row can come for this consumer");
  }

  [Test]
  [Arguments(0, 0.25)]
  [Arguments(2, 0.0)]
  [Arguments(2, 0.51)]
  public async Task AnInvalidBoundOrShare_IsRefusedAsync(int slots, double share) {
    await Assert.That(() => new FairShareDispatchQueue<Row>(slots, share, r => r.Stream, r => r.Retaken))
      .Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task NullSelectors_AreRefusedAsync() {
    await Assert.That(() => new FairShareDispatchQueue<Row>(2, 0.25, null!, r => r.Retaken)).Throws<ArgumentNullException>();
    await Assert.That(() => new FairShareDispatchQueue<Row>(2, 0.25, r => r.Stream, null!)).Throws<ArgumentNullException>();
  }
}
