// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="SubjectKeyCache"/>: sliding expiry, reference-counted holds and revocation.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyCache.cs</code-under-test>
public class SubjectKeyCacheTests {
  private static readonly TimeSpan _ttl = TimeSpan.FromMinutes(5);
  private static readonly SubjectKeyRef _personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
  private static readonly SubjectKeyRef _financial = new(_personal.Subject, DataClass.Financial);

  private static (SubjectKeyCache Cache, FakeSubjectKeyStore Store, FakeTimeProvider Clock) _cache() {
    var store = new FakeSubjectKeyStore();
    var clock = new FakeTimeProvider();
    return (new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions { Ttl = _ttl }), clock), store, clock);
  }

  [Test]
  public async Task Options_DefaultToAFiveMinuteTtl_UnderTheirSectionAsync() {
    await Assert.That(new SubjectKeyCacheOptions().Ttl).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(SubjectKeyCacheOptions.SECTION).IsEqualTo("Whizbang:DataProtection:KeyCache");
  }

  [Test]
  public async Task Constructor_RefusesMissingDependenciesAsync() {
    var options = Options.Create(new SubjectKeyCacheOptions());
    await Assert.That(() => new SubjectKeyCache(null!, options, new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectKeyCache(new FakeSubjectKeyStore(), null!, new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectKeyCache(new FakeSubjectKeyStore(), options, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AcquireOrCreate_CreatesTheKeys_InOneStoreCall_AndTheLeaseFindsThemByRefAndByIdAsync() {
    var (cache, store, _) = _cache();

    await using var lease = await cache.AcquireOrCreateAsync([_personal, _financial]);

    await Assert.That(store.GetOrCreateManyCalls).IsEqualTo(1);
    var personal = lease[_personal];
    await Assert.That(personal).IsNotNull();
    await Assert.That(lease.FindByDekId(personal!.DekId)).IsSameReferenceAs(personal);
    await Assert.That(lease[_financial]).IsNotNull();
    await Assert.That(lease.FindByDekId(Guid.CreateVersion7())).IsNull();
    await Assert.That(lease[new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)]).IsNull();
    await Assert.That(cache.Count).IsEqualTo(2);
  }

  [Test]
  public async Task Acquire_AKeyThatDoesNotExist_LeavesItAbsent_AndCachesNothingAsync() {
    var (cache, store, _) = _cache();

    await using var lease = await cache.AcquireAsync([_personal]);

    await Assert.That(store.GetManyCalls).IsEqualTo(1);
    await Assert.That(lease[_personal]).IsNull();
    await Assert.That(cache.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AHit_FetchesNothing_AndAnEmptyRequestNeverReachesTheStoreAsync() {
    var (cache, store, _) = _cache();
    (await cache.AcquireOrCreateAsync([_personal])).Dispose();

    await using var read = await cache.AcquireAsync([_personal]);
    await using var write = await cache.AcquireOrCreateAsync([_personal]);
    await using var empty = await cache.AcquireAsync([]);

    await Assert.That(store.GetManyCalls).IsEqualTo(0);
    await Assert.That(store.GetOrCreateManyCalls).IsEqualTo(1);
    await Assert.That(read[_personal]).IsNotNull();
  }

  [Test]
  public async Task AnIdleKey_IsEvictedAfterTheTtl_AndAHitSlidesItsExpiryAsync() {
    var (cache, store, clock) = _cache();
    (await cache.AcquireOrCreateAsync([_personal])).Dispose();

    clock.Advance(_ttl - TimeSpan.FromSeconds(1));
    (await cache.AcquireAsync([_personal])).Dispose();   // a hit: slides the expiry
    clock.Advance(_ttl - TimeSpan.FromSeconds(1));
    await using (var stillWarm = await cache.AcquireAsync([_personal])) {
      await Assert.That(stillWarm[_personal]).IsNotNull();
    }
    await Assert.That(store.GetManyCalls).IsEqualTo(0).Because("each hit restarted the idle timer");

    clock.Advance(_ttl);
    await using var afterIdle = await cache.AcquireAsync([_financial]);   // any acquire sweeps idle keys
    await Assert.That(cache.Count).IsEqualTo(0);
  }

  [Test]
  public async Task AHeldKey_IsNeverEvictedForIdleness_AndItsTimerStartsAtReleaseAsync() {
    var (cache, _, clock) = _cache();
    var lease = await cache.AcquireOrCreateAsync([_personal]);

    clock.Advance(_ttl * 3);
    (await cache.AcquireAsync([_financial])).Dispose();
    await Assert.That(cache.Count).IsEqualTo(1).Because("a key held by a lease stays resident however long the work takes");

    await lease.DisposeAsync();
    clock.Advance(_ttl - TimeSpan.FromSeconds(1));
    (await cache.AcquireAsync([_financial])).Dispose();
    await Assert.That(cache.Count).IsEqualTo(1).Because("the idle timer started when the lease was released");

    clock.Advance(TimeSpan.FromSeconds(1));
    (await cache.AcquireAsync([_financial])).Dispose();
    await Assert.That(cache.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Holds_AreReferenceCounted_AcrossConcurrentLeasesAsync() {
    var (cache, _, clock) = _cache();
    var first = await cache.AcquireOrCreateAsync([_personal]);
    var second = await cache.AcquireAsync([_personal]);

    first.Dispose();
    first.Dispose();   // a second release of the same lease counts once
    clock.Advance(_ttl * 2);
    (await cache.AcquireAsync([_financial])).Dispose();
    await Assert.That(cache.Count).IsEqualTo(1).Because("the second lease still holds the key");

    await second.DisposeAsync();
    clock.Advance(_ttl);
    (await cache.AcquireAsync([_financial])).Dispose();
    await Assert.That(cache.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Revoke_OverridesEveryHold_SoAHeldLeaseFindsNothingAfterwardsAsync() {
    var (cache, _, _) = _cache();
    await using var lease = await cache.AcquireOrCreateAsync([_personal, _financial]);
    var dekId = lease[_personal]!.DekId;

    cache.Revoke([_personal]);

    await Assert.That(lease[_personal]).IsNull();
    await Assert.That(lease.FindByDekId(dekId)).IsNull();
    await Assert.That(lease[_financial]).IsNotNull().Because("a revocation drops only the keys it names");
    await Assert.That(cache.Count).IsEqualTo(1);
    cache.Revoke([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Other)]);   // revoking an absent key is a no-op
  }

  [Test]
  public async Task Acquire_RefusesANullRequest_AndRevokeANullListAsync() {
    var (cache, _, _) = _cache();

    await Assert.That(async () => await cache.AcquireAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await cache.AcquireOrCreateAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => cache.Revoke(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #3089: a rotated key is held at every version its store keeps. Writes seal under the current version; a read opens
  /// each value with the exact version its envelope pins, so values sealed before the rotation still read. A key never
  /// rotated costs no extra store call.
  /// </summary>
  [Test]
  public async Task ARotatedKey_IsHeldAtEveryVersion_WritesTakeTheCurrentOne_AndReadsFindTheVersionAnEnvelopePinsAsync() {
    var (cache, store, _) = _cache();
    var first = (await store.GetOrCreateManyAsync([_personal]))[_personal];
    await store.GetOrCreateManyAsync([_financial]);
    var second = (await store.RotateManyAsync([_personal]))[_personal];

    await using var read = await cache.AcquireAsync([_personal, _financial]);
    var callsAfterRead = store.VersionCalls;
    cache.Forget([_personal, _financial]);
    await using var write = await cache.AcquireOrCreateAsync([_personal, _financial]);

    await Assert.That(second.Version).IsEqualTo(2);
    await Assert.That(second.DekId).IsEqualTo(first.DekId).Because("a key keeps its id across versions; the envelope pins the version");
    await Assert.That(read[_personal]).IsSameReferenceAs(second);
    await Assert.That(write[_personal]!.Version).IsEqualTo(2).Because("new writes use the current version");
    await Assert.That(read.FindKey(first.DekId, 1)!.Material.ToArray()).IsEquivalentTo(first.Material.ToArray());
    await Assert.That(read.FindKey(first.DekId, 2)).IsSameReferenceAs(second);
    await Assert.That(write.FindKey(first.DekId, 1)).IsNotNull().Because("a write's lease reads every version too");
    await Assert.That(read.FindKey(first.DekId, 3)).IsNull();
    await Assert.That(read.FindKey(Guid.CreateVersion7(), 1)).IsNull();
    await Assert.That(read.FindByDekId(first.DekId)).IsSameReferenceAs(second);
    await Assert.That(callsAfterRead).IsEqualTo(1).Because("only the rotated key's versions are asked for");
    await Assert.That(store.VersionCalls).IsEqualTo(2);
  }

  /// <summary>
  /// #3089: revocation is per version. Retiring a version drops it alone, from every lease holding it; an erasure drops
  /// every version of the key at once.
  /// </summary>
  [Test]
  public async Task RetiringAVersion_DropsItAlone_AndAnErasureDropsEveryVersionAsync() {
    var (cache, store, _) = _cache();
    var first = (await store.GetOrCreateManyAsync([_personal]))[_personal];
    await store.RotateManyAsync([_personal]);
    await store.RotateManyAsync([_personal]);
    await using var lease = await cache.AcquireAsync([_personal]);

    cache.RevokeVersions([new SubjectKeyVersion(_personal, 1), new SubjectKeyVersion(_financial, 1)]);
    var afterRetire = (lease.FindKey(first.DekId, 1), lease.FindKey(first.DekId, 2), lease[_personal]);
    cache.Revoke([_personal]);

    await Assert.That(afterRetire.Item1).IsNull();
    await Assert.That(afterRetire.Item2).IsNotNull();
    await Assert.That(afterRetire.Item3!.Version).IsEqualTo(3);
    await Assert.That(lease.FindKey(first.DekId, 2)).IsNull().Because("an erasure destroys every version");
    await Assert.That(lease.FindKey(first.DekId, 3)).IsNull();
    await Assert.That(lease[_personal]).IsNull();
    await Assert.That(() => cache.RevokeVersions(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => cache.Forget(null!)).Throws<ArgumentNullException>();
  }

  /// <summary>
  /// #3089: forgetting a key after a rotation leaves every lease that holds it as it was, and the next acquire fetches the
  /// new current version.
  /// </summary>
  [Test]
  public async Task Forget_LeavesHeldLeasesAlone_AndTheNextAcquireFetchesTheNewVersionAsync() {
    var (cache, store, _) = _cache();
    await store.GetOrCreateManyAsync([_personal]);
    await using var before = await cache.AcquireAsync([_personal]);
    await store.RotateManyAsync([_personal]);

    cache.Forget([_personal, _financial]);
    await using var after = await cache.AcquireAsync([_personal]);

    await Assert.That(before[_personal]!.Version).IsEqualTo(1);
    await Assert.That(after[_personal]!.Version).IsEqualTo(2);
  }

  /// <summary>
  /// #3089: a key in constant use is still fetched again once it is older than the maximum age, so a rotation made by
  /// another process reaches this one within it, however hot the key.
  /// </summary>
  [Test]
  public async Task AKeyInConstantUse_IsFetchedAgain_OnceOlderThanTheMaximumAgeAsync() {
    var store = new FakeSubjectKeyStore();
    var clock = new FakeTimeProvider();
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions { Ttl = _ttl, MaxAge = TimeSpan.FromMinutes(10) }), clock);
    await store.GetOrCreateManyAsync([_personal]);
    await using var held = await cache.AcquireAsync([_personal]);
    await store.RotateManyAsync([_personal]);

    clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
    await using var hit = await cache.AcquireAsync([_personal]);
    clock.Advance(TimeSpan.FromSeconds(1));
    await using var refreshed = await cache.AcquireAsync([_personal]);

    await Assert.That(new SubjectKeyCacheOptions().MaxAge).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(hit[_personal]!.Version).IsEqualTo(1).Because("younger than the maximum age, it is a hit");
    await Assert.That(refreshed[_personal]!.Version).IsEqualTo(2);
    await Assert.That(held[_personal]!.Version).IsEqualTo(1).Because("a lease keeps the keys it was given");
    await Assert.That(cache.Count).IsEqualTo(1);
  }

  // #3262: what a synchronous document reader asks first, so a key it fetched is counted however fast the store answers.
  [Test]
  public async Task TryAcquireResident_HoldsKeysAlreadyResident_WithoutAskingTheStoreAsync() {
    var (cache, store, clock) = _cache();
    (await cache.AcquireOrCreateAsync([_personal])).Dispose();
    var (hits, misses) = (cache.Hits, cache.Misses);

    var taken = cache.TryAcquireResident([_personal], out var lease);
    clock.Advance(_ttl);
    (await cache.AcquireAsync([])).Dispose();   // sweeps idle keys: a held one stays

    await Assert.That(taken).IsTrue();
    await Assert.That(lease![_personal]).IsNotNull();
    await Assert.That(cache.Count).IsEqualTo(1).Because("the lease holds the key");
    await Assert.That(store.GetManyCalls + store.GetOrCreateManyCalls).IsEqualTo(1).Because("only the first acquire asked the store");
    await Assert.That((cache.Hits, cache.Misses)).IsEqualTo((hits + 1, misses));
    lease.Dispose();
    await Assert.That(cache.TryAcquireResident([], out var empty)).IsTrue();
    await Assert.That(empty).IsNotNull();
  }

  [Test]
  public async Task TryAcquireResident_WhenAnyKeyIsNotResident_HoldsNothing_AndCountsNothingAsync() {
    var (cache, store, _) = _cache();
    (await cache.AcquireOrCreateAsync([_personal])).Dispose();
    var (hits, misses) = (cache.Hits, cache.Misses);

    var taken = cache.TryAcquireResident([_personal, _financial], out var lease);

    await Assert.That(taken).IsFalse();
    await Assert.That(lease).IsNull();
    await Assert.That((cache.Hits, cache.Misses)).IsEqualTo((hits, misses)).Because("the acquire that follows counts the keys");
    await Assert.That(store.GetManyCalls).IsEqualTo(0);
    await Assert.That(() => cache.TryAcquireResident(null!, out _)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TryAcquireResident_AKeyPastItsMaxAge_IsNotResident_HoweverHotAsync() {
    var store = new FakeSubjectKeyStore();
    var clock = new FakeTimeProvider();
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions { Ttl = _ttl, MaxAge = TimeSpan.FromMinutes(10) }), clock);
    await using var held = await cache.AcquireOrCreateAsync([_personal]);

    clock.Advance(TimeSpan.FromMinutes(10));

    await Assert.That(cache.TryAcquireResident([_personal], out var lease)).IsFalse()
      .Because("an entry older than MaxAge is fetched again, so another process's rotation reaches it");
    await Assert.That(lease).IsNull();
  }
}
