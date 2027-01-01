// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The runner's fold on read (#2640): a stream's model as of every committed event, read from the stored row and its
/// last-applied position, the stream's later events and the caller's pending events, folded in memory and never written.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
public class RunnerBaseStreamFoldTests {
  // The fold is an explicit interface implementation, reachable only through the interface the generated read takes.
#pragma warning disable CA1859 // Use concrete types when possible for improved performance
  private static IPerspectiveStreamFold<RbModel> _fold(RbHarness harness) => harness.Runner;
#pragma warning restore CA1859

  [Test]
  public async Task EventTypes_AreTheTypesThePerspectiveFoldsAsync() {
    var harness = new RbHarness();

    await Assert.That(_fold(harness).EventTypes).IsEquivalentTo([typeof(RbMarked), typeof(RbOther), typeof(RbScoped)]);
  }

  [Test]
  public async Task FoldAsync_OfAStreamWithNoRowAndNoEvents_IsNullAsync() {
    var harness = new RbHarness();

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull();
  }

  [Test]
  public async Task FoldAsync_OfAStreamWithNoRow_FoldsEveryEventOfTheStreamAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("ab");
    await Assert.That(model.Id).IsEqualTo(harness.StreamId);
  }

  [Test]
  public async Task FoldAsync_FoldsTheEventsAfterTheRowsPosition_OntoTheStoredRowAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));
    _ = harness.Add(harness.Marked("c"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value, first.LocalCommitSequence);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("Abc")
      .Because("the stored row already holds the first event; only the two after its position are folded onto it");
  }

  [Test]
  public async Task FoldAsync_OfARowAtTheStreamsTip_IsTheStoredRowAsync() {
    var harness = new RbHarness();
    var only = harness.Add(harness.Marked("a"));
    var stored = new RbModel { Id = harness.StreamId, Marks = "stored" };
    harness.Rows.Seed(harness.StreamId, stored, only.MessageId.Value, only.LocalCommitSequence);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsSameReferenceAs(stored);
  }

  [Test]
  public async Task FoldAsync_SkipsAnEventTheRowsCommitSequenceAlreadyCoversAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    // The row was written at the second event's commit sequence but records the first event's id: a read after that id
    // returns the second event, which the commit sequence shows is already in the row.
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "AB" }, first.MessageId.Value, second.LocalCommitSequence);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("AB");
  }

  [Test]
  public async Task FoldAsync_OfARowWithNoRecordedPosition_ReFoldsTheWholeStreamFromEmptyAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, stampEventId: null);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("ab")
      .Because("a row that records no position cannot say which events it holds, so the stream is folded from its start");
  }

  [Test]
  public async Task FoldAsync_FoldsThePendingEventsAfterTheCommittedOnesAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    var pending = new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked("p"));

    var model = await _fold(harness).FoldAsync(harness.StreamId, [pending]);

    await Assert.That(model!.Marks).IsEqualTo("ap");
  }

  [Test]
  public async Task FoldAsync_APendingEventAlreadyCommitted_IsFoldedOnceAsync() {
    var harness = new RbHarness();
    var committed = harness.Add(harness.Marked("a"));
    var pending = new PendingStreamEvent(committed.MessageId.Value, committed.Payload);

    var model = await _fold(harness).FoldAsync(harness.StreamId, [pending]);

    await Assert.That(model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_APendingEventOfATypeThePerspectiveDoesNotFold_IsIgnoredAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    var pending = new PendingStreamEvent(TrackedGuid.New().Value, new RbIgnored { StreamId = harness.StreamId });

    var model = await _fold(harness).FoldAsync(harness.StreamId, [pending]);

    await Assert.That(model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_TheFirstPendingEventOfAnEmptyStream_IsFoldedAsTheStreamsFirstAsync() {
    var harness = new RbHarness();
    var firsts = new List<bool>();
    harness.Runner.Apply = (model, @event) => {
      firsts.Add(ApplyContext.Current.IsFirstEventInStream);
      return (model! with { Marks = model.Marks + "x" }, ModelAction.None);
    };

    _ = await _fold(harness).FoldAsync(harness.StreamId, [
      new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked()),
      new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked()),
    ]);

    await Assert.That(firsts).IsEquivalentTo([true, false]);
  }

  [Test]
  public async Task FoldAsync_APendingEventAfterCommittedOnes_IsNotTheStreamsFirstAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    var firsts = new List<bool>();
    harness.Runner.Apply = (model, @event) => {
      firsts.Add(ApplyContext.Current.IsFirstEventInStream);
      return (model! with { Marks = model.Marks + "x" }, ModelAction.None);
    };

    _ = await _fold(harness).FoldAsync(harness.StreamId, [new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked())]);

    await Assert.That(firsts).IsEquivalentTo([true, false])
      .Because("the committed event is the stream's first, so the pending one after it is not");
  }

  [Test]
  public async Task FoldAsync_WritesNothingAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));

    _ = await _fold(harness).FoldAsync(harness.StreamId, [new PendingStreamEvent(TrackedGuid.New().Value, harness.Marked("p"))]);

    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
    await Assert.That(harness.Rows.Has(harness.StreamId)).IsFalse();
    await Assert.That(harness.Rows.Purged).IsEmpty();
  }

  [Test]
  public async Task FoldAsync_AnApplyThatThrows_ThrowsATransientReadErrorNamingTheStreamAsync() {
    var harness = new RbHarness();
    var failing = harness.Add(harness.Marked("a"));
    var cause = new InvalidOperationException("apply failed");
    harness.Runner.Apply = (_, _) => throw cause;

    var thrown = await Assert.ThrowsAsync<StreamModelReadException>(() => _fold(harness).FoldAsync(harness.StreamId, []));

    await Assert.That(thrown!.InnerException).IsSameReferenceAs(cause);
    await Assert.That(thrown.StreamId).IsEqualTo(harness.StreamId);
    await Assert.That(thrown.EventId).IsEqualTo(failing.MessageId.Value);
    await Assert.That(thrown.ModelType).IsEqualTo(typeof(RbModel));
    await Assert.That(thrown.Message).Contains(harness.StreamId.ToString());
  }

  [Test]
  public async Task FoldAsync_AnApplyCanceled_PropagatesTheCancellationAsIsAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    harness.Runner.Apply = (_, _) => throw new OperationCanceledException();

    await Assert.ThrowsAsync<OperationCanceledException>(() => _fold(harness).FoldAsync(harness.StreamId, []));
  }

  [Test]
  public async Task FoldAsync_AnApplyReturningNoModelOnANewStream_IsNullAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull();
  }

  [Test]
  public async Task FoldAsync_ASoftDeleteOfAStoredRow_ReadsNoModel_ForTheRecordIsDeletedAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("d"));
    var stored = new RbModel { Id = harness.StreamId, Marks = "A" };
    harness.Rows.Seed(harness.StreamId, stored, first.MessageId.Value, first.LocalCommitSequence);
    harness.Runner.Apply = (_, _) => (null, ModelAction.Delete);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull().Because("a deleted record is not the stream's live model (#3063)");
  }

  [Test]
  public async Task FoldAsync_ASoftDeleteWithNoModelOnANewStream_LeavesNoRecordAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("d"));
    _ = harness.Add(harness.Marked("e"));
    harness.Runner.Apply = (_, _) => (null, ModelAction.Delete);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull().Because("a delete with nothing to keep leaves no record, deleted or live");
  }

  [Test]
  public async Task FoldAsync_ASoftDeleteWithAModel_ReadsNoModel_ThenAnUndeleteReadsItAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("d"));
    harness.Runner.Apply = (model, @event) => @event is RbOther
      ? (null, ModelAction.Undelete)
      : (model! with { Marks = "deleted" }, ModelAction.Delete);

    var whileDeleted = await _fold(harness).FoldAsync(harness.StreamId, []);
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    var restored = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(whileDeleted).IsNull();
    await Assert.That(restored!.Marks).IsEqualTo("deleted").Because("an undelete continues from the model the record was deleted with");
  }

  [Test]
  public async Task FoldAsync_APurge_LeavesNoModel_AndSkipsTheEventsAfterItAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    _ = harness.Add(harness.Marked("b"));
    harness.Runner.Apply = (model, @event) => @event is RbOther
      ? (null, ModelAction.Purge)
      : (model! with { Marks = model.Marks + ((RbMarked)@event).Mark }, ModelAction.None);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull()
      .Because("a purged stream stays purged: an event after the purge does not recreate the row");
  }

  [Test]
  public async Task FoldAsync_AResurrectAfterAPurge_RecreatesTheModelFromEmptyAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    _ = harness.Add(harness.Marked("r"));
    harness.Runner.Apply = (model, @event) => @event switch {
      RbOther => (null, ModelAction.Purge),
      RbMarked { Mark: "r" } => (model! with { Marks = model.Marks + "r" }, ModelAction.Resurrect),
      RbMarked marked => (model! with { Marks = model.Marks + marked.Mark }, ModelAction.None),
      _ => (model, ModelAction.None),
    };

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("r")
      .Because("a resurrect folds onto an empty model, as the live apply does on a purged stream");
  }

  [Test]
  public async Task FoldAsync_AResurrectWithNoModelAfterAPurge_LeavesNoModelAsync() {
    var harness = new RbHarness();
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    _ = harness.Add(harness.Marked("r"));
    harness.Runner.Apply = (_, @event) => @event is RbOther ? (null, ModelAction.Purge) : (null, ModelAction.Resurrect);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model).IsNull();
  }

  [Test]
  public async Task FoldAsync_AnApplyThatThrowsAfterAPurge_ThrowsATransientReadErrorAsync() {
    var harness = new RbHarness();
    _ = harness.Add(new RbOther { StreamId = harness.StreamId });
    _ = harness.Add(harness.Marked("a"));
    harness.Runner.Apply = (_, @event) => @event is RbOther ? (null, ModelAction.Purge) : throw new InvalidOperationException("x");

    await Assert.ThrowsAsync<StreamModelReadException>(() => _fold(harness).FoldAsync(harness.StreamId, []));
  }

  [Test]
  public async Task FoldAsync_ARowThatMovesWhileItIsRead_IsReadAgainAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value, first.LocalCommitSequence);
    var moves = 1;
    harness.Rows.OnModelRead = id => {
      if (moves-- > 0) {
        // A writer commits the second event between the read of the row's position and the read of its model.
        harness.Rows.Seed(id, new RbModel { Id = id, Marks = "AB" }, second.MessageId.Value, second.LocalCommitSequence);
      }
    };

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("AB")
      .Because("the model read with the first position would hold the second event and fold it a second time");
  }

  [Test]
  public async Task FoldAsync_ARowThatMovesUnderEveryRead_ThrowsATransientReadErrorAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value, first.LocalCommitSequence);
    harness.Rows.OnModelRead = harness.Rows.Touch;

    var thrown = await Assert.ThrowsAsync<StreamModelReadException>(() => _fold(harness).FoldAsync(harness.StreamId, []));

    await Assert.That(thrown!.InnerException).IsNull();
    await Assert.That(thrown.EventId).IsNull();
  }

  [Test]
  public async Task FoldAsync_ARowRemovedWhileItIsRead_FoldsTheStreamFromItsStartAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value, first.LocalCommitSequence);
    harness.Rows.OnModelRead = harness.Rows.Remove;

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_OverAStoreThatTracksNoVersions_ReadsTheModelAndItsMetadataAsync() {
    var harness = new RbHarness();
    harness.Rows.Versioned = false;
    var first = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "A" }, first.MessageId.Value, first.LocalCommitSequence);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("Ab");
  }

  [Test]
  public async Task FoldAsync_ARowWhoseStoreKeepsNoMetadata_ReFoldsTheWholeStreamFromEmptyAsync() {
    // A row with no metadata at all records no position, as a row whose metadata names no event does: it cannot say
    // which events it holds, so it is not folded onto.
    var harness = new RbHarness();
    harness.Rows.Versioned = false;
    harness.Rows.KeepsMetadata = false;
    var first = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, first.MessageId.Value, first.LocalCommitSequence);

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("ab");
  }

  [Test]
  public async Task FoldAsync_ARowWhosePositionIsNotAnEventId_ReFoldsTheWholeStreamFromEmptyAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, stampText: "not-an-event-id");

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("ab");
  }

  [Test]
  public async Task FoldAsync_OverAStoreThatTracksNoVersions_WithNoRow_FoldsTheStreamAsync() {
    var harness = new RbHarness();
    harness.Rows.Versioned = false;
    _ = harness.Add(harness.Marked("a"));

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_ReadsOnlyTheStreamItIsAskedForAsync() {
    var harness = new RbHarness();
    var other = TrackedGuid.New().Value;
    _ = harness.Events.Add(other, new RbMarked { StreamId = other, Mark = "z" });
    _ = harness.Add(harness.Marked("a"));

    var model = await _fold(harness).FoldAsync(harness.StreamId, []);

    await Assert.That(model!.Marks).IsEqualTo("a");
    await Assert.That(harness.Events.StreamReads).IsEquivalentTo([harness.StreamId]);
  }
}
