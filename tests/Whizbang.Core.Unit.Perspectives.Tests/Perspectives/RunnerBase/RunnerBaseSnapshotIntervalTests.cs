// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives.RunnerBase;

/// <summary>
/// The snapshot interval counts the events applied to a stream since its newest snapshot, however many drains they
/// arrive in (#3360). A runner is created anew for every drain, so each drain here runs on a runner of its own; only the
/// stored rows and snapshots are shared between them.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.cs</code-under-test>
public class RunnerBaseSnapshotIntervalTests {
  private const int INTERVAL = 3;

  private static RbHarness _harness(RbTraits? traits = null, int every = INTERVAL, int ephemeralEvery = INTERVAL) => new() {
    Traits = traits ?? new RbTraits(),
    Snapshots = new RbSnapshots(),
    SnapshotOptions = new PerspectiveSnapshotOptions {
      Enabled = true,
      SnapshotEveryNEvents = every,
      EphemeralSnapshotEveryNEvents = ephemeralEvery,
      MaxSnapshotsPerStream = 4,
      EphemeralMaxSnapshotsPerStream = 1,
    },
  };

  /// <summary>Applies <paramref name="count"/> new events of the harness's stream in one drain, on a new runner.</summary>
  private static async Task<Guid[]> _drainAsync(RbHarness harness, int count = 1) {
    var events = Enumerable.Range(0, count).Select(_ => harness.Add(harness.Marked("m"), tenant: "tenant-a")).ToList();
    await harness.Build().RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, events);
    return [.. events.Select(static e => e.MessageId.Value)];
  }

  private static async Task<List<Guid>> _drainOneByOneAsync(RbHarness harness, int drains) {
    var ids = new List<Guid>();
    for (var i = 0; i < drains; i++) {
      ids.AddRange(await _drainAsync(harness));
    }
    return ids;
  }

  private static List<Guid> _snapshotsOf(RbHarness harness) => [.. harness.Snapshots!.Created.Select(static s => s.EventId)];

  [Test]
  public async Task EventsThatArriveOnePerDrain_AreSnapshottedAtEveryIntervalAsync() {
    var harness = _harness();

    var events = await _drainOneByOneAsync(harness, 7);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([events[2], events[5]])
      .Because("the interval counts the events since the newest snapshot, not the events of one drain");
  }

  [Test]
  public async Task DrainsThatCrossTheInterval_AreSnapshottedAtTheDrainThatReachesIt_AndTheCountStartsAgainAsync() {
    var harness = _harness();

    await _drainAsync(harness, 2);
    var crossing = await _drainAsync(harness, 2);
    await _drainAsync(harness, 2);
    var second = await _drainAsync(harness, 1);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([crossing[^1], second[^1]]);
  }

  [Test]
  public async Task OneDrainLargerThanTheInterval_TakesOneSnapshotAtItsEnd_AndTheCountStartsAgainAsync() {
    var harness = _harness();

    var large = await _drainAsync(harness, 7);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([large[^1]]).Because("a drain takes one snapshot, at its last event");

    var after = await _drainOneByOneAsync(harness, 3);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([large[^1], after[2]]);
  }

  [Test]
  public async Task SetBasedDrains_CountTowardTheInterval_AsPerPairDrainsDoAsync() {
    var harness = _harness();
    harness.Rows.Prepares = true;
    var events = new List<Guid>();
    for (var i = 0; i < 4; i++) {
      var marked = harness.Add(harness.Marked("m"));
      events.Add(marked.MessageId.Value);
      var runner = harness.Build();
      var prepared = await runner.PrepareAsync(harness.StreamId, RbHarness.NAME, null, [marked], null);
      await runner.CompleteAsync(prepared, harness.Rows.ApplyPrepared(prepared.Write!));
    }

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([events[2]]);
  }

  [Test]
  public async Task ADrainThatTakesNoSnapshot_MakesOneWrite_AndAsksTheSnapshotStoreNothingAsync() {
    var harness = _harness(every: 100);

    await _drainAsync(harness);
    var readsOfTheFirst = harness.Rows.RowReads.Count;
    await _drainOneByOneAsync(harness, 9);

    await Assert.That(harness.Rows.Writes).IsEqualTo(10).Because("the count travels in the row's own write");
    await Assert.That(harness.Rows.RowReads.Count - readsOfTheFirst).IsEqualTo(9 * 2)
      .Because("each drain reads the row's version and metadata, then its model, as it always did");
    await Assert.That(harness.Snapshots!.SlotProbes).IsEqualTo(0);
    await Assert.That(harness.Snapshots.Created).IsEmpty();
  }

  // ===== Upgrades and the switch =====

  [Test]
  public async Task StreamsWithALongHistoryAndNoStoredCount_AreNotSnapshottedAtOnce_ButAfterAnIntervalOfNewEventsAsync() {
    var harness = _harness();
    var streams = Enumerable.Range(0, 50).Select(static _ => TrackedGuid.New().Value).ToList();
    foreach (var stream in streams) {
      var last = harness.Events.Add(stream, new RbMarked { StreamId = stream });
      harness.Rows.Seed(stream, new RbModel { Id = stream, Marks = new string('m', 500) }, last.MessageId.Value, last.LocalCommitSequence);
    }

    async Task DrainEachAsync() {
      foreach (var stream in streams) {
        var next = harness.Events.Add(stream, new RbMarked { StreamId = stream });
        await harness.Build().RunWithEventsAsync(stream, RbHarness.NAME, null, [next]);
      }
    }

    await DrainEachAsync();
    await DrainEachAsync();
    await Assert.That(harness.Snapshots!.Created).IsEmpty()
      .Because("a row an earlier release wrote records no count, so counting starts at its next event instead of finding every stream overdue");

    await DrainEachAsync();
    await Assert.That(harness.Snapshots.Created).Count().IsEqualTo(50);
  }

  [Test]
  public async Task SnapshotsTurnedOn_StartTheCountAtTheNextEventAsync() {
    var harness = _harness();
    var options = harness.SnapshotOptions!;
    options.Enabled = false;
    await _drainOneByOneAsync(harness, 5);
    options.Enabled = true;

    var events = await _drainOneByOneAsync(harness, 3);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([events[2]]);
  }

  // ===== Ephemeral perspectives =====

  [Test]
  public async Task AnEphemeralPerspective_CountsItsOwnIntervalAcrossDrainsAsync() {
    var harness = _harness(new RbTraits { IsEphemeral = true }, every: 100, ephemeralEvery: 2);

    var events = await _drainOneByOneAsync(harness, 2);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([events[1]]);
    await Assert.That(harness.Snapshots!.Prunes).IsEquivalentTo([1]).Because("an ephemeral perspective keeps its own number of snapshots");
  }

  [Test]
  public async Task AnEphemeralPerspectiveWhoseSlotIsTaken_IsAskedOncePerInterval_AndNeverReplacesItAsync() {
    var harness = _harness(new RbTraits { IsEphemeral = true }, ephemeralEvery: 3);
    harness.Snapshots!.HasAny = true;

    await _drainOneByOneAsync(harness, 6);

    await Assert.That(harness.Snapshots.Created).IsEmpty().Because("the reap-boundary snapshot keeps the slot");
    await Assert.That(harness.Snapshots.SlotProbes).IsEqualTo(2).Because("the count starts again when the slot is taken");
  }

  // ===== Rewinds and rebuilds =====

  [Test]
  public async Task ARewind_TakesItsSnapshot_AndTheCountStartsAgainFromItAsync() {
    var harness = _harness();
    var before = await _drainAsync(harness, 2);
    await harness.Build().RewindAndRunAsync(harness.StreamId, RbHarness.NAME, before[0]);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([before[1]]).Because("the control: a rewind ends in a snapshot");

    var after = await _drainOneByOneAsync(harness, 4);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([before[1], after[2]]);
  }

  [Test]
  public async Task ARebuildOfFewerEventsThanTheInterval_LeavesThemCountedAsync() {
    var harness = _harness();
    var first = harness.Add(harness.Marked("a"));
    var second = harness.Add(harness.Marked("b"));
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      await harness.Build().RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [first, second]));
    await Assert.That(harness.Snapshots!.Created).IsEmpty();

    var third = await _drainAsync(harness);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo(third);
  }

  [Test]
  public async Task ARebuildOfALongStream_CountsWhatItFolds_NotWhatTheRowHadCountedAsync() {
    var harness = _harness();
    await _drainAsync(harness, 2);
    await Rb.WithModeAsync(ProcessingMode.Rebuild, async () =>
      await harness.Build().RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, harness.Events.Stream(harness.StreamId)));
    await Assert.That(harness.Snapshots!.Created).IsEmpty()
      .Because("the rebuild folded the stream's two events again; they are not two more");

    var third = await _drainAsync(harness);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo(third);
  }

  // ===== Failures =====

  [Test]
  public async Task EventsSavedAsPartialProgress_AreCountedAsync() {
    var harness = _harness();
    await _drainAsync(harness);
    var second = harness.Add(harness.Marked("b"));
    var third = harness.Add(harness.Marked("c"));
    using var interrupted = new CancellationTokenSource();
    var stopping = harness.Build();
    stopping.Apply = (model, @event) => {
      interrupted.Cancel();
      return (model! with { Marks = model.Marks + ((RbMarked)@event).Mark }, ModelAction.None);
    };
    await Assert.That(async () => await stopping.RunWithEventsAsync(
        harness.StreamId, RbHarness.NAME, null, [second, third], interrupted.Token))
      .Throws<OperationCanceledException>();
    await Assert.That(harness.Rows.MetadataOf(harness.StreamId).EventId).IsEqualTo(second.MessageId.Value.ToString("D"))
      .Because("the control: the first event of the interrupted drain was saved");

    await harness.Build().RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [second, third]);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([third.MessageId.Value]);
  }

  // ===== Rows with collectives =====

  private static (RbHarness Harness, RbFence Fence) _withFence() {
    var harness = _harness();
    var fence = new RbFence();
    var collective = new RbHarness {
      Collectives = new RbApplier(),
      Snapshots = harness.Snapshots,
      SnapshotOptions = harness.SnapshotOptions,
    };
    collective.Services.AddSingleton<ICollectiveSnapshotFence>(fence);
    return (collective, fence);
  }

  [Test]
  public async Task ARowWithCollectives_ReadsTheFenceOnlyOnTheDrainThatReachesTheInterval_AndRecordsItsMarkAsync() {
    var (harness, fence) = _withFence();

    await _drainOneByOneAsync(harness, 2);
    await Assert.That(fence.Tenants).IsEmpty().Because("a drain that takes no snapshot pays nothing for the fence");
    var third = await _drainAsync(harness);

    await Assert.That(fence.Tenants.Select(static t => t ?? "(none)")).IsEquivalentTo(["tenant-a", "tenant-a"]).Because("once before the row's write and once after it");
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo(third);
    await Assert.That(harness.Snapshots!.Created.Single().CollectivesThrough).IsEqualTo(0L);
  }

  [Test]
  public async Task ASnapshotDeferredByACollectiveInFlight_StaysDueInTheNextDrainAsync() {
    var (harness, fence) = _withFence();
    fence.InFlight = true;
    await _drainOneByOneAsync(harness, 3);
    await Assert.That(harness.Snapshots!.Created).IsEmpty();
    fence.InFlight = false;

    var next = await _drainAsync(harness);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo(next)
      .Because("the row still records the interval as reached, so the next drain takes the snapshot");
  }

  [Test]
  public async Task ASnapshotDeferredAfterTheRowsWrite_StaysDueForTheSameRunner_AndIsTakenWithinAnIntervalByOthersAsync() {
    var (harness, fence) = _withFence();
    await _drainOneByOneAsync(harness, 2);
    fence.MovesAfterTheWrite = true;
    var runner = harness.Build();
    await runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [harness.Add(harness.Marked("m"))]);
    await Assert.That(harness.Snapshots!.Created).IsEmpty();
    fence.MovesAfterTheWrite = false;

    var next = harness.Add(harness.Marked("m"));
    await runner.RunWithEventsAsync(harness.StreamId, RbHarness.NAME, null, [next]);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([next.MessageId.Value]);

    // Deferred again, with no later batch on that runner: the row's count started again with its write.
    await _drainOneByOneAsync(harness, 2);
    fence.MovesAfterTheWrite = true;
    await _drainAsync(harness);
    fence.MovesAfterTheWrite = false;
    var later = await _drainOneByOneAsync(harness, 3);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([next.MessageId.Value, later[2]]);
  }

  [Test]
  public async Task AReplayThatFoldsACollectiveInFlight_TakesNoSnapshot_AndItsEventsStayCountedAsync() {
    var harness = new RbHarness {
      Collectives = new RbApplier { ReplayTail = 1, InFlight = true },
      Snapshots = new RbSnapshots(),
      SnapshotOptions = new PerspectiveSnapshotOptions { SnapshotEveryNEvents = INTERVAL, RewindSnapshotIntervalEvents = 0 },
    };
    var first = harness.Add(harness.Marked("a"), tenant: "tenant-a");
    harness.Add(harness.Marked("b"), tenant: "tenant-a");
    await harness.Build().RewindAndRunAsync(harness.StreamId, RbHarness.NAME, first.MessageId.Value);
    await Assert.That(harness.Snapshots!.Created).IsEmpty().Because("the control: the replay's collective is still in flight");
    harness.Collectives = null;

    var next = await _drainAsync(harness, 1);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo(next);
  }

  [Test]
  public async Task AReplayWhoseLastSnapshotIsAnIntermediateOne_CountsTheEventsAfterItAsync() {
    var harness = new RbHarness {
      Collectives = new RbApplier { ReplayTail = 1, InFlight = true },
      Snapshots = new RbSnapshots(),
      SnapshotOptions = new PerspectiveSnapshotOptions { SnapshotEveryNEvents = INTERVAL, RewindSnapshotIntervalEvents = 2 },
    };
    var replayed = Enumerable.Range(0, 3).Select(_ => harness.Add(harness.Marked("a"), tenant: "tenant-a").MessageId.Value).ToList();
    await harness.Build().RewindAndRunAsync(harness.StreamId, RbHarness.NAME, replayed[0]);
    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([replayed[1]]).Because("the control: one intermediate snapshot, and none at the end");
    harness.Collectives = null;

    var after = await _drainOneByOneAsync(harness, 2);

    await Assert.That(_snapshotsOf(harness)).IsEquivalentTo([replayed[1], after[1]])
      .Because("one event of the replay and two after it have been applied since the intermediate snapshot");
  }
}
