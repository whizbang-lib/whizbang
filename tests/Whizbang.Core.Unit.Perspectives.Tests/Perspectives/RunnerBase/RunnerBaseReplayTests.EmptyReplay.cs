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
/// as they are. It used to report only that it did not complete, which the worker cannot tell from a rewind that did not run.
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
  public async Task ARewindFromAnEventThePerspectiveDoesNotRead_OnAStreamThatHoldsOneItReads_ReplaysThatOneAsync() {
    var harness = new RbHarness { Snapshots = new RbSnapshots(), SnapshotOptions = new PerspectiveSnapshotOptions { Enabled = false } };
    var read = harness.Add(harness.Marked("a"));
    harness.Snapshots.Floor = new PerspectiveSnapshotFloor(read.MessageId.Value, 1, Rb.SnapshotOf(new RbModel { Id = harness.StreamId, Marks = "s" }), null);

    // The trigger is not among the events the runner reads, so no snapshot can be placed before it: a full replay.
    var completion = await harness.Runner.RewindAndRunAsync(harness.StreamId, RbHarness.NAME, TrackedGuid.New().Value);

    await Assert.That(completion.EventsProcessed).IsEqualTo(1);
    await Assert.That(completion.NothingToReplay).IsFalse().Because("the replay is empty only when the stream holds nothing the perspective reads");
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.LastEventId).IsEqualTo(read.MessageId.Value);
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
