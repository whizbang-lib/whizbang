// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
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

  [Test]
  public async Task AStampedCollectiveThatCannotBeRead_FailsTheReplay_NamingItAsync() {
    var setup = new Setup();
    var e1 = _event(0x10, 10);
    var lost = setup.Collective(0x15, 15, listed: false, hot: false);
    setup.Stamp(lost, Setup.FIRST, seq: 1, anchor: e1);
    var applier = setup.Applier();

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
        Stamps = (_, _, _, _, _) => Task.FromResult(new CollectiveStampRead([stamp], new HashSet<(Guid, string)>(), false)),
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

  // ===== Helpers =====

  private static CollectiveReplayStart _fromStart() => new(TENANT) { RowId = _row, StampMark = 0 };

  private static CollectiveReplayStart _from(MessageEnvelope<IEvent> snapshotAt, long? stampMark) =>
    new(TENANT, snapshotAt.MessageId.Value, snapshotAt.LocalCommitSequence) { RowId = _row, StampMark = stampMark };

  private static Guid _id(byte order) => new($"01937000-0000-7000-8000-0000000000{order:x2}");

  private static MessageEnvelope<IEvent> _event(byte order, long? sequence) =>
    new(MessageId.From(_id(order)), new RowEvent(), []) { LocalCommitSequence = sequence };

  // An event as the test reads the merge: e:<commit> for a stream event, c:<commit> for a collective merged by the rule
  // before stamping, s:<seq> for a stamp.
  private static List<string> _shape(IReadOnlyList<MessageEnvelope<IEvent>> merged) => [.. merged.Select(e => e.Payload switch {
    StampedCollectiveEvent stamped => "s:" + stamped.Seq,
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

    public Type ModelType => typeof(Model);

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

    public Executor Executor { get; } = new();

    public bool StampingInForce { get; init; }

    public int StampReads { get; private set; }

    public (string Model, Guid Row, Guid? Last) MarkAsked { get; private set; }

    public static CollectiveApplyEntry Entry(string name) => new(
      ModelType: typeof(Model), EventType: typeof(Bonus),
      HandlerType: name == FIRST ? typeof(FirstHandler) : typeof(SecondHandler),
      MethodName: "Apply", ScopeHandling: default, SpecKind: default, Invoker: (_, _, _) => name);

    public MessageEnvelope<IEvent> Collective(byte order, long? sequence, bool listed = true, string tenant = TENANT, bool hot = true) {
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
          Version = 1,
          EventType = TypeNameFormatter.Format(typeof(Bonus)),
          EventData = null,
          Metadata = null,
          Scope = new Whizbang.Core.Lenses.PerspectiveScope { TenantId = tenant },
          CommitSequence = sequence,
        });
      }
      return envelope;
    }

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

    private Task<CollectiveStampRead> _readStamps(string model, Guid? row, long? after) {
      StampReads++;
      return Task.FromResult(row == _row && model == TypeNameFormatter.FormatClrTypeName(typeof(Model))
        ? new CollectiveStampRead([.. _stamps.Where(s => after is not long mark || s.Seq > mark)], _stampedApplies, StampingInForce)
        : CollectiveStampRead.None);
    }

    private Task<long> _readMark(string model, Guid row, Guid? last) {
      MarkAsked = (model, row, last);
      return Task.FromResult(42L);
    }

    public CollectiveReplayApplier Applier(bool stamps = true) {
      var services = new ServiceCollection().AddSingleton(new FirstHandler()).AddSingleton(new SecondHandler()).BuildServiceProvider();
      var sources = new CollectiveReplayApplier.ReplaySources(
        ArchivedStreams: (_, tenant, _) => Task.FromResult<IReadOnlyList<Guid>>(
          tenant is not null && _archived.TryGetValue(tenant, out var streams) ? streams : []),
        Reach: (_, _) => Task.FromResult<IReadOnlyDictionary<Guid, CollectiveApplyReach>>(CollectiveApplyReach.From(_reach)),
        FanOuts: []) {
        Stamps = stamps ? (model, row, after, _, _) => _readStamps(model, row, after) : null,
        StampMark = stamps ? (model, row, last, _) => _readMark(model, row, last) : null,
        CollectiveStreams = stamps
          ? (ids, _) => Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(
            ids.Where(_hot.ContainsKey).ToDictionary(id => id, id => _hot[id]))
          : null,
      };
      return new CollectiveReplayApplier(
        [Entry(FIRST), Entry(SECOND)], services, new Store(_streams), new RecordQuery(_listed), [Executor], sources);
    }
  }

  private sealed class RecordQuery(List<EventStoreRecord> records) : IEventStoreQuery {
    public IQueryable<EventStoreRecord> Query => records.AsQueryable();
    public IQueryable<EventStoreRecord> GetStreamEvents(Guid streamId) => Query;
    public IQueryable<EventStoreRecord> GetEventsByType(string eventType) => Query;
  }

  private sealed class Store(Dictionary<Guid, List<MessageEnvelope<IEvent>>> streams) : IEventStore {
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
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
      (streams.GetValueOrDefault(streamId) ?? []).ToAsyncEnumerable();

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
