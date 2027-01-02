// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: the in-process consumer directory store, which a host without a database uses. It keeps the same rules as the
/// Postgres store: a service's own set is the union of its live instances' keep sets, a member leaves only after the
/// dwell, only the rebuild that moved the generation reports the change, a peer's newer generation replaces an older
/// one, a hash is compared with the one held, and silence never removes an entry.
/// </summary>
public class InMemoryConsumerDirectoryStoreTests {
  private static readonly TimeSpan _dwell = TimeSpan.FromMinutes(15);
  private static readonly Guid _a = Guid.Parse("0193d1c0-0000-7000-8000-00000000000a");
  private static readonly Guid _b = Guid.Parse("0193d1c0-0000-7000-8000-00000000000b");

  private static (InMemoryConsumerDirectoryStore Store, FakeTimeProvider Time, HashSet<Guid> Live) _build() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    var live = new HashSet<Guid> { _a, _b };
    return (new InMemoryConsumerDirectoryStore(time, live.Contains), time, live);
  }

  private static InstanceKeepSet _instance(Guid id, int level, params string[] types) =>
    new(id, "orders", KeepSet.Create(types, []), level);

  private static ConsumerDirectoryEntry _entry(string service, long generation, string hash, params string[] types) =>
    new(service, ConsumerDirectoryKinds.CONSUMED, generation, hash, 1, types, ["archive.ns"], true, TimeSpan.Zero);

  [Test]
  public async Task Build_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync() {
    var (store, _, _) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 0, "B, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(Guid.Parse("0193d1c0-0000-7000-8000-00000000000c"), "billing",
      KeepSet.Create(["C, X"], []), 1), CancellationToken.None);

    var built = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);

    await Assert.That(built.ServiceName).IsEqualTo("orders");
    await Assert.That(built.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(built.ProtocolLevel).IsEqualTo(0);
    await Assert.That(built.Generation).IsEqualTo(1);
    await Assert.That(built.Changed).IsTrue();
    await Assert.That(built.ShrinkDueIn).IsNull();
  }

  /// <summary>As the database does (#3375): an instance that can't say its versions is on the first.</summary>
  [Test]
  public async Task Build_WithAnInstanceThatCanNotSayItsVersions_SaysTheFirstForItAsync() {
    var (store, time, live) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "Shop.Cart, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 2, "Shop.Cart, X", "Shop.Cart@3", "my@key@12"), CancellationToken.None);

    var rolling = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);
    live.Remove(_a);
    time.Advance(_dwell + TimeSpan.FromMinutes(1));
    var deployedEverywhere = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);

    await Assert.That(rolling.KeepSet.Types).IsEquivalentTo(["Shop.Cart, X", "Shop.Cart@1", "Shop.Cart@3", "my@key@1", "my@key@12"]);
    await Assert.That(deployedEverywhere.KeepSet.Types).IsEquivalentTo(["Shop.Cart, X", "Shop.Cart@3", "my@key@12"]);
  }

  [Test]
  public async Task Build_OnlyTheRebuildThatMovedTheGeneration_ReportsTheChangeAsync() {
    var (store, _, _) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);

    var first = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);
    var again = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X", "C, X"), CancellationToken.None);
    var grown = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);

    await Assert.That(first.Changed).IsTrue();
    await Assert.That(again.Changed).IsFalse();
    await Assert.That(again.Generation).IsEqualTo(1);
    await Assert.That(grown.Changed).IsTrue();
    await Assert.That(grown.Generation).IsEqualTo(2);
    await Assert.That(grown.KeepSet.Types).IsEquivalentTo(["A, X", "C, X"]);
  }

  [Test]
  public async Task Build_TypeLeavesOnlyAfterDwell_OnTheStoresClockAsync() {
    var (store, time, live) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 1, "B, X"), CancellationToken.None);
    _ = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);

    _ = live.Remove(_b);
    time.Advance(TimeSpan.FromMinutes(10));
    var dwelling = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);
    var members = await store.ReadKeepSetMembersAsync("orders", CancellationToken.None);
    time.Advance(TimeSpan.FromMinutes(6));
    var shrunk = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);

    await Assert.That(dwelling.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(dwelling.Changed).IsFalse();
    await Assert.That(dwelling.ShrinkDueIn).IsEqualTo(TimeSpan.FromMinutes(5)).Because("B, X was last kept ten minutes ago");
    await Assert.That(members.Single(m => m.Name == "B, X").SinceLastKept).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(members.Single(m => m.Name == "A, X").SinceLastKept).IsEqualTo(TimeSpan.Zero);
    await Assert.That(shrunk.KeepSet.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(shrunk.Generation).IsEqualTo(2);
    await Assert.That(shrunk.Changed).IsTrue();
    await Assert.That(shrunk.ShrinkDueIn).IsNull();
    await Assert.That(await store.ReadKeepSetMembersAsync("unknown", CancellationToken.None)).IsEmpty();
  }

  [Test]
  public async Task Build_AZeroDwell_KeepsWhatALiveInstanceKeeps_AndDropsTheRestAtOnceAsync() {
    var (store, time, live) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 1, "B, X"), CancellationToken.None);
    var both = await store.BuildServiceKeepSetAsync("orders", TimeSpan.Zero, CancellationToken.None);
    _ = live.Remove(_b);
    time.Advance(TimeSpan.FromSeconds(1));

    var one = await store.BuildServiceKeepSetAsync("orders", TimeSpan.Zero, CancellationToken.None);

    await Assert.That(both.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]).Because("a member kept at this rebuild never leaves in it");
    await Assert.That(one.KeepSet.Types).IsEquivalentTo(["A, X"]);
  }

  [Test]
  public async Task Build_NamespacesAreMembers_AndNoLiveInstanceBuildsAnEmptySetAtLevelZeroAsync() {
    var (store, _, live) = _build();
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(_a, "orders", KeepSet.Create(["A, X"], ["archive.ns"]), 1), CancellationToken.None);
    var withNamespace = await store.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None);
    live.Clear();

    var none = await store.BuildServiceKeepSetAsync("nobody", _dwell, CancellationToken.None);

    await Assert.That(withNamespace.KeepSet.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That((await store.ReadKeepSetMembersAsync("orders", CancellationToken.None)).Any(m => m.Kind == KeepSetMemberKinds.NAMESPACE)).IsTrue();
    await Assert.That(none.KeepSet.Types).IsEmpty();
    await Assert.That(none.ProtocolLevel).IsEqualTo(0);
    await Assert.That(none.Generation).IsEqualTo(0);
    await Assert.That(none.Changed).IsFalse();
  }

  [Test]
  public async Task Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync() {
    var (store, time, _) = _build();

    var first = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromHours(1));
    var repeat = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), CancellationToken.None);
    var older = await store.RecordEntryAsync(_entry("billing", 1, "h1", "B, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromMinutes(2));
    var entry = (await store.LoadAsync(CancellationToken.None)).Single();

    await Assert.That(first).IsTrue();
    await Assert.That(repeat).IsFalse();
    await Assert.That(older).IsFalse();
    await Assert.That(entry.Generation).IsEqualTo(2);
    await Assert.That(entry.KeepSetHash).IsEqualTo("h2");
    await Assert.That(entry.Kind).IsEqualTo(ConsumerDirectoryKinds.CONSUMED);
    await Assert.That(entry.ProtocolLevel).IsEqualTo(1);
    await Assert.That(entry.Complete).IsTrue();
    await Assert.That(entry.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(entry.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(entry.HeardAgo).IsEqualTo(TimeSpan.FromMinutes(2)).Because("the repeat refreshed when it was heard");
  }

  [Test]
  public async Task NoteHeard_ComparesTheHash_AndRefreshesHeardAndTheProtocolAsync() {
    var (store, time, _) = _build();
    _ = await store.RecordEntryAsync(_entry("billing", 2, "h2", "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromHours(1));

    var unknown = await store.NoteHeardAsync("nobody", ConsumerDirectoryKinds.CONSUMED, "h", 1, CancellationToken.None);
    var otherKind = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.AUTHORED, "h2", 1, CancellationToken.None);
    var matches = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.CONSUMED, "h2", 3, CancellationToken.None);
    var differs = await store.NoteHeardAsync("billing", ConsumerDirectoryKinds.CONSUMED, "h3", 3, CancellationToken.None);
    var entry = (await store.LoadAsync(CancellationToken.None)).Single();

    await Assert.That(unknown).IsEqualTo(HeldHashComparison.Unknown);
    await Assert.That(otherKind).IsEqualTo(HeldHashComparison.Unknown);
    await Assert.That(matches).IsEqualTo(HeldHashComparison.Matches);
    await Assert.That(differs).IsEqualTo(HeldHashComparison.Differs);
    await Assert.That(entry.HeardAgo).IsEqualTo(TimeSpan.Zero);
    await Assert.That(entry.ProtocolLevel).IsEqualTo(3);
    await Assert.That(entry.KeepSetHash).IsEqualTo("h2").Because("noting a hash never replaces the held set");
    await Assert.That(await store.LoadAsync(CancellationToken.None)).Count().IsEqualTo(1).Because("noting an unknown service stores nothing");
  }

  [Test]
  public async Task Retire_RemovesEveryKindOfTheService_AndSilenceRemovesNothingAsync() {
    var (store, time, _) = _build();
    _ = await store.RecordEntryAsync(_entry("gone", 1, "h", "A, X"), CancellationToken.None);
    _ = await store.RecordEntryAsync(_entry("gone", 1, "h", "A, X") with { Kind = ConsumerDirectoryKinds.AUTHORED }, CancellationToken.None);
    _ = await store.RecordEntryAsync(_entry("alive", 1, "h", "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromDays(400));

    await Assert.That(await store.LoadAsync(CancellationToken.None)).Count().IsEqualTo(3);
    await Assert.That(await store.RetireAsync("gone", CancellationToken.None)).IsTrue();
    await Assert.That(await store.RetireAsync("gone", CancellationToken.None)).IsFalse();
    await Assert.That((await store.LoadAsync(CancellationToken.None)).Select(e => e.ServiceName)).IsEquivalentTo(["alive"]);
  }

  [Test]
  public async Task Store_RequiresItsArgumentsAsync() {
    var (store, _, _) = _build();

    await Assert.That(() => new InMemoryConsumerDirectoryStore(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RegisterInstanceKeepSetAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RecordEntryAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    // Without a liveness test every registered instance is live (one process).
    var single = new InMemoryConsumerDirectoryStore(new FakeTimeProvider());
    await single.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await Assert.That((await single.BuildServiceKeepSetAsync("orders", _dwell, CancellationToken.None)).KeepSet.Types).IsEquivalentTo(["A, X"]);
  }
}
