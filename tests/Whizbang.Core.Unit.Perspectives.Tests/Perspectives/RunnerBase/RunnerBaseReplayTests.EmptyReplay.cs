// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// #3464: a rewind that reads the stream and finds nothing to apply says so, and leaves the row and the cursor's position
/// as they are. It used to report only that it did not complete, which the worker cannot tell from a rewind that did not
/// run, and a replay from a snapshot reported the snapshot's event as the cursor's new position.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#a-replay-with-nothing-to-apply</docs>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
public partial class RunnerBaseReplayTests {
  [Test]
  public async Task ARewindThatFindsNoEventToApply_SaysSo_AndLeavesTheRowAsync() {
    var harness = new RbHarness();
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "kept" });

    var completion = await harness.Runner.RewindAndRunAsync(harness.StreamId, RbHarness.NAME, TrackedGuid.New().Value);

    await Assert.That(completion.NothingToReplay).IsTrue();
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.None).Because("no event of a batch was applied");
    await Assert.That(completion.LastEventId).IsEqualTo(Guid.Empty);
    await Assert.That(completion.RowChanged).IsFalse();
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("kept");
    await Assert.That(harness.Rows.WrittenScopes).IsEmpty().Because("nothing was written");
  }

  [Test]
  public async Task ARewindFromASnapshot_WithNoEventAfterIt_NamesNoPositionAsync() {
    var harness = new RbHarness { Snapshots = new RbSnapshots(), SnapshotOptions = new PerspectiveSnapshotOptions { Enabled = false } };
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "kept" });
    var floor = harness.Add(harness.Marked("a"));
    harness.Snapshots.Floor = new PerspectiveSnapshotFloor(floor.MessageId.Value, 1, Rb.SnapshotOf(new RbModel { Id = harness.StreamId, Marks = "s" }), null);

    // The trigger is of a type the perspective does not read, so the runner's read does not hold it.
    var completion = await harness.Runner.RewindAndRunAsync(harness.StreamId, RbHarness.NAME, TrackedGuid.New().Value);

    await Assert.That(completion.EventsProcessed).IsEqualTo(0);
    await Assert.That(completion.NothingToReplay).IsTrue();
    await Assert.That(completion.LastEventId).IsEqualTo(Guid.Empty)
      .Because("the snapshot's event is not a position this rewind reached; the cursor stays where it is");
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("kept");
  }

  [Test]
  public async Task ARewindThatAppliesAnEvent_DoesNotSayItFoundNothingAsync() {
    var harness = new RbHarness();
    var marked = harness.Add(harness.Marked("a"));

    var completion = await harness.Runner.RewindAndRunAsync(harness.StreamId, RbHarness.NAME, marked.MessageId.Value);

    await Assert.That(completion.NothingToReplay).IsFalse();
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
  }
}
