// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Addressing;
using static Whizbang.Core.Tests.Addressing.AddressingTestDoubles;

namespace Whizbang.Core.Tests.Addressing;

/// <summary>
/// #2847: the in-process consumer directory store, which a host without a database uses. It keeps the same rules as the
/// Postgres store: a service entry is the union of its live instances' keep sets, a type leaves only after the dwell,
/// the window is won by one claim per interval, and silence never removes an entry.
/// </summary>
public class InMemoryConsumerDirectoryStoreTests {
  private static readonly TimeSpan _interval = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan _dwell = TimeSpan.FromMinutes(15);
  private static readonly Guid _a = Guid.Parse("0193d1c0-0000-7000-8000-00000000000a");
  private static readonly Guid _b = Guid.Parse("0193d1c0-0000-7000-8000-00000000000b");

  private static (InMemoryConsumerDirectoryStore Store, FakeTimeProvider Time, HashSet<Guid> Live) _build() {
    var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
    var live = new HashSet<Guid> { _a, _b };
    return (new InMemoryConsumerDirectoryStore(time, live.Contains), time, live);
  }

  private static InstanceKeepSet _instance(Guid id, int level, params string[] types) =>
    new(id, "orders", KeepSet.Create(types, []), level);

  [Test]
  public async Task Claim_IsTheUnionOfLiveInstances_WithTheMinimumProtocolLevelAsync() {
    var (store, _, _) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 0, "B, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(Guid.Parse("0193d1c0-0000-7000-8000-00000000000c"), "billing",
      KeepSet.Create(["C, X"], []), 1), CancellationToken.None);

    var entry = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);

    await Assert.That(entry!.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]).Because("another service's instance is not this service's");
    await Assert.That(entry.ProtocolLevel).IsEqualTo(0);
    await Assert.That(entry.Generation).IsEqualTo(1);
    await Assert.That(entry.ServiceName).IsEqualTo("orders");
  }

  [Test]
  public async Task Claim_OnePerInterval_UnlessForcedAsync() {
    var (store, time, _) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);

    var first = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);
    var second = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);
    var forced = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: true, CancellationToken.None);
    time.Advance(_interval);
    var next = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);

    await Assert.That(first).IsNotNull();
    await Assert.That(second).IsNull();
    await Assert.That(forced!.Generation).IsEqualTo(1);
    await Assert.That(next!.Generation).IsEqualTo(1);
  }

  [Test]
  public async Task Advertiser_TypeLeavesOnlyAfterDwell_OnTheStoresClockAsync() {
    // C4, F5: growth is immediate; a type no live instance keeps leaves only after the dwell, and the generation moves
    // only when the set does.
    var (store, time, live) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(_instance(_b, 1, "B, X"), CancellationToken.None);
    _ = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);

    live.Remove(_b);
    time.Advance(_interval);
    var dwelling = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);
    var members = await store.ReadKeepSetMembersAsync("orders", CancellationToken.None);
    time.Advance(_dwell);
    var shrunk = await store.ClaimAdvertisementAsync("orders", _interval, _dwell, force: false, CancellationToken.None);

    await Assert.That(dwelling!.KeepSet.Types).IsEquivalentTo(["A, X", "B, X"]);
    await Assert.That(dwelling.Generation).IsEqualTo(1);
    await Assert.That(members.Single(m => m.Name == "B, X").SinceLastKept).IsEqualTo(_interval);
    await Assert.That(members.Single(m => m.Name == "A, X").SinceLastKept).IsEqualTo(TimeSpan.Zero);
    await Assert.That(members.All(m => m.Kind == KeepSetMemberKinds.TYPE)).IsTrue();
    await Assert.That(shrunk!.KeepSet.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(shrunk.Generation).IsEqualTo(2);
  }

  [Test]
  public async Task Claim_AnInstanceThatChangesItsSet_ReplacesItsOldOne_AndNamespacesAreMembersAsync() {
    var (store, _, _) = _build();
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);
    await store.RegisterInstanceKeepSetAsync(new InstanceKeepSet(_a, "orders", KeepSet.Create(["C, X"], ["archive.ns"]), 1), CancellationToken.None);

    var entry = await store.ClaimAdvertisementAsync("orders", _interval, TimeSpan.Zero, force: true, CancellationToken.None);
    var members = await store.ReadKeepSetMembersAsync("orders", CancellationToken.None);

    await Assert.That(entry!.KeepSet.Types).IsEquivalentTo(["C, X"]);
    await Assert.That(entry.KeepSet.Namespaces).IsEquivalentTo(["archive.ns"]);
    await Assert.That(members.Single(m => m.Kind == KeepSetMemberKinds.NAMESPACE).Name).IsEqualTo("archive.ns");
    await Assert.That(await store.ReadKeepSetMembersAsync("unknown", CancellationToken.None)).IsEmpty();
  }

  [Test]
  public async Task Claim_NoLiveInstance_AdvertisesNothingAtLevelZeroAsync() {
    var time = new FakeTimeProvider();
    var store = new InMemoryConsumerDirectoryStore(time, _ => false);
    await store.RegisterInstanceKeepSetAsync(_instance(_a, 1, "A, X"), CancellationToken.None);

    var entry = await store.ClaimAdvertisementAsync("orders", _interval, TimeSpan.Zero, force: false, CancellationToken.None);

    await Assert.That(entry!.KeepSet.Types).IsEmpty();
    await Assert.That(entry.ProtocolLevel).IsEqualTo(0);
  }

  [Test]
  public async Task Record_KeepsTheNewestGeneration_AndRefreshesHeardOnARepeatAsync() {
    var (store, time, _) = _build();

    var first = await store.RecordAdvertisementAsync(Advertisement("billing", 2, "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(30));
    var repeat = await store.RecordAdvertisementAsync(Advertisement("billing", 2, "A, X"), CancellationToken.None);
    var older = await store.RecordAdvertisementAsync(Advertisement("billing", 1, "B, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromSeconds(10));
    var entry = (await store.LoadAsync(CancellationToken.None)).Single();

    await Assert.That(first).IsTrue();
    await Assert.That(repeat).IsFalse();
    await Assert.That(older).IsFalse();
    await Assert.That(entry.Generation).IsEqualTo(2);
    await Assert.That(entry.Types).IsEquivalentTo(["A, X"]);
    await Assert.That(entry.HeardAgo).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(entry.Complete).IsTrue();
    await Assert.That(entry.ProtocolLevel).IsEqualTo(ConsumerDirectoryAdvertisement.PROTOCOL_LEVEL);
  }

  [Test]
  public async Task Directory_AutomaticRetirement_RemovesOnlyEntriesSilentLongerThanTheLimitAsync() {
    var (store, time, _) = _build();
    _ = await store.RecordAdvertisementAsync(Advertisement("gone", 1, "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromDays(6));
    _ = await store.RecordAdvertisementAsync(Advertisement("alive", 1, "A, X"), CancellationToken.None);
    time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));

    var retired = await store.RetireSilentAsync(TimeSpan.FromDays(7), CancellationToken.None);

    await Assert.That(retired).IsEquivalentTo(["gone"]);
    await Assert.That((await store.LoadAsync(CancellationToken.None)).Select(e => e.ServiceName)).IsEquivalentTo(["alive"]);
    await Assert.That(await store.RetireAsync("alive", CancellationToken.None)).IsTrue();
    await Assert.That(await store.RetireAsync("alive", CancellationToken.None)).IsFalse();
  }

  [Test]
  public async Task Store_RequiresItsArgumentsAsync() {
    var (store, _, _) = _build();
    await Assert.That(() => new InMemoryConsumerDirectoryStore(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RegisterInstanceKeepSetAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.RecordAdvertisementAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }
}
