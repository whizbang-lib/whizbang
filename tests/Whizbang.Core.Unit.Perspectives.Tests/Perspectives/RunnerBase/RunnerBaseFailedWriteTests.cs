// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// A row write that fails is never checkpointed (#2805). The partial-progress save is for a fold that stopped part-way:
/// the events folded before the failure are written and the row is stamped at the last of them. Once the batch's row
/// write has begun, a failure is the write's, nothing in it is applied, and no second write may stamp the row at an
/// event whose write failed: the idempotency filter would read that stamp on the next run and drop the event as already
/// applied, leaving the row without it and nothing pending to repair it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
public class RunnerBaseFailedWriteTests {
  private const string READ_ONLY = "cannot execute SELECT FOR KEY SHARE in a read-only transaction";

  /// <summary>
  /// The whole sequence: the set-based write is rejected, the per-pair write it falls back to fails too, and the next
  /// run must apply the event again rather than filter it.
  /// </summary>
  [Test]
  public async Task ASetBasedWriteRejected_ThenAPerPairWriteThatFails_IsNotCheckpointed_AndTheNextRunAppliesTheEventAsync() {
    var harness = new RbHarness();
    harness.Rows.Prepares = true;
    var marked = harness.Add(harness.Marked("a"));
    var prepared = await harness.Runner.PrepareAsync(harness.StreamId, RbHarness.NAME, null, [marked], null);
    _failFirstWriteOnly(harness);

    await Assert.That(async () => await harness.Runner.CompleteAsync(
        prepared, PerspectiveWriteOutcome.Failed(new InvalidCastException("an enum value the statement cannot bind"))))
      .Throws<InvalidOperationException>();

    await Assert.That(harness.Rows.Writes).IsEqualTo(1)
      .Because("the failed per-pair write is not followed by a second write of the same batch");
    await Assert.That(harness.Rows.Has(harness.StreamId)).IsFalse()
      .Because("nothing was written, so nothing stamps the row at the event whose write failed");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(0);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(2)
      .Because("the set-based rejection and the failed per-pair write each say what failed");

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.all-dropped]")).IsEqualTo(0)
      .Because("the event was never written, so it is not already applied");
    await Assert.That(completion.EventsProcessed).IsEqualTo(1);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(marked.MessageId.Value.ToString("D"));
  }

  [Test]
  public async Task APerPairWriteThatFails_IsNotCheckpointed_AndTheNextRunAppliesTheEventAsync() {
    var harness = new RbHarness();
    var cursor = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, cursor.MessageId.Value);
    var next = harness.Add(harness.Marked("b"));
    _failFirstWriteOnly(harness);

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, cursor.MessageId.Value, [next]))
      .Throws<InvalidOperationException>();

    await Assert.That(harness.Rows.Writes).IsEqualTo(1);
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(cursor.MessageId.Value.ToString("D"))
      .Because("the row keeps the stamp of the last event that was written");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(0);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(1);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, cursor.MessageId.Value, [next]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.all-dropped]")).IsEqualTo(0);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(next.MessageId.Value.ToString("D"));
  }

  [Test]
  public async Task APreparedWriteThatFailsToPrepare_SavesNoPartialProgress_AndRethrowsAsync() {
    var harness = new RbHarness();
    harness.Rows.Prepares = true;
    harness.Runner.Physical = _ => throw new InvalidCastException("an enum value the statement cannot bind");
    var marked = harness.Add(harness.Marked("a"));

    await Assert.That(async () => await harness.Runner.PrepareAsync(harness.StreamId, RbHarness.NAME, null, [marked], null))
      .Throws<InvalidCastException>();

    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
    await Assert.That(harness.Rows.Has(harness.StreamId)).IsFalse();
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(0);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Failed to save partial progress")).IsEqualTo(0);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(1);
  }

  [Test]
  public async Task ACompletionWhoseFinishFails_AfterTheWrite_WritesNothingMoreAsync() {
    var harness = new RbHarness();
    harness.Rows.Prepares = true;
    harness.Rows.FlushFails = new InvalidOperationException("flush failed");
    var marked = harness.Add(harness.Marked("a"));
    var prepared = await harness.Runner.PrepareAsync(harness.StreamId, RbHarness.NAME, null, [marked], null);

    await Assert.That(async () => await harness.Runner.CompleteAsync(prepared, PerspectiveWriteOutcome.Written))
      .Throws<InvalidOperationException>();

    await Assert.That(harness.Rows.Writes).IsEqualTo(0)
      .Because("the batch's write is the set-based one; a failure after it is not answered with a second write");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(0);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(1);
  }

  [Test]
  public async Task AWriteFencedByAnOwnershipChange_IsNotWrittenAgainByThePartialSaveAsync() {
    var harness = new RbHarness();
    harness.Rows.WriteFails = new PartitionOwnershipLostException(harness.StreamId);
    var marked = harness.Add(harness.Marked("a"));

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]))
      .Throws<PartitionOwnershipLostException>();

    await Assert.That(harness.Rows.Writes).IsEqualTo(1)
      .Because("a stale owner's write is not retried as partial progress");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Failed to save partial progress")).IsEqualTo(0);
  }

  [Test]
  public async Task AFoldThatStopsPartWay_SavesTheRowAtTheLastFoldedEvent_AndTheNextRunAppliesTheRestAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    using var interrupted = new CancellationTokenSource();
    harness.Runner.Apply = (model, @event) => {
      interrupted.Cancel();
      return (model! with { Marks = model.Marks + ((RbMarked)@event).Mark }, ModelAction.None);
    };

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(
        harness.StreamId, RbHarness.NAME, null, [first, second], interrupted.Token))
      .Throws<OperationCanceledException>();

    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(1);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(0);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(first.MessageId.Value.ToString("D"));

    harness.Runner.Apply = null;
    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, second]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab")
      .Because("the first event was written and is filtered; the second was not and is applied");
  }

  [Test]
  public async Task AFoldThatStopsPartWay_WhosePartialSaveFails_ThrowsTheSaveFailure_AndWritesNothingAsync() {
    var harness = new RbHarness();
    harness.Rows.WriteFails = new TimeoutException("save failed");
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    using var interrupted = new CancellationTokenSource();
    harness.Runner.Apply = (model, @event) => {
      interrupted.Cancel();
      return (model! with { Marks = model.Marks + ((RbMarked)@event).Mark }, ModelAction.None);
    };

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(
        harness.StreamId, RbHarness.NAME, null, [first, second], interrupted.Token))
      .Throws<TimeoutException>();

    await Assert.That(harness.Log.Count(LogLevel.Warning, "Failed to save partial progress")).IsEqualTo(1);
    await Assert.That(harness.Rows.Has(harness.StreamId)).IsFalse()
      .Because("the batch is retried and nothing in it is marked applied");
  }

  /// <summary>The first row write throws, as a fence lock refused in a read-only transaction; every later one lands.</summary>
  private static void _failFirstWriteOnly(RbHarness harness) {
    harness.Rows.WriteFails = new InvalidOperationException(READ_ONLY);
    harness.Rows.BeforeWrite = _ => {
      if (harness.Rows.Writes > 1) {
        harness.Rows.WriteFails = null;
      }
    };
  }
}
