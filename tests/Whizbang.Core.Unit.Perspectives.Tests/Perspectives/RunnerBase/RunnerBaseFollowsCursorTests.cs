// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// #2933: an event the drain found after the row in the stream's order, although stored below the row's recorded commit
/// sequence, is applied: the runner neither drops it as already applied nor rewinds for it, and the row keeps recording the
/// higher commit sequence, so every event at or below it still reads as applied. The verdict counts only against the
/// position the row records.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
[NotInParallel("RunnerBaseActivity")]
public class RunnerBaseFollowsCursorTests {
  [Test]
  public async Task AnEventAfterTheRowInTheStreamsOrder_StoredBelowIt_IsApplied_AndTheRowKeepsItsSequenceAsync() {
    var harness = new RbHarness();
    // Stored first, after the first note in its origin's order. Its id is minted after the first note's, as its origin
    // minted it: the harness's store refuses a write below the row's id, as a versioned target's guard does.
    var (firstId, secondId) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var second = harness.Add(harness.Marked("2"), id: secondId);
    var first = harness.Add(harness.Marked("1"), id: firstId);
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "1" }, first.MessageId.Value, first.LocalCommitSequence);
    _follows(second, first.LocalCommitSequence!.Value);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [second]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.rewind-below-position]")).IsEqualTo(0);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("12").Because("applied once, after the first note");
    await Assert.That(completion.EventsProcessed).IsEqualTo(1);
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).CommitSequence).IsEqualTo(first.LocalCommitSequence)
      .Because("the row still holds every event at or below the first note's commit sequence");
    await Assert.That(completion.LastCommitSequence).IsEqualTo(first.LocalCommitSequence)
      .Because("the worker's cursor holds the position the row records");

    second.FollowsCursorAt = null;   // a later fetch finds it among the applied events (the marks hold it): no verdict
    var again = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [second]);
    await Assert.That(again.EventsProcessed).IsEqualTo(0).Because("delivered again, it is already applied");
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("12");
  }

  [Test]
  public async Task AVerdictJudgedAgainstAnotherPosition_IsNotTrusted_AndTheStreamIsRewoundAsync() {
    var harness = new RbHarness();
    var second = harness.Add(harness.Marked("2"));
    var first = harness.Add(harness.Marked("1"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "1" }, first.MessageId.Value, first.LocalCommitSequence);
    _follows(second, first.LocalCommitSequence!.Value + 50);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [second]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.rewind-below-position]")).IsEqualTo(1)
      .Because("the row records another position than the one the event was judged against");
  }

  [Test]
  public async Task ABatchWithALaterEventToo_RecordsTheLaterEventsSequenceAsync() {
    var harness = new RbHarness();
    var (firstId, secondId) = ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());
    var second = harness.Add(harness.Marked("2"), id: secondId);
    var first = harness.Add(harness.Marked("1"), id: firstId);
    var third = harness.Add(harness.Marked("3"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "1" }, first.MessageId.Value, first.LocalCommitSequence);
    _follows(second, first.LocalCommitSequence!.Value);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [second, third]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("123");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).CommitSequence).IsEqualTo(third.LocalCommitSequence);
    await Assert.That(completion.LastCommitSequence).IsEqualTo(third.LocalCommitSequence);
  }

  private static void _follows(MessageEnvelope<IEvent> envelope, long cursorCommitSequence) =>
    envelope.FollowsCursorAt = new Dictionary<string, long>(StringComparer.Ordinal) { [RbHarness.NAME] = cursorCommitSequence };
}
