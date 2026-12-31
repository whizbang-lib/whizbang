// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Testing.Tests.StorageChanges;

/// <summary>
/// #3241: the in-memory source records changes with a new provider id, position and date each, refuses a kind it does not
/// declare, redelivers what a queue-like source did not acknowledge, fails a read when told to, and makes a push read wait
/// for the next change.
/// </summary>
/// <code-under-test>src/Whizbang.Testing/StorageChanges/InMemoryStorageChangeSource.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#testing-with-the-in-memory-source</docs>
public class InMemoryStorageChangeSourceTests {
  private static readonly DateTimeOffset _t0 = new(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Record_GivesEachChangeAnIdAPositionAndTheTimeAsync() {
    var time = new FakeTimeProvider(_t0);
    var source = new InMemoryStorageChangeSource("mem", "acct", timeProvider: time);

    var first = source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt");
    time.Advance(TimeSpan.FromSeconds(5));
    var second = source.Record(StorageChangeKind.ObjectRenamed, "uploads", "b.txt", previousPath: "a.txt");

    await Assert.That(first).IsEqualTo(new StorageChange {
      Kind = StorageChangeKind.ObjectCreated,
      Location = new StorageObjectLocation("in-memory", "acct", "uploads", "a.txt"),
      OccurredAt = _t0,
      ProviderEventId = "mem-1",
      Position = "00000000000000000001",
    });
    await Assert.That(second.PreviousLocation).IsEqualTo(new StorageObjectLocation("in-memory", "acct", "uploads", "a.txt"));
    await Assert.That(second.OccurredAt).IsEqualTo(_t0.AddSeconds(5));
    await Assert.That(second.ProviderEventId).IsEqualTo("mem-2");
    await Assert.That(source.Changes).IsEquivalentTo([first, second], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(source.Provider).IsEqualTo(InMemoryStorageChangeSource.PROVIDER_NAME);
    await Assert.That(source.Capabilities).IsEqualTo(InMemoryStorageChangeSource.DEFAULT_CAPABILITIES);
  }

  [Test]
  public async Task Record_AndAppend_RefuseAKindTheSourceDoesNotDeclareAsync() {
    var source = new InMemoryStorageChangeSource(capabilities: StorageChangeCapabilities.ObjectDeleted);
    var created = new StorageChange {
      Kind = StorageChangeKind.ObjectCreated,
      Location = new StorageObjectLocation("in-memory", "test-account", "c", "x"),
      OccurredAt = _t0,
      ProviderEventId = "x",
    };

    await Assert.That(() => source.Record(StorageChangeKind.ObjectCreated, "c", "x")).Throws<InvalidOperationException>()
      .WithMessageMatching("*ObjectCreated*");
    await Assert.That(() => source.Append(created)).Throws<InvalidOperationException>();
    await Assert.That(() => source.Append(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new InMemoryStorageChangeSource().Record(StorageChangeKind.ObjectRenamed, "c", "b"))
      .Throws<ArgumentException>().WithMessageMatching("*path the object had before*");
    await Assert.That(source.DescribeFix(StorageChangeCapabilities.ObjectCreated)).IsEqualTo(
      "The in-memory source 'in-memory' was created without ObjectCreated; pass them in its capabilities.");
  }

  [Test]
  public async Task Constructor_RefusesABlankNameOrAccountAsync() {
    await Assert.That(() => new InMemoryStorageChangeSource(" ")).Throws<ArgumentException>();
    await Assert.That(() => new InMemoryStorageChangeSource("n", "")).Throws<ArgumentException>();
    await Assert.That(new InMemoryStorageChangeSource().Name).IsEqualTo("in-memory");
    await Assert.That(new InMemoryStorageChangeSource().Capabilities.HasFlag(StorageChangeCapabilities.Push)).IsTrue()
      .Because("an application's test receives a change as it is recorded, with no database, transport or schedule");
  }

  [Test]
  public async Task AQueue_RedeliversWhatWasNotAcknowledged_AndAnAppendedRedeliveryAsync() {
    var source = new InMemoryStorageChangeSource("q", capabilities: StorageChangeCapabilities.AllKinds, timeProvider: new FakeTimeProvider(_t0));
    var a = source.Record(StorageChangeKind.ObjectCreated, "c", "a");
    source.Record(StorageChangeKind.ObjectDeleted, "c", "a");

    var first = await source.ReadAsync(null, 1, default);
    var again = await source.ReadAsync(null, 1, default);
    await source.AcknowledgeAsync(again, default);
    source.Append(a);
    var rest = await source.ReadAsync(null, 10, default);

    await Assert.That(first.Changes.Single().ProviderEventId).IsEqualTo("q-1");
    await Assert.That(again.Changes.Single().ProviderEventId).IsEqualTo("q-1");
    await Assert.That(first.Cursor).IsNull();
    await Assert.That(rest.Changes.Select(c => c.ProviderEventId)).IsEquivalentTo(["q-2", "q-1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(source.Reads).IsEqualTo(3);
  }

  [Test]
  public async Task AReplayableSource_ReadsFromAPosition_AndIgnoresAcknowledgementsAsync() {
    var source = new InMemoryStorageChangeSource(timeProvider: new FakeTimeProvider(_t0));
    source.Record(StorageChangeKind.ObjectCreated, "c", "a");
    source.Record(StorageChangeKind.ObjectDeleted, "c", "a");

    var first = await source.ReadAsync(null, 1, default);
    await source.AcknowledgeAsync(first, default);
    var second = await source.ReadAsync(first.Cursor, 5, default);
    var fromStart = await source.ReadAsync(null, 5, default);

    await Assert.That(first.Cursor).IsEqualTo("1");
    await Assert.That(second.Changes.Single().Kind).IsEqualTo(StorageChangeKind.ObjectDeleted);
    await Assert.That(second.Cursor).IsEqualTo("2");
    await Assert.That(fromStart.Changes.Count).IsEqualTo(2);
  }

  [Test]
  public async Task FailNextRead_FailsOneReadAsync() {
    var source = new InMemoryStorageChangeSource(capabilities: StorageChangeCapabilities.AllKinds) { FailNextRead = new InvalidOperationException("unreachable") };

    await Assert.That(async () => await source.ReadAsync(null, 1, default)).Throws<InvalidOperationException>();
    var after = await source.ReadAsync(null, 1, default);

    await Assert.That(after.Changes.Count).IsEqualTo(0);
    await Assert.That(source.FailNextRead).IsNull();
  }

  [Test]
  public async Task APushRead_WaitsForTheNextChange_OrItsCancellationAsync() {
    var source = new InMemoryStorageChangeSource("p", capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Push);
    using var cancel = new CancellationTokenSource();

    var waiting = source.ReadAsync(null, 5, default);
    var pendingBeforeAppend = waiting.IsCompleted;
    source.Record(StorageChangeKind.ObjectCreated, "c", "a");
    var read = await waiting;
    await source.AcknowledgeAsync(read, default);
    var canceled = source.ReadAsync(null, 5, cancel.Token);
    await cancel.CancelAsync();

    await Assert.That(pendingBeforeAppend).IsFalse().Because("a push read with nothing to read waits");
    await Assert.That(read.Changes.Single().Location.Path).IsEqualTo("a");
    await Assert.That(async () => await canceled).Throws<OperationCanceledException>();
  }
}
