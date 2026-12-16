// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The losses a flow's replays meet, collected for a caller that reports them, and how a rebuild that met some reads (#3031,
/// the owner's option b).
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
public class CollectiveReplayLossesTests {
  private static CollectiveLoss _loss(long applyId) => new(applyId, Guid.CreateVersion7(), "Handler.Apply:Model", "tenant-a", "Model");

  [Test]
  public async Task Losses_AreCollectedOnlyWhileACollectionIsBegun_EachApplyOnce_AndANestedOneReportsOutwardAsync() {
    CollectiveReplayLosses.Record(_loss(1));
    using var outer = CollectiveReplayLosses.Begin();
    var first = _loss(2);
    using (var inner = CollectiveReplayLosses.Begin()) {
      CollectiveReplayLosses.Record(first);
      CollectiveReplayLosses.Record(first with { CollectiveId = Guid.CreateVersion7() });
      await Assert.That(inner.Losses).IsEquivalentTo([first]).Because("an apply is one loss, however often it is met");
    }
    var third = _loss(3);
    CollectiveReplayLosses.Record(third);

    await Assert.That(outer.Losses).IsEquivalentTo([first, third], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stream of a run reports to the run, and the run collects again once the stream's collection ends; "
             + "a loss met before any collection began is collected nowhere");
    await Assert.That(() => CollectiveReplayLosses.Record(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Losses_ReadAgainWithNothingRecorded_AreTheSameList_AndAReadKeepsWhatItSawAsync() {
    using var recorder = CollectiveReplayLosses.Begin();
    var first = _loss(1);
    CollectiveReplayLosses.Record(first);

    var seen = recorder.Losses;
    await Assert.That(recorder.Losses).IsSameReferenceAs(seen).Because("reading the losses copies nothing");

    var second = _loss(2);
    CollectiveReplayLosses.Record(second);
    await Assert.That(recorder.Losses).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(seen).IsEquivalentTo([first]).Because("a list already read does not change under its reader");
  }

  [Test]
  public async Task ARebuildResult_SaysHowItEnded_LossesNeverAPlainSuccessAsync() {
    var completed = new RebuildResult("P", 1, 1, TimeSpan.Zero, true, null);

    await Assert.That(completed.Outcome).IsEqualTo(RebuildOutcome.Completed);
    await Assert.That((completed with { RecordedLosses = [_loss(1)] }).Outcome).IsEqualTo(RebuildOutcome.CompletedWithRecordedLosses);
    await Assert.That((completed with { Success = false, Error = "x", RecordedLosses = [_loss(1)] }).Outcome).IsEqualTo(RebuildOutcome.Failed);
  }
}
