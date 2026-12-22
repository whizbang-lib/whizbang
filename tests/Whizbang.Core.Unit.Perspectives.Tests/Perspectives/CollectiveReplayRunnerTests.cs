// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// How the generated runner folds the collectives a replay interleaves into a row. A collective is another stream's
/// event: it folds into the row, and it never moves the row's checkpoint, as on the live path, where the set-based sink
/// never touches a row's cursor.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
public class CollectiveReplayRunnerTests {
  private const string FOLDED_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.FoldedPermissionsPerspectiveRunner";
  private const string OVERWRITE_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.OverwritePermissionsPerspectiveRunner";

  // The last UUIDv7 there is (a message id must be one), so any read anchored on it reads nothing.
  private static readonly Guid _lastId = Guid.Parse("ffffffff-ffff-7fff-bfff-ffffffffffff");

  // #1957: the fold after a purge took the collective as the row's last event, so the checkpoint named another stream's
  // event, which may be archived and is never one of the row's own.
  [Test]
  public async Task ARebuild_ACollectiveAfterAPurge_LeavesTheCheckpointOnTheStreamsOwnEventAsync() {
    var applier = new FakeCollectiveApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var revoked = await harness.AppendAsync(userId, new PermissionsRevoked { UserId = userId });
    var collective = applier.Add();

    var completions = await harness.RebuildAsync(userId);

    await Assert.That(harness.Rows.Has(userId)).IsFalse().Because("the control: the purge folded, so the collective met a purged row");
    await Assert.That(completions.Single().EventsProcessed).IsEqualTo(3)
      .Because("the control: the collective was interleaved after the purge and taken by the fold");
    await Assert.That(completions.Single().LastEventId).IsEqualTo(revoked.MessageId.Value)
      .Because("a collective folds without moving the row's checkpoint, after a purge as everywhere else");
    await Assert.That(completions.Single().LastEventId).IsNotEqualTo(collective.MessageId.Value);
  }

  // ===== #1956: a rewind folds the collectives committed after where it starts =====

  [Test]
  public async Task ARewindWithoutASnapshot_FoldsTheCollectivesFromTheStreamsStart_WithoutMovingTheCheckpointAsync() {
    var applier = new FakeCollectiveApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    applier.Add();

    var completion = await harness.RewindAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("write+c")
      .Because("a rewind is a replay, and a replay folds the row's collectives as a rebuild does");
    await Assert.That(applier.Starts.Single().AfterEventId).IsNull().Because("a replay from the start folds every collective");
    await Assert.That(completion.LastEventId).IsEqualTo(last.MessageId.Value)
      .Because("a collective folds into the row without moving its checkpoint");
  }

  /// <summary>
  /// #3256: what a rewind with no snapshot below its trigger replays. A re-sequence that moves a stream's first slot (its
  /// creating event given version 1 by the origin-version fill) rewinds it with nothing below the trigger, so the replay
  /// starts at the stream's start and folds every collective of the row's tenant again, each one counted as an event
  /// replayed: a stream of a few events in a tenant of many collectives reports a replay of the tenant's collectives.
  /// </summary>
  [Test]
  public async Task ARewindWithoutASnapshot_CountsEveryCollectiveOfTheTenantItFoldsAgain_AmongTheEventsReplayedAsync() {
    var applier = new FakeCollectiveApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    const int tenantCollectives = 25;
    for (var i = 0; i < tenantCollectives; i++) {
      applier.Add();
    }

    var completion = await harness.RewindAsync(userId);

    await Assert.That(completion.EventsProcessed).IsEqualTo(2 + tenantCollectives)
      .Because("the stream's own two events and every collective of its tenant are folded again from the stream's start");
    await Assert.That(applier.Applied).IsEqualTo(tenantCollectives);
  }

  [Test]
  public async Task ARewindFromASnapshot_FoldsTheCollectivesCommittedAfterTheSnapshotsEventAsync() {
    var applier = new FakeCollectiveApplier();
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshots = new OneSnapshot(snapshotEventId, new PermissionSetModel { Revision = 5, Permissions = "from-snapshot" });
    var harness = new Harness(applier, snapshots: snapshots);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "admin" });
    applier.Add();

    _ = await harness.RewindAsync(userId);

    await Assert.That(applier.Starts.Single().AfterEventId).IsEqualTo(snapshotEventId)
      .Because("the snapshot already holds the collectives committed before its event");
    await Assert.That(applier.Starts.Single().CollectivesThroughSequence).IsNull()
      .Because("a snapshot that records no collectives mark keeps the snapshot-event rule (#1963)");
    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("admin+c");
  }

  [Test]
  public async Task ARewindOfAnOverwriteOnlyPerspective_WhoseModelHasCollectives_FoldsEveryEventAndTheCollectivesAsync() {
    var applier = new FakeCollectiveApplier { NamesCollectives = true };
    var harness = new Harness(applier, OVERWRITE_RUNNER);
    var userId = TrackedGuid.New().Value;
    for (var revision = 1; revision <= 3; revision++) {
      await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = revision, Permissions = $"perm-{revision}" });
    }
    applier.Add();

    _ = await harness.RewindAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("perm-3+c")
      .Because("a collective committed after the last event changes the row the last event alone would write");
    await Assert.That(harness.Counter.Applies).IsEqualTo(3).Because("the stream is folded in full, collectives and all");
  }

  [Test]
  public async Task ARewindOfAnOverwriteOnlyPerspective_WhoseModelHasNoCollectives_StillAppliesOnlyTheLastEventAsync() {
    var applier = new FakeCollectiveApplier { NamesCollectives = false };
    var harness = new Harness(applier, OVERWRITE_RUNNER);
    var userId = TrackedGuid.New().Value;
    for (var revision = 1; revision <= 3; revision++) {
      await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = revision, Permissions = $"perm-{revision}" });
    }

    _ = await harness.RewindAsync(userId);

    await Assert.That(harness.Counter.Applies).IsEqualTo(1)
      .Because("an applier is registered for the service, but this model has no collective to fold");
    await Assert.That(applier.Starts).IsEmpty();
  }

  // The rewind re-reads the stream after each pass for events appended meanwhile, and the applier hands back every
  // collective after the start on each pass: each folds once. A collective is another stream's event, so it never anchors
  // the next read, even when its id sorts after every event of the stream.
  [Test]
  public async Task ARewindsCatchUpPasses_FoldEachCollectiveOnce_AndNeverAnchorTheReadOnOneAsync() {
    var applier = new FakeCollectiveApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    applier.Collectives.Add(GeneratedRunners.Envelope(new PermissionsBulkGranted(), messageId: MessageId.From(_lastId)));
    // Another writer appends while the first pass applies, so the rewind makes a catch-up pass.
    harness.Counter.OnFirstApply = () => harness.AppendAsync(
      userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" }).GetAwaiter().GetResult();

    _ = await harness.RewindAsync(userId);

    await Assert.That(applier.Starts.Count).IsEqualTo(2).Because("the control: the catch-up pass asked for the collectives again");
    await Assert.That(applier.Applied).IsEqualTo(1).Because("the collective the first pass folded is not folded again");
    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("write")
      .Because("the catch-up read resumes after the stream's own events; anchored on the collective's id it would read nothing after it");
  }

  // A snapshot taken at an event holds the collectives committed before it and none after (#1956), or a rewind from it
  // would fold one of those again.
  [Test]
  public async Task ARewindsSnapshot_IsTheRowAtItsLastEvent_BeforeTheCollectivesCommittedAfterItAsync() {
    var applier = new FakeCollectiveApplier();
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    applier.Add();

    _ = await harness.RewindAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("read+c").Because("the control: the row holds the collective");
    await Assert.That(snapshots.Taken.Single().EventId).IsEqualTo(last.MessageId.Value);
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("read")
      .Because("the collective was committed after the snapshot's event, so a rewind from the snapshot folds it");
  }

  [Test]
  public async Task ARebuildsSnapshot_IsTheRowAtItsLastEvent_BeforeTheCollectivesCommittedAfterItAsync() {
    var applier = new FakeCollectiveApplier();
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots,
      snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true, SnapshotEveryNEvents = 1 });
    var userId = TrackedGuid.New().Value;
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    applier.Add();

    _ = await harness.RebuildAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("read+c").Because("the control: the row holds the collective");
    await Assert.That(snapshots.Taken.Single().EventId).IsEqualTo(last.MessageId.Value);
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("read");
  }

  [Test]
  public async Task AnApplierWrittenBeforeRewindsFoldedCollectives_InterleavesNoneAfterAStartAsync() {
    IReadOnlyList<MessageEnvelope<IEvent>> streamEvents = [GeneratedRunners.Envelope(new PermissionsNoted())];

    ICollectiveReplayApplier minimal = new MinimalApplier();

    var merged = await minimal.InterleaveAfterAsync(
      typeof(PermissionSetModel), streamEvents, new CollectiveReplayStart(TenantId: null), CancellationToken.None);

    await Assert.That(merged).IsSameReferenceAs(streamEvents);
  }

  [Test]
  public async Task AnApplierWrittenBeforeInFlightCollectivesWereKnown_SaysNoneIsInFlightAsync() {
    ICollectiveReplayApplier minimal = new MinimalApplier();

    await Assert.That(minimal.IsInFlight(new PermissionsNoted())).IsFalse()
      .Because("an applier that reads no progress keeps every replay's snapshots as they were");
  }

  // ===== #1963: a live snapshot records how far the row's collectives were complete =====

  [Test]
  public async Task ALiveSnapshot_OfARowWithCollectives_RecordsTheFencesMark_ReadBeforeTheRowAndAgainAfterItsWriteAsync() {
    var fence = new FakeFence(_reading(30, false), _reading(30, false));
    var harness = _liveHarness(fence, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;

    var set = await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.Taken.Single().EventId).IsEqualTo(set.MessageId.Value);
    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsEqualTo(30L)
      .Because("every collective of the row stamped at or below the first read's mark was complete, and none moved before the second");
    await Assert.That(fence.Calls).Count().IsEqualTo(2);
    await Assert.That(fence.Calls[0].After).IsNull();
    await Assert.That(fence.Calls[0].RowReads).IsEqualTo(0).Because("the first read comes before the row is read");
    await Assert.That(fence.Calls[1].After).IsEqualTo(30L).Because("the second read asks whether a collective was stamped past the first's mark");
    await Assert.That(fence.Calls[1].RowWrites).IsEqualTo(1).Because("the second read comes after the row's write");
    await Assert.That(fence.Calls[0].Types).IsEquivalentTo(["PermissionsBulkGranted"]).Because("only the model's collectives can make the snapshot wrong");
    await Assert.That(harness.Deferred()).IsEqualTo(0);
  }

  [Test]
  public async Task ALiveSnapshot_IsDeferred_WhenACollectiveOfTheRowIsInFlightBeforeTheReadAsync() {
    var fence = new FakeFence(_reading(30, true));
    var harness = _liveHarness(fence, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("read").Because("the control: the apply wrote the row");
    await Assert.That(harness.Snapshots.Taken).IsEmpty()
      .Because("the row read while a collective is in flight may hold some of it, and nothing says which");
    await Assert.That(fence.Calls).Count().IsEqualTo(1).Because("a snapshot already deferred needs no second read");
    await Assert.That(harness.Deferred()).IsEqualTo(1).Because("a deferral is counted, so a snapshot that keeps being deferred shows");
  }

  [Test]
  public async Task ALiveSnapshot_IsDeferred_WhenACollectiveOfTheRowMovedByTheReadAfterTheWriteAsync() {
    var fence = new FakeFence(_reading(30, false), _reading(31, true));
    var harness = _liveHarness(fence, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.Taken).IsEmpty()
      .Because("a collective that started or completed between the reads may have changed the row before it was read");
    await Assert.That(harness.Deferred()).IsEqualTo(1);
  }

  [Test]
  public async Task ADeferredSnapshot_StaysDue_AndTheNextQuietApplyTakesItAsync() {
    var fence = new FakeFence(_reading(30, true), _reading(40, false), _reading(40, false));
    var harness = _liveHarness(fence, everyNEvents: 2);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "one" });
    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "two" });
    var third = await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 3, Permissions = "three" });

    await Assert.That(fence.Calls).Count().IsEqualTo(3).Because("the control: the first apply was not due, and the second was deferred");
    await Assert.That(harness.Snapshots.Taken.Single().EventId).IsEqualTo(third.MessageId.Value)
      .Because("a deferred snapshot is still due, so the next apply takes it instead of starting the count again");
    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsEqualTo(40L);
    await Assert.That(harness.Deferred()).IsEqualTo(1);
  }

  [Test]
  public async Task ALiveSnapshot_OfAStoreWithNoStampedEvent_RecordsAMarkOfZero_AndTheSecondReadLooksPastZeroAsync() {
    var fence = new FakeFence(_reading(null, false), _reading(null, false));
    var harness = _liveHarness(fence, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsEqualTo(0L)
      .Because("no collective was complete, so a replay from the snapshot folds every one; no mark at all would mean the snapshot-event rule");
    await Assert.That(fence.Calls[1].After).IsEqualTo(0L).Because("any collective stamped between the reads is past zero");
  }

  [Test]
  public async Task ALiveSnapshot_OfAModelWithNoCollectives_ReadsNoFence_AndRecordsNoMarkAsync() {
    var fence = new FakeFence();
    var harness = _liveHarness(fence, everyNEvents: 1, applier: new FakeCollectiveApplier { NamesCollectives = false });
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsNull();
    await Assert.That(fence.Calls).IsEmpty().Because("a model no collective changes pays nothing for the fence");
  }

  [Test]
  public async Task ALiveSnapshot_InAHostWithNoFence_RecordsNoMarkAsync() {
    var harness = _liveHarness(fence: null, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsNull()
      .Because("without the fence the snapshot cannot say what it holds, so it keeps the snapshot-event rule");
  }

  [Test]
  public async Task ARebuildsSnapshot_ReadsNoFence_AndRecordsNoMarkAsync() {
    var fence = new FakeFence();
    var harness = _liveHarness(fence, everyNEvents: 1);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    _ = await harness.RebuildAsync(userId);

    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsNull()
      .Because("a full rebuild folds every collective in commit order, so its snapshot holds exactly those before its event");
    await Assert.That(fence.Calls).IsEmpty();
  }

  [Test]
  public async Task ABootstrapSnapshot_OfARowWithCollectives_RecordsTheFencesMark_ForTheRowsTenantAsync() {
    var fence = new FakeFence(_reading(30, false), _reading(30, false));
    var harness = _liveHarness(fence, everyNEvents: 100, rowTenant: "tenant-a");
    var userId = TrackedGuid.New().Value;
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1, Permissions = "read" });
    var at = TrackedGuid.New().Value;

    await harness.Runner.BootstrapSnapshotAsync(userId, harness.PerspectiveName, at, CancellationToken.None);

    await Assert.That(harness.Snapshots.Taken.Single().EventId).IsEqualTo(at);
    await Assert.That(harness.Snapshots.Taken.Single().CollectivesThrough).IsEqualTo(30L);
    await Assert.That(fence.Calls.Select(c => c.Tenant ?? "(none)")).IsEquivalentTo(["tenant-a", "tenant-a"])
      .Because("the row's collectives are its tenant's, read from the row the snapshot is taken of");
    await Assert.That(fence.Calls[0].RowReads).IsEqualTo(0).Because("the first read comes before the model is read");
    await Assert.That(fence.Calls[1].RowReads).IsEqualTo(1);
  }

  [Test]
  public async Task ABootstrapSnapshot_IsDeferred_WhenACollectiveOfTheRowIsInFlightAsync() {
    var fence = new FakeFence(_reading(30, false), _reading(30, true));
    var harness = _liveHarness(fence, everyNEvents: 100, rowTenant: "tenant-a");
    var userId = TrackedGuid.New().Value;
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1, Permissions = "read" });

    await harness.Runner.BootstrapSnapshotAsync(userId, harness.PerspectiveName, TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(harness.Snapshots.Taken).IsEmpty();
    await Assert.That(harness.Deferred()).IsEqualTo(1);
  }

  [Test]
  public async Task ABootstrapSnapshot_OfARowWhoseTenantTheStoreDoesNotSay_IsDeferredAsync() {
    var fence = new FakeFence();
    var harness = _liveHarness(fence, everyNEvents: 100);
    var userId = TrackedGuid.New().Value;
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1, Permissions = "read" });

    await harness.Runner.BootstrapSnapshotAsync(userId, harness.PerspectiveName, TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(harness.Snapshots.Taken).IsEmpty()
      .Because("without the row's tenant the fence cannot be read, and a snapshot that cannot say what it holds is not taken");
    await Assert.That(fence.Calls).IsEmpty();
    await Assert.That(harness.Deferred()).IsEqualTo(1);
  }

  // ===== #1963: a replay starts from its snapshot's mark, and its own snapshots record the mark they hold =====

  [Test]
  public async Task ARewindFromASnapshotThatRecordsItsCollectives_StartsFromItsMarkAsync() {
    var applier = new FakeCollectiveApplier();
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshots = new MarkedSnapshot(snapshotEventId, new PermissionSetModel { Revision = 5, Permissions = "from-snapshot" }, collectivesThrough: 20);
    var harness = new Harness(applier, snapshots: snapshots);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "admin" });

    _ = await harness.RewindAsync(userId);

    await Assert.That(applier.Starts.Single().CollectivesThroughSequence).IsEqualTo(20L)
      .Because("the snapshot holds the collectives complete through its mark, and a collective in flight when it was taken is after it");
    await Assert.That(applier.Starts.Single().AfterEventId).IsEqualTo(snapshotEventId);
  }

  [Test]
  public async Task ADefaultRebuildFromTheNewestSnapshot_StartsFromItsMarkAsync() {
    var applier = new FakeCollectiveApplier();
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshots = new MarkedSnapshot(snapshotEventId, new PermissionSetModel { Revision = 5, Permissions = "from-snapshot" }, collectivesThrough: 20);
    var harness = new Harness(applier, snapshots: snapshots);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "admin" });

    _ = await harness.Runner.RunRebuildFromLatestSnapshotAsync(userId, harness.PerspectiveName, CancellationToken.None);

    await Assert.That(applier.Starts.Single().CollectivesThroughSequence).IsEqualTo(20L);
  }

  [Test]
  [Arguments(20L, 30L)]
  [Arguments(50L, 50L)]
  public async Task AReplaysSnapshot_RecordsTheMarkItHolds_TheStartsAndThatOfEverythingFoldedBeforeItsEventAsync(long startMark, long expected) {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshots = new MarkedSnapshot(snapshotEventId, new PermissionSetModel { Revision = 5, Permissions = "from-snapshot" }, collectivesThrough: startMark);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "six" });
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 7, Permissions = "seven" });
    harness.Sequences[first.MessageId.Value] = 25;
    harness.Sequences[last.MessageId.Value] = 30;
    applier.Add(commitSequence: 22);
    applier.Add(commitSequence: 60);

    _ = await harness.RewindAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("seven+c")
      .Because("the control: the collective after the last event folded into the row");
    await Assert.That(snapshots.Taken.Single().EventId).IsEqualTo(last.MessageId.Value);
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("seven").Because("the trailing collective is not in the snapshot");
    await Assert.That(snapshots.Taken.Single().CollectivesThrough).IsEqualTo(expected)
      .Because("the snapshot holds what its start held and every collective folded before its event, and no collective stamped above the mark");
  }

  [Test]
  public async Task AReplaysSnapshot_AfterAnUnstampedCollectiveFoldedBeforeItsEvent_RecordsNoMarkAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshotEventId = TrackedGuid.New().Value;
    var snapshots = new MarkedSnapshot(snapshotEventId, new PermissionSetModel { Revision = 5, Permissions = "from-snapshot" }, collectivesThrough: 20);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    applier.Add(commitSequence: null);
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "six" });
    harness.Sequences[last.MessageId.Value] = 25;
    applier.PutFirst = true;

    _ = await harness.RewindAsync(userId);

    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("six")
      .Because("the control: the collective folded before the event, which overwrites the row");
    await Assert.That(snapshots.Taken.Single().CollectivesThrough).IsNull()
      .Because("a commit sequence cannot say the snapshot holds a collective that had none, so it records no mark");
  }

  // ===== #3028: stamps fold at their anchors, and every snapshot records the highest stamp it holds =====

  [Test]
  public async Task ALiveSnapshot_RecordsTheRowsStampMark_LeavingOutTheStampsAnchoredAtTheEventItWroteAsync() {
    var applier = new FakeCollectiveApplier();
    applier.Marks.Enqueue(12);
    var harness = _liveHarness(fence: null, everyNEvents: 1, applier: applier);
    var userId = TrackedGuid.New().Value;

    var set = await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.StampMarks.Single()).IsEqualTo(12L);
    await Assert.That(applier.MarkAsks.Single()).IsEqualTo((userId, (Guid?)set.MessageId.Value))
      .Because("an apply that reaches the row after this write anchors at the event it wrote, and the snapshot does not hold it");
  }

  // #3028 H38: a record that left its table has history, so a fold that finds it missing wakes it through a replay, and
  // that replay's write checks whether it is a record coming back, only for a model collectives reach.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task ARewindThatMakesTheRecord_ChecksForItsReturn_OnlyForAModelWithCollectivesAsync(bool namesCollectives) {
    AbsentRows? rows = null;
    var harness = new Harness(new FakeCollectiveApplier { NamesCollectives = namesCollectives }, store: r => rows = new AbsentRows(r));
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    _ = await harness.RewindAsync(userId);

    var made = rows!.Absences.Single();
    await Assert.That(made?.Recreates == true).IsEqualTo(namesCollectives)
      .Because("a model collectives reach checks for a return when its record is made again; another has nothing to catch up");
    await Assert.That(made?.ModelName).IsEqualTo(namesCollectives ? typeof(PermissionSetModel).FullName : null);
  }

  // #3028 H38: a live write that makes a record makes a new one (a record that had left would have woken through a
  // replay), and a write that updates the record: neither checks for a return.
  [Test]
  public async Task ALiveWrite_ChecksForNoReturn_WhetherItMakesOrUpdatesTheRecordAsync() {
    AbsentRows? rows = null;
    var harness = new Harness(new FakeCollectiveApplier(), store: r => rows = new AbsentRows(r));
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });

    await Assert.That(rows!.Absences.Count).IsEqualTo(2).Because("the control: both writes reached the store");
    await Assert.That(rows.Absences.All(static a => a is null)).IsTrue();
  }

  [Test]
  public async Task ALiveSnapshot_OfAModelWithNoCollectives_AsksNoStampMark_AndRecordsNoneAsync() {
    var applier = new FakeCollectiveApplier { NamesCollectives = false };
    var harness = _liveHarness(fence: null, everyNEvents: 1, applier: applier);
    var userId = TrackedGuid.New().Value;

    await harness.ApplyAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    await Assert.That(harness.Snapshots.StampMarks.Single()).IsNull();
    await Assert.That(applier.MarkAsks).IsEmpty();
  }

  [Test]
  public async Task ARewindFromAStampMarkedSnapshot_StartsAtItsMark_AndItsSnapshotHoldsTheStampsFoldedBeforeItsLastEventAsync() {
    var applier = new FakeCollectiveApplier();
    applier.StampsFirst.Add(FakeCollectiveApplier.Stamp(8));
    applier.Collectives.Add(FakeCollectiveApplier.Stamp(9));
    var snapshots = new StampMarkedSnapshot(TrackedGuid.New().Value, new PermissionSetModel { Revision = 5, Permissions = "snap" }, 5);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "admin" });

    _ = await harness.RewindAsync(userId);

    await Assert.That((applier.Starts.Single().RowId, applier.Starts.Single().StampMark)).IsEqualTo(((Guid?)userId, (long?)5L));
    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("admin+c").Because("the control: both stamps folded");
    await Assert.That(snapshots.StampMarks.Single()).IsEqualTo(8L)
      .Because("the stamp folded before the last event is in the snapshot; the one after it is not, so a replay from it folds it");
  }

  [Test]
  public async Task ARewindFromTheStreamsStart_StartsAtStampMarkZero_AndCountsTheStampsItFoldedAsync() {
    var applier = new FakeCollectiveApplier();
    applier.StampsFirst.Add(FakeCollectiveApplier.Stamp(3));
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    _ = await harness.RewindAsync(userId);

    await Assert.That(applier.Starts.Single().StampMark).IsEqualTo(0L);
    await Assert.That(snapshots.StampMarks.Single()).IsEqualTo(3L);
  }

  [Test]
  public async Task ARewindThatDecidesAgain_WritesEachDecisionWithTheRow_InFoldOrder_AndTakesNoSnapshotAsync() {
    var applier = new FakeCollectiveApplier();
    var anchor = TrackedGuid.New().Value;
    applier.StampsFirst.Add(FakeCollectiveApplier.Redecided(applyId: 4, wasReached: true));
    applier.Collectives.Add(FakeCollectiveApplier.Redecided(applyId: 5, wasReached: false, anchor, anchorCommitSequence: 9));
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    _ = await harness.RewindAsync(userId);

    var set = harness.Rows.Decisions.Single(static d => d is not null)!;
    await Assert.That(set.Decisions).IsEquivalentTo([
      new CollectiveRowDecision(4, Reached: false, WasReached: true, null, null),
      new CollectiveRowDecision(5, Reached: true, WasReached: false, anchor, 9),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each is written as the fold decided it, with the anchor at its cut");
    await Assert.That((set.ModelName, set.PerspectiveName, set.StartEventId))
      .IsEqualTo((TypeNameFormatter.FormatClrTypeName(typeof(PermissionSetModel)), harness.PerspectiveName, (Guid?)null));
    await Assert.That(applier.Starts.Single().PerspectiveName).IsEqualTo(harness.PerspectiveName)
      .Because("the cursor of the perspective rewound says where the history changed");
    await Assert.That(snapshots.StampMarks).IsEmpty()
      .Because("the new stamps' order is known only once written, so no snapshot of this replay could record it");
  }

  [Test]
  public async Task ARewindFromASnapshotThatRecordsNoStampMark_TakesSnapshotsThatRecordNoneAsync() {
    var applier = new FakeCollectiveApplier();
    applier.StampsFirst.Add(FakeCollectiveApplier.Stamp(8));
    var snapshots = new StampMarkedSnapshot(TrackedGuid.New().Value, new PermissionSetModel { Revision = 5 }, stampMark: null);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "admin" });

    _ = await harness.RewindAsync(userId);

    await Assert.That(applier.Starts.Single().StampMark).IsNull();
    await Assert.That(snapshots.StampMarks.Single()).IsNull()
      .Because("the start cannot say which stamps it holds, so neither can a snapshot the replay takes");
  }

  [Test]
  public async Task ABootstrapSnapshot_RecordsTheWholeRowsStampMark_ReadBeforeAndAfterTheRowAsync() {
    var applier = new FakeCollectiveApplier();
    applier.Marks.Enqueue(5);
    applier.Marks.Enqueue(5);
    var harness = _liveHarness(fence: null, everyNEvents: 100, applier: applier);
    var userId = TrackedGuid.New().Value;
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1, Permissions = "read" });

    await harness.Runner.BootstrapSnapshotAsync(userId, harness.PerspectiveName, TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(harness.Snapshots.StampMarks.Single()).IsEqualTo(5L);
    await Assert.That(applier.MarkAsks).IsEquivalentTo([(userId, (Guid?)null), (userId, (Guid?)null)])
      .Because("the row as read holds every stamp of it, those anchored at its last event too");
  }

  [Test]
  public async Task ABootstrapSnapshot_IsDeferred_WhenAStampLandsWhileTheRowIsReadAsync() {
    var applier = new FakeCollectiveApplier();
    applier.Marks.Enqueue(5);
    applier.Marks.Enqueue(6);
    var harness = _liveHarness(fence: null, everyNEvents: 100, applier: applier);
    var userId = TrackedGuid.New().Value;
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1, Permissions = "read" });

    var outcome = await harness.Runner.TryBootstrapSnapshotAsync(userId, harness.PerspectiveName, TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Deferred)
      .Because("the snapshot could not say whether the row it read holds the stamp recorded meanwhile");
    await Assert.That(harness.Snapshots.Taken).IsEmpty();
    await Assert.That(harness.Deferred()).IsEqualTo(1);
  }

  [Test]
  public async Task ARebuild_InterleavesTheRowsStampsByTheRowAsync() {
    var applier = new FakeCollectiveApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });

    _ = await harness.RebuildAsync(userId);

    await Assert.That(applier.ReplayRows).IsEquivalentTo([userId]);
  }

  [Test]
  public async Task ABootstrapThroughTheBoundary_HoldsTheStampsFoldedBeforeTheBoundary_AndRecordsTheirMarkAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[first.MessageId.Value] = 10;
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    applier.Collectives.Add(FakeCollectiveApplier.Stamp(4, commitSequence: 15));
    applier.Collectives.Add(FakeCollectiveApplier.Stamp(7, commitSequence: 25));
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 2, Permissions = "write+c+c" });

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Written);
    await Assert.That(snapshots.StampMarks.Single()).IsEqualTo(4L).Because("the stamp placed after the boundary is not held");
    await Assert.That((applier.Starts.Single().RowId, applier.Starts.Single().StampMark)).IsEqualTo(((Guid?)userId, (long?)0L));
  }

  // ===== #2456: the reap-boundary snapshot of a row with collectives =====

  // A reap-driven snapshot is taken through the reap boundary (#2296). A row with collectives was still snapshotted at the
  // cursor, a floor only for a late event after it. The fold to the boundary now folds the row's collectives too: those
  // the placement puts before the boundary's last event, and none it puts after every event through the boundary.
  [Test]
  public async Task ABootstrapThroughTheBoundary_OfARowWithCollectives_HoldsTheCollectivesBeforeTheBoundary_AndRecordsItsMarkAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[first.MessageId.Value] = 10;
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    applier.Add(commitSequence: 15);
    applier.Add(commitSequence: 25);
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 2, Permissions = "write+c" });

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Written);
    await Assert.That(snapshots.Taken.Single().EventId).IsEqualTo(boundary.MessageId.Value)
      .Because("the snapshot is taken at the reap boundary, not at the cursor, so a late event below the cursor finds it");
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("read+c")
      .Because("the collective committed between the first event and the boundary is folded, the one committed after the boundary is not");
    await Assert.That(snapshots.Taken.Single().CollectivesThrough).IsEqualTo(20L)
      .Because("the row holds every collective committed up to the boundary, so a replay from it folds only those past that");
    await Assert.That(applier.Starts.Single().AfterEventId).IsNull()
      .Because("with no snapshot below the boundary, the fold starts at the stream's start and takes every collective from there");
  }

  [Test]
  public async Task ABootstrapThroughTheBoundary_ThatMeetsACollectiveInFlight_IsDeferred_AndWritesNothingAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true, InFlight = true };
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[first.MessageId.Value] = 10;
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    applier.Add(commitSequence: 15);

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Deferred)
      .Because("a collective still in flight may yet reach the row live, so the snapshot could not say what it holds");
    await Assert.That(snapshots.Taken).IsEmpty();
  }

  [Test]
  public async Task ABootstrapThroughTheBoundary_FoldsNoCollectiveCommittedBeforeTheStreamsFirstEvent_WhenThereWasNoRowAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshots = new RecordingSnapshots();
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    applier.Add(commitSequence: 5);

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.RowMissing)
      .Because("live, a collective committed before the stream had a row reached no row, and the boundary event made none");
    await Assert.That(snapshots.Taken).IsEmpty();
  }

  [Test]
  public async Task ABootstrapThroughTheBoundary_FromASnapshotBelowIt_StartsTheCollectivesFromThatSnapshotsMarkAsync() {
    var applier = new FakeCollectiveApplier { MergeByCommitSequence = true };
    var snapshots = new FloorAt(new PermissionSetModel { Revision = 1, Permissions = "read+c" }, collectivesThrough: 12);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var floorEvent = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[floorEvent.MessageId.Value] = 10;
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    snapshots.FloorEventId = floorEvent.MessageId.Value;
    applier.Add(commitSequence: 11);
    applier.Add(commitSequence: 15);

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Written);
    await Assert.That(applier.Starts.Single().AfterEventId).IsEqualTo(floorEvent.MessageId.Value);
    await Assert.That(applier.Starts.Single().AfterCommitSequence).IsEqualTo(10L);
    await Assert.That(applier.Starts.Single().CollectivesThroughSequence).IsEqualTo(12L)
      .Because("the snapshot below holds the collectives through its mark, so only those past it are folded again");
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("read+c+c")
      .Because("the snapshot's row, and the one collective committed past its mark and before the boundary");
    await Assert.That(snapshots.Taken.Single().CollectivesThrough).IsEqualTo(20L);
  }

  // ===== #2621: a replay folds the fan-outs of the streams the row's keys take =====

  [Test]
  public async Task AnApplierWrittenBeforeReplaysFoldedFanOuts_FoldsNoneAsync() {
    IReadOnlyList<MessageEnvelope<IEvent>> remaining = [GeneratedRunners.Envelope(new PermissionsNoted())];
    ICollectiveReplayApplier minimal = new MinimalApplier();

    await Assert.That(minimal.FoldsFanOutsInto(typeof(PermissionSetModel))).IsFalse();
    await Assert.That(minimal.FanOutKeysOf(typeof(PermissionSetModel), new PermissionSetModel())).IsEmpty();
    await Assert.That(await minimal.RewindIfFanOutsMissedAsync(
        typeof(PermissionSetModel), new FanOutMissCheck(Guid.Empty, "p", "t", Guid.Empty, [], []), CancellationToken.None)).IsEqualTo(0);
    await Assert.That(await minimal.InterleaveFanOutsAsync(
        typeof(PermissionSetModel), remaining, Guid.CreateVersion7(), new CollectiveReplayStart(TenantId: null), CancellationToken.None))
      .IsSameReferenceAs(remaining);
  }

  // #2622: a live write of a row a fan-out targets asks, once it has committed, whether the sink applied a foreign
  // event of the row's keys that the write missed; the row's keys, with where it took each, and the batch's first event.
  [Test]
  public async Task ALiveWrite_OfARowAFanOutTargets_AsksWhetherItMissedAnAppliedFanOutAsync() {
    var applier = new FakeFanOutApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    var set = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    set.LocalCommitSequence = 10;

    _ = await harness.Runner.RunWithEventsAsync(userId, harness.PerspectiveName, null, [set], CancellationToken.None);

    var check = applier.Checks.Single();
    await Assert.That(check.RowId).IsEqualTo(userId);
    await Assert.That(check.PerspectiveName).IsEqualTo(harness.PerspectiveName);
    await Assert.That(check.TriggerEventId).IsEqualTo(set.MessageId.Value).Because("a rewind replays from the batch's first event");
    await Assert.That(check.Keys).IsEquivalentTo([new FanOutKeyTaken(FakeFanOutApplier.Key, 10, set.MessageId.Value)])
      .Because("the key the event gave the row, taken at that event");
    await Assert.That(check.Folded).IsEmpty().Because("the write folded no foreign event");
  }

  [Test]
  public async Task ALiveWrite_ThatLeftNoKey_AndAReplay_AskNothingAsync() {
    var applier = new FakeFanOutApplier();
    var harness = new Harness(applier);
    var (keyless, rebuilt) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var noKey = await harness.AppendAsync(keyless, new PermissionsSet { UserId = keyless, Revision = 0, Permissions = "none" });
    await harness.AppendAsync(rebuilt, new PermissionsSet { UserId = rebuilt, Revision = 1, Permissions = "read" });

    _ = await harness.Runner.RunWithEventsAsync(keyless, harness.PerspectiveName, null, [noKey], CancellationToken.None);
    _ = await harness.RebuildAsync(rebuilt);

    await Assert.That(harness.Rows.Row(keyless).Permissions).IsEqualTo("none").Because("the control: the live batch wrote the row");
    await Assert.That(applier.Checks).IsEmpty()
      .Because("a row with no key holds no stream, and a rebuild folds every fan-out itself");
  }

  // A row purged after its key was set holds no key: the events after the purge read no stream for it, live or in a
  // rebuild, and the live write asks nothing of a row it removed.
  [Test]
  public async Task ARowAFanOutTargets_PurgedAfterItTookAKey_TakesNoMoreLive_OrInARebuildAsync() {
    var applier = new FakeFanOutApplier();
    var harness = new Harness(applier);
    var (live, rebuilt) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    var set = await harness.AppendAsync(live, new PermissionsSet { UserId = live, Revision = 1, Permissions = "read" });
    var revoked = await harness.AppendAsync(live, new PermissionsRevoked { UserId = live });
    await harness.AppendAsync(rebuilt, new PermissionsSet { UserId = rebuilt, Revision = 1, Permissions = "read" });
    await harness.AppendAsync(rebuilt, new PermissionsRevoked { UserId = rebuilt });

    _ = await harness.Runner.RunWithEventsAsync(live, harness.PerspectiveName, null, [set, revoked], CancellationToken.None);
    var liveMerges = applier.Merges.Count;
    _ = await harness.RebuildAsync(rebuilt);

    await Assert.That(await harness.Rows.GetByStreamIdAsync(live)).IsNull().Because("the control: the live batch purged the row");
    await Assert.That(await harness.Rows.GetByStreamIdAsync(rebuilt)).IsNull().Because("the control: the rebuild purged the row");
    await Assert.That(liveMerges).IsEqualTo(1).Because("only the event that set the key read its stream; the purge left no key");
    await Assert.That(applier.Merges.Count - liveMerges).IsEqualTo(1).Because("the rebuild read the key's stream once, at the set");
    await Assert.That(applier.Checks).IsEmpty().Because("a purged row holds no key, so the live write asks nothing");
  }

  [Test]
  public async Task ARebuild_FoldsTheFanOutsAKeyBringsIn_ThoseCommittedAfterTheEventThatSetItAsync() {
    var applier = new FakeFanOutApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    var set = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var noted = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    harness.Sequences[set.MessageId.Value] = 10;
    harness.Sequences[noted.MessageId.Value] = 20;
    applier.Add(commitSequence: 5);
    applier.Add(commitSequence: 15);

    _ = await harness.RebuildAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("read+f")
      .Because("the fan-out committed after the event that gave the row its key folds; the one before it reached no row live");
    await Assert.That(applier.Merges.Single().Start.AfterEventId).IsEqualTo(set.MessageId.Value);
    await Assert.That(applier.Merges.Single().Key).IsEqualTo(FakeFanOutApplier.Key);
  }

  // A fan-out-only model counts as one with collectives (it names none), so a rewind folds it in full and from its start.
  [Test]
  public async Task ARewindsCatchUpPass_FoldsEachFanOutOnce_FromWhereTheKeyWasTakenAsync() {
    var applier = new FakeFanOutApplier();
    var harness = new Harness(applier);
    var userId = TrackedGuid.New().Value;
    var set = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    harness.Sequences[set.MessageId.Value] = 10;
    applier.Add(commitSequence: 15);
    // Another writer appends while the first pass applies, so the rewind makes a catch-up pass.
    harness.Counter.OnFirstApply = () => harness.AppendAsync(userId, new PermissionsNoted { UserId = userId }).GetAwaiter().GetResult();

    _ = await harness.RewindAsync(userId);

    await Assert.That(harness.Rows.Row(userId).Permissions).IsEqualTo("read+f").Because("the fan-out folded once, across both passes");
    await Assert.That(applier.Merges.Count).IsEqualTo(2).Because("the control: the catch-up pass read the key's stream again");
    await Assert.That(applier.Merges.Select(m => m.Start.AfterEventId).Distinct()).IsEquivalentTo([(Guid?)set.MessageId.Value])
      .Because("the catch-up pass reads the key's stream from where the row took the key, not from the replay's start");
  }

  [Test]
  public async Task ABootstrapThroughTheBoundary_OfARowAFanOutTargets_FoldsTheFanOutsBeforeTheBoundaryOnlyAsync() {
    var applier = new FakeFanOutApplier();
    var snapshots = new FloorAt(new PermissionSetModel { Revision = 1, Permissions = "read" }, collectivesThrough: 12);
    var harness = new Harness(applier, snapshots: snapshots, snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true });
    var userId = TrackedGuid.New().Value;
    var floorEvent = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var boundary = await harness.AppendAsync(userId, new PermissionsNoted { UserId = userId });
    var cursor = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });
    harness.Sequences[floorEvent.MessageId.Value] = 10;
    harness.Sequences[boundary.MessageId.Value] = 20;
    harness.Sequences[cursor.MessageId.Value] = 30;
    snapshots.FloorEventId = floorEvent.MessageId.Value;
    applier.Add(commitSequence: 15);
    applier.Add(commitSequence: 25);

    var outcome = await harness.Runner.TryBootstrapSnapshotThroughAsync(
      userId, harness.PerspectiveName, cursor.MessageId.Value, boundary.MessageId.Value, CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(SnapshotBootstrapOutcome.Written);
    await Assert.That(applier.Merges.Single().Start.AfterEventId).IsEqualTo(floorEvent.MessageId.Value)
      .Because("the floor's row holds the key, so its stream is read from the floor, as a rewind from it reads it");
    await Assert.That(snapshots.Taken.Single().Model.Permissions).IsEqualTo("read+f")
      .Because("the fan-out committed before the boundary folds, the one committed after it does not");
    await Assert.That(snapshots.Taken.Single().CollectivesThrough).IsEqualTo(20L);
  }

  /// <summary>
  /// An applier with one fan-out, by a key the row holds once its revision is set: it names no collective, and merges the
  /// fan-outs that follow each start by commit sequence, every time it is asked, so a replay has to fold each once itself.
  /// </summary>
  private sealed class FakeFanOutApplier : ICollectiveReplayApplier {
    public static readonly Guid Key = Guid.Parse("0000000f-0000-7000-8000-000000000000");
    public List<MessageEnvelope<IEvent>> FanOuts { get; } = [];
    public List<(Guid Key, CollectiveReplayStart Start)> Merges { get; } = [];
    public List<FanOutMissCheck> Checks { get; } = [];

    public Task<int> RewindIfFanOutsMissedAsync(Type modelType, FanOutMissCheck check, CancellationToken cancellationToken) {
      Checks.Add(check);
      return Task.FromResult(0);
    }

    public void Add(long commitSequence) {
      var envelope = GeneratedRunners.Envelope(new PermissionsBulkGranted());
      envelope.LocalCommitSequence = commitSequence;
      FanOuts.Add(envelope);
    }

    public bool FoldsFanOutsInto(Type modelType) => modelType == typeof(PermissionSetModel);

    public IReadOnlyList<Guid> FanOutKeysOf(Type modelType, object currentModel) =>
      ((PermissionSetModel)currentModel).Revision > 0 ? [Key] : [];

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveFanOutsAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> remaining, Guid keyStreamId, CollectiveReplayStart start,
        CancellationToken cancellationToken) {
      Merges.Add((keyStreamId, start));
      return Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>(
        [.. remaining.Concat(FanOuts.Where(start.Follows)).OrderBy(e => e.LocalCommitSequence ?? long.MaxValue)]);
    }

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) =>
      (PermissionSetModel)currentModel with { Permissions = ((PermissionSetModel)currentModel).Permissions + "+f" };
  }

  // ===== CollectiveReplayStart =====

  [Test]
  public async Task AReplayFromTheStart_FollowsEveryCollectiveAsync() {
    var collective = GeneratedRunners.Envelope(new PermissionsBulkGranted());

    await Assert.That(new CollectiveReplayStart("tenant-a").Follows(collective)).IsTrue();
  }

  [Test]
  public async Task AStart_ComparesCommitSequences_WhenBothCarryOneAsync() {
    var start = new CollectiveReplayStart("tenant-a", TrackedGuid.New().Value, AfterCommitSequence: 10);
    // Ids minted before the start's, so only the commit sequence can put them after it.
    var before = _collective(commitSequence: 10);
    var after = _collective(commitSequence: 11);

    await Assert.That(start.Follows(after)).IsTrue();
    await Assert.That(start.Follows(before)).IsFalse().Because("the start's own position is not after it");
  }

  // #3154: an event is placed by its commit sequence only. The stamper numbers an event after every event it numbered
  // before (migration 197), so an unstamped collective follows a stamped start, and a stamped one precedes an unstamped
  // start, whatever their ids say: a derived id keeps its cause's timestamp (#2274), so an id is never a commit order.
  [Test]
  public async Task AStart_IsFollowedByEveryUnstampedCollective_WhateverItsIdAsync() {
    var start = new CollectiveReplayStart("tenant-a", _newerId, AfterCommitSequence: 10);
    var derived = _collective(commitSequence: null, _olderId);

    await Assert.That(start.Follows(derived)).IsTrue()
      .Because("an unstamped collective is numbered after every stamped event, the start's included, though its id sorts before it");
  }

  [Test]
  public async Task AnUnstampedStart_IsFollowedByNoStampedCollective_WhateverItsIdAsync() {
    var start = new CollectiveReplayStart("tenant-a", _olderId, AfterCommitSequence: null);
    var stamped = _collective(commitSequence: 1, _newerId);

    await Assert.That(start.Follows(stamped)).IsFalse()
      .Because("a stamped collective was numbered before the start's event, which is still waiting for its number");
  }

  [Test]
  public async Task AnUnstampedStart_IsFollowedByAnUnstampedCollective_WhateverItsIdAsync() {
    var start = new CollectiveReplayStart("tenant-a", _newerId, AfterCommitSequence: null);
    var derived = _collective(commitSequence: null, _olderId);

    await Assert.That(start.Follows(derived)).IsTrue()
      .Because("neither is numbered yet; the collective folds, as one past a snapshot's mark does, and never by its id");
  }

  // #3154: a start is named by its sequence as well as by its event, as the missed fan-out lookup names it (FanOutKeyTaken),
  // so the two read the same start the same way.
  [Test]
  public async Task AStartNamingOnlyACommitSequence_IsPlacedByItAsync() {
    var start = new CollectiveReplayStart("tenant-a", AfterEventId: null, AfterCommitSequence: 10);

    await Assert.That(start.NamesAStart).IsTrue();
    await Assert.That(start.Follows(_collective(commitSequence: 10))).IsFalse().Because("the start's own position is not after it");
    await Assert.That(start.Follows(_collective(commitSequence: 11))).IsTrue();
  }

  // A derived id keeps an older cause's timestamp, so it sorts before an id minted for the start.
  private static readonly Guid _olderId = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddYears(40));
  private static readonly Guid _newerId = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddYears(50));

  // #1963: a snapshot that records how far its row's collectives were complete is started from that mark, not from its
  // event: a collective in flight when it was taken counts as after it, whatever its position against the event.
  [Test]
  public async Task AStart_FromASnapshotThatRecordsItsCollectives_FollowsTheStampedCollectivesAboveTheMark_OnlyAsync() {
    var start = new CollectiveReplayStart("tenant-a", TrackedGuid.New().Value, AfterCommitSequence: 50) { CollectivesThroughSequence = 20 };
    var held = _collective(commitSequence: 20);
    var inFlight = _collective(commitSequence: 21);

    await Assert.That(start.Follows(inFlight)).IsTrue()
      .Because("a collective not complete when the snapshot was taken counts as after it, though it sits before the snapshot's event");
    await Assert.That(start.Follows(held)).IsFalse().Because("the snapshot holds every collective complete through its mark");
  }

  [Test]
  public async Task AStart_FromASnapshotThatRecordsItsCollectives_FollowsAnUnstampedCollective_WhateverItsIdAsync() {
    var earlier = _collective(commitSequence: null);
    var start = new CollectiveReplayStart("tenant-a", TrackedGuid.New().Value, AfterCommitSequence: 50) { CollectivesThroughSequence = 20 };

    await Assert.That(start.Follows(earlier)).IsTrue()
      .Because("every collective the snapshot holds was stamped when it was taken, so one still unstamped came after it");
  }

  [Test]
  public async Task AStart_RefusesANullCollectiveAsync() {
    await Assert.That(() => new CollectiveReplayStart(null).Follows(null!)).ThrowsExactly<ArgumentNullException>();
  }

  private static MessageEnvelope<IEvent> _collective(long? commitSequence, Guid? id = null) {
    var envelope = GeneratedRunners.Envelope(new PermissionsBulkGranted(), messageId: id is Guid given ? new MessageId(given) : null);
    envelope.LocalCommitSequence = commitSequence;
    return envelope;
  }

  // -------------------------------------------------------------------------------------------

  /// <summary>A collective the fake applier interleaves; its mutation appends a mark to the permissions.</summary>
  private sealed record PermissionsBulkGranted : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope("tenant-a");
  }

  /// <summary>Interleaves the collectives a test adds after the stream's events and marks the row each one folds into.</summary>
  private sealed class FakeCollectiveApplier : ICollectiveReplayApplier {
    public List<MessageEnvelope<IEvent>> Collectives { get; } = [];
    public List<CollectiveReplayStart> Starts { get; } = [];
    public bool NamesCollectives { get; init; } = true;

    /// <summary>Merges the collectives that follow the start among the stream's events in commit order, as the real applier does.</summary>
    public bool MergeByCommitSequence { get; init; }

    /// <summary>Puts the collectives before the stream's events, for a collective with no commit sequence to merge by.</summary>
    public bool PutFirst { get; set; }

    /// <summary>Says every collective is still in flight (#1970).</summary>
    public bool InFlight { get; init; }

    public bool IsInFlight(IEvent collectiveEvent) => InFlight;

    public MessageEnvelope<IEvent> Add(long? commitSequence = null) {
      var envelope = GeneratedRunners.Envelope(new PermissionsBulkGranted());
      envelope.LocalCommitSequence = commitSequence;
      Collectives.Add(envelope);
      return envelope;
    }

    /// <summary>#3028: stamps the applier folds before the stream's events (anchored at the start).</summary>
    public List<MessageEnvelope<IEvent>> StampsFirst { get; } = [];

    /// <summary>A stamp of seq <paramref name="seq"/>, as the applier hands it to the runner.</summary>
    public static MessageEnvelope<IEvent> Stamp(long seq, long? commitSequence = null) {
      var envelope = GeneratedRunners.Envelope(new StampedCollectiveEvent(new PermissionsBulkGranted(), "H.Apply:M", seq));
      envelope.LocalCommitSequence = commitSequence;
      return envelope;
    }

    /// <summary>What each decision made again decides when folded; by default, the opposite of what it was.</summary>
    public Func<RedecidedCollectiveEvent, bool> Decide { get; init; } = static r => !r.WasReached;

    /// <summary>A decision made again (#3028 I3), as the applier hands it to the runner.</summary>
    public static MessageEnvelope<IEvent> Redecided(long applyId, bool wasReached, Guid? anchor = null, long? anchorCommitSequence = null) =>
      GeneratedRunners.Envelope(new RedecidedCollectiveEvent(
        new PermissionsBulkGranted(), "H.Apply:M", applyId, anchor, anchorCommitSequence, wasReached));

    /// <summary>The stamp marks the applier answers, one per ask, and what each ask named.</summary>
    public Queue<long?> Marks { get; } = new();
    public List<(Guid Row, Guid? Last)> MarkAsks { get; } = [];

    public Task<long?> StampMarkAsync(Type modelType, Guid rowId, Guid? lastEventId, CancellationToken cancellationToken) {
      MarkAsks.Add((rowId, lastEventId));
      return Task.FromResult(Marks.Count > 0 ? Marks.Dequeue() : null);
    }

    /// <summary>The rows a rebuild asked to interleave for (#3028).</summary>
    public List<Guid> ReplayRows { get; } = [];

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, Guid rowId, CancellationToken cancellationToken) {
      ReplayRows.Add(rowId);
      return InterleaveForReplayAsync(modelType, streamEvents, cancellationToken);
    }

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>([.. streamEvents, .. Collectives]);

    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveAfterAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CancellationToken cancellationToken) {
      Starts.Add(start);
      if (!MergeByCommitSequence) {
        return Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>([.. StampsFirst, .. streamEvents, .. Collectives]);
      }
      var following = Collectives.Where(start.Follows).ToList();
      Collectives.RemoveAll(following.Contains);
      return Task.FromResult<IReadOnlyList<MessageEnvelope<IEvent>>>(PutFirst
        ? [.. following, .. streamEvents]
        : [.. streamEvents.Concat(following).OrderBy(e => e.LocalCommitSequence ?? long.MaxValue)]);
    }

    public int Applied { get; private set; }

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) {
      Applied++;
      if (collectiveEvent is RedecidedCollectiveEvent redecided) {
        redecided.Reached = Decide(redecided);
      }
      return (PermissionSetModel)currentModel with { Permissions = ((PermissionSetModel)currentModel).Permissions + "+c" };
    }

    public IReadOnlyList<string> CollectiveEventTypeNamesFor(string modelTypeName) =>
      NamesCollectives && modelTypeName == typeof(PermissionSetModel).FullName ? ["PermissionsBulkGranted"] : [];
  }

  /// <summary>An applier that implements only what every applier must.</summary>
  private sealed class MinimalApplier : ICollectiveReplayApplier {
    public Task<IReadOnlyList<MessageEnvelope<IEvent>>> InterleaveForReplayAsync(
        Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CancellationToken cancellationToken) =>
      Task.FromResult(streamEvents);

    public object ApplyInMemory(Type modelType, object currentModel, Guid streamId, IEvent collectiveEvent) => currentModel;
  }

  private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<PermissionSetModel> _modelInfo =>
    (System.Text.Json.Serialization.Metadata.JsonTypeInfo<PermissionSetModel>)
      Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(PermissionSetModel));

  /// <summary>Holds one snapshot, placed before every event the test appends.</summary>
  private sealed class OneSnapshot(Guid snapshotEventId, PermissionSetModel model) : SnapshotsBase {
    private static JsonDocument _snapshotData(PermissionSetModel snapshot) {
      using var doc = JsonSerializer.SerializeToDocument(snapshot, _modelInfo);
      return SnapshotEnvelope.Wrap(doc.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
    }

    public override Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult<(Guid, JsonDocument)?>((snapshotEventId, _snapshotData(model)));

    public override Task<(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeEventInStreamOrderAsync(
        Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      Task.FromResult<(Guid, int?, JsonDocument)?>((snapshotEventId, 0, _snapshotData(model)));
  }

  /// <summary>Holds no snapshot and records each one a run takes, as the model it holds.</summary>
  private sealed class RecordingSnapshots : SnapshotsBase;

  /// <summary>Holds one snapshot before every event the test appends, recording the stamp mark it was given (#3028).</summary>
  private sealed class StampMarkedSnapshot(Guid snapshotEventId, PermissionSetModel model, long? stampMark)
      : SnapshotsBase, IPerspectiveSnapshotStore {
    public Task<PerspectiveSnapshotFloor?> GetSnapshotFloorAsync(
        Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) {
      using var doc = JsonSerializer.SerializeToDocument(model, _modelInfo);
      return Task.FromResult<PerspectiveSnapshotFloor?>(new PerspectiveSnapshotFloor(
        snapshotEventId, 0, SnapshotEnvelope.Wrap(doc.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT),
        ArchivedThroughVersion: null) { StampMark = stampMark });
    }
  }

  /// <summary>Holds one snapshot that records its collectives mark (#1963), placed before every event the test appends.</summary>
  private sealed class MarkedSnapshot(Guid snapshotEventId, PermissionSetModel model, long collectivesThrough) : SnapshotsBase, IPerspectiveSnapshotStore {
    private static JsonDocument _snapshotData(PermissionSetModel snapshot) {
      using var doc = JsonSerializer.SerializeToDocument(snapshot, _modelInfo);
      return SnapshotEnvelope.Wrap(doc.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
    }

    private PerspectiveSnapshotFloor _floor() =>
      new(snapshotEventId, 0, _snapshotData(model), ArchivedThroughVersion: null) { CollectivesThroughSequence = collectivesThrough };

    public Task<PerspectiveSnapshotFloor?> GetSnapshotFloorAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      Task.FromResult<PerspectiveSnapshotFloor?>(_floor());

    public Task<PerspectiveSnapshotFloor?> GetLatestSnapshotFloorAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult<PerspectiveSnapshotFloor?>(_floor());
  }

  /// <summary>
  /// Holds one snapshot at the stream's first event, recording its collectives mark, and records each one a run takes:
  /// the floor below a reap boundary (#2456).
  /// </summary>
  private sealed class FloorAt(PermissionSetModel model, long collectivesThrough) : SnapshotsBase, IPerspectiveSnapshotStore {
    public Guid FloorEventId { get; set; }

    public Task<PerspectiveSnapshotFloor?> GetSnapshotFloorAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) {
      using var doc = JsonSerializer.SerializeToDocument(model, _modelInfo);
      var data = SnapshotEnvelope.Wrap(doc.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
      return Task.FromResult<PerspectiveSnapshotFloor?>(
        new PerspectiveSnapshotFloor(FloorEventId, 1, data, ArchivedThroughVersion: null) { CollectivesThroughSequence = collectivesThrough });
    }
  }

  private abstract class SnapshotsBase : IPerspectiveSnapshotStore {
    /// <summary>Every snapshot a run took: its event, the model it holds and its collectives mark.</summary>
    public List<(Guid EventId, PermissionSetModel Model, long? CollectivesThrough)> Taken { get; } = [];

    /// <summary>The stamp mark each snapshot in <see cref="Taken"/> recorded (#3028).</summary>
    public List<long?> StampMarks { get; } = [];

    public async Task CreateSnapshotAsync(
        Guid streamId, string perspectiveName, Guid snapshotEventId, long? snapshotCommitSequence, JsonDocument snapshotData,
        CollectiveSnapshotMarks marks, CancellationToken ct = default) {
      await CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, snapshotCommitSequence, snapshotData,
        marks.CollectivesThroughSequence, ct);
      StampMarks.Add(marks.StampMark);
    }

    public Task CreateSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, JsonDocument snapshotData, CancellationToken ct = default) =>
      CreateSnapshotAsync(streamId, perspectiveName, snapshotEventId, null, snapshotData, collectivesThroughSequence: null, ct);

    public Task CreateSnapshotAsync(
        Guid streamId, string perspectiveName, Guid snapshotEventId, long? snapshotCommitSequence, JsonDocument snapshotData,
        long? collectivesThroughSequence, CancellationToken ct = default) {
      var read = SnapshotEnvelope.Read(snapshotData, Whizbang.Core.Serialization.SerializationVersion.CURRENT, SnapshotUpgradePolicy.RebuildFromEvents);
      Taken.Add((snapshotEventId, JsonSerializer.Deserialize(read.Model.GetRawText(), _modelInfo)!, collectivesThroughSequence));
      return Task.CompletedTask;
    }


    public virtual Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult<(Guid, JsonDocument)?>(null);

    public Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      GetLatestSnapshotAsync(streamId, perspectiveName, ct);

    public virtual Task<(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeEventInStreamOrderAsync(
        Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      Task.FromResult<(Guid, int?, JsonDocument)?>(null);

    public Task<bool> HasAnySnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) => Task.FromResult(false);

    public Task PruneOldSnapshotsAsync(Guid streamId, string perspectiveName, int keepCount, CancellationToken ct = default) => Task.CompletedTask;

    public Task DeleteAllSnapshotsAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) => Task.CompletedTask;
  }

  private static Harness _liveHarness(
      ICollectiveSnapshotFence? fence, int everyNEvents, FakeCollectiveApplier? applier = null, string? rowTenant = null) =>
    new(applier ?? new FakeCollectiveApplier(), snapshots: new RecordingSnapshots(),
      snapshotOptions: new PerspectiveSnapshotOptions { Enabled = true, SnapshotEveryNEvents = everyNEvents },
      fence: fence, rowTenant: rowTenant);

  private static CollectiveSnapshotFenceReading _reading(long? completeThrough, bool inFlight) => new(completeThrough, inFlight);

  /// <summary>Answers each read with the next reading it was given, and records what each read asked and when.</summary>
  private sealed class FakeFence(params CollectiveSnapshotFenceReading[] readings) : ICollectiveSnapshotFence {
    private readonly Queue<CollectiveSnapshotFenceReading> _readings = new(readings);
    public List<(string? Tenant, IReadOnlyList<string> Types, long? After, int RowReads, int RowWrites)> Calls { get; } = [];
    public InMemoryRows<PermissionSetModel>? Rows { get; set; }

    public Task<CollectiveSnapshotFenceReading> ReadAsync(
        string? tenantId, IReadOnlyList<string> collectiveEventTypes, long? afterSequence, CancellationToken cancellationToken = default) {
      Calls.Add((tenantId, collectiveEventTypes, afterSequence, Rows!.Reads, Rows.Writes));
      return Task.FromResult(_readings.Dequeue());
    }
  }

  /// <summary>The in-memory store, with each event's commit sequence the test gave it.</summary>
  private sealed class SequencedEvents(IEventStore inner, Dictionary<Guid, long> sequences) : ForwardingEventStoreDecorator(inner) {
    public override async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await foreach (var envelope in Inner.ReadPolymorphicAsync(streamId, fromEventId, eventTypes, cancellationToken)) {
        envelope.LocalCommitSequence = sequences.TryGetValue(envelope.MessageId.Value, out var sequence) ? sequence : null;
        yield return envelope;
      }
    }

    public override Task<long?> GetCommitSequenceAsync(Guid eventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(sequences.TryGetValue(eventId, out var sequence) ? sequence : (long?)null);
  }

  /// <summary>
  /// The in-memory rows, reporting a missing row as absent, as a Postgres store reads one, and recording the absence change
  /// each write carries (#3028 A.7).
  /// </summary>
  private sealed class AbsentRows(InMemoryRows<PermissionSetModel> inner) : IPerspectiveStore<PermissionSetModel> {
    public List<CollectiveRowAbsenceChange?> Absences { get; } = [];

    public Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new PerspectiveApplyRead(inner.Has(streamId) ? PerspectiveRowVersion.Of(1) : PerspectiveRowVersion.Absent, null, null));

    public Task<PermissionSetModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      inner.GetByStreamIdAsync(streamId, cancellationToken);

    public Task UpsertAsync(Guid streamId, PermissionSetModel model, CancellationToken cancellationToken = default) {
      Absences.Add(CollectiveRowAbsences.For(streamId));
      return inner.UpsertAsync(streamId, model, cancellationToken);
    }

    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, PermissionSetModel model, IDictionary<string, object?> physicalFieldValues, Whizbang.Core.Lenses.PerspectiveScope? scope = null, CancellationToken cancellationToken = default) {
      Absences.Add(CollectiveRowAbsences.For(streamId));
      return inner.UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, cancellationToken);
    }

    public Task<PermissionSetModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.GetByPartitionKeyAsync(partitionKey, cancellationToken);

    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, PermissionSetModel model, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.UpsertByPartitionKeyAsync(partitionKey, model, cancellationToken);

    public Task FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);

    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) => inner.PurgeAsync(streamId, cancellationToken);

    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.PurgeByPartitionKeyAsync(partitionKey, cancellationToken);
  }

  /// <summary>The in-memory rows, reporting each row present under one tenant, as a Postgres store reads a row's scope.</summary>
  private sealed class TenantRows(InMemoryRows<PermissionSetModel> inner, string tenant) : IPerspectiveStore<PermissionSetModel> {
    public Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new PerspectiveApplyRead(PerspectiveRowVersion.Of(1), null, new Whizbang.Core.Lenses.PerspectiveScope { TenantId = tenant }));

    public Task<PermissionSetModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      inner.GetByStreamIdAsync(streamId, cancellationToken);

    public Task UpsertAsync(Guid streamId, PermissionSetModel model, CancellationToken cancellationToken = default) =>
      inner.UpsertAsync(streamId, model, cancellationToken);

    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, PermissionSetModel model, IDictionary<string, object?> physicalFieldValues, Whizbang.Core.Lenses.PerspectiveScope? scope = null, CancellationToken cancellationToken = default) =>
      inner.UpsertWithPhysicalFieldsAsync(streamId, model, physicalFieldValues, scope, cancellationToken);

    public Task<PermissionSetModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.GetByPartitionKeyAsync(partitionKey, cancellationToken);

    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, PermissionSetModel model, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.UpsertByPartitionKeyAsync(partitionKey, model, cancellationToken);

    public Task FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);

    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) => inner.PurgeAsync(streamId, cancellationToken);

    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      inner.PurgeByPartitionKeyAsync(partitionKey, cancellationToken);
  }

  private sealed class Harness {
    public InMemoryEventStore Events { get; } = new();
    public Dictionary<Guid, long> Sequences { get; } = [];
    public InMemoryRows<PermissionSetModel> Rows { get; } = new();
    public ApplyCounter Counter { get; } = new();
    public IPerspectiveRunner Runner { get; }
    public RecordingSnapshots Snapshots { get; }
    public string PerspectiveName { get; }
    public MetricAssertionHelper Metrics { get; }

    public Harness(
        ICollectiveReplayApplier applier,
        string runnerTypeName = FOLDED_RUNNER,
        IPerspectiveSnapshotStore? snapshots = null,
        PerspectiveSnapshotOptions? snapshotOptions = null,
        ICollectiveSnapshotFence? fence = null,
        string? rowTenant = null,
        Func<InMemoryRows<PermissionSetModel>, IPerspectiveStore<PermissionSetModel>>? store = null) {
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddSingleton<FoldedPermissionsPerspective>();
      services.AddSingleton<OverwritePermissionsPerspective>();
      var meterFactory = new TestMeterFactory();
      services.AddSingleton(new PerspectiveMetrics(new WhizbangMetrics(meterFactory)));
      Metrics = new MetricAssertionHelper(meterFactory.CreatedMeters[0]);
      if (fence is not null) {
        services.AddSingleton(fence);
      }
      if (fence is FakeFence fake) {
        fake.Rows = Rows;
      }
      Snapshots = snapshots as RecordingSnapshots ?? new RecordingSnapshots();
      PerspectiveName = runnerTypeName == OVERWRITE_RUNNER ? nameof(OverwritePermissionsPerspective) : nameof(FoldedPermissionsPerspective);
      IPerspectiveStore<PermissionSetModel> rows = store?.Invoke(Rows) ?? (rowTenant is null ? Rows : new TenantRows(Rows, rowTenant));
      Runner = GeneratedRunners.Create(
        runnerTypeName, services.BuildServiceProvider(), new SequencedEvents(Events, Sequences), rows, snapshots,
        Options.Create(snapshotOptions ?? new PerspectiveSnapshotOptions { Enabled = false }), collectiveReplayApplier: applier);
    }

    /// <summary>Snapshots deferred for this perspective, from the tagged series of the deferral counter.</summary>
    public double Deferred() =>
      Metrics.GetByName("whizbang.perspective.snapshots_deferred")
        .Where(m => m.Tags.TryGetValue("perspective_name", out var name) && name == PerspectiveName)
        .Sum(m => m.Value);

    /// <summary>
    /// A rewind for the stream's first event, as a late event triggers one: the trigger is an event of the stream, which
    /// the rewind places a snapshot floor against (#2379). A stream with no event is rewound for an id it does not hold.
    /// </summary>
    public async Task<PerspectiveCursorCompletion> RewindAsync(Guid userId) {
      ApplyCounter.Current.Value = Counter;
      var trigger = _firstAppended.TryGetValue(userId, out var first) ? first : TrackedGuid.New().Value;
      return await Runner.RewindAndRunAsync(userId, PerspectiveName, trigger, CancellationToken.None);
    }

    private readonly Dictionary<Guid, Guid> _firstAppended = [];

    public async Task<MessageEnvelope<IEvent>> AppendAsync(Guid userId, IEvent payload) {
      var envelope = GeneratedRunners.Envelope(payload);
      await Events.AppendAsync(userId, envelope);
      _firstAppended.TryAdd(userId, envelope.MessageId.Value);
      return envelope;
    }

    /// <summary>A live apply of one new event, as the worker hands the runner a batch.</summary>
    public async Task<MessageEnvelope<IEvent>> ApplyAsync(Guid userId, IEvent payload) {
      var envelope = await AppendAsync(userId, payload);
      _ = await Runner.RunWithEventsAsync(userId, PerspectiveName, null, [envelope], CancellationToken.None);
      return envelope;
    }

    public async Task<IReadOnlyList<PerspectiveCursorCompletion>> RebuildAsync(Guid userId) {
      var previous = ProcessingModeAccessor.Current;
      ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
      try {
        return await Runner.RunRebuildAsync(userId, PerspectiveName, CancellationToken.None);
      } finally {
        ProcessingModeAccessor.Current = previous;
      }
    }
  }
}
