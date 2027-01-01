// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>Creates the record.</summary>
public sealed record LivesCreated : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Renames the record and counts the change, written as create-or-update.</summary>
public sealed record LivesRenamed : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Soft-deletes the record, keeping the current model.</summary>
public sealed record LivesDeleted : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

/// <summary>Soft-deletes the record with a final model of its own.</summary>
public sealed record LivesDeletedAs : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Undeletes the most recent deleted record, continuing from its state.</summary>
public sealed record LivesRestored : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

/// <summary>Undeletes the most recent deleted record with a model of its own.</summary>
public sealed record LivesRestoredAs : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Starts a new life with the returned model.</summary>
public sealed record LivesReopened : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
  public string Name { get; init; } = string.Empty;
}

/// <summary>Starts a new life with no model of its own.</summary>
public sealed record LivesReopenedBare : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

/// <summary>Purges every record of the stream.</summary>
public sealed record LivesPurged : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

/// <summary>Throws in Apply.</summary>
public sealed record LivesBroken : IEvent {
  [StreamId]
  public Guid StreamId { get; init; }
}

public sealed class LivesModel {
  [StreamId]
  public Guid Id { get; set; }
  public string Name { get; set; } = string.Empty;
  public int Changes { get; set; }
}

/// <summary>A perspective whose events delete, undelete, start new lives and purge.</summary>
public sealed class LivesPerspective :
    IPerspectiveFor<LivesModel, LivesCreated>,
    IPerspectiveFor<LivesModel, LivesRenamed>,
    IPerspectiveFor<LivesModel, LivesBroken>,
    IPerspectiveWithActionsFor<LivesModel, LivesDeleted>,
    IPerspectiveWithActionsFor<LivesModel, LivesDeletedAs>,
    IPerspectiveWithActionsFor<LivesModel, LivesRestored>,
    IPerspectiveWithActionsFor<LivesModel, LivesRestoredAs>,
    IPerspectiveWithActionsFor<LivesModel, LivesReopened>,
    IPerspectiveWithActionsFor<LivesModel, LivesReopenedBare>,
    IPerspectiveWithActionsFor<LivesModel, LivesPurged> {
  public LivesModel Apply(LivesModel currentData, LivesCreated @event) =>
    new() { Id = @event.StreamId, Name = @event.Name, Changes = 1 };

  public LivesModel Apply(LivesModel currentData, LivesRenamed @event) =>
    new() { Id = @event.StreamId, Name = @event.Name, Changes = currentData.Changes + 1 };

  public LivesModel Apply(LivesModel currentData, LivesBroken @event) =>
    throw new InvalidOperationException("this event cannot be applied");

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesDeleted @event) => ModelAction.Delete;

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesDeletedAs @event) =>
    (new LivesModel { Id = @event.StreamId, Name = @event.Name, Changes = currentData.Changes + 1 }, ModelAction.Delete);

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesRestored @event) => ApplyResult<LivesModel>.Undelete();

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesRestoredAs @event) =>
    ApplyResult<LivesModel>.Undelete(new LivesModel { Id = @event.StreamId, Name = @event.Name, Changes = currentData.Changes + 1 });

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesReopened @event) =>
    ApplyResult<LivesModel>.Resurrect(new LivesModel { Id = @event.StreamId, Name = @event.Name, Changes = 100 });

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesReopenedBare @event) => ModelAction.Resurrect;

  public ApplyResult<LivesModel> Apply(LivesModel currentData, LivesPurged @event) => ModelAction.Purge;
}

/// <summary>
/// Framework-owned soft delete (#3063) over the real generated runner: a delete moves the live record aside as a deleted
/// record keyed by the deleting event, later events are skipped and counted, an undelete restores the most recent deleted
/// record and keeps folding from it, a resurrect starts a new life beside the deleted ones, and a purge removes every
/// life. Live drain, rewind and rebuild produce the same records.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
public class SoftDeleteRunnerTests {
  private const string PERSPECTIVE_NAME = nameof(LivesPerspective);

  [Test]
  public async Task Delete_MovesTheLiveRecordAside_KeyedByTheDeletingEvent_AndDatedAtItsTimeAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted], CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull()
      .Because("a deleted stream has no live record");
    var record = harness.Rows.Deleted(streamId).Single();
    await Assert.That(record.DeletedId).IsEqualTo(deleted.MessageId.Value);
    await Assert.That(record.DeletedAt).IsEqualTo(new DateTimeOffset(_timeOf(deleted), TimeSpan.Zero))
      .Because("deleted_at is the deleting event's business time, so a rebuild reproduces it");
    await Assert.That(record.Model.Name).IsEqualTo("order")
      .Because("a Delete with no model keeps the current model as the deleted record's final state");
  }

  [Test]
  public async Task Delete_WithAModel_KeepsThatModelAsTheDeletedRecordsFinalStateAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }),
      _envelope(new LivesDeletedAs { StreamId = streamId, Name = "canceled" }),
    ], CancellationToken.None);

    var record = harness.Rows.Deleted(streamId).Single();
    await Assert.That(record.Model.Name).IsEqualTo("canceled");
    await Assert.That(record.Model.Changes).IsEqualTo(2);
  }

  [Test]
  public async Task LaterBatch_AfterDelete_IsSkipped_AndCountedAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }), deleted,
    ], CancellationToken.None);

    var renamed = _envelope(new LivesRenamed { StreamId = streamId, Name = "late" });
    var completion = await harness.Runner.RunWithEventsAsync(
      streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [renamed], CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull()
      .Because("an event after a delete does not silently create a new record");
    await Assert.That(harness.Rows.Deleted(streamId).Single().Model.Name).IsEqualTo("order")
      .Because("the deleted record is not changed by a skipped event");
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.LastEventId).IsEqualTo(renamed.MessageId.Value)
      .Because("the skipped event is done, so the cursor moves past it");
    await Assert.That(harness.Count("whizbang.perspective.deleted_events_skipped")).IsEqualTo(1);
  }

  [Test]
  public async Task SameBatch_DeleteThenFollowUp_SkipsTheFollowUpAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "late" }),
    ], CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull();
    await Assert.That(harness.Rows.Deleted(streamId).Single().Model.Name).IsEqualTo("order");
    await Assert.That(harness.Count("whizbang.perspective.deleted_events_skipped")).IsEqualTo(1);
  }

  [Test]
  public async Task FailingApply_OnADeletedStream_IsSkipped_NotAnErrorAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }), deleted,
    ], CancellationToken.None);
    var broken = _envelope(new LivesBroken { StreamId = streamId });

    var completion = await harness.Runner.RunWithEventsAsync(
      streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [broken], CancellationToken.None);

    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(completion.LastEventId).IsEqualTo(broken.MessageId.Value);
    await Assert.That(harness.Count("whizbang.perspective.deleted_events_skipped")).IsEqualTo(1);
  }

  [Test]
  public async Task Resurrect_AfterDelete_StartsANewLife_BesideTheDeletedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "first" }),
      deleted,
      _envelope(new LivesRenamed { StreamId = streamId, Name = "skipped" }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "second" }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "second-renamed" }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("second-renamed");
    await Assert.That(live.Changes).IsEqualTo(101)
      .Because("the new life folds from the model the Resurrect returned, not from the deleted record");
    var record = harness.Rows.Deleted(streamId).Single();
    await Assert.That(record.DeletedId).IsEqualTo(deleted.MessageId.Value);
    await Assert.That(record.Model.Name).IsEqualTo("first").Because("the deleted record is kept beside the new life");
    await Assert.That(harness.Count("whizbang.perspective.deleted_events_skipped")).IsEqualTo(1);
  }

  [Test]
  public async Task Resurrect_WithNoModel_AfterDelete_StartsTheNewLifeFromAnEmptyModelAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "first" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopenedBare { StreamId = streamId }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "fresh" }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("fresh");
    await Assert.That(live.Changes).IsEqualTo(1)
      .Because("a new life with no model of its own starts from an empty model, not from the deleted record");
    await Assert.That(harness.Rows.Deleted(streamId).Single().Model.Name).IsEqualTo("first");
  }

  [Test]
  public async Task Resurrect_OnALiveStream_IsAnOrdinaryUpdateAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "first" }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "again" }),
    ], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("again");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty();
  }

  [Test]
  public async Task Undelete_RestoresTheDeletedRecord_AndKeepsFoldingFromItAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }), deleted,
    ], CancellationToken.None);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [
      _envelope(new LivesRenamed { StreamId = streamId, Name = "skipped" }),
      _envelope(new LivesRestored { StreamId = streamId }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "restored" }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("restored");
    await Assert.That(live.Changes).IsEqualTo(2)
      .Because("folding continues from the deleted record's state; the event before the undelete was skipped");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty()
      .Because("the undelete moves the deleted record back, so no deleted record remains");
  }

  [Test]
  public async Task Undelete_WithAModel_RestoresThatModelAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesRestoredAs { StreamId = streamId, Name = "reinstated" }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("reinstated");
    await Assert.That(live.Changes).IsEqualTo(2).Because("the Apply saw the deleted record's state as current");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty();
  }

  [Test]
  public async Task Undelete_OnALiveStream_IsAReportedConflict_AndChangesNothingAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    var completion = await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }),
      _envelope(new LivesRestoredAs { StreamId = streamId, Name = "ignored" }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "renamed" }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("renamed");
    await Assert.That(live.Changes).IsEqualTo(2).Because("the refused undelete changed nothing");
    await Assert.That(completion.Status).IsEqualTo(PerspectiveProcessingStatus.Completed);
    await Assert.That(harness.Count("whizbang.perspective.undelete_conflicts")).IsEqualTo(1);
  }

  [Test]
  public async Task Undelete_WhileANewLifeIsLive_IsAReportedConflict_AndKeepsTheDeletedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "first" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "second" }),
      _envelope(new LivesRestored { StreamId = streamId }),
    ], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("second");
    await Assert.That(harness.Rows.Deleted(streamId).Single().Model.Name).IsEqualTo("first");
    await Assert.That(harness.Count("whizbang.perspective.undelete_conflicts")).IsEqualTo(1);
  }

  [Test]
  public async Task DeleteThenUndelete_InOneBatch_LeavesOneLiveRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesRestored { StreamId = streamId }),
    ], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("order");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty();
  }

  [Test]
  public async Task SeveralLives_EachDeleteKeepsItsRecord_AndUndeleteRestoresTheMostRecentAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var first = _envelope(new LivesDeleted { StreamId = streamId });
    var second = _envelope(new LivesDeleted { StreamId = streamId });
    var history = new[] {
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      first,
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
      second,
      _envelope(new LivesReopened { StreamId = streamId, Name = "c" }),
    };
    // One batch per event: every life boundary crosses a batch boundary.
    Guid? cursor = null;
    foreach (var envelope in history) {
      cursor = (await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, cursor, [envelope], CancellationToken.None)).LastEventId;
    }

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("c");
    var deleted = harness.Rows.Deleted(streamId);
    await Assert.That(deleted.Select(r => (r.DeletedId, r.Model.Name)).ToList())
      .IsEquivalentTo(new List<(Guid, string)> { (first.MessageId.Value, "a"), (second.MessageId.Value, "b") });
  }

  [Test]
  public async Task Undelete_AfterSeveralLives_RestoresTheMostRecentlyDeletedAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var first = _envelope(new LivesDeleted { StreamId = streamId });
    var second = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      first,
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
      second,
    ], CancellationToken.None);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, second.MessageId.Value,
      [_envelope(new LivesRestored { StreamId = streamId })], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("b");
    await Assert.That(harness.Rows.Deleted(streamId).Single().DeletedId).IsEqualTo(first.MessageId.Value);
  }

  [Test]
  public async Task Delete_WithNoModel_OnANewStream_WritesNothingAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null,
      [_envelope(new LivesDeleted { StreamId = streamId })], CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull();
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty()
      .Because("no Apply produced a model, so no record is stored, deleted or live (#1677)");
  }

  [Test]
  public async Task Purge_AfterSeveralLives_RemovesEveryLifeAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
    ], CancellationToken.None);
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null,
      [_envelope(new LivesPurged { StreamId = streamId })], CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull();
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty().Because("a purge removes every life of the stream");
  }

  [Test]
  public async Task PurgeThenResurrect_InOneBatch_LeavesOnlyTheNewLiveRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
    ], CancellationToken.None);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesPurged { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "c" }),
    ], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("c");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty()
      .Because("the purge removed every earlier life before the resurrect started the stream over");
  }

  [Test]
  public async Task Rebuild_ReproducesTheRecordsLiveProducedAsync() {
    var streamId = Guid.CreateVersion7();
    var live = new Harness();
    var rebuilt = new Harness(live.Events);
    var history = new[] {
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "a2" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "skipped" }),
      _envelope(new LivesRestored { StreamId = streamId }),
      _envelope(new LivesDeletedAs { StreamId = streamId, Name = "a-final" }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopenedBare { StreamId = streamId }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "c" }),
    };
    Guid? cursor = null;
    foreach (var envelope in history) {
      await live.Events.AppendAsync(streamId, envelope);
      cursor = (await live.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, cursor, [envelope], CancellationToken.None)).LastEventId;
    }

    await rebuilt.Runner.RunRebuildAsync(streamId, PERSPECTIVE_NAME, CancellationToken.None);

    await Assert.That(rebuilt.Rows.Snapshot(streamId)).IsEquivalentTo(live.Rows.Snapshot(streamId))
      .Because("a rebuild splits the stream into lives at each Delete and Resurrect, and produces the records live did");
  }

  [Test]
  public async Task Rebuild_OverStaleLives_ReplacesThemWithTheLivesTheHistoryProducesAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Events.AppendAsync(streamId, created);
    await harness.Events.AppendAsync(streamId, deleted);
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted], CancellationToken.None);
    // A stale record no event of the history produces, and a live record the history no longer leaves.
    harness.Rows.Put(streamId, deleted.MessageId.Value, new LivesModel { Id = streamId, Name = "stale" }, DateTimeOffset.UnixEpoch);
    harness.Rows.Put(streamId, null, new LivesModel { Id = streamId, Name = "stale-live" }, null);

    await harness.Runner.RunRebuildAsync(streamId, PERSPECTIVE_NAME, CancellationToken.None);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(streamId)).IsNull();
    var record = harness.Rows.Deleted(streamId).Single();
    await Assert.That(record.Model.Name).IsEqualTo("a");
    await Assert.That(record.DeletedAt).IsEqualTo(new DateTimeOffset(_timeOf(deleted), TimeSpan.Zero));
  }

  [Test]
  public async Task Rewind_ReproducesTheLivesItsEventsCloseAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "b" });
    foreach (var envelope in new[] { created, deleted, reopened }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted, reopened], CancellationToken.None);
    var before = harness.Rows.Snapshot(streamId);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, created.MessageId.Value, CancellationToken.None);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEquivalentTo(before);
  }

  [Test]
  public async Task Rebuild_OfAStreamThatEndsDeleted_LeavesItsArchivedRecordArchived_AndWritesNothingAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }));
    harness.Rows.Archive(streamId, history[1]);

    await _rebuildAsync(harness, streamId);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEmpty()
      .Because("the deleted record the rebuild reproduces is archived, so it is not written back into the table");
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Rebuild_AcrossAnArchivedLife_LeavesItArchived_AndKeepsTheLaterLifeLiveAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "b2" }));
    harness.Rows.Archive(streamId, history[1]);
    var before = harness.Rows.Snapshot(streamId);

    await _rebuildAsync(harness, streamId);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEquivalentTo(before)
      .Because("the live record stays the later life's, and the archived life is not written back beside it");
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Rebuild_OverALiveRecordTheHistoryEndsDeletedAt_RemovesIt_AndLeavesTheArchivedRecordArchivedAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }));
    harness.Rows.Archive(streamId, history[1]);
    // A live record the history no longer leaves: the rebuild moves it to the archived life, which is not kept here.
    harness.Rows.Put(streamId, null, new LivesModel { Id = streamId, Name = "stale-live" }, null);

    await _rebuildAsync(harness, streamId);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEmpty();
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Rebuild_ThatWritesNoDeletedRecord_NeverAsksTheArchiveAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    foreach (var envelope in new[] {
        _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
        _envelope(new LivesDeleted { StreamId = streamId }),
        _envelope(new LivesRestored { StreamId = streamId }) }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }

    await _rebuildAsync(harness, streamId);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("a");
    await Assert.That(harness.Rows.ArchiveAsks).IsEqualTo(0)
      .Because("a write of lives that leaves no record deleted has nothing to ask the archive");
  }

  [Test]
  public async Task Rebuild_ThatWritesADeletedRecord_AsksTheArchiveOnceAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    foreach (var envelope in new[] {
        _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
        _envelope(new LivesDeleted { StreamId = streamId }) }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }

    await _rebuildAsync(harness, streamId);

    await Assert.That(harness.Rows.Deleted(streamId).Single().Model.Name).IsEqualTo("a");
    await Assert.That(harness.Rows.ArchiveAsks).IsEqualTo(1);
  }

  [Test]
  public async Task Rewind_AcrossAnArchivedLife_LeavesItArchived_AndKeepsTheLaterLifeLiveAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }),
      _envelope(new LivesRenamed { StreamId = streamId, Name = "b2" }));
    harness.Rows.Archive(streamId, history[1]);
    var before = harness.Rows.Snapshot(streamId);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, history[0], CancellationToken.None);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEquivalentTo(before)
      .Because("a rewind across the archived life writes the later life over the live record, and nothing beside it");
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Rewind_OfAStreamThatEndsDeleted_WritesNothingForItsArchivedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }));
    harness.Rows.Archive(streamId, history[1]);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, history[0], CancellationToken.None);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEmpty();
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Rewind_OverALiveRecordTheHistoryEndsDeletedAt_RemovesIt_AndLeavesTheArchivedRecordArchivedAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }));
    harness.Rows.Archive(streamId, history[1]);
    harness.Rows.Put(streamId, null, new LivesModel { Id = streamId, Name = "stale-live" }, null);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, history[0], CancellationToken.None);

    await Assert.That(harness.Rows.Snapshot(streamId)).IsEmpty();
    List<Guid> expected = [history[1]];
    await Assert.That(harness.Rows.Archived(streamId)).IsEquivalentTo(expected);
  }

  [Test]
  public async Task Undelete_OfAnArchivedRecord_PutsItBack_AndKeepsFoldingFromItAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }));
    harness.Rows.Archive(streamId, history[1]);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, history[1], [
      _envelope(new LivesRenamed { StreamId = streamId, Name = "skipped" }),
      _envelope(new LivesRestored { StreamId = streamId }),
    ], CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live!.Name).IsEqualTo("a").Because("the undelete continues from the archived record's state");
    await Assert.That(harness.Rows.Archived(streamId)).IsEmpty().Because("the undeleted record left the archive");
    await Assert.That(harness.Rows.Deleted(streamId)).IsEmpty();
  }

  [Test]
  public async Task PurgeThenResurrect_InOneBatch_RemovesTheArchivedRecordsTooAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var history = await _liveAsync(harness, streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }),
      _envelope(new LivesDeleted { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "b" }));
    harness.Rows.Archive(streamId, history[1]);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, history[2], [
      _envelope(new LivesPurged { StreamId = streamId }),
      _envelope(new LivesReopened { StreamId = streamId, Name = "c" }),
    ], CancellationToken.None);

    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("c");
    await Assert.That(harness.Rows.Archived(streamId)).IsEmpty()
      .Because("the purge removed every earlier life, the archived one included");
  }

  [Test]
  public async Task StreamFold_OfADeletedStream_SeesNoModel_UntilAnUndeleteAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Events.AppendAsync(streamId, created);
    await harness.Events.AppendAsync(streamId, deleted);
    var fold = (IPerspectiveStreamFold<LivesModel>)harness.Runner;

    var whileDeleted = await fold.FoldAsync(streamId, [], CancellationToken.None);
    var restored = await fold.FoldAsync(streamId, [
      new PendingStreamEvent(Guid.CreateVersion7(), new LivesRestored { StreamId = streamId }),
    ], CancellationToken.None);

    await Assert.That(whileDeleted).IsNull().Because("a deleted stream has no live model to read");
    await Assert.That(restored!.Name).IsEqualTo("order");
  }

  // A stream whose only record the store holds is a deleted one: the fold starts from it, deleted, and decides each later
  // event as the live apply does: an undelete shows its state again, a resurrect starts a new life (from the model it
  // returns, or an empty one), and any other event is skipped.
  [Test]
  public async Task StreamFold_OfAStreamWhoseStoredRecordIsDeleted_StartsFromIt_AndDecidesEachEventAsLiveDoesAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    _ = await _deleteAsync(harness, streamId);
    var fold = (IPerspectiveStreamFold<LivesModel>)harness.Runner;

    var whileDeleted = await fold.FoldAsync(streamId, [], CancellationToken.None);
    var skipped = await fold.FoldAsync(streamId, [
      new PendingStreamEvent(Guid.CreateVersion7(), new LivesRenamed { StreamId = streamId, Name = "renamed" }),
    ], CancellationToken.None);
    var restored = await fold.FoldAsync(streamId, [
      new PendingStreamEvent(Guid.CreateVersion7(), new LivesRestored { StreamId = streamId }),
    ], CancellationToken.None);
    var reopened = await fold.FoldAsync(streamId, [
      new PendingStreamEvent(Guid.CreateVersion7(), new LivesReopened { StreamId = streamId, Name = "again" }),
    ], CancellationToken.None);
    var reopenedBare = await fold.FoldAsync(streamId, [
      new PendingStreamEvent(Guid.CreateVersion7(), new LivesReopenedBare { StreamId = streamId }),
    ], CancellationToken.None);

    await Assert.That(whileDeleted).IsNull().Because("the stream's only record is deleted");
    await Assert.That(skipped).IsNull().Because("an event that neither undeletes nor starts a new life is skipped");
    await Assert.That(restored!.Name).IsEqualTo("order").Because("an undelete continues from the stored deleted record");
    await Assert.That((reopened!.Name, reopened.Changes)).IsEqualTo(("again", 100)).Because("a resurrect starts a new life from its model");
    await Assert.That(reopenedBare).IsNotNull().Because("a resurrect with no model of its own starts the new life from an empty one");
    await Assert.That(reopenedBare!.Name).IsEqualTo(string.Empty);
  }

  // A replay decides a resurrect on a deleted record as the live apply does: one with no model of its own starts the new
  // life from an empty model.
  // A rewind decides a resurrect on a deleted record as the live apply does: one with no model of its own starts the new
  // life from an empty model.
  [Test]
  public async Task Rewind_AResurrectWithNoModelAfterADelete_StartsTheNewLifeFromAnEmptyModelAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopenedBare { StreamId = streamId });
    foreach (var envelope in new[] { created, deleted, reopened }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted, reopened], CancellationToken.None);
    var before = harness.Rows.Snapshot(streamId);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, created.MessageId.Value, CancellationToken.None);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That((live!.Name, live.Changes)).IsEqualTo((string.Empty, 0));
    await Assert.That(harness.Rows.Snapshot(streamId)).IsEquivalentTo(before).Because("the rewind reproduces what live produced");
  }

  [Test]
  public async Task Rebuild_AResurrectWithNoModelAfterADelete_StartsTheNewLifeFromAnEmptyModelAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopenedBare { StreamId = streamId });
    foreach (var envelope in new[] { created, deleted, reopened }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }

    await _rebuildAsync(harness, streamId);

    var live = await harness.Rows.GetByStreamIdAsync(streamId);
    await Assert.That(live).IsNotNull().Because("the bare resurrect started a live record beside the deleted one");
    await Assert.That((live!.Name, live.Changes)).IsEqualTo((string.Empty, 0));
    var deletedRecords = harness.Rows.Deleted(streamId);
    await Assert.That(deletedRecords.Count).IsEqualTo(1);
    await Assert.That((deletedRecords[0].DeletedId, deletedRecords[0].Model.Name)).IsEqualTo(((Guid?)deleted.MessageId.Value, "order"));
  }

  // #3028 A.7: a record write records its absence in its own statement. A delete of the live record, or of a record the
  // batch made, is a departure at the deleting event; an undelete is a return at the undeleting event. A model with no
  // collective records nothing, nor does a write that keeps the record where it was, or a new life beside a deleted one.
  [Test]
  public async Task Absences_ADeleteDeparts_AtItsDeletingEvent_AndAnUndeleteReturns_AtItsUndeletingEventAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(collectives: new TypesOnlyApplier(["Tests.Collective"]));
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var restored = _envelope(new LivesRestored { StreamId = streamId });

    await _liveAsync(harness, streamId, created, deleted);
    var departure = harness.Rows.Absences[^1];
    await _liveAsync(harness, streamId, restored);
    var arrival = harness.Rows.Absences[^1];

    await Assert.That(harness.Rows.Absences[0]).IsNull().Because("a write of the live record that stays live records no absence");
    await Assert.That(departure).IsNotNull();
    await Assert.That(departure!.Departure!.Value.Kind).IsEqualTo(CollectiveAbsenceKind.SoftDeleted);
    await Assert.That(departure.Departure.Value.LeftEventId).IsEqualTo(deleted.MessageId.Value);
    await Assert.That(departure.ReturnEventId).IsNull();
    await Assert.That(arrival).IsNotNull();
    await Assert.That(arrival!.Departure).IsNull();
    await Assert.That(arrival.ReturnEventId).IsEqualTo(restored.MessageId.Value);
  }

  [Test]
  public async Task Absences_ARecordMadeAndDeletedInOneBatch_DepartsAtItsDeletingEventAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(collectives: new TypesOnlyApplier(["Tests.Collective"]));
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Events.AppendAsync(streamId, created);
    await harness.Events.AppendAsync(streamId, deleted);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted], CancellationToken.None);

    var departure = harness.Rows.Absences.Single(a => a is not null);
    await Assert.That(departure!.Departure!.Value.LeftEventId).IsEqualTo(deleted.MessageId.Value)
      .Because("a record the batch made and deleted was never live in its table, and still departs");
  }

  // A record the batch makes, deletes and undeletes is inserted live. Its write carries the undelete as its return, with no
  // departure: it was never in its table, so the return finds no absence of its to close.
  [Test]
  public async Task Absences_ARecordMadeDeletedAndUndeletedInOneBatch_ReturnsAtItsUndeleteWithNoDepartureAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(collectives: new TypesOnlyApplier(["Tests.Collective"]));
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var restored = _envelope(new LivesRestored { StreamId = streamId });
    foreach (var envelope in new[] { created, deleted, restored }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted, restored], CancellationToken.None);

    var change = harness.Rows.Absences.Single(a => a is not null);
    await Assert.That(change!.Departure).IsNull();
    await Assert.That(change.ReturnEventId).IsEqualTo(restored.MessageId.Value);
    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("order");
  }

  [Test]
  public async Task Absences_ANewLifeBesideADeletedRecord_AndAModelWithNoCollective_RecordNoneAsync() {
    var streamId = Guid.CreateVersion7();
    var other = Guid.CreateVersion7();
    var harness = new Harness(collectives: new TypesOnlyApplier(["Tests.Collective"]));
    var noCollectives = new Harness(collectives: new TypesOnlyApplier([]));
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "again" });

    await _liveAsync(harness, streamId, created, deleted);
    var before = harness.Rows.Absences.Count;
    await _liveAsync(harness, streamId, reopened);
    await _liveAsync(noCollectives, other,
      _envelope(new LivesCreated { StreamId = other, Name = "order" }), _envelope(new LivesDeleted { StreamId = other }));
    var bounced = Guid.CreateVersion7();
    var bounces = new Harness(collectives: new TypesOnlyApplier(["Tests.Collective"]));
    await _liveAsync(bounces, bounced, _envelope(new LivesCreated { StreamId = bounced, Name = "order" }));
    var (leaves, returns) = (_envelope(new LivesDeleted { StreamId = bounced }), _envelope(new LivesRestored { StreamId = bounced }));
    await bounces.Events.AppendAsync(bounced, leaves);
    await bounces.Events.AppendAsync(bounced, returns);
    await bounces.Runner.RunWithEventsAsync(bounced, PERSPECTIVE_NAME, null, [leaves, returns], CancellationToken.None);

    await Assert.That(harness.Rows.Absences.Skip(before).All(a => a is null)).IsTrue()
      .Because("a new life is a new record: it neither leaves nor comes back");
    await Assert.That(noCollectives.Rows.Absences.All(a => a is null)).IsTrue()
      .Because("a model with no collective has nothing to be absent from");
    await Assert.That(bounces.Rows.Absences.All(a => a is null)).IsTrue()
      .Because("a live record deleted and undeleted in one batch is live where it was: it never left its table");
  }

  // #3028 H43: a rewind that moves records between lives writes each decision with the record whose life it was made on.
  // A decision made after a resurrect is the new live record's, and rides the live write; the deleted record's write
  // carries none.
  [Test]
  public async Task Rewind_ADecisionMadeOnTheLiveRecord_RidesItsWrite_NotTheDeletedRecordsAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness(collectives: new DecidingAfterTheLastEventApplier());
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "order" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "again" });
    foreach (var envelope in new[] { created, deleted, reopened }) {
      await harness.Events.AppendAsync(streamId, envelope);
    }
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted, reopened], CancellationToken.None);
    harness.Rows.DecisionWrites.Clear();

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, created.MessageId.Value, CancellationToken.None);

    var writes = harness.Rows.DecisionWrites;
    var live = writes.Where(w => w.ToKey is null || w.ToKey == PerspectiveLives.LiveKey).ToList();
    var deletedWrites = writes.Where(w => w.ToKey == deleted.MessageId.Value).ToList();
    await Assert.That(live.Count).IsEqualTo(1);
    await Assert.That(live[0].Decisions!.Decisions.Select(d => d.ApplyId).ToList()).IsEquivalentTo([7L])
      .Because("the decision was made on the live record's life");
    await Assert.That(deletedWrites.All(w => w.Decisions is null)).IsTrue();
  }

  /// <summary>Adds one apply decided again after the replay's last stream event, and decides it reached.</summary>
  private sealed class DecidingAfterTheLastEventApplier : ICollectiveReplayApplier {
    private bool _served;

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CancellationToken cancellationToken) {
      if (_served || streamEvents.Count == 0) {
        return Task.FromResult(streamEvents);
      }
      _served = true;
      var anchor = streamEvents[^1];
      var decided = _envelope(new RedecidedCollectiveEvent(
        new RunnerBase.RbCollective(), "entry", 7, anchor.MessageId.Value, anchor.LocalCommitSequence, wasReached: false));
      return Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>([.. streamEvents, decided]);
    }

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) {
      ((RedecidedCollectiveEvent)collectiveEvent).Reached = true;
      return currentModel;
    }

    public IReadOnlyList<string> CollectiveEventTypeNamesFor(string modelTypeName) => ["Tests.Collective"];
  }

  /// <summary>A collective replay applier that names the model's collectives and folds nothing.</summary>
  private sealed class TypesOnlyApplier(IReadOnlyList<string> types) : ICollectiveReplayApplier {
    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) => currentModel;

    public IReadOnlyList<string> CollectiveEventTypeNamesFor(string modelTypeName) => types;
  }

  [Test]
  public async Task APreparedPair_TheBatchFoundADeletedRecordFor_RunsPerPairAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = await _deleteAsync(harness, streamId);
    var batch = new LivesBatch { Deleted = true };
    var readsBefore = harness.Rows.DeletedReads;

    var prepared = await harness.Runner.PrepareAsync(
      streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [_envelope(new LivesRenamed { StreamId = streamId, Name = "late" })], batch);

    await Assert.That(prepared.PerPairReason).IsEqualTo(PerspectivePerPairReason.DeletedStream);
    await Assert.That(batch.DeletedAsks).IsEqualTo(1);
    await Assert.That(harness.Rows.DeletedReads - readsBefore).IsEqualTo(0)
      .Because("only the stream's own run continues a deleted record, so the prepare does not read it");
  }

  [Test]
  public async Task ABatchedRun_TheBatchFoundADeletedRecordFor_ContinuesItAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    await _deleteAsync(harness, streamId);
    var batch = new LivesBatch { Deleted = true };
    var readsBefore = harness.Rows.DeletedReads;

    await harness.Runner.RunRebuildWithEventsAsync(
      streamId, PERSPECTIVE_NAME, [_envelope(new LivesRestored { StreamId = streamId })], batch);

    await Assert.That(batch.DeletedAsks).IsEqualTo(1);
    await Assert.That(harness.Rows.DeletedReads - readsBefore).IsEqualTo(1).Because("a run that continues the record reads it");
    await Assert.That((await harness.Rows.GetByStreamIdAsync(streamId))!.Name).IsEqualTo("order")
      .Because("the deleted record is continued, and the undelete restores it");
  }

  [Test]
  public async Task APreparedPair_TheBatchFoundNoDeletedRecordFor_IsNeverReadForOneAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var batch = new LivesBatch { Deleted = false };

    var prepared = await harness.Runner.PrepareAsync(
      streamId, PERSPECTIVE_NAME, Guid.CreateVersion7(), [_envelope(new LivesRenamed { StreamId = streamId, Name = "new" })], batch);

    await Assert.That(prepared.PerPairReason).IsNotEqualTo(PerspectivePerPairReason.DeletedStream);
    await Assert.That(batch.DeletedAsks).IsEqualTo(1);
    await Assert.That(harness.Rows.DeletedReads).IsEqualTo(0)
      .Because("the batch answered for every missing row at once, so this stream is not read on its own");
  }

  [Test]
  public async Task APreparedPair_TheBatchCannotAnswerFor_IsReadForItsDeletedRecordAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deleted = await _deleteAsync(harness, streamId);
    var readsBefore = harness.Rows.DeletedReads;

    var prepared = await harness.Runner.PrepareAsync(
      streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [_envelope(new LivesRenamed { StreamId = streamId, Name = "late" })],
      new AnswerlessLivesBatch());

    await Assert.That(prepared.PerPairReason).IsEqualTo(PerspectivePerPairReason.DeletedStream);
    await Assert.That(harness.Rows.DeletedReads - readsBefore).IsEqualTo(1)
      .Because("a batch state that cannot answer leaves the stream to its own read");
  }

  /// <summary>Creates and deletes the stream, and returns the deleting event.</summary>
  private static async Task<MessageEnvelope<IEvent>> _deleteAsync(Harness harness, Guid streamId) {
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      _envelope(new LivesCreated { StreamId = streamId, Name = "order" }), deleted,
    ], CancellationToken.None);
    return deleted;
  }

  /// <summary>A batch whose row read cannot answer and whose deleted-record answer is set by the test.</summary>
  private sealed class LivesBatch : AnswerlessLivesBatch, IPerspectiveBatchState {
    public bool? Deleted { get; init; }
    public int DeletedAsks { get; private set; }

    public Task<bool?> HasDeletedLifeAsync<TModel>(
        IPerspectiveStore<TModel> store, Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
        where TModel : class {
      DeletedAsks++;
      return Task.FromResult(Deleted);
    }
  }

  /// <summary>A batch that answers nothing, its deleted-record answer the interface's default.</summary>
  private class AnswerlessLivesBatch : IPerspectiveBatchState {
    public bool IsKnownNew(Guid streamId, string perspectiveName) => false;

    public Task<PerspectiveStoredRow<TModel>?> ReadRowAsync<TModel>(
        IPerspectiveStore<TModel> store, Guid streamId, string perspectiveName, CancellationToken cancellationToken = default)
        where TModel : class => Task.FromResult<PerspectiveStoredRow<TModel>?>(null);

    public Task<bool?> IsPurgedAsync(IPerspectivePurgeMarkerStore markers, Guid streamId, string perspectiveName,
        CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);

    public Task<bool?> HasHistoryBeforeAsync(IEventStore eventStore, Guid streamId, string perspectiveName, Guid beforeEventId,
        IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) => Task.FromResult<bool?>(null);

    public Task<PerspectiveCommitSequence?> CommitSequenceOfAsync(IEventStore eventStore, Guid eventId,
        CancellationToken cancellationToken = default) => Task.FromResult<PerspectiveCommitSequence?>(null);
  }

  // -------------------------------------------------------------------------------------------

  // ===== #3028: a record's life is the event that started it, carried through every fold =====

  [Test]
  public async Task LifeIds_ANewRecord_TakesItsFirstEvent_AndTheDeletedRecordKeepsItAfterANewLifeAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "b" });

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [
      created, _envelope(new LivesRenamed { StreamId = streamId, Name = "a-2" }), deleted, reopened,
    ], CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, deleted.MessageId.Value)).IsEqualTo(created.MessageId.Value.ToString("D"))
      .Because("the deleted record keeps the life its first event started; the delete never renames it");
    await Assert.That(harness.Rows.LifeOf(streamId, PerspectiveLives.LiveKey)).IsEqualTo(reopened.MessageId.Value.ToString("D"))
      .Because("a Resurrect starts a new life, named by itself");
  }

  [Test]
  public async Task LifeIds_AnUndeleteInALaterBatch_ContinuesTheDeletedRecordsLifeAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [created, deleted], CancellationToken.None);

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, deleted.MessageId.Value, [
      _envelope(new LivesRestored { StreamId = streamId }), _envelope(new LivesRenamed { StreamId = streamId, Name = "back" }),
    ], CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, PerspectiveLives.LiveKey)).IsEqualTo(created.MessageId.Value.ToString("D"))
      .Because("an undelete continues the deleted record's life");
  }

  [Test]
  public async Task LifeIds_APurgeThenAResurrect_StartsTheLifeAtTheResurrectAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null,
      [_envelope(new LivesCreated { StreamId = streamId, Name = "a" })], CancellationToken.None);
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "c" });

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null,
      [_envelope(new LivesPurged { StreamId = streamId }), reopened], CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, PerspectiveLives.LiveKey)).IsEqualTo(reopened.MessageId.Value.ToString("D"))
      .Because("a purge ends every life, and the resurrect after it starts the next");
  }

  [Test]
  public async Task LifeIds_ADeleteThatMakesTheRecord_StartsItsLifeAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var deletedAs = _envelope(new LivesDeletedAs { StreamId = streamId, Name = "born-deleted" });

    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, [deletedAs], CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, deletedAs.MessageId.Value)).IsEqualTo(deletedAs.MessageId.Value.ToString("D"));
  }

  [Test]
  public async Task LifeIds_ARecordWrittenBeforeLifeIds_KeepsTheLifeItsStampsNameAsync() {
    var live = Guid.CreateVersion7();
    var deletedStream = Guid.CreateVersion7();
    var deletedId = Guid.CreateVersion7();
    var harness = new Harness(rows: new LivesRowStore { TracksVersions = true });
    harness.Rows.SeedWithoutLife(live, PerspectiveLives.LiveKey, new LivesModel { Id = live, Name = "old", Changes = 1 }, null, Guid.CreateVersion7());
    harness.Rows.SeedWithoutLife(deletedStream, deletedId, new LivesModel { Id = deletedStream, Name = "old", Changes = 1 },
      DateTimeOffset.UnixEpoch, deletedId);

    await harness.Runner.RunWithEventsAsync(live, PERSPECTIVE_NAME, null,
      [_envelope(new LivesRenamed { StreamId = live, Name = "new" })], CancellationToken.None);
    await harness.Runner.RunWithEventsAsync(deletedStream, PERSPECTIVE_NAME, null,
      [_envelope(new LivesRestored { StreamId = deletedStream })], CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(live, PerspectiveLives.LiveKey)).IsEqualTo(Guid.Empty.ToString("D"))
      .Because("a live record with no recorded life is the life that was live when life ids began");
    await Assert.That(harness.Rows.LifeOf(deletedStream, PerspectiveLives.LiveKey)).IsEqualTo(deletedId.ToString("D"))
      .Because("a deleted record with no recorded life is named by the event that deleted it, as its stamps name it");
  }

  [Test]
  public async Task LifeIds_ARewindFromTheStreamsStart_FindsTheSameLivesAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var deleted = _envelope(new LivesDeleted { StreamId = streamId });
    var restored = _envelope(new LivesRestored { StreamId = streamId });
    var deletedAgain = _envelope(new LivesDeleted { StreamId = streamId });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "b" });
    var history = new[] { created, deleted, restored, deletedAgain, reopened };
    foreach (var envelope in history) {
      await harness.Events.AppendAsync(streamId, envelope);
    }
    await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, null, history, CancellationToken.None);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, created.MessageId.Value, CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, deletedAgain.MessageId.Value)).IsEqualTo(created.MessageId.Value.ToString("D"))
      .Because("the replay continues the first life through the undelete and deletes it again");
    await Assert.That(harness.Rows.LifeOf(streamId, PerspectiveLives.LiveKey)).IsEqualTo(reopened.MessageId.Value.ToString("D"));
  }

  [Test]
  public async Task LifeIds_ARewindAcrossAPurge_StartsTheLifeAtTheResurrectAfterItAsync() {
    var streamId = Guid.CreateVersion7();
    var harness = new Harness();
    var created = _envelope(new LivesCreated { StreamId = streamId, Name = "a" });
    var reopened = _envelope(new LivesReopened { StreamId = streamId, Name = "c" });
    var bornDeleted = Guid.CreateVersion7();
    var deletedAs = _envelope(new LivesDeletedAs { StreamId = bornDeleted, Name = "x" });
    var history = new[] { created, _envelope(new LivesPurged { StreamId = streamId }), reopened };
    foreach (var envelope in history) {
      await harness.Events.AppendAsync(streamId, envelope);
    }
    await harness.Events.AppendAsync(bornDeleted, deletedAs);

    await harness.Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, created.MessageId.Value, CancellationToken.None);
    await harness.Runner.RewindAndRunAsync(bornDeleted, PERSPECTIVE_NAME, deletedAs.MessageId.Value, CancellationToken.None);

    await Assert.That(harness.Rows.LifeOf(streamId, PerspectiveLives.LiveKey)).IsEqualTo(reopened.MessageId.Value.ToString("D"));
    await Assert.That(harness.Rows.LifeOf(bornDeleted, deletedAs.MessageId.Value)).IsEqualTo(deletedAs.MessageId.Value.ToString("D"))
      .Because("a replayed delete that makes the record starts its life");
  }

  // ===== #3360: a deleted record keeps the events counted toward its stream's next snapshot =====

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task AStreamDeletedAndUndeleted_KeepsItsSnapshotCount_ThroughTheDeletedRecordAsync(bool rewound) {
    var streamId = Guid.CreateVersion7();
    var events = new InMemoryEventStore();
    var rows = new LivesRowStore();
    var snapshots = new RunnerBase.RbSnapshots();
    // A new runner for every drain, as the worker makes one.
    Harness Drain() => new(events, rows, snapshots: snapshots,
      snapshotOptions: new PerspectiveSnapshotOptions { SnapshotEveryNEvents = 4, RewindSnapshotIntervalEvents = 0 });
    var history = await _liveAsync(Drain(), streamId,
      _envelope(new LivesCreated { StreamId = streamId, Name = "a" }), _envelope(new LivesRenamed { StreamId = streamId, Name = "b" }));
    var deleted = await _liveAsync(Drain(), streamId, _envelope(new LivesDeleted { StreamId = streamId }));
    if (rewound) {
      await Drain().Runner.RewindAndRunAsync(streamId, PERSPECTIVE_NAME, history[0], CancellationToken.None);
    }
    await Assert.That(rows.Deleted(streamId).Single().DeletedId).IsEqualTo(deleted[0]).Because("the control: the stream is deleted");
    await Assert.That(snapshots.Created).IsEmpty().Because("a stream that ends deleted has no live record to snapshot");

    var restored = await _liveAsync(Drain(), streamId, _envelope(new LivesRestored { StreamId = streamId }));

    await Assert.That(snapshots.Created.Select(static s => s.EventId)).IsEquivalentTo(restored)
      .Because("the undelete is the fourth event applied to the stream since it began");
  }

  private sealed class Harness {
    public InMemoryEventStore Events { get; }
    public LivesRowStore Rows { get; }
    public IPerspectiveRunner Runner { get; }
    public MetricAssertionHelper Metrics { get; }

    public Harness(InMemoryEventStore? events = null, LivesRowStore? rows = null, ICollectiveReplayApplier? collectives = null,
        IPerspectiveSnapshotStore? snapshots = null, PerspectiveSnapshotOptions? snapshotOptions = null) {
      Events = events ?? new InMemoryEventStore();
      Rows = rows ?? new LivesRowStore();
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddSingleton<LivesPerspective>();
      var meterFactory = new TestMeterFactory();
      services.AddSingleton(new PerspectiveMetrics(new WhizbangMetrics(meterFactory)));
      Metrics = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
      var provider = services.BuildServiceProvider();
      // The real generated runner, resolved by name: naming a generated type in source does not
      // compile in a workspace that loads without running the generators (the formatting gate).
      var runnerType = typeof(SoftDeleteRunnerTests).Assembly
        .GetType("Whizbang.Core.Unit.Perspectives.Tests.Generated.LivesPerspectiveRunner", throwOnError: true)!;
      var logger = Activator.CreateInstance(typeof(NullLogger<>).MakeGenericType(runnerType))!;
      var ctor = runnerType.GetConstructors().Single();
      var args = new object?[ctor.GetParameters().Length];
      args[0] = provider;
      args[1] = logger;
      args[2] = Events;
      args[3] = Rows;
      args[4] = provider.GetRequiredService<IServiceScopeFactory>();
      args[6] = snapshots;
      args[7] = snapshotOptions is null ? null : Microsoft.Extensions.Options.Options.Create(snapshotOptions);
      args[9] = collectives;
      Runner = (IPerspectiveRunner)ctor.Invoke(args);
    }

    /// <summary>The perspective's tagged count of the named counter.</summary>
    public double Count(string name) =>
      Metrics.GetByName(name)
        .Where(m => m.Tags.TryGetValue("perspective_name", out var tag) && tag == PERSPECTIVE_NAME)
        .Sum(m => m.Value);
  }

  /// <summary>Rebuilds the stream as the rebuilder runs it, in the rebuild processing mode.</summary>
  private static async Task _rebuildAsync(Harness harness, Guid streamId) {
    var mode = ProcessingModeAccessor.Current;
    ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
    try {
      await harness.Runner.RunRebuildAsync(streamId, PERSPECTIVE_NAME, CancellationToken.None);
    } finally {
      ProcessingModeAccessor.Current = mode;
    }
  }

  /// <summary>Appends each event and applies it live in a batch of its own; returns the events' ids in order.</summary>
  private static async Task<Guid[]> _liveAsync(Harness harness, Guid streamId, params MessageEnvelope<IEvent>[] history) {
    Guid? cursor = null;
    foreach (var envelope in history) {
      await harness.Events.AppendAsync(streamId, envelope);
      cursor = (await harness.Runner.RunWithEventsAsync(streamId, PERSPECTIVE_NAME, cursor, [envelope], CancellationToken.None)).LastEventId;
    }
    return [.. history.Select(static e => e.MessageId.Value)];
  }

  private static long _clock = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

  private static DateTime _timeOf(MessageEnvelope<IEvent> envelope) => envelope.Hops[^1].Timestamp.UtcDateTime;

  /// <summary>
  /// An envelope whose id sorts after every earlier one, dated by its own id's millisecond, so the runner's id order is
  /// the order the test wrote the events in and every event has a distinct business time.
  /// </summary>
  private static MessageEnvelope<IEvent> _envelope(IEvent payload) {
    var at = DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Increment(ref _clock));
    return new() {
      MessageId = MessageId.From(Guid.CreateVersion7(at)),
      Payload = payload,
      Hops = [
        new MessageHop {
          Type = HopType.Current,
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = at,
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    };
  }
}

/// <summary>One stored record of a stream, as the lives-aware test store holds it.</summary>
public sealed record LivesStoredRecord(Guid? DeletedId, DateTimeOffset? DeletedAt, LivesModel Model);

/// <summary>
/// An in-memory store that keeps a stream's lives the way the database drivers do (#3063): records keyed by the stream
/// and <c>deleted_id</c>, the live one under the sentinel, every write landing on the life <see cref="PerspectiveRowLife"/>
/// names for it.
/// </summary>
public sealed class LivesRowStore : IPerspectiveStore<LivesModel> {
  private readonly Dictionary<(Guid StreamId, Guid Key), (LivesModel Model, DateTimeOffset? DeletedAt, PerspectiveMetadata? Metadata)> _rows = [];
  private readonly Dictionary<(Guid StreamId, Guid Key), (LivesModel Model, DateTimeOffset DeletedAt, PerspectiveMetadata? Metadata)> _archived = [];

  /// <summary>
  /// Whether the store reports a row's version as the database drivers do (absent with no live record, present with
  /// one), so a replay inserts a record that is not stored; off, every read is unchecked.
  /// </summary>
  public bool TracksVersions { get; init; }

  /// <summary>The life a record's metadata names (#3028), by its key: the live record's, or a deleted one's.</summary>
  public string? LifeOf(Guid streamId, Guid key) => _rows[(streamId, key)].Metadata?.LifeId;

  /// <summary>Stores a record as a release before life ids wrote it: metadata with no life id.</summary>
  public void SeedWithoutLife(Guid streamId, Guid key, LivesModel model, DateTimeOffset? deletedAt, Guid lastEvent) =>
    _rows[(streamId, key)] = (model, deletedAt, new PerspectiveMetadata { EventId = lastEvent.ToString("D"), EventType = "Earlier" });

  /// <summary>How many times a replay asked which of its deleted records are archived.</summary>
  public int ArchiveAsks { get; private set; }

  /// <summary>Moves a deleted record out of the table into the archive, as the ArchiveSeparately mover does (#3063).</summary>
  public void Archive(Guid streamId, Guid deletedId) {
    var (model, deletedAt, metadata) = _rows[(streamId, deletedId)];
    _rows.Remove((streamId, deletedId));
    _archived[(streamId, deletedId)] = (model, deletedAt!.Value, metadata);
  }

  /// <summary>The stream's archived deleted records, by deleting event.</summary>
  public IReadOnlyList<Guid> Archived(Guid streamId) => [
    .. _archived.Keys.Where(k => k.StreamId == streamId).Select(k => k.Key).Order()];

  public Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default) {
    if (!TracksVersions) {
      return Task.FromResult(PerspectiveApplyRead.Unchecked);
    }
    return Task.FromResult(_rows.TryGetValue((streamId, PerspectiveLives.LiveKey), out var row)
      ? new PerspectiveApplyRead(PerspectiveRowVersion.Of(1), row.Metadata)
      : new PerspectiveApplyRead(PerspectiveRowVersion.Absent, null));
  }

  public Task<IReadOnlyList<PerspectiveArchivedLife<LivesModel>>> ReadArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyList<PerspectiveArchivedLife<LivesModel>>>([
      .. _archived.Where(a => a.Key.StreamId == streamId).OrderByDescending(a => a.Value.DeletedAt)
        .Select(a => new PerspectiveArchivedLife<LivesModel>(a.Key.Key, a.Value.DeletedAt, DateTimeOffset.UnixEpoch, a.Value.Model))]);

  public Task<IReadOnlySet<Guid>> ArchivedLivesAmongAsync(Guid streamId, IReadOnlyCollection<Guid> deletedIds, CancellationToken cancellationToken = default) {
    ArchiveAsks++;
    return Task.FromResult<IReadOnlySet<Guid>>(deletedIds.Where(d => _archived.ContainsKey((streamId, d))).ToHashSet());
  }

  public Task RemoveArchivedLivesAsync(Guid streamId, CancellationToken cancellationToken = default) {
    foreach (var key in _archived.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _archived.Remove(key);
    }
    return Task.CompletedTask;
  }

  /// <summary>The stream's deleted records, oldest deletion first.</summary>
  public IReadOnlyList<LivesStoredRecord> Deleted(Guid streamId) => [
    .. _rows.Where(r => r.Key.StreamId == streamId && r.Key.Key != PerspectiveLives.LiveKey)
      .OrderBy(r => r.Value.DeletedAt).ThenBy(r => r.Key.Key)
      .Select(r => new LivesStoredRecord(r.Key.Key, r.Value.DeletedAt, r.Value.Model))];

  /// <summary>Every record of the stream as comparable text: key, deleted_at and the model's fields.</summary>
  public IReadOnlyList<string> Snapshot(Guid streamId) => [
    .. _rows.Where(r => r.Key.StreamId == streamId)
      .OrderBy(r => r.Key.Key)
      .Select(r => $"{r.Key.Key}|{r.Value.DeletedAt:O}|{r.Value.Model.Name}|{r.Value.Model.Changes}")];

  /// <summary>Stores a record directly, as an earlier write left it.</summary>
  public void Put(Guid streamId, Guid? deletedId, LivesModel model, DateTimeOffset? deletedAt) =>
    _rows[(streamId, PerspectiveLives.ToKey(deletedId))] = (model, deletedAt, null);

  public Task<LivesModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult(_rows.TryGetValue((streamId, PerspectiveLives.LiveKey), out var row) ? row.Model : null);

  public Task<PerspectiveMetadata?> GetMetadataByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult(_rows.TryGetValue((streamId, PerspectiveLives.LiveKey), out var row) ? row.Metadata : null);

  /// <summary>How many times a stream's most recent deleted record was read on its own.</summary>
  public int DeletedReads { get; private set; }

  public Task<PerspectiveStoredLife<LivesModel>?> ReadLatestDeletedLifeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    DeletedReads++;
    var latest = _rows.Where(r => r.Key.StreamId == streamId && r.Key.Key != PerspectiveLives.LiveKey)
      .OrderByDescending(r => r.Value.DeletedAt).ThenByDescending(r => r.Key.Key)
      .Select(r => (KeyValuePair<(Guid, Guid), (LivesModel, DateTimeOffset?, PerspectiveMetadata?)>?)r)
      .FirstOrDefault();
    if (latest is { } found) {
      return Task.FromResult<PerspectiveStoredLife<LivesModel>?>(new PerspectiveStoredLife<LivesModel>(
          found.Key.Item2, found.Value.Item2!.Value, found.Value.Item1,
          new PerspectiveApplyRead(PerspectiveRowVersion.Unchecked, found.Value.Item3, Scope: null)));
    }
    // #3063: a stream whose deleted records are all archived is still deleted; its most recent one is read from there.
    var archived = _archived.Where(a => a.Key.StreamId == streamId).OrderByDescending(a => a.Value.DeletedAt)
      .Select(a => (KeyValuePair<(Guid, Guid), (LivesModel, DateTimeOffset, PerspectiveMetadata?)>?)a).FirstOrDefault();
    return Task.FromResult(archived is { } kept
      ? new PerspectiveStoredLife<LivesModel>(kept.Key.Item2, kept.Value.Item2, kept.Value.Item1,
          new PerspectiveApplyRead(PerspectiveRowVersion.Unchecked, kept.Value.Item3, Scope: null))
      : null);
  }

  public Task RemoveDeletedLivesAsync(Guid streamId, IReadOnlyCollection<Guid>? deletedIds, CancellationToken cancellationToken = default) {
    foreach (var key in _rows.Keys.Where(k => k.StreamId == streamId && k.Key != PerspectiveLives.LiveKey
        && deletedIds?.Contains(k.Key) != false).ToList()) {
      _rows.Remove(key);
    }
    return Task.CompletedTask;
  }

  public Task UpsertAsync(Guid streamId, LivesModel model, CancellationToken cancellationToken = default) =>
    _write(streamId, model, metadata: null);

  public Task UpsertAsync(
      Guid streamId, LivesModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata metadata, CancellationToken cancellationToken = default) =>
    _write(streamId, model, metadata);

  public Task UpsertAsync(
      Guid streamId, LivesModel model, PerspectiveScope scope, bool forceUpdateScope,
      PerspectiveMetadata metadata, PerspectiveRowVersion expectedVersion, CancellationToken cancellationToken = default) =>
    _write(streamId, model, metadata);

  /// <summary>The absence each write recorded in its own statement (#3028 A.7), or null for a write that recorded none.</summary>
  public List<CollectiveRowAbsenceChange?> Absences { get; } = [];

  /// <summary>The life each write landed on (null: the live record in place) and the decisions it carried (#3028 I3).</summary>
  public List<(Guid? ToKey, CollectiveRowDecisionSet? Decisions)> DecisionWrites { get; } = [];

  private Task _write(Guid streamId, LivesModel model, PerspectiveMetadata? metadata) {
    Absences.Add(CollectiveRowAbsences.For(streamId));
    DecisionWrites.Add((PerspectiveRowLife.For(streamId)?.ToKey, CollectiveRowDecisions.For(streamId)));
    var life = PerspectiveRowLife.For(streamId);
    if (life is { FromKey: { } from }) {
      _rows.Remove((streamId, from));
      _archived.Remove((streamId, from));
    }
    var key = life?.ToKey ?? PerspectiveLives.LiveKey;
    _rows[(streamId, key)] = (model, life?.DeletedAt, metadata);
    return Task.CompletedTask;
  }

  public Task UpsertWithPhysicalFieldsAsync(Guid streamId, LivesModel model, IDictionary<string, object?> physicalFieldValues, PerspectiveScope? scope = null, CancellationToken cancellationToken = default) =>
    UpsertAsync(streamId, model, cancellationToken);

  public Task<LivesModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
    Task.FromResult<LivesModel?>(null);

  public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, LivesModel model, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
    Task.CompletedTask;

  public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) {
    foreach (var key in _rows.Keys.Where(k => k.StreamId == streamId).ToList()) {
      _rows.Remove(key);
    }
    return RemoveArchivedLivesAsync(streamId, cancellationToken);
  }

  public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
    Task.CompletedTask;
}
