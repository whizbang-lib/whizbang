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
}
