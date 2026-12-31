// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: one read resumes at the saved position, publishes what a watch wants in the order read, skips what was already
/// dispatched (a redelivery, or a read again after a crash), acknowledges the batch and saves the position after it; a
/// publish that fails leaves the batch unacknowledged and the position where it was, so nothing is lost and nothing
/// already published is published again.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeReader.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeSaveStep.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#checkpoints-and-deduplication</docs>
public class StorageChangeReaderTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  private sealed class Harness {
    public Harness(FakeStorageChangeSource source, params (string Name, StorageChangeWatch Watch)[] watches) {
      Source = source;
      foreach (var (name, watch) in watches) {
        Options.Watches[name] = watch;
      }
      Time.SetUtcNow(_t0);
    }

    public FakeStorageChangeSource Source { get; }
    public StorageChangeOptions Options { get; } = new();
    public InMemoryStorageChangeLedger Ledger { get; } = new();
    public RecordingStorageChangePublisher Publisher { get; } = new();
    public FakeTimeProvider Time { get; } = new();

    public StorageChangeSaveServices Services => new(Ledger, Publisher, new NoScopes());

    public StorageChangeReader Reader(IReadOnlyCollection<IStorageChangeSource>? sources = null) =>
      new(Source, Options, Services, Time, sources);
  }

  /// <summary>These changes hold no messages, so no scope is ever needed to store any.</summary>
  private sealed class NoScopes : IServiceScopeFactory {
    public IServiceScope CreateScope() => throw new NotSupportedException();
  }

  private static StorageChangeWatch _watch(StorageChangeCapabilities kinds = StorageChangeCapabilities.None, string? container = null) {
    var watch = new StorageChangeWatch { Kinds = kinds };
    if (container is not null) {
      watch.Containers.Add(container);
    }
    return watch;
  }

  [Test]
  public async Task ReadNext_PublishesTheWatchedChangesInOrder_AcknowledgesAndSavesThePositionAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable)
      .Then(new StorageChangeBatch([
        FakeStorageChangeSource.Change("e1", container: "uploads"),
        FakeStorageChangeSource.Change("e2", container: "elsewhere"),
        FakeStorageChangeSource.Change("e3", StorageChangeKind.ObjectDeleted, container: "uploads"),
      ], "cursor-1"));
    var harness = new Harness(source, ("w", _watch(container: "uploads")));

    var pass = await harness.Reader().ReadNextAsync(default);

    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", Read: 3, Dispatched: 2, Duplicates: 0, Unwatched: 1, "cursor-1", Advanced: true));
    await Assert.That(harness.Publisher.Published.Select(e => e.ProviderEventId)).IsEquivalentTo(["e1", "e3"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(harness.Publisher.Published[0]).IsTypeOf<StorageObjectCreated>();
    await Assert.That(harness.Publisher.Published[1]).IsTypeOf<StorageObjectDeleted>();
    await Assert.That(harness.Publisher.Published[0].Source).IsEqualTo("fake");
    await Assert.That(source.CursorsRead).IsEquivalentTo([(string?)null]);
    await Assert.That(source.Acknowledged.Count).IsEqualTo(1);
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsEqualTo("cursor-1");
    await Assert.That(await harness.Ledger.FindDispatchedAsync("fake", ["e1", "e2", "e3"], default)).IsEquivalentTo(["e1", "e3"])
      .Because("only what was published is remembered");
  }

  [Test]
  public async Task ReadNext_ResumesAtTheSavedPosition_AfterARestartAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds);
    var harness = new Harness(source, ("w", _watch()));
    await harness.Ledger.SaveAsync("fake", read: null, next: "saved", _t0);

    var pass = await harness.Reader().ReadNextAsync(default);

    await Assert.That(source.CursorsRead.Single()).IsEqualTo("saved");
    await Assert.That(pass).IsEqualTo(new StorageChangePass("fake", 0, 0, 0, 0, "saved"));
  }

  [Test]
  public async Task ReadNext_ARedeliveredChange_IsNotPublishedAgainAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push)
      .Then(new StorageChangeBatch([FakeStorageChangeSource.Change("e1"), FakeStorageChangeSource.Change("e1")], null))
      .Then(new StorageChangeBatch([FakeStorageChangeSource.Change("e1"), FakeStorageChangeSource.Change("e2")], null));
    var harness = new Harness(source, ("w", _watch()));
    var reader = harness.Reader();

    var first = await reader.ReadNextAsync(default);
    var second = await reader.ReadNextAsync(default);

    await Assert.That(first).IsEqualTo(new StorageChangePass("fake", 2, 1, 1, 0, null)).Because("the same id twice in one batch is one change");
    await Assert.That(second).IsEqualTo(new StorageChangePass("fake", 2, 1, 1, 0, null));
    await Assert.That(harness.Publisher.Published.Select(e => e.ProviderEventId)).IsEquivalentTo(["e1", "e2"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(source.Acknowledged.Count).IsEqualTo(2).Because("a batch of duplicates is still acknowledged, so it is not delivered again");
    await Assert.That(await harness.Ledger.ReadCursorAsync("fake", default)).IsNull().Because("a source with no position saves none");
  }

  [Test]
  public async Task ReadNext_APublishThatFails_LeavesTheBatchUnacknowledged_AndTheRetryPublishesOnlyWhatWasNotAsync() {
    var batch = new StorageChangeBatch([FakeStorageChangeSource.Change("e1"), FakeStorageChangeSource.Change("e2")], "after-e2");
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable).Then(batch).Then(batch);
    var harness = new Harness(source, ("w", _watch()));
    harness.Publisher.FailOn = e => e.ProviderEventId == "e2";
    var reader = harness.Reader();

    await Assert.That(async () => await reader.ReadNextAsync(default)).Throws<InvalidOperationException>();
    var ackedAfterFailure = source.Acknowledged.Count;
    var cursorAfterFailure = await harness.Ledger.ReadCursorAsync("fake", default);
    harness.Publisher.FailOn = null;
    var retry = await reader.ReadNextAsync(default);

    await Assert.That(ackedAfterFailure).IsEqualTo(0);
    await Assert.That(cursorAfterFailure).IsNull();
    await Assert.That(retry).IsEqualTo(new StorageChangePass("fake", 2, 1, 1, 0, "after-e2", Advanced: true));
    await Assert.That(harness.Publisher.Published.Select(e => e.ProviderEventId)).IsEquivalentTo(["e1", "e2"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("e1 was published once, before the failure, and not again");
  }

  [Test]
  public async Task ReadNext_ForgetsDispatchedIdsOlderThanTheWindow_OncePerIntervalAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds);
    var harness = new Harness(source, ("w", _watch()));
    harness.Options.DeduplicationWindow = TimeSpan.FromDays(7);
    var reader = harness.Reader();
    await harness.Ledger.SaveAsync("fake", read: null, next: null, _t0.AddDays(-8), "old");

    await reader.ReadNextAsync(default);
    var afterFirst = await harness.Ledger.FindDispatchedAsync("fake", ["old"], default);
    await harness.Ledger.SaveAsync("fake", read: null, next: null, _t0.AddDays(-9), "older");
    harness.Time.Advance(StorageChangeSaveStep.PruneInterval - TimeSpan.FromSeconds(1));
    await reader.ReadNextAsync(default);
    var withinInterval = await harness.Ledger.FindDispatchedAsync("fake", ["older"], default);
    harness.Time.Advance(TimeSpan.FromSeconds(1));
    await reader.ReadNextAsync(default);
    var afterInterval = await harness.Ledger.FindDispatchedAsync("fake", ["older"], default);

    await Assert.That(afterFirst.Count).IsEqualTo(0);
    await Assert.That(withinInterval.Count).IsEqualTo(1);
    await Assert.That(afterInterval.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Watches_AreTheOnesOfThisSource_AndTheirKindsAddUpAsync() {
    var mine = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "mine")
      .Then(new StorageChangeBatch([
        FakeStorageChangeSource.Change("c", StorageChangeKind.ObjectCreated),
        FakeStorageChangeSource.Change("d", StorageChangeKind.ObjectDeleted),
        FakeStorageChangeSource.Change("r", StorageChangeKind.ObjectPropertiesChanged),
      ], null));
    var other = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "other");
    var harness = new Harness(mine,
      ("creates", new StorageChangeWatch { Source = "mine", Kinds = StorageChangeCapabilities.ObjectCreated }),
      ("deletes", new StorageChangeWatch { Source = "mine", Kinds = StorageChangeCapabilities.ObjectDeleted }),
      ("theirs", new StorageChangeWatch { Source = "other" }));

    var reader = harness.Reader([mine, other]);
    var otherReader = new StorageChangeReader(other, harness.Options, harness.Services, harness.Time, [mine, other]);
    var unwatched = new StorageChangeReader(new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "none"),
      harness.Options, harness.Services, harness.Time, [mine, other]);
    var pass = await reader.ReadNextAsync(default);

    await Assert.That(reader.HasWatches).IsTrue();
    await Assert.That(otherReader.HasWatches).IsTrue();
    await Assert.That(unwatched.HasWatches).IsFalse();
    await Assert.That(pass).IsEqualTo(new StorageChangePass("mine", 3, 2, 0, 1, null));
  }

  [Test]
  public async Task AWatchForWrites_DispatchesOneEventPerWrite_AsItAsksForItAsync() {
    static FakeStorageChangeSource feed() => new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated)
      .Then(new StorageChangeBatch([
        FakeStorageChangeSource.Change("new", StorageChangeKind.ObjectCreated),
        FakeStorageChangeSource.Change("again", StorageChangeKind.ObjectContentUpdated),
      ], null));
    var specific = new Harness(feed(),
      ("one", _watch(StorageChangeCapabilities.ObjectWritten)), ("two", _watch(StorageChangeCapabilities.ObjectCreated, container: "uploads")));
    var written = new Harness(feed(),
      ("one", new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectWritten, Writes = StorageWriteEvents.Written }),
      ("two", new StorageChangeWatch { Writes = StorageWriteEvents.Written }));

    var specificPass = await specific.Reader().ReadNextAsync(default);
    var writtenPass = await written.Reader().ReadNextAsync(default);

    await Assert.That(specificPass.Dispatched).IsEqualTo(2);
    await Assert.That(specific.Publisher.Published.Select(e => e.GetType())).IsEquivalentTo(
      [typeof(StorageObjectCreated), typeof(StorageObjectContentUpdated)], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("by default a write arrives as what it was, once, however many watches match it");
    await Assert.That(writtenPass.Dispatched).IsEqualTo(2);
    await Assert.That(written.Publisher.Published.Select(e => e.GetType())).IsEquivalentTo(
      [typeof(StorageObjectWritten), typeof(StorageObjectWritten)]);
  }

  [Test]
  public async Task WatchesOfDifferentPlaces_EachGetTheirWritesAsTheyAskAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated)
      .Then(new StorageChangeBatch([
        FakeStorageChangeSource.Change("a", StorageChangeKind.ObjectCreated, container: "a"),
        FakeStorageChangeSource.Change("b", StorageChangeKind.ObjectCreated, container: "b"),
      ], null));
    var writtenInA = _watch(StorageChangeCapabilities.ObjectWritten, container: "a");
    writtenInA.Writes = StorageWriteEvents.Written;
    var harness = new Harness(source, ("a", writtenInA), ("b", _watch(StorageChangeCapabilities.ObjectWritten, container: "b")));

    _ = await harness.Reader().ReadNextAsync(default);

    await Assert.That(harness.Publisher.Published.Select(e => e.GetType())).IsEquivalentTo(
      [typeof(StorageObjectWritten), typeof(StorageObjectCreated)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Constructor_RefusesAMissingPartAsync() {
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds);
    var options = new StorageChangeOptions();
    var services = new Harness(source).Services;

    await Assert.That(() => new StorageChangeReader(null!, options, services)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeReader(source, null!, services)).Throws<ArgumentNullException>();
    await Assert.That(() => new StorageChangeReader(source, options, null!)).Throws<ArgumentNullException>();
    await Assert.That(new StorageChangeReader(source, options, services).Source).IsSameReferenceAs(source);
  }
}
