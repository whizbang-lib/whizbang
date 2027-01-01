// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The fold on read reads the stream's version when asked (#2659), first, before the row and the events: a commit that
/// lands between the version and the fold can only make the version older than what was folded, so the append is refused
/// and retried, never accepted over an event the read did not see.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
public class RunnerBaseStreamFoldVersionTests {
#pragma warning disable CA1859 // Use concrete types when possible for improved performance
  private static IPerspectiveStreamFold<RbModel> _fold(RbHarness harness) => harness.Runner;
#pragma warning restore CA1859

  private static readonly StreamFoldOptions _readsVersion = new() { ReadsStreamVersion = true };

  [Test]
  public async Task FoldAsync_AskedForTheVersion_AnswersTheStreamsHighestVersionAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    _ = harness.Add(new RbIgnored { StreamId = harness.StreamId });

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _readsVersion);

    await Assert.That(fold.StreamVersion).IsEqualTo(2L)
      .Because("the version is the stream's, counting events of types the perspective does not fold");
    await Assert.That(fold.Model!.Marks).IsEqualTo("a");
  }

  [Test]
  public async Task FoldAsync_AskedForTheVersionOfAStreamWithNoEvents_AnswersZeroAsync() {
    var harness = new RbHarness();

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _readsVersion);

    await Assert.That(fold.StreamVersion).IsEqualTo(0L)
      .Because("the store numbers a new stream's first event 1, so the version before it is 0");
    await Assert.That(fold.Model).IsNull();
  }

  [Test]
  public async Task FoldAsync_AskedForTheVersion_ReadsItBeforeTheRowAndTheEventsAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));
    var rowReadsBefore = -1;
    harness.Events.OnHeadRead = _ => rowReadsBefore = harness.Rows.RowReads.Count;

    _ = await _fold(harness).FoldAsync(harness.StreamId, [], _readsVersion);

    await Assert.That(rowReadsBefore).IsEqualTo(0);
  }

  [Test]
  public async Task FoldAsync_AskedForTheVersion_ReadsTheHeadTheAppendIsCheckedAgainst_NotTheLastSequenceAsync() {
    // A stream whose hot events are gone while its ledger row records a version: the history read answers that version,
    // the append's check numbers from the head. The fold records the head, so the append is not refused forever.
    var harness = new RbHarness();
    harness.Events.LastSequence = 5;

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], _readsVersion);

    await Assert.That(fold.StreamVersion).IsEqualTo(0L);
  }

  [Test]
  public async Task FoldAsync_NotAskedForTheVersion_ReadsNoneAsync() {
    var harness = new RbHarness();
    _ = harness.Add(harness.Marked("a"));

    var fold = await _fold(harness).FoldAsync(harness.StreamId, [], StreamFoldOptions.Unscoped);

    await Assert.That(fold.StreamVersion).IsNull();
    await Assert.That(harness.Events.HeadReads).IsEmpty();
  }
}
