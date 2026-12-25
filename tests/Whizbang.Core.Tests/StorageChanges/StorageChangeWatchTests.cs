// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: a watch takes the changes of the kinds it asks for (every kind its source reports when it names none), in the
/// containers it lists (every container when it lists none), under its path prefix; a rename is taken when either end
/// of it is watched; a container's own change is not narrowed by a path prefix.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeOptions.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#watching-for-changes</docs>
public class StorageChangeWatchTests {
  private static readonly StorageObjectLocation _a = new("p", "acct", "uploads", "invoices/a.pdf");

  private static StorageChange _change(StorageChangeKind kind, StorageObjectLocation location, StorageObjectLocation? previous = null) => new() {
    Kind = kind,
    Location = location,
    PreviousLocation = previous,
    OccurredAt = DateTimeOffset.UnixEpoch,
    ProviderEventId = "e",
  };

  [Test]
  public async Task KindsFrom_IsWhatTheWatchAsks_OrEveryKindTheSourceReportsAsync() {
    var source = new FakeStorageChangeSource(
      StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered);

    var asked = new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered };
    var all = new StorageChangeWatch();
    var onlyOrder = new StorageChangeWatch { Kinds = StorageChangeCapabilities.Ordered };

    await Assert.That(asked.KindsFrom(source)).IsEqualTo(StorageChangeCapabilities.ObjectDeleted);
    await Assert.That(all.KindsFrom(source)).IsEqualTo(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectDeleted);
    await Assert.That(onlyOrder.KindsFrom(source)).IsEqualTo(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectDeleted)
      .Because("a watch that asks only for a delivery flag still watches every kind");
  }

  [Test]
  public async Task KindsFrom_AWatchForWrites_IncludesTheCreatesAndOverwritesTheSourceTellsApartAsync() {
    const StorageChangeCapabilities both = StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated;
    var watch = new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectWritten };

    await Assert.That(watch.KindsFrom(new FakeStorageChangeSource(both | StorageChangeCapabilities.ObjectDeleted)))
      .IsEqualTo(both | StorageChangeCapabilities.ObjectWritten);
    await Assert.That(watch.KindsFrom(new FakeStorageChangeSource(StorageChangeCapabilities.ObjectWritten)))
      .IsEqualTo(StorageChangeCapabilities.ObjectWritten);
  }

  [Test]
  public async Task AsWatched_IsTheWriteAsTheWatchWantsIt_AndAnyOtherChangeAsItIsAsync() {
    var specific = new StorageChangeWatch();
    var written = new StorageChangeWatch { Writes = StorageWriteEvents.Written };
    var created = _change(StorageChangeKind.ObjectCreated, _a);
    var updated = _change(StorageChangeKind.ObjectContentUpdated, _a);
    var deleted = _change(StorageChangeKind.ObjectDeleted, _a);

    await Assert.That(specific.AsWatched(created)).IsSameReferenceAs(created);
    await Assert.That(written.AsWatched(created)).IsEqualTo(created with { Kind = StorageChangeKind.ObjectWritten });
    await Assert.That(written.AsWatched(updated)).IsEqualTo(updated with { Kind = StorageChangeKind.ObjectWritten });
    await Assert.That(written.AsWatched(deleted)).IsSameReferenceAs(deleted);
    await Assert.That(() => written.AsWatched(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Matches_TakesTheAskedKinds_InTheListedContainers_UnderThePrefixAsync() {
    var watch = new StorageChangeWatch { PathPrefix = "invoices/" };
    watch.Containers.Add("uploads");
    var kinds = StorageChangeCapabilities.ObjectCreated;

    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectCreated, _a), kinds)).IsTrue();
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectDeleted, _a), kinds)).IsFalse().Because("a kind not asked for");
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectCreated, _a with { Container = "other" }), kinds)).IsFalse();
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectCreated, _a with { Path = "receipts/a.pdf" }), kinds)).IsFalse();
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectCreated, _a with { Path = "Invoices/a.pdf" }), kinds)).IsFalse()
      .Because("the prefix is compared exactly, as object paths are case sensitive");
  }

  [Test]
  public async Task Matches_WithNoContainersOrPrefix_TakesEveryObjectAsync() {
    var watch = new StorageChangeWatch { PathPrefix = "" };

    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectDeleted, _a with { Container = "any" }), StorageChangeCapabilities.ObjectDeleted)).IsTrue();
    await Assert.That(new StorageChangeWatch().Matches(_change(StorageChangeKind.ObjectDeleted, _a), StorageChangeCapabilities.ObjectDeleted)).IsTrue();
  }

  [Test]
  public async Task Matches_AContainersOwnChange_IsNotNarrowedByThePrefixAsync() {
    var watch = new StorageChangeWatch { PathPrefix = "invoices/" };
    watch.Containers.Add("uploads");
    var container = _a with { Path = "" };

    await Assert.That(watch.Matches(_change(StorageChangeKind.ContainerCreated, container), StorageChangeCapabilities.ContainerCreated)).IsTrue();
  }

  [Test]
  public async Task Matches_ARename_IsTakenWhenEitherEndIsWatchedAsync() {
    var watch = new StorageChangeWatch { PathPrefix = "invoices/" };
    var outside = _a with { Path = "drafts/a.pdf" };

    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectRenamed, outside, _a), StorageChangeCapabilities.ObjectRenamed)).IsTrue()
      .Because("moved out of the watched prefix");
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectRenamed, _a, outside), StorageChangeCapabilities.ObjectRenamed)).IsTrue()
      .Because("moved into the watched prefix");
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectRenamed, outside, outside with { Path = "drafts/b.pdf" }),
      StorageChangeCapabilities.ObjectRenamed)).IsFalse();
    await Assert.That(watch.Matches(_change(StorageChangeKind.ObjectRenamed, outside), StorageChangeCapabilities.ObjectRenamed)).IsFalse()
      .Because("a rename with no previous location is judged by its new one");
  }
}
