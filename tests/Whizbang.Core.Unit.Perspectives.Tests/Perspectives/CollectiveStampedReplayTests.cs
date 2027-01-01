// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Tests.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// How the replay applier folds a row's stamps (#3028 phase 2): each stamp at its anchor, in stamp order, with its
/// handler's setters and no predicate; above the start's stamp mark, or, from a snapshot that records none, anchored at
/// or after its event; a stamped apply never by the rule before stamping; a collective the sink will stamp never in
/// flight; a collective a stamp names read by its id, and a replay that cannot read it failing with its name (#3031).
/// No database: the sources stand in for the stamp, reach and archive reads.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.cs</code-under-test>
[Category("Unit")]
[Category("CollectiveEvents")]
[Category("Shard1")]
public class CollectiveStampedReplayTests {
  private const string TENANT = "tenant-a";
  private static readonly Guid _row = Guid.Parse("01937000-0000-7000-8000-0000000000aa");

  [Test]
  public async Task AStampFoldsRightAfterItsAnchor_InStampOrder_WithItsHandlersSettersAlone_AndTheCollectiveLeavesTheMergeAsync() {
    var setup = new Setup();
    var (e1, e2, e3) = (_event(0x10, 10), _event(0x20, 20), _event(0x30, 30));
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.SECOND, seq: 7, anchor: e2);
    setup.Stamp(c, Setup.FIRST, seq: 5, anchor: e2);
    setup.StampedApply(c, Setup.FIRST);
    setup.StampedApply(c, Setup.SECOND);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2, e3], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "e:20", "s:5", "s:7", "e:30"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("both stamps fold after their anchor, in stamp order, and the stamped collective is not merged by commit order");
    var folded = merged.Where(e => e.Payload is StampedCollectiveEvent).Aggregate(
      (object)new Model(), (model, e) => applier.ApplyInMemory(typeof(Model), model, _row, e.Payload));
    await Assert.That(((Model)folded).Setters).IsEquivalentTo([Setup.FIRST, Setup.SECOND], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.Executor.Predicates).IsEqualTo(0).Because("a stamp is a decision: no predicate is asked");
    await Assert.That(applier.IsInFlight(merged[2].Payload)).IsFalse();
    await Assert.That(merged[2].MessageId).IsNotEqualTo(merged[3].MessageId).Because("each stamp folds under an id of its own");
  }

  [Test]
  public async Task FromASnapshotWithAStampMark_FoldsTheStampsAboveIt_ThoseAnchoredAtItsEventFirstAsync() {
    var setup = new Setup();
    var (snapshotAt, e2) = (_event(0x05, 5), _event(0x20, 20));
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 4, anchor: snapshotAt);
    var d = setup.Collective(0x16, 16);
    setup.Stamp(d, Setup.FIRST, seq: 8, anchor: snapshotAt);
    var f = setup.Collective(0x17, 17);
    setup.Stamp(f, Setup.FIRST, seq: 9, anchor: e2);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e2], _from(snapshotAt, stampMark: 6), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["s:8", "e:20", "s:9"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stamp at 4 is in the snapshot; the one at 8 is anchored at its event, so it folds before every event");
  }

  [Test]
  public async Task FromASnapshotWithNoStampMark_FoldsOnlyTheStampsAnchoredAtOrAfterItsEventAsync() {
    var setup = new Setup();
    var (snapshotAt, e2, e3) = (_event(0x05, 50), _event(0x20, 60), _event(0x30, 70));
    var atSnapshot = setup.Collective(0x15, 15);
    setup.Stamp(atSnapshot, Setup.FIRST, seq: 1, anchor: snapshotAt);
    var before = setup.Collective(0x16, 16);
    setup.Stamp(before, Setup.FIRST, seq: 2, anchor: _event(0x01, 40), anchorCommitSequence: 40);
    var gone = setup.Collective(0x17, 17);
    setup.Stamp(gone, Setup.FIRST, seq: 3, anchor: _event(0x25, 65), anchorCommitSequence: 65);
    var unknown = setup.Collective(0x18, 18);
    setup.Stamp(unknown, Setup.FIRST, seq: 4, anchor: _event(0x02, 1));
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e2, e3], _from(snapshotAt, stampMark: null), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["s:1", "e:60", "s:3", "e:70"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("anchored at the snapshot's event folds first; anchored before it (by commit order, or with no commit sequence "
             + "to tell) is in the snapshot; a vanished anchor after it folds by its commit position");
  }

  [Test]
  public async Task AStampWhoseAnchorIsGone_FoldsAfterEveryEventCommittedAtOrBeforeIt_ElseAtItsCollectivesPositionAsync() {
    var setup = new Setup();
    var (e1, e2, e3) = (_event(0x10, 10), _event(0x20, 20), _event(0x30, 30));
    var unsequencedEvent = _event(0x40, null);
    var byAnchor = setup.Collective(0x15, 15);
    setup.Stamp(byAnchor, Setup.FIRST, seq: 1, anchor: _event(0x22, 25), anchorCommitSequence: 25);
    var byCollective = setup.Collective(0x16, 15);
    setup.Stamp(byCollective, Setup.FIRST, seq: 2, anchor: null);
    var unsequenced = setup.Collective(0x17, null);
    setup.Stamp(unsequenced, Setup.FIRST, seq: 3, anchor: null);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2, e3, unsequencedEvent], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["s:3", "e:10", "s:2", "e:20", "s:1", "e:30", "e:"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the anchor's commit sequence places the first, the collective's places the second, and with neither the third "
             + "folds before every event");
  }

  [Test]
  public async Task APartlyStampedCollective_FoldsItsOtherHandlersByTheRuleBeforeStamping_AndItsStampedOneByItsStampAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var c = setup.Collective(0x15, 15);
    setup.StampedApply(c, Setup.FIRST);
    var stamped = setup.Collective(0x16, 16);
    setup.Stamp(stamped, Setup.FIRST, seq: 4, anchor: e1);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);
    var model = (Model)applier.ApplyInMemory(typeof(Model), new Model(), _row, merged[2].Payload);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "s:4", "c:15"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stamp folds after its anchor, ahead of the collective merged after the stream's last event");
    await Assert.That(model.Setters).IsEquivalentTo([Setup.SECOND]).Because("the stamped handler folds through its stamps only");
  }

  [Test]
  public async Task ACollectiveTheSinkWillStamp_IsNotInFlightWhileQueued_ButOneWithAnUnstampedApplyIsAsync() {
    var setup = new Setup { StampingInForce = true };
    var willStamp = setup.Collective(0x15, 15);
    var legacy = setup.Collective(0x16, 16);
    setup.Queued(willStamp);
    setup.Queued(legacy, recordedUnstamped: Setup.FIRST);
    var applier = setup.Applier();

    _ = await applier.InterleaveAfterAsync(typeof(Model), [_event(0x10, 10)], _fromStart(), CancellationToken.None);

    await Assert.That(applier.IsInFlight(willStamp.Payload)).IsFalse().Because("its stamps will say which rows it reached");
    await Assert.That(applier.IsInFlight(legacy.Payload)).IsTrue().Because("an apply recorded unstamped follows the rule before stamping");
  }

  [Test]
  public async Task AStampedCollectiveTheMergeDidNotRead_IsReadByItsId_FromTheHotStore_OrTheArchiveOfItsTenantAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var hot = setup.Collective(0x15, 15, listed: false);
    setup.Stamp(hot, Setup.FIRST, seq: 1, anchor: e1);
    var archived = setup.Collective(0x16, 16, listed: false, tenant: "tenant-b", hot: false);
    setup.Stamp(archived, Setup.FIRST, seq: 2, anchor: e1, tenant: "tenant-b");
    setup.ArchivedIn("tenant-b", archived);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "s:1", "s:2"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stamp folds whatever tenant or archive its collective now lives in");
  }

  // ===== a replay reads only the collectives it can fold (#3028 bounds, row 4) =====

  [Test]
  public async Task AReplayOfAStampedTenant_ReadsOnlyTheCollectivesItsRowsStampsName_AndFoldsAsBeforeAsync() {
    var setup = new Setup();
    var (e1, e2) = (_event(0x10, 10), _event(0x40, 100));
    var collectives = Enumerable.Range(0x15, 20).Select(i => setup.Collective((byte)i, i)).ToList();
    foreach (var c in collectives) {
      setup.StampedApply(c, Setup.FIRST);
      setup.StampedApply(c, Setup.SECOND);
    }
    setup.Stamp(collectives[3], Setup.FIRST, seq: 1, anchor: e1);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "s:1", "e:100"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.StreamsRead).IsEquivalentTo([setup.StreamOf(collectives[3])])
      .Because("nineteen of the tenant's twenty collectives were decided not to reach this row, so nothing here folds their payloads");
    await Assert.That(setup.StampReads).IsEqualTo(1).Because("what decides which to read is the row's one stamp read");
  }

  [Test]
  public async Task ACollectiveNotFullyStamped_IsReadAndFoldedByTheRuleBeforeStamping_BesideOnesThatAreAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var unstamped = setup.Collective(0x15, 15);
    var partly = setup.Collective(0x16, 16);
    setup.StampedApply(partly, Setup.FIRST);
    var stamped = setup.Collective(0x17, 17);
    setup.StampedApply(stamped, Setup.FIRST);
    setup.StampedApply(stamped, Setup.SECOND);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "c:15", "c:16"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.StreamsRead).IsEquivalentTo([setup.StreamOf(unstamped), setup.StreamOf(partly)]);
  }

  // A stream archived through a prefix lists only its hot collectives; the read of the stream brings the archived ones.
  [Test]
  public async Task AStreamWhoseFirstCollectiveIsArchived_IsReadThoughItsHotOnesAreStamped_AndItsArchivedOneIsAskedAboutAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var hot = setup.Collective(0x16, 16, version: 2);
    setup.StampedApply(hot, Setup.FIRST);
    setup.StampedApply(hot, Setup.SECOND);
    var archivedPrefix = setup.CollectiveInFrontOf(hot, 0x15, 15);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "c:15"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the archived one was applied before stamping, so it folds; the hot one is stamped and did not reach the row");
    await Assert.That(setup.StampQueries.Select(static q => string.Join(',', q.CollectiveIds)))
      .IsEquivalentTo([hot.MessageId.Value.ToString(), archivedPrefix.MessageId.Value.ToString()], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the positions name the hot one before the read; the archived one is known only once it is read");
  }

  // An upcaster that changes a stored collective's type can make it another handler's, which only its payload says.
  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task WhereAnUpcasterChangesACollectiveIntoTheModels_EveryCollectiveIsReadAsync(bool changesType) {
    var setup = new Setup();
    var c = setup.Collective(0x15, 15);
    setup.StampedApply(c, Setup.FIRST);
    setup.StampedApply(c, Setup.SECOND);
    var applier = setup.Applier(configure: s => s.AddSingleton(new MessageUpcasterPipeline([new ToBonus(changesType)])));

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [_event(0x10, 10)], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10"]);
    await Assert.That(setup.StreamsRead.Count).IsEqualTo(changesType ? 1 : 0);
  }

  private sealed class ToBonus(bool changesType) : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => changesType ? [typeof(Whizbang.Core.IEvent)] : [];
    public IReadOnlyList<Type> TargetTypes => changesType ? [typeof(Bonus)] : [];
    public bool CanUpcast(IEvent storedEvent) => false;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  [Test]
  public async Task AStampedCollectiveThatCannotBeRead_FailsTheReplay_NamingItAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var lost = setup.Collective(0x15, 15, listed: false, hot: false);
    setup.Stamp(lost, Setup.FIRST, seq: 1, anchor: e1);
    // A service with no forced-loss source has no purge to leave it out for.
    var applier = setup.Applier(forcedLosses: false);

    var thrown = await Assert.That(async () =>
        await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None))
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains(lost.MessageId.Value.ToString()).And.Contains("#3031");
  }

  [Test]
  public async Task AStampWhoseApplyRecordIsGone_FailsTheReplay_NamingTheApplyAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    setup.OrphanStamp(applyId: 4242, seq: 1, anchor: e1);
    var applier = setup.Applier();

    var thrown = await Assert.That(async () =>
        await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None))
      .Throws<InvalidOperationException>();

    await Assert.That(thrown!.Message).Contains("4242");
  }

  [Test]
  public async Task AReplayThatNamesNoRow_OrAnApplierWithNoStamps_FoldsNoStamp_AndKeepsTheRuleBeforeStampingAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 1, anchor: e1);
    setup.StampedApply(c, Setup.FIRST);
    setup.StampedApply(c, Setup.SECOND);
    var applier = setup.Applier();
    var withoutStamps = setup.Applier(stamps: false);

    var unnamed = await applier.InterleaveAfterAsync(typeof(Model), [e1], new CollectiveReplayStart(TENANT), CancellationToken.None);
    var unstamped = await withoutStamps.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(unnamed)).IsEquivalentTo(["e:10", "c:15"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(_shape(unstamped)).IsEquivalentTo(["e:10", "c:15"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.StampReads).IsEqualTo(0).Because("no row named, and no stamp source: nothing is asked");
  }

  [Test]
  public async Task InterleaveForReplayAsync_ForARow_FoldsItsStampsFromTheStreamsStart_InARebuildOrReplayOnlyAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 1, anchor: e1);
    setup.StampedApply(c, Setup.FIRST);
    setup.StampedApply(c, Setup.SECOND);
    var applier = setup.Applier();
    var mode = ProcessingModeAccessor.Current;

    IReadOnlyList<MessageEnvelope<IEvent>> live;
    IReadOnlyList<MessageEnvelope<IEvent>> rebuilt;
    IReadOnlyList<MessageEnvelope<IEvent>> empty;
    try {
      ProcessingModeAccessor.Current = null;
      live = await applier.InterleaveForReplayAsync(typeof(Model), [e1], _row, CancellationToken.None);
      ProcessingModeAccessor.Current = ProcessingMode.Live;
      _ = await applier.InterleaveForReplayAsync(typeof(Model), [e1], _row, CancellationToken.None);
      ProcessingModeAccessor.Current = ProcessingMode.Replay;
      _ = await applier.InterleaveForReplayAsync(typeof(Model), [e1], _row, CancellationToken.None);
      _ = await applier.InterleaveForReplayAsync(typeof(Model), [], _row, CancellationToken.None);
      ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
      rebuilt = await applier.InterleaveForReplayAsync(typeof(Model), [e1], _row, CancellationToken.None);
      empty = await applier.InterleaveForReplayAsync(typeof(Model), [], _row, CancellationToken.None);
    } finally {
      ProcessingModeAccessor.Current = mode;
    }

    await Assert.That(_shape(live)).IsEquivalentTo(["e:10"]).Because("the live drain applies collectives through the sink");
    await Assert.That(_shape(rebuilt)).IsEquivalentTo(["e:10", "s:1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(empty).IsEmpty();
    await Assert.That(async () => await applier.InterleaveForReplayAsync(null!, [e1], _row, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await applier.InterleaveForReplayAsync(typeof(Model), null!, _row, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  [Test]
  public async Task StampMarkAsync_ReadsTheModelsRowMark_ByTheModelsName_OrNoneWithoutAStampSourceAsync() {
    var setup = new Setup();
    var last = Guid.CreateVersion7();
    var applier = setup.Applier();

    var mark = await applier.StampMarkAsync(typeof(Model), _row, last, CancellationToken.None);
    var none = await setup.Applier(stamps: false).StampMarkAsync(typeof(Model), _row, last, CancellationToken.None);

    await Assert.That(mark).IsEqualTo(42L);
    await Assert.That(setup.MarkAsked).IsEqualTo((TypeNameFormatter.FormatClrTypeName(typeof(Model)), _row, (Guid?)last));
    await Assert.That(none).IsNull();
    await Assert.That(async () => await applier.StampMarkAsync(null!, _row, null, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AStampOfAHandlerThisReleaseNoLongerHas_FoldsNothingAsync() {
    var setup = new Setup();
    var applier = setup.Applier();
    var c = setup.Collective(0x15, 15);

    var model = (Model)applier.ApplyInMemory(typeof(Model), new Model(), _row,
      new StampedCollectiveEvent((ICollectiveEvent)c.Payload, "Gone.Handler.Apply:Model", 1));

    await Assert.That(model.Setters).IsEmpty();
  }

  // From a snapshot with no stamp mark, a stamp the replay cannot place after the snapshot's event folds nowhere: one with
  // no anchor, one whose anchor recorded no commit sequence, and any when the snapshot's event has no commit sequence.
  [Test]
  public async Task FromASnapshotWithNoStampMark_AStampItCannotPlaceAfterItsEvent_FoldsNowhereAsync() {
    var setup = new Setup();
    var (snapshotAt, e2) = (_event(0x05, 50), _event(0x20, 60));
    var noAnchor = setup.Collective(0x15, 15);
    setup.Stamp(noAnchor, Setup.FIRST, seq: 1, anchor: null);
    var noSequence = setup.Collective(0x16, 16);
    setup.Stamp(noSequence, Setup.FIRST, seq: 2, anchor: _event(0x25, null));
    var afterBySequence = setup.Collective(0x17, 17);
    setup.Stamp(afterBySequence, Setup.FIRST, seq: 3, anchor: _event(0x26, 70), anchorCommitSequence: 70);
    var applier = setup.Applier();
    var unsequencedSnapshot = _event(0x06, null);

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e2], _from(snapshotAt, stampMark: null), CancellationToken.None);
    var fromUnsequenced = await applier.InterleaveAfterAsync(
      typeof(Model), [e2], _from(unsequencedSnapshot, stampMark: null), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:60", "s:3"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("only the stamp whose anchor was committed after the snapshot's event folds, by its commit position");
    await Assert.That(_shape(fromUnsequenced)).IsEquivalentTo(["e:60"]).Because("nothing places a stamp after an unsequenced snapshot");
  }

  // A real executor folds a stamp with its setters alone, whatever the row now says to the predicate: through the replay's
  // compiled spec, and directly when the host keeps no compiled specs.
  [Test]
  [Arguments(4096)]
  [Arguments(0)]
  public async Task AStamp_FoldsTheSettersOfTheRealExecutor_ThroughTheCompiledSpecOrDirectly_WithNoPredicateAsync(int capacity) {
    var e1 = _event(0x10, 10);
    var retag = new MessageEnvelope<IEvent>(MessageId.From(_id(0x15)), new Retag(["a", "b"]), []) { LocalCommitSequence = 15 };
    var stream = Guid.CreateVersion7();
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(Ticket), EventType: typeof(Retag), HandlerType: typeof(FirstHandler), MethodName: "Apply",
      ScopeHandling: default, SpecKind: default,
      Invoker: (_, e, _) => new TicketSpec(s => s.SetProperty(t => t.Tags, ((Retag)e).Tags), r => r.Data.Status == "Open"));
    var services = new ServiceCollection().AddSingleton(new FirstHandler())
      .AddSingleton(new CollectiveDefaults { ReplaySpecCacheCapacity = capacity }).BuildServiceProvider();
    var stamp = new CollectiveStampFold(1, retag.MessageId.Value, entry.EntryKey, 1, e1.MessageId.Value, 10, TENANT);
    var applier = new CollectiveReplayApplier([entry], services, new Store(new() { [stream] = [retag] }), new RecordQuery([]),
      [new CollectiveInMemoryExecutor<Ticket>()],
      new CollectiveReplayApplier.ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: []) {
        Stamps = (_, _) => Task.FromResult(new CollectiveStampRead([stamp], new HashSet<(Guid, string)>(), false)),
        CollectiveStreams = (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid> { [retag.MessageId.Value] = stream }),
      });

    var merged = await applier.InterleaveAfterAsync(typeof(Ticket), [e1], _fromStart(), CancellationToken.None);
    var closed = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket { Status = "Closed" }, _row, merged[1].Payload);
    var anotherRow = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket { Status = "Closed" }, Guid.CreateVersion7(), merged[1].Payload);
    var unstampedClosed = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket { Status = "Closed" }, _row, retag.Payload);
    var unstampedOpen = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, retag.Payload);

    await Assert.That(closed.Tags).IsEquivalentTo(["a", "b"]).Because("the stamp says the apply reached the row; the predicate is not asked");
    await Assert.That(anotherRow.Tags).IsEquivalentTo(["a", "b"]).Because("a later row folds the same compiled setters with its own values");
    await Assert.That(unstampedClosed.Tags).IsNull().Because("the control: by the rule before stamping, the predicate decides");
    await Assert.That(unstampedOpen.Tags).IsEquivalentTo(["a", "b"]);
  }

  [Test]
  public async Task AnExecutorWrittenBeforeStamping_RefusesToFoldAStamp_AndAStampedFold_IsItsCollectivesScopeAsync() {
    ICollectiveInMemoryExecutor before = new ExecutorBeforeStamping();
    var bonus = new Bonus();
    var stamped = new StampedCollectiveEvent(bonus, "H.Apply:M", 3);

    await Assert.That(() => before.ApplySettersToRow(new object(), new Model())).Throws<NotSupportedException>();
    await Assert.That(stamped.Scope).IsSameReferenceAs(bonus.Scope);
    await Assert.That((stamped.Collective, stamped.EntryKey, stamped.Seq)).IsEqualTo(((ICollectiveEvent)bonus, "H.Apply:M", 3L));
    await Assert.That(() => new StampedCollectiveEvent(null!, "k", 1)).Throws<ArgumentNullException>();
    await Assert.That(() => new StampedCollectiveEvent(bonus, " ", 1)).Throws<ArgumentException>();
  }

  [Test]
  public async Task AnApplierOverTheDatabase_IsMadeForAHostWithNoLogging_AndRefusesNoServicesAsync() {
    var database = new PostgresArchiveConnection(_ => throw new InvalidOperationException("never opened"), Schema: null);
    var noLogging = new ServiceCollection().BuildServiceProvider();

    var applier = new CollectiveReplayApplier([], noLogging, new Store([]), new RecordQuery([]), [], database, fanOuts: []);

    await Assert.That(applier).IsNotNull();
    await Assert.That(() => new CollectiveReplayApplier([], null!, new Store([]), new RecordQuery([]), [], database, fanOuts: []))
      .Throws<ArgumentNullException>();
  }

  // ===== A history change decides again (#3028 I3) =====

  [Test]
  public async Task AHistoryChange_ReDecidesTheStampsWhoseCutIsAtOrAfterIt_AtTheirAnchors_AndFoldsTheOthersAsStampsAsync() {
    var setup = new Setup();
    var (e1, e2, e3) = (_event(0x10, 10), _event(0x20, 20), _event(0x30, 30));
    var before = setup.Collective(0x15, 15);
    setup.Stamp(before, Setup.FIRST, seq: 1, anchor: e1);
    var after = setup.Collective(0x35, 35);
    setup.Stamp(after, Setup.FIRST, seq: 2, anchor: e3);
    setup.HistoryChangedAt = e2.MessageId.Value;
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2, e3], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "s:1", "e:20", "e:30", "r:200"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the stamp anchored before the change folds as recorded; the one anchored after it is decided again at its anchor");
    var redecided = (RedecidedCollectiveEvent)merged[4].Payload;
    await Assert.That((redecided.AnchorEventId, redecided.AnchorCommitSequence, redecided.WasReached, redecided.EntryKey))
      .IsEqualTo((e3.MessageId.Value, (long?)30, true, Setup.Entry(Setup.FIRST).EntryKey));
    await Assert.That(setup.StampQueries[0].Perspective).IsEqualTo(PERSPECTIVE).Because("the change point is the cursor's");
  }

  // A stamp or a decision folds as an envelope of its own, whose id the runner keeps to fold it once across the replay's
  // passes. It is a message id, so it is a UUIDv7 at its collective's position (the framework's derived layout), never
  // the collective's id with bits flipped: flipping the first bytes moved a decision's id to another millisecond.
  [Test]
  public async Task AStampAndADecision_FoldUnderV7IdsDerivedAtTheirCollectivesPosition_TheSameOnEveryPassAsync() {
    var setup = new Setup();
    var (e1, e2, e3) = (_event(0x10, 10), _event(0x20, 20), _event(0x30, 30));
    var before = setup.Collective(0x15, 15);
    setup.Stamp(before, Setup.FIRST, seq: 1, anchor: e1);
    var after = setup.Collective(0x35, 35);
    setup.Stamp(after, Setup.FIRST, seq: 2, anchor: e3);
    setup.HistoryChangedAt = e2.MessageId.Value;

    var first = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e1, e2, e3], _fromStart(), CancellationToken.None);
    var second = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e1, e2, e3], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(first)).IsEquivalentTo(["e:10", "s:1", "e:20", "e:30", "r:200"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var (stampId, decisionId) = (first[1].MessageId.Value, first[4].MessageId.Value);
    foreach (var (id, collective) in new[] { (stampId, before.MessageId.Value), (decisionId, after.MessageId.Value) }) {
      var bytes = id.ToByteArray(bigEndian: true);
      await Assert.That(bytes[6] >> 4).IsEqualTo(7).Because("a fold's id is a message id, so it is version 7");
      await Assert.That(bytes[8] & 0xC0).IsEqualTo(0x80).Because("with the RFC 9562 variant");
      await Assert.That(_position(id)).IsEquivalentTo(_position(collective), TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because("it sorts where its collective does: the same millisecond, counter and ordinal");
      await Assert.That(id).IsNotEqualTo(collective).Because("it is an id of its own, apart from its collective's");
    }
    await Assert.That((second[1].MessageId.Value, second[4].MessageId.Value)).IsEqualTo((stampId, decisionId))
      .Because("a second pass derives the same ids, so the runner folds each once");
  }

  // The first 92 bits of an id: its millisecond, its generator's counter and its ordinal.
  private static byte[] _position(Guid id) {
    var bytes = id.ToByteArray(bigEndian: true)[..12];
    bytes[11] &= 0xF0;
    return bytes;
  }

  [Test]
  public async Task ARedecision_FoldsTheSettersWhenThePredicateMatchesAtTheCut_ElseNothing_AndRecordsWhichAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 1, anchor: e1);
    setup.HistoryChangedAt = e1.MessageId.Value;
    var applier = setup.Applier();
    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);
    var redecided = (RedecidedCollectiveEvent)merged[1].Payload;

    var matched = (Model)applier.ApplyInMemory(typeof(Model), new Model(), _row, redecided);
    var reachedWhenMatched = redecided.Reached;
    setup.Executor.Where = static _ => false;
    var unmatched = (Model)applier.ApplyInMemory(typeof(Model), new Model { Setters = ["kept"] }, _row, redecided);

    await Assert.That(matched.Setters).IsEquivalentTo([Setup.FIRST]);
    await Assert.That(reachedWhenMatched == true).IsTrue();
    await Assert.That(unmatched.Setters).IsEquivalentTo(["kept"]).Because("no match at the cut: the setters do not fold");
    await Assert.That(redecided.Reached == false).IsTrue();
    await Assert.That(setup.Executor.Predicates).IsEqualTo(2).Because("a re-decision asks the predicate, at the cut");
  }

  [Test]
  public async Task AReDecidedStampWhoseAnchorIsGone_IsDecidedAtItsCommitOrderCut_AnchoredAtTheEventThereAsync() {
    var setup = new Setup();
    var (e1, e2, e3) = (_event(0x10, 10), _event(0x20, 20), _event(0x30, 30));
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 1, anchor: _event(0x22, 25), anchorCommitSequence: 25);
    setup.HistoryChangedAt = e1.MessageId.Value;
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2, e3], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "e:20", "r:100", "e:30"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(((RedecidedCollectiveEvent)merged[2].Payload).AnchorEventId).IsEqualTo(e2.MessageId.Value)
      .Because("decided again after the last event committed at or before the removed anchor, which is the new anchor");
  }

  [Test]
  public async Task AMarkerWhoseCommitOrderCutIsAtOrAfterTheChange_IsDecidedThere_AsNotReachedBeforeAsync() {
    var setup = new Setup();
    var (e1, late, e2) = (_event(0x10, 10), _event(0x40, 40), _event(0x20, 20));
    var c = setup.Collective(0x15, 25);
    setup.Marker(c, Setup.FIRST, applyId: 7);
    setup.HistoryChangedAt = late.MessageId.Value;
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, late, e2], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "e:40", "e:20", "r:7"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the late event lands before the cut, after the last event committed before the collective");
    var redecided = (RedecidedCollectiveEvent)merged[3].Payload;
    await Assert.That((redecided.AnchorEventId, redecided.WasReached)).IsEqualTo((e2.MessageId.Value, false));
    await Assert.That(setup.MarkerQueries.Single()).IsEqualTo(
      new CollectiveMarkerQuery(TypeNameFormatter.FormatClrTypeName(typeof(Model)), _row, TENANT, 20, null, 1000))
      .Because("only an apply committed after the earliest event at or after the change can have its cut there");
  }

  [Test]
  public async Task Markers_AreReadInPages_EachAfterTheLastOfThePreviousAsync() {
    var setup = new Setup { MarkerPage = 2 };
    var (e1, e2) = (_event(0x10, 10), _event(0x20, 20));
    setup.Marker(setup.Collective(0x15, 15), Setup.FIRST, applyId: 1);
    setup.Marker(setup.Collective(0x16, 16), Setup.FIRST, applyId: 2);
    setup.Marker(setup.Collective(0x17, 17), Setup.FIRST, applyId: 3);
    setup.HistoryChangedAt = e1.MessageId.Value;
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1, e2], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "r:1", "r:2", "r:3", "e:20"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.MarkerQueries.Select(static q => q.After)).IsEquivalentTo(
      new (long, long)?[] { null, (16, 2) }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a short page ends the read");
  }

  [Test]
  public async Task WithNoHistoryChange_NoMarkerIsRead_AndEveryStampFoldsAsRecordedAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var c = setup.Collective(0x15, 15);
    setup.Stamp(c, Setup.FIRST, seq: 1, anchor: e1);
    setup.Marker(setup.Collective(0x16, 16), Setup.FIRST, applyId: 9);
    var applier = setup.Applier();

    var merged = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "s:1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(setup.MarkerQueries).IsEmpty();
  }

  [Test]
  public async Task AHistoryChange_AfterEveryCommitSequence_ReadsNoMarker_AndOneTheReplayDoesNotFold_ReDecidesEveryStampAsync() {
    var setup = new Setup();
    var snapshotAt = _event(0x05, 5);
    var (e1, unsequenced) = (_event(0x10, 10), _event(0x50, null));
    var atStart = setup.Collective(0x07, 7);
    setup.Stamp(atStart, Setup.FIRST, seq: 3, anchor: snapshotAt);
    setup.Marker(setup.Collective(0x16, 16), Setup.FIRST, applyId: 9);
    setup.HistoryChangedAt = unsequenced.MessageId.Value;
    var onlyUnsequenced = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e1, unsequenced], _from(snapshotAt, 2), CancellationToken.None);
    setup.HistoryChangedAt = Guid.NewGuid();

    var merged = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e1], _from(snapshotAt, 2), CancellationToken.None);

    await Assert.That(_shape(onlyUnsequenced)).IsEquivalentTo(["s:3", "e:10", "e:"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("no event at or after the change carries a commit sequence, so no apply's cut is there");
    await Assert.That(_shape(merged)).IsEquivalentTo(["r:300", "e:10", "r:9"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a change point the replay does not fold cannot be placed: every decision the replay reads is made again");
    var atTheStart = (RedecidedCollectiveEvent)merged[0].Payload;
    await Assert.That((atTheStart.AnchorEventId, atTheStart.AnchorCommitSequence)).IsEqualTo((snapshotAt.MessageId.Value, (long?)5))
      .Because("decided before every event: anchored at the start's event");
  }

  [Test]
  public async Task AnExecutorWrittenBeforeReDecision_RefusesToEvaluateAPredicate_AndARedecisionNeedsItsCollectiveAsync() {
    ICollectiveInMemoryExecutor before = new ExecutorBeforeStamping();
    var e1 = _event(0x10, 10);

    await Assert.That(() => before.Matches("spec", new Model(), _row)).Throws<NotSupportedException>();
    await Assert.That(() => new RedecidedCollectiveEvent(null!, "k", 1, null, null, false)).Throws<ArgumentNullException>();
    await Assert.That(() => new RedecidedCollectiveEvent(new Bonus(), " ", 1, null, null, false)).Throws<ArgumentException>();
    await Assert.That(new RedecidedCollectiveEvent(new Bonus { Scope = new TenantCollectiveScope("t") }, "k", 1, e1.MessageId.Value, 10, true).Scope)
      .IsEqualTo(new TenantCollectiveScope("t"));
  }

  [Test]
  public async Task ARewindThatDecidesAgain_RecordsHowMany_AndWarnsNamingTheRow_AboveTheThresholdAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    setup.Stamp(setup.Collective(0x15, 15), Setup.FIRST, seq: 1, anchor: e1);
    setup.Stamp(setup.Collective(0x16, 16), Setup.FIRST, seq: 2, anchor: e1);
    setup.HistoryChangedAt = e1.MessageId.Value;
    var meters = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meters));
    using var recorded = new MetricAssertionHelper(meters.CreatedMeters[0]);
    var warnings = new Warnings();
    CollectiveReplayApplier applier(int threshold) => setup.Applier(configure: s => s
      .AddSingleton(metrics).AddSingleton(new CollectiveDefaults { RedecisionWarnThreshold = threshold })
      .AddLogging().AddSingleton<ILoggerProvider>(warnings));

    _ = await applier(2).InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);
    var atTheThreshold = warnings.Lines.Count;
    _ = await applier(1).InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(recorded.GetByName("whizbang.collective.redecisions_per_rewind").Select(static m => m.Value))
      .IsEquivalentTo([2d, 2d]).Because("each rewind records how many applies it decided again");
    await Assert.That(atTheThreshold).IsEqualTo(0).Because("at the threshold, no warning");
    await Assert.That(warnings.Lines.Single()).Contains(_row.ToString()).And.Contains("2");
  }

  [Test]
  [Arguments(4096)]
  [Arguments(0)]
  public async Task ARedecision_ThroughTheRealExecutor_AsksThePredicate_ThroughTheCompiledSpecOrDirectlyAsync(int capacity) {
    var e1 = _event(0x10, 10);
    var retag = new MessageEnvelope<IEvent>(MessageId.From(_id(0x15)), new Retag(["a", "b"]), []) { LocalCommitSequence = 15 };
    var stream = Guid.CreateVersion7();
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(Ticket), EventType: typeof(Retag), HandlerType: typeof(FirstHandler), MethodName: "Apply",
      ScopeHandling: default, SpecKind: default,
      Invoker: (_, e, _) => new TicketSpec(s => s.SetProperty(t => t.Tags, ((Retag)e).Tags), r => r.Data.Status == "Open"));
    var services = new ServiceCollection().AddSingleton(new FirstHandler())
      .AddSingleton(new CollectiveDefaults { ReplaySpecCacheCapacity = capacity }).BuildServiceProvider();
    var stamp = new CollectiveStampFold(1, retag.MessageId.Value, entry.EntryKey, 1, e1.MessageId.Value, 10, TENANT);
    var applier = new CollectiveReplayApplier([entry], services, new Store(new() { [stream] = [retag] }), new RecordQuery([]),
      [new CollectiveInMemoryExecutor<Ticket>()],
      new CollectiveReplayApplier.ReplaySources(ArchivedStreams: null, Reach: null, FanOuts: []) {
        Stamps = (_, _) => Task.FromResult(new CollectiveStampRead([stamp], new HashSet<(Guid, string)>(), false) {
          HistoryChangedAt = e1.MessageId.Value,
        }),
        CollectiveStreams = (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid> { [retag.MessageId.Value] = stream }),
      });

    var merged = await applier.InterleaveAfterAsync(typeof(Ticket), [e1], _fromStart(), CancellationToken.None);
    var redecided = (RedecidedCollectiveEvent)merged[1].Payload;
    var closed = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket { Status = "Closed" }, _row, redecided);
    var closedReached = redecided.Reached;
    var open = (Ticket)applier.ApplyInMemory(typeof(Ticket), new Ticket(), _row, redecided);

    await Assert.That(closed.Tags).IsNull().Because("decided again on a Closed row, the predicate says no");
    await Assert.That(closedReached == false).IsTrue();
    await Assert.That(open.Tags).IsEquivalentTo(["a", "b"]);
    await Assert.That(redecided.Reached == true).IsTrue();
    await Assert.That(() => new CollectiveInMemoryExecutor<Ticket>().Matches(null!, new Ticket(), _row)).Throws<ArgumentNullException>();
    await Assert.That(() => new CollectiveInMemoryExecutor<Ticket>().Matches(new object(), null!, _row)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ARedecisionOfAHandlerThisReleaseNoLongerHas_ReachesNothingAsync() {
    var applier = new Setup().Applier();
    var redecided = new RedecidedCollectiveEvent(new Bonus(), "Gone.Apply:Model", 1, null, null, wasReached: true);

    var folded = (Model)applier.ApplyInMemory(typeof(Model), new Model { Setters = ["kept"] }, _row, redecided);

    await Assert.That(folded.Setters).IsEquivalentTo(["kept"]);
    await Assert.That(redecided.Reached == false).IsTrue().Because("its apply no longer exists, so it reaches no row");
  }

  [Test]
  public async Task AStampWithNoAnchor_IsDecidedAgain_AndAnApplierWithNoMarkerRead_DecidesNoMarkerAsync() {
    var setup = new Setup();
    var (e1, e2) = (_event(0x10, 10), _event(0x20, 20));
    setup.Stamp(setup.Collective(0x15, 15), Setup.FIRST, seq: 1, anchor: null);
    setup.Marker(setup.Collective(0x16, 16), Setup.FIRST, applyId: 9);
    setup.HistoryChangedAt = e2.MessageId.Value;

    var merged = await setup.Applier(markers: false).InterleaveAfterAsync(typeof(Model), [e1, e2], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(merged)).IsEquivalentTo(["e:10", "r:100", "e:20"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a stamp that recorded no anchor cannot say its cut is before the change, so it is decided again, by its collective's position");
  }

  [Test]
  public async Task Losses_AreReadOncePerTenantAndModel_ReportedToTheCollection_EachRecordedOneAlertedOnlyByTheReadThatRecordedItAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    setup.LostRows.Add(new CollectiveLossRow(1, first, Setup.Entry(Setup.FIRST).EntryKey, TENANT, RecordedNow: true));
    setup.LostRows.Add(new CollectiveLossRow(2, second, Setup.Entry(Setup.FIRST).EntryKey, null, RecordedNow: false));
    var warnings = new Warnings();
    var applier = setup.Applier(configure: s => s.AddLogging().AddSingleton<ILoggerProvider>(warnings));

    using var losses = CollectiveReplayLosses.Begin();
    _ = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);
    _ = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(setup.LossReads).IsEqualTo(1).Because("a replay scope asks once per tenant and model");
    await Assert.That(losses.Losses.Select(static l => (l.ApplyId, l.Tenant, l.ModelName))).IsEquivalentTo([
      (1L, (string?)TENANT, TypeNameFormatter.FormatClrTypeName(typeof(Model))), (2L, (string?)null, TypeNameFormatter.FormatClrTypeName(typeof(Model))),
    ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(warnings.Lines.Count(l => l.Contains(first.ToString(), StringComparison.Ordinal))).IsEqualTo(1)
      .Because("the read that recorded it raises its one alert, with no metrics registered");
    await Assert.That(warnings.Lines.Any(l => l.Contains(second.ToString(), StringComparison.Ordinal))).IsFalse()
      .Because("another replay recorded it, and alerted it then");
  }

  [Test]
  public async Task ALossRecordedNow_IsCountedOnce_WhenMetricsAreRegisteredAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    setup.LostRows.Add(new CollectiveLossRow(1, Guid.CreateVersion7(), Setup.Entry(Setup.FIRST).EntryKey, TENANT, RecordedNow: true));
    setup.LostRows.Add(new CollectiveLossRow(2, Guid.CreateVersion7(), Setup.Entry(Setup.FIRST).EntryKey, TENANT, RecordedNow: false));
    var meters = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meters));
    using var recorded = new MetricAssertionHelper(meters.CreatedMeters[0]);
    var applier = setup.Applier(configure: s => s.AddSingleton(metrics));

    using var losses = CollectiveReplayLosses.Begin();
    _ = await applier.InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(recorded.GetByName("whizbang.perspective.collective_replay.collectives_lost").Sum(static m => m.Value))
      .IsEqualTo(1d).Because("only the loss this read recorded is counted; another replay counted the other");
  }

  // #3028 A.7: an absence that returned at an event the replay passes is caught up right after it; one that returned at the
  // start's own event, before every folded one; one that returned at an event this replay does not fold is left to the
  // replay that does. With nothing pending, each caught up is closed.
  [Test]
  public async Task AReturnedAbsence_IsCaughtUpAtTheStartsOwnEventOrAPassedOne_AndOneTheReplayDoesNotFoldIsLeftAsync() {
    var setup = new Setup();
    var (snapshotAt, e2) = (_event(0x05, 5), _event(0x20, 20));
    setup.Returns.Add((1, snapshotAt.MessageId.Value));
    setup.Returns.Add((2, e2.MessageId.Value));
    setup.Returns.Add((3, Guid.CreateVersion7()));

    _ = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e2], _from(snapshotAt, stampMark: 0), CancellationToken.None);

    await Assert.That(setup.Closed).IsEquivalentTo([1L, 2L], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the start's own event and a folded one are this replay's to catch up; another event is not");
  }

  // #3028 D8: a stamped collective an operator purged anyway is left out of the replay rather than failing it, reported to
  // the flow's collection, and counted by the read that reported it first, whether or not metrics are registered.
  [Test]
  public async Task AStampedCollectiveForcedAway_IsLeftOut_ReportedAndCounted_WithOrWithoutMetricsAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var lost = setup.Collective(0x15, 15, listed: false, hot: false);
    setup.Stamp(lost, Setup.FIRST, seq: 1, anchor: e1);
    setup.ForcedRows.Add(new CollectiveLossRow(100, lost.MessageId.Value, Setup.Entry(Setup.FIRST).EntryKey, TENANT, RecordedNow: true));
    var meters = new TestMeterFactory();
    var metrics = new PerspectiveMetrics(new WhizbangMetrics(meters));
    using var recorded = new MetricAssertionHelper(meters.CreatedMeters[0]);

    using var losses = CollectiveReplayLosses.Begin();
    var counted = await setup.Applier(configure: s => s.AddSingleton(metrics))
      .InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);
    var uncounted = await setup.Applier().InterleaveAfterAsync(typeof(Model), [e1], _fromStart(), CancellationToken.None);

    await Assert.That(_shape(counted)).IsEquivalentTo(["e:10"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the forced-away collective is left out, not folded and not failing the replay");
    await Assert.That(_shape(uncounted)).IsEquivalentTo(["e:10"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(losses.Losses.Select(static l => l.ApplyId)).Contains(100L);
    await Assert.That(recorded.GetByName("whizbang.perspective.collective_replay.collectives_lost").Sum(static m => m.Value))
      .IsEqualTo(1d).Because("the replay with metrics counted the loss it reported; the one without has nothing to count on");
  }

  // ===== Helpers =====

  /// <summary>Every line logged at Warning or above.</summary>
  private sealed class Warnings : ILoggerProvider {
    public List<string> Lines { get; } = [];

    public ILogger CreateLogger(string categoryName) => new Writer(this);

    public void Dispose() { }

    private sealed class Writer(Warnings log) : ILogger {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

      public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
          Func<TState, Exception?, string> formatter) {
        if (IsEnabled(logLevel)) {
          log.Lines.Add(formatter(state, exception));
        }
      }
    }
  }

  private const string PERSPECTIVE = "Tests.ModelPerspective";

  private static CollectiveReplayStart _fromStart() => new(TENANT) { RowId = _row, StampMark = 0, PerspectiveName = PERSPECTIVE };

  private static CollectiveReplayStart _from(MessageEnvelope<IEvent> snapshotAt, long? stampMark) =>
    new(TENANT, snapshotAt.MessageId.Value, snapshotAt.LocalCommitSequence) { RowId = _row, StampMark = stampMark, PerspectiveName = PERSPECTIVE };

  private static Guid _id(byte order) => new($"01937000-0000-7000-8000-0000000000{order:x2}");

  private static MessageEnvelope<IEvent> _event(byte order, long? sequence) =>
    new(MessageId.From(_id(order)), new RowEvent(), []) { LocalCommitSequence = sequence };

  // An event as the test reads the merge: e:<commit> for a stream event, c:<commit> for a collective merged by the rule
  // before stamping, s:<seq> for a stamp.
  private static List<string> _shape(IReadOnlyList<MessageEnvelope<IEvent>> merged) => [.. merged.Select(e => e.Payload switch {
    StampedCollectiveEvent stamped => "s:" + stamped.Seq,
    RedecidedCollectiveEvent redecided => "r:" + redecided.ApplyId,
    ICollectiveEvent => "c:" + e.LocalCommitSequence,
    _ => "e:" + e.LocalCommitSequence,
  })];

  public sealed record Model {
    public List<string> Setters { get; init; } = [];
  }

  private sealed record RowEvent : IEvent;

  public sealed class Ticket {
    public string Status { get; set; } = "Open";
    public List<string>? Tags { get; set; }
  }

  private sealed record Retag(List<string> Tags) : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  private sealed record TicketSpec(
      System.Linq.Expressions.Expression<Action<ICollectiveSetters<Ticket>>> Setters,
      System.Linq.Expressions.Expression<Func<Whizbang.Core.Lenses.PerspectiveRow<Ticket>, bool>>? Where = null) : ICollectiveSpec<Ticket>;

  private sealed class ExecutorBeforeStamping : ICollectiveInMemoryExecutor {
    public Type ModelType => typeof(Model);

    public object ApplyToRow(object spec, object currentModel, Guid streamId) => currentModel;
  }

  private sealed record Bonus : ICollectiveEvent {
    public CollectiveScope Scope { get; init; } = new TenantCollectiveScope(TENANT);
  }

  private sealed class FirstHandler;

  private sealed class SecondHandler;

  // The spec a handler builds names the handler, so the executor records whose setters folded.
  private sealed class Executor : ICollectiveInMemoryExecutor {
    public int Predicates { get; private set; }

    // The predicate a re-decision evaluates: by default every row matches.
    public Func<Model, bool> Where { get; set; } = static _ => true;

    public Type ModelType => typeof(Model);

    public bool Matches(object spec, object currentModel, Guid streamId) {
      Predicates++;
      return Where((Model)currentModel);
    }

    public object ApplyToRow(object spec, object currentModel, Guid streamId) {
      Predicates++;
      return ApplySettersToRow(spec, currentModel);
    }

    public object ApplySettersToRow(object spec, object currentModel) {
      var model = (Model)currentModel;
      return model with { Setters = [.. model.Setters, (string)spec] };
    }
  }

  private sealed class Setup {
    public const string FIRST = "First";
    public const string SECOND = "Second";

    private readonly Dictionary<Guid, List<MessageEnvelope<IEvent>>> _streams = [];
    private readonly List<EventStoreRecord> _listed = [];
    private readonly List<CollectiveStampFold> _stamps = [];
    private readonly HashSet<(Guid, string)> _stampedApplies = [];
    private readonly Dictionary<Guid, Guid> _hot = [];
    private readonly Dictionary<string, List<Guid>> _archived = [];
    private readonly List<(Guid EventId, string? EntryKey, Guid? Through, bool Completed, bool Abandoned, bool Queued)> _reach = [];
    private readonly Dictionary<MessageEnvelope<IEvent>, Guid> _streamOf = [];
    private readonly List<CollectiveMarker> _markers = [];

    public Guid? HistoryChangedAt { get; set; }

    public int MarkerPage { get; init; } = 1000;

    public List<CollectiveMarkerQuery> MarkerQueries { get; } = [];

    public List<CollectiveStampQuery> StampQueries { get; } = [];

    // A completed stamped apply that did not reach the row: a decision of "not reached" (#3028 I2).
    public void Marker(MessageEnvelope<IEvent> collective, string handler, long applyId) {
      _markers.Add(new CollectiveMarker(applyId, collective.MessageId.Value, Entry(handler).EntryKey, collective.LocalCommitSequence!.Value));
      StampedApply(collective, FIRST);
      StampedApply(collective, SECOND);
    }

    private Task<IReadOnlyList<CollectiveMarker>> _readMarkers(CollectiveMarkerQuery query) {
      MarkerQueries.Add(query);
      return Task.FromResult<IReadOnlyList<CollectiveMarker>>([.. _markers
        .Where(m => m.CommitSequence > query.AfterCommitSequence
          && (query.After is not { } after || (m.CommitSequence, m.ApplyId).CompareTo(after) > 0))
        .OrderBy(static m => m.CommitSequence).ThenBy(static m => m.ApplyId)
        .Take(query.Limit)]);
    }

    public Executor Executor { get; } = new();

    public bool StampingInForce { get; init; }

    public int StampReads { get; private set; }

    public (string Model, Guid Row, Guid? Last) MarkAsked { get; private set; }

    public static CollectiveApplyEntry Entry(string name) => new(
      ModelType: typeof(Model), EventType: typeof(Bonus),
      HandlerType: name == FIRST ? typeof(FirstHandler) : typeof(SecondHandler),
      MethodName: "Apply", ScopeHandling: default, SpecKind: default, Invoker: (_, _, _) => name);

    public MessageEnvelope<IEvent> Collective(byte order, long? sequence, bool listed = true, string tenant = TENANT, bool hot = true,
        int version = 1) {
      var envelope = new MessageEnvelope<IEvent>(MessageId.From(_id(order)), new Bonus { Scope = new TenantCollectiveScope(tenant) }, []) {
        LocalCommitSequence = sequence,
      };
      var stream = Guid.CreateVersion7();
      _streams[stream] = [envelope];
      _streamOf[envelope] = stream;
      if (hot) {
        _hot[envelope.MessageId.Value] = stream;
      }
      if (listed) {
        _listed.Add(new EventStoreRecord {
          Id = envelope.MessageId.Value,
          StreamId = stream,
          AggregateId = stream,
          AggregateType = "Collective",
          Version = version,
          EventType = TypeNameFormatter.Format(typeof(Bonus)),
          EventData = null,
          Metadata = null,
          Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = tenant },
          CommitSequence = sequence,
        });
      }
      return envelope;
    }

    /// <summary>An archived collective in front of <paramref name="behind"/> on its stream, which no position lists.</summary>
    public MessageEnvelope<IEvent> CollectiveInFrontOf(MessageEnvelope<IEvent> behind, byte order, long sequence) {
      var envelope = Collective(order, sequence, listed: false, hot: false);
      _streams[_streamOf[behind]].Insert(0, envelope);
      return envelope;
    }

    /// <summary>The stream the collective is stored on.</summary>
    public Guid StreamOf(MessageEnvelope<IEvent> collective) => _streamOf[collective];

    /// <summary>Every stream read, in order.</summary>
    public List<Guid> StreamsRead { get; } = [];

    // A stamp of a collective every handler of which applied stamped, as an apply recorded since stamping is.
    public void Stamp(MessageEnvelope<IEvent> collective, string handler, long seq, MessageEnvelope<IEvent>? anchor,
        long? anchorCommitSequence = null, string tenant = TENANT) {
      _stamps.Add(new CollectiveStampFold(seq * 100, collective.MessageId.Value, Entry(handler).EntryKey, seq,
        anchor?.MessageId.Value, anchorCommitSequence ?? anchor?.LocalCommitSequence, tenant));
      StampedApply(collective, FIRST);
      StampedApply(collective, SECOND);
    }

    public void OrphanStamp(long applyId, long seq, MessageEnvelope<IEvent> anchor) =>
      _stamps.Add(new CollectiveStampFold(applyId, null, null, seq, anchor.MessageId.Value, anchor.LocalCommitSequence, null));

    public void StampedApply(MessageEnvelope<IEvent> collective, string handler) =>
      _stampedApplies.Add((collective.MessageId.Value, Entry(handler).EntryKey));

    public void Queued(MessageEnvelope<IEvent> collective, string? recordedUnstamped = null) {
      _reach.Add((collective.MessageId.Value, null, null, false, false, true));
      if (recordedUnstamped is not null) {
        _reach.Add((collective.MessageId.Value, Entry(recordedUnstamped).EntryKey, null, false, false, false));
      }
    }

    public void ArchivedIn(string tenant, MessageEnvelope<IEvent> collective) {
      if (!_archived.TryGetValue(tenant, out var streams)) {
        _archived[tenant] = streams = [];
      }
      streams.Add(_streamOf[collective]);
    }

    private Task<CollectiveStampRead> _readStamps(CollectiveStampQuery query) {
      StampReads++;
      StampQueries.Add(query);
      return Task.FromResult(query.Row == _row && query.Model == TypeNameFormatter.FormatClrTypeName(typeof(Model))
        ? new CollectiveStampRead([.. _stamps.Where(s => query.AfterSeq is not long mark || s.Seq > mark)], _stampedApplies, StampingInForce) {
          HistoryChangedAt = HistoryChangedAt,
          Returns = Returns,
        }
        : CollectiveStampRead.None);
    }

    private Task<long> _readMark(string model, Guid row, Guid? last) {
      MarkAsked = (model, row, last);
      return Task.FromResult(42L);
    }

    /// <summary>The row's absences that returned, each at the event it returned at (#3028 A.7).</summary>
    public List<(long AbsenceId, Guid ReturnEventId)> Returns { get; } = [];

    /// <summary>The absences a catch-up closed, having nothing pending.</summary>
    public List<long> Closed { get; } = [];

    /// <summary>The applies whose collective's stream an operator purged anyway (#3028 D8).</summary>
    public List<CollectiveLossRow> ForcedRows { get; } = [];

    public List<CollectiveLossRow> LostRows { get; } = [];

    public int LossReads { get; private set; }

    private Task<IReadOnlyList<CollectiveLossRow>> _readLosses() {
      LossReads++;
      return Task.FromResult<IReadOnlyList<CollectiveLossRow>>(LostRows);
    }

    public CollectiveReplayApplier Applier(
        bool stamps = true, Action<IServiceCollection>? configure = null, bool markers = true, bool forcedLosses = true) {
      var collection = new ServiceCollection().AddSingleton(new FirstHandler()).AddSingleton(new SecondHandler());
      configure?.Invoke(collection);
      var services = collection.BuildServiceProvider();
      var sources = new CollectiveReplayApplier.ReplaySources(
        ArchivedStreams: (_, tenant, _) => Task.FromResult<IReadOnlyList<Guid>>(
          tenant is not null && _archived.TryGetValue(tenant, out var streams) ? streams : []),
        Reach: (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, CollectiveApplyReach>>(CollectiveApplyReach.From(_reach)),
        FanOuts: []) {
        Stamps = stamps ? (query, _) => _readStamps(query) : null,
        Markers = stamps && markers ? (query, _) => _readMarkers(query) : null,
        Losses = stamps ? (_, _) => _readLosses() : null,
        MarkerPage = MarkerPage,
        StampMark = stamps ? (model, row, last, _) => _readMark(model, row, last) : null,
        ForcedLosses = forcedLosses
          ? (ids, _) => Task.FromResult<IReadOnlyList<CollectiveLossRow>>([.. ForcedRows.Where(r => ids.Contains(r.ApplyId))])
          : null,
        Pending = (_, _, _) => Task.FromResult<IReadOnlyList<CollectivePendingApply>>([]),
        CloseAbsence = (absence, _, _, _) => {
          Closed.Add(absence);
          return Task.CompletedTask;
        },
        CollectiveStreams = stamps
          ? (ids, _) => Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(
            ids.Where(_hot.ContainsKey).ToDictionary(id => id, id => _hot[id]))
          : null,
      };
      return new CollectiveReplayApplier(
        [Entry(FIRST), Entry(SECOND)], services, new Store(_streams, StreamsRead), new RecordQuery(_listed), [Executor], sources);
    }
  }

  private sealed class RecordQuery(List<EventStoreRecord> records) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => records.AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }

  private sealed class Store(Dictionary<Guid, List<MessageEnvelope<IEvent>>> streams, List<Guid>? read = null) : IEventStore {
    public Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;

    public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default)
        where TMessage : notnull => Task.CompletedTask;

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
        Guid streamId, long fromSequence, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
        Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default) =>
      System.Linq.AsyncEnumerable.Empty<MessageEnvelope<TMessage>>();

    public IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) {
      read?.Add(streamId);
      return (streams.GetValueOrDefault(streamId) ?? []).ToAsyncEnumerable();
    }

    public Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
        Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<TMessage>>());

    public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
        Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes,
        CancellationToken cancellationToken = default) =>
      Task.FromResult(new List<MessageEnvelope<IEvent>>());

    public Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.FromResult(0L);

    public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
        IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) => [];
  }
}
