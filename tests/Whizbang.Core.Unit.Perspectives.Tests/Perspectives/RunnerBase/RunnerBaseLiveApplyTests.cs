// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tracing;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The live apply of the runner base (#2469): the idempotency filter over the row's recorded position, the fold's
/// treatment of each Apply outcome, scope events, traces, and the write that ends the batch.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
[NotInParallel("RunnerBaseActivity")]
public class RunnerBaseLiveApplyTests {
  // ===== The idempotency filter =====

  [Test]
  public async Task ABatchTheRowAlreadyHolds_IsReportedCompleted_AndWarnedAboutAsync() {
    var harness = new RbHarness();
    var applied = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, applied.MessageId.Value, applied.LocalCommitSequence);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [applied]);

    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.EventsProcessed).IsEqualTo(0);
    await Assert.That(completion.LastEventId).IsEqualTo(applied.MessageId.Value);
    await Assert.That(completion.ProcessedEventIds).IsEquivalentTo([applied.MessageId.Value]);
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.all-dropped]")).IsEqualTo(1);
    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
  }

  [Test]
  public async Task ABatchTheRowAlreadyHolds_WithWarningsOff_LogsNothing_AndFallsBackToTheCursorAsync() {
    var harness = new RbHarness();
    harness.Log.Minimum = LogLevel.Error;
    var applied = harness.Add(harness.Marked("a"));
    // A recorded position whose event id is not a Guid: the completion reports the cursor it was given.
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, null, applied.LocalCommitSequence, stampText: "not-a-guid");
    var cursor = TrackedGuid.New().Value;

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, cursor, [applied]);
    var withNoCursor = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [applied]);

    await Assert.That(harness.Log.Lines).IsEmpty();
    await Assert.That(completion.LastEventId).IsEqualTo(cursor);
    await Assert.That(withNoCursor.LastEventId).IsEqualTo(Guid.Empty);
  }

  [Test]
  public async Task ABatchPartlyHeld_FoldsOnlyTheRest_AndLogsTheDroppedOnesAtDebugAsync() {
    var harness = new RbHarness();
    var applied = harness.Add(harness.Marked("a"));
    var fresh = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, applied.MessageId.Value, applied.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [applied, fresh]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab");
    await Assert.That(harness.Log.Count(LogLevel.Debug, "[diag.filter.partial-dropped]")).IsEqualTo(1);
  }

  [Test]
  public async Task ABatchPartlyHeld_WithDebugOff_FoldsTheRestSilentlyAsync() {
    var harness = new RbHarness();
    harness.Log.Minimum = LogLevel.Information;
    var applied = harness.Add(harness.Marked("a"));
    var fresh = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, applied.MessageId.Value, applied.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [applied, fresh]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab");
    await Assert.That(harness.Log.Lines.Where(l => l.Message.Contains("[diag.filter"))).IsEmpty();
  }

  [Test]
  public async Task AnEventBelowTheRowsPosition_RewindsTheStreamInsteadOfDroppingItAsync() {
    var harness = new RbHarness();
    var late = harness.Add(harness.Marked("a"));
    var later = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "b" }, later.MessageId.Value, later.LocalCommitSequence);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [late]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.filter.rewind-below-position]")).IsEqualTo(1);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab");
    await Assert.That(completion.EventsProcessed).IsEqualTo(2);
  }

  // ===== The fold =====

  [Test]
  public async Task AnApplyThatThrows_IsSkipped_AndTheCheckpointMovesPastItAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (model, e) => e is RbOther ? throw new InvalidOperationException("bad") : (model! with { Marks = model.Marks + "a" }, ModelAction.None);
    var good = harness.Add(harness.Marked("a"));
    var bad = harness.Add(new RbOther { StreamId = harness.StreamId }, hops: false);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [good, bad]);

    await Assert.That(completion.LastEventId).IsEqualTo(bad.MessageId.Value);
    await Assert.That(completion.EventsProcessed).IsEqualTo(2);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Log.Count(LogLevel.Error, "Error applying RbOther")).IsEqualTo(1);
  }

  [Test]
  public async Task AnEventWithNoHops_IsStampedAtTheApplyAsync() {
    var harness = new RbHarness();
    var bare = harness.Add(harness.Marked("a"), hops: false);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [bare]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).Timestamp).IsGreaterThan(Rb.Minted.UtcDateTime)
      .Because("an event that carries no hop has no time of its own, so the row is stamped at the apply");
  }

  [Test]
  public async Task ASoftDelete_KeepsTheModelItReturns_OrTheRowWhenItReturnsNoneAsync() {
    var harness = new RbHarness();
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "kept" });
    harness.Runner.Apply = (model, e) => e is RbOther ? (null, ModelAction.Delete) : (model! with { Marks = "deleted" }, ModelAction.Delete);
    var noModel = harness.Add(new RbOther { StreamId = harness.StreamId });

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [noModel]);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("kept");

    var withModel = harness.Add(harness.Marked());
    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [withModel]);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("deleted");
  }

  [Test]
  public async Task AScopeEvent_SetsTheRowsScope_AndAScopePerspectiveDecidesItAsync() {
    var harness = new RbHarness { Traits = new RbTraits { HasScopeInterface = true } };
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId }, scope: new PerspectiveScope { TenantId = "stored" });
    var first = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new() { TenantId = "t1", UserId = "u1" } });
    var second = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new() { TenantId = "t2", UserId = "u2" } });

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, second]);

    var (scope, force) = harness.Rows.WrittenScopes.Single();
    await Assert.That(scope!.TenantId).IsEqualTo("stored")
      .Because("the perspective keeps the current tenant: the row's stored scope, then the first scope event's result");
    await Assert.That(scope.UserId).IsEqualTo("u2");
    await Assert.That(force).IsTrue();
  }

  [Test]
  public async Task AScopeEvent_OnARowWithNoStoredScope_StartsFromAnEmptyScopeAsync() {
    var harness = new RbHarness { Traits = new RbTraits { HasScopeInterface = true } };
    var scoped = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new() { TenantId = "t1", UserId = "u1" } });

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [scoped]);

    await Assert.That(harness.Rows.WrittenScopes.Single().Scope!.TenantId).IsEqualTo("t1");
  }

  [Test]
  public async Task AScopeEvent_WithoutAScopePerspective_SetsTheProposedScopeAsync() {
    var harness = new RbHarness();
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId }, scope: new PerspectiveScope { TenantId = "stored" });
    var scoped = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new() { TenantId = "t1" } });

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [scoped]);

    await Assert.That(harness.Rows.WrittenScopes.Single().Scope!.TenantId).IsEqualTo("t1");
  }

  [Test]
  public async Task TheApplyIsTraced_PerEventWhenSpansAreOn_AndSummarizedOnTheCurrentActivityAsync() {
    var started = new List<Activity>();
    // Read before the listener is added: reading it inside ShouldListenTo would run WhizbangActivitySource's type
    // initializer from within the callback the initializer's own sources raise, when no earlier test has run it.
    var tracing = WhizbangActivitySource.Tracing.Name;
    using var listener = new ActivityListener {
      ShouldListenTo = source => source.Name == tracing,
      Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
      ActivityStarted = started.Add,
    };
    ActivitySource.AddActivityListener(listener);
    var harness = new RbHarness { Tracing = new TracingOptions { EnablePerspectiveEventSpans = true } };
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    using var parent = new Activity("perspective-run").Start();

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, second]);

    var spans = started.Where(a => a.OperationName == "Apply RbMarked" && a.GetTagItem("whizbang.perspective.stream_id") as string == harness.StreamId.ToString()).ToList();
    await Assert.That(spans).Count().IsEqualTo(2);
    await Assert.That(spans[0].GetTagItem("whizbang.perspective.event_type")).IsEqualTo(PerspectiveRunnerTypeNames.Recorded(typeof(RbMarked)));
    await Assert.That(spans[0].GetTagItem("whizbang.perspective.action")).IsEqualTo("None");
    await Assert.That(parent.GetTagItem("whizbang.perspective.events_applied")).IsEqualTo(2);
    await Assert.That(parent.GetTagItem("whizbang.perspective.event_types")).IsEqualTo("RbMarked:2");
  }

  [Test]
  public async Task WithSpansOff_TheApplyStartsNoSpanAsync() {
    var harness = new RbHarness { Tracing = new TracingOptions { EnablePerspectiveEventSpans = false } };
    var first = harness.Add(harness.Marked("a"));

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
  }

  [Test]
  public async Task ARebuildEndingInAnUnconditionalPurge_FoldsOnlyThePurgeAsync() {
    var harness = new RbHarness();
    var markers = new RbMarkers();
    harness.Services.AddSingleton<IPerspectivePurgeMarkerStore>(markers);
    harness.Runner.Purges = e => e is RbOther;
    var folds = 0;
    harness.Runner.Apply = (model, e) => {
      folds++;
      return e is RbOther ? (null, ModelAction.Purge) : (model, ModelAction.None);
    };
    var first = harness.Add(harness.Marked("a"));
    var purge = harness.Add(new RbOther { StreamId = harness.StreamId });

    PerspectiveCursorCompletion? completion = null;
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, purge]));

    await Assert.That(folds).IsEqualTo(1).Because("the events before an unconditional purge fold into a row it removes");
    await Assert.That(completion!.EventsProcessed).IsEqualTo(2);
  }

  [Test]
  public async Task ARebuildOverAStoredRow_StartsEmpty_AndRecordsTheHighestCommitSequenceFoldedAsync() {
    var harness = new RbHarness();
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    var unstamped = harness.Add(harness.Marked("c"), stamped: false);
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, first.MessageId.Value, first.LocalCommitSequence);
    // Stamped after the fact: the last version carries the lowest commit sequence on the stream.
    first.LocalCommitSequence = 9000;

    await Rb.WithModeAsync(ProcessingMode.Rebuild, () =>
      harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, second, unstamped]));

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("abc");
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).CommitSequence).IsEqualTo(9000);
  }

  /// <summary>
  /// #3081: a rebuild is the fold's truth. A stream whose fold yields no model owes no row, so a stored row the fold does
  /// not produce is stale: the rebuild removes it and reports the row changed (a repair), with no purge marker, since no
  /// event deleted the record and a later event that produces a model writes the row again.
  /// </summary>
  [Test]
  public async Task ARebuildWhoseFoldYieldsNoModel_OverAStaleStoredRow_RemovesTheRow_AsARepairAsync() {
    var harness = new RbHarness();
    var markers = new RbMarkers();
    harness.Services.AddSingleton<IPerspectivePurgeMarkerStore>(markers);
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    var first = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "stale" }, first.MessageId.Value, first.LocalCommitSequence);

    PerspectiveCursorCompletion? completion = null;
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first]));

    await Assert.That(harness.Rows.Has(harness.StreamId)).IsFalse().Because("the fold owes the stream no row, so the stale one goes");
    await Assert.That(completion!.RowChanged).IsTrue().Because("removing a row the fold does not produce is a repair");
    await Assert.That(markers.Marked).IsEmpty().Because("no event deleted the record, so nothing marks it purged");
  }

  [Test]
  public async Task ARebuildWhoseFoldYieldsNoModel_WithNoStoredRow_IsAlreadyCorrectAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    var first = harness.Add(harness.Marked("a"));

    PerspectiveCursorCompletion? completion = null;
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first]));

    await Assert.That(completion!.RowChanged).IsFalse();
    await Assert.That(completion.UnchangedReason).IsEqualTo(PerspectiveRowUnchangedReason.NoModel)
      .Because("no row is owed and none is stored, which the rebuilder counts as already correct");
    await Assert.That(harness.Rows.Purged).IsEmpty();
  }

  [Test]
  public async Task ALiveBatchWhoseFoldYieldsNoModel_OverAStoredRow_KeepsTheRowAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [second]);

    await Assert.That(harness.Rows.Has(harness.StreamId)).IsTrue()
      .Because("a live batch folds onto the row; only a rebuild, which folds the whole stream, may judge it stale");
  }

  /// <summary><c>ApplyResult.None()</c> is documented as "No change (skip update)", on a stored row as on a new stream.</summary>
  [Test]
  public async Task ALiveBatchWhoseEveryEventChangesNothing_OverAStoredRow_WritesNoRowAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    harness.Runner.NeverChanges = _ => true;
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [second]);

    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.LastEventId).IsEqualTo(second.MessageId.Value)
      .Because("the cursor moves past an event that changes nothing");
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
    await Assert.That(harness.Rows.Writes).IsEqualTo(0)
      .Because("no event of the batch changed the row, so there is nothing to write");
  }

  /// <summary>
  /// An Apply that returned no change for this row may answer differently once a late event has changed it, so the row
  /// records the event (#1347): the late event is then below the row's position, and the stream is replayed.
  /// </summary>
  [Test]
  public async Task AnEventThatOnlySometimesChangesNothing_MovesTheRowsPosition_SoALateEventReplaysItAsync() {
    var harness = new RbHarness();
    // RbOther changes a row only once "late" is in it.
    harness.Runner.Apply = (model, e) => e switch {
      RbMarked marked => (model! with { Marks = model.Marks + marked.Mark }, ModelAction.None),
      _ when model!.Marks.Contains("late", StringComparison.Ordinal) => (model with { Marks = model.Marks + "+seen" }, ModelAction.None),
      _ => (null, ModelAction.None),
    };
    var first = harness.Add(harness.Marked("a"));
    var late = harness.Add(harness.Marked("late"));
    var conditional = harness.Add(new RbOther { StreamId = harness.StreamId });
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [conditional]);
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(conditional.MessageId.Value.ToString("D"));

    // The cursor given is behind the row, as when its move has not been stored yet.
    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [late]);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("alate+seen");
  }

  [Test]
  public async Task AScopeEventThatChangesNothingElse_StillWritesTheRowsScopeAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    harness.Runner.NeverChanges = _ => true;
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" });
    var scoped = harness.Add(new RbScoped { StreamId = harness.StreamId, Scope = new PerspectiveScope { TenantId = "moved" } });

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [scoped]);

    await Assert.That(harness.Rows.Writes).IsEqualTo(1);
    await Assert.That(harness.Rows.WrittenScopes.Single().Scope!.TenantId).IsEqualTo("moved");
  }

  [Test]
  public async Task ABatchThatLeavesTheRow_TakesNoSnapshot_AndTheNextWriteDoesAsync() {
    var harness = new RbHarness {
      Snapshots = new RbSnapshots { HasAny = true },
      SnapshotOptions = new PerspectiveSnapshotOptions { Enabled = true, SnapshotEveryNEvents = 1 },
    };
    harness.Runner.Apply = (model, e) => e is RbOther ? (null, ModelAction.None) : (model! with { Marks = model.Marks + "b" }, ModelAction.None);
    harness.Runner.NeverChanges = e => e is RbOther;
    var first = harness.Add(harness.Marked("a"));
    var nothing = harness.Add(new RbOther { StreamId = harness.StreamId });
    var changes = harness.Add(harness.Marked("b"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [nothing]);
    await Assert.That(harness.Snapshots!.Created).IsEmpty();

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, nothing.MessageId.Value, [changes]);
    await Assert.That(harness.Snapshots.Created.Single().EventId).IsEqualTo(changes.MessageId.Value);
  }

  [Test]
  public async Task ALiveBatchWithOneEventThatChangesTheRow_AmongOnesThatDoNot_WritesTheRowOnceAsync() {
    var harness = new RbHarness();
    harness.Runner.Apply = (model, e) => e is RbOther ? (null, ModelAction.None) : (model! with { Marks = model.Marks + "b" }, ModelAction.None);
    var first = harness.Add(harness.Marked("a"));
    var changes = harness.Add(harness.Marked("b"));
    var changesNothing = harness.Add(new RbOther { StreamId = harness.StreamId });
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value, [changes, changesNothing]);

    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("ab");
    await Assert.That(harness.Rows.Writes).IsEqualTo(1);
  }

  [Test]
  public async Task ARebuildWhoseWriteIsRefused_ReportsWhetherTheRowWasAlreadyRightAsync() {
    var harness = new RbHarness();
    harness.Rows.RefuseWrites = true;
    var first = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, first.MessageId.Value, first.LocalCommitSequence);

    PerspectiveCursorCompletion? completion = null;
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first]));

    await Assert.That(completion!.RowChanged).IsFalse();
    await Assert.That(completion.UnchangedReason).IsEqualTo(PerspectiveRowUnchangedReason.AlreadyCorrect);
  }

  [Test]
  public async Task ARebuildOfASplitModelWhoseWriteIsRefused_ComparesTheFoldTakenBeforeTheWriteAsync() {
    var harness = new RbHarness { Traits = new RbTraits { SnapshotsBeforeWrite = true } };
    harness.Rows.RefuseWrites = true;
    var first = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "z" }, first.MessageId.Value, first.LocalCommitSequence);

    PerspectiveCursorCompletion? completion = null;
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first]));

    await Assert.That(completion!.UnchangedReason).IsEqualTo(PerspectiveRowUnchangedReason.WriteRefused);
  }

  [Test]
  public async Task APhysicalFieldModel_IsWrittenWithItsValues_AndItsDocumentStrippedAsync() {
    var harness = new RbHarness();
    harness.Runner.Physical = m => new Dictionary<string, object?> { ["marks"] = m.Marks };
    harness.Runner.Strip = m => m with { Marks = "" };
    var marked = harness.Add(harness.Marked("a"));

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]);

    await Assert.That(harness.Rows.PhysicalWrites.Single()["marks"]).IsEqualTo("a");
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("");
  }

  [Test]
  public async Task AStoreThatTracksNoVersions_ReadsTheMetadataOnItsOwnAsync() {
    var harness = new RbHarness();
    harness.Rows.Versioned = false;
    var applied = harness.Add(harness.Marked("a"));
    harness.Rows.Seed(harness.StreamId, new RbModel { Id = harness.StreamId, Marks = "a" }, applied.MessageId.Value, applied.LocalCommitSequence);

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [applied]);

    await Assert.That(completion.EventsProcessed).IsEqualTo(0)
      .Because("the metadata read on its own says the row holds the event");
  }

  [Test]
  public async Task ALiveWriteTheOrderingGuardRefuses_WaitsForItsStages_ThenRewindsAsync() {
    var harness = new RbHarness();
    var registry = new Whizbang.Core.Tests.Helpers.AlwaysReceptorRegistry();
    harness.Services.AddSingleton<IReceptorRegistry>(registry);
    harness.Rows.RefuseWrites = true;
    var marked = harness.Add(harness.Marked("a"));

    var completion = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]);

    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.refused]")).IsEqualTo(1);
    await Assert.That(completion.RowChanged).IsFalse();
  }

  [Test]
  public async Task ASlowWrite_IsLoggedWithItsTimingAsync() {
    var clock = new FakeTimeProvider();
    var harness = new RbHarness();
    harness.Services.AddSingleton<TimeProvider>(clock);
    harness.Rows.OnFlush = () => clock.Advance(TimeSpan.FromMilliseconds(80));
    var marked = harness.Add(harness.Marked("a"));

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]);

    await Assert.That(harness.Log.Count(LogLevel.Debug, "PERF SaveModelAndCheckpoint")).IsEqualTo(1);
  }

  [Test]
  public async Task ALargeBatch_IsLoggedWithItsTiming_AndAFastSmallOneIsNotAsync() {
    var clock = new FakeTimeProvider();
    var harness = new RbHarness();
    harness.Services.AddSingleton<TimeProvider>(clock);
    var events = Enumerable.Range(0, 10).Select(i => harness.Add(harness.Marked("x"))).ToList();
    var small = new RbHarness();
    small.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());

    await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, events);
    await small.Runner.RunWithEventsAsync(small.StreamId, RbHarness.NAME, null, [small.Add(small.Marked("a"))]);

    await Assert.That(harness.Log.Count(LogLevel.Debug, "PERF SaveModelAndCheckpoint")).IsEqualTo(1);
    await Assert.That(small.Log.Count(LogLevel.Debug, "PERF SaveModelAndCheckpoint")).IsEqualTo(0);
  }

  [Test]
  public async Task AFlushThatFailsAfterTheWrite_IsRethrown_AndNotAnsweredWithASecondWriteAsync() {
    var harness = new RbHarness();
    harness.Rows.FlushFails = new InvalidOperationException("flush failed");
    var marked = harness.Add(harness.Marked("a"));

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]))
      .Throws<InvalidOperationException>();
    await Assert.That(harness.Rows.Writes).IsEqualTo(1)
      .Because("a failure after the row write began is the write's, so no partial progress is saved over it (#2805)");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "[diag.write.failed]")).IsEqualTo(1);
  }

  [Test]
  public async Task AFailedApplyWithNoModel_SavesNothing_AndRethrowsAsync() {
    var harness = new RbHarness();
    harness.Rows.FlushFails = new InvalidOperationException("flush failed");
    harness.Runner.Apply = (_, _) => (null, ModelAction.None);
    var marked = harness.Add(harness.Marked("a"));

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]))
      .Throws<InvalidOperationException>();
    await Assert.That(harness.Rows.Writes).IsEqualTo(0);
  }
  /// <summary>
  /// #2788 with #2805: a strict write the cursor fence stopped wrote nothing, so it is never saved as partial progress,
  /// which would stamp the row with the refused event and have the idempotency filter drop that event for good. The
  /// refusal passes straight through, and the same events apply again on the redo.
  /// </summary>
  [Test]
  public async Task AStrictWriteTheFenceStopped_IsNeverSavedAsPartialProgress_AndItsEventsApplyAgainOnTheRedoAsync() {
    var harness = new RbHarness();
    var marked = harness.Add(harness.Marked("a"));
    harness.Rows.WriteFails = new PerspectiveCursorMovedException(harness.StreamId, RbHarness.NAME);

    await Assert.That(async () => await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]))
      .Throws<PerspectiveCursorMovedException>();
    var writesWhenStopped = harness.Rows.Writes;
    harness.Rows.WriteFails = null;
    var redo = await harness.Runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [marked]);

    await Assert.That(writesWhenStopped).IsEqualTo(1).Because("no partial-progress save follows a refused write");
    await Assert.That(harness.Log.Count(LogLevel.Warning, "Saving partial progress")).IsEqualTo(0);
    await Assert.That(redo.EventsProcessed).IsEqualTo(1).Because("the refused event is applied again, not filtered as applied");
    await Assert.That(redo.LastEventId).IsEqualTo(marked.MessageId.Value);
    await Assert.That(harness.Rows.Row(harness.StreamId).Marks).IsEqualTo("a");
  }
}
