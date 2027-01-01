// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// #3089: what <see cref="ISubjectKeyCache"/> and <see cref="IKeyLease"/> define for a cache written before key versions.
/// Retiring a version revokes its key whole, the safe side of a retirement; forgetting changes nothing such a cache holds;
/// and a lease finds a version only when it is the one it holds.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ISubjectKeyCache.cs</code-under-test>
public class SubjectKeyCacheDefaultsTests {
  private static readonly SubjectKeyRef _personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
  private static readonly SubjectKey _key = new(Guid.CreateVersion7(), 2, RandomNumberGenerator.GetBytes(SubjectKey.KEY_BYTES));

  [Test]
  public async Task AnEarlierCache_RevokesAKeyWhole_WhenAVersionIsRetired_AndForgetsNothingAsync() {
    var cache = new OneVersionCache();
    ISubjectKeyCache keys = cache;

    keys.RevokeVersions([new SubjectKeyVersion(_personal, 1), new SubjectKeyVersion(_personal, 2)]);
    keys.Forget([_personal]);

    await Assert.That(cache.Revoked.Single().Single()).IsEqualTo(_personal).Because("one revocation, each key once");
    await Assert.That(() => keys.RevokeVersions(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => keys.Forget(null!)).Throws<ArgumentNullException>();
  }

  // #3262: a cache that cannot say what it holds reports nothing resident, so a synchronous reader counts every fetch.
  [Test]
  public async Task AnEarlierCache_HoldsNothingResident_SoEverySynchronousReadIsCountedAsync() {
    ISubjectKeyCache keys = new OneVersionCache();

    await Assert.That(keys.TryAcquireResident([_personal], out var lease)).IsFalse();
    await Assert.That(lease).IsNull();
    await Assert.That(() => keys.TryAcquireResident(null!, out _)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AnEarlierLease_FindsAVersion_OnlyWhenItIsTheOneItHoldsAsync() {
    IKeyLease lease = new OneVersionLease();

    await Assert.That(lease.FindKey(_key.DekId, 2)).IsSameReferenceAs(_key);
    await Assert.That(lease.FindKey(_key.DekId, 1)).IsNull();
    await Assert.That(lease.FindKey(Guid.CreateVersion7(), 2)).IsNull();
  }

  private sealed class OneVersionCache : ISubjectKeyCache {
    public List<IReadOnlyCollection<SubjectKeyRef>> Revoked { get; } = [];

    public ValueTask<IKeyLease> AcquireAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IKeyLease>(new OneVersionLease());

    public ValueTask<IKeyLease> AcquireOrCreateAsync(IReadOnlyCollection<SubjectKeyRef> refs, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IKeyLease>(new OneVersionLease());

    public void Revoke(IReadOnlyCollection<SubjectKeyRef> refs) => Revoked.Add(refs);
  }

  private sealed class OneVersionLease : IKeyLease {
    public SubjectKey? this[SubjectKeyRef key] => key == _personal ? _key : null;

    public SubjectKey? FindByDekId(Guid dekId) => dekId == _key.DekId ? _key : null;

    public void Dispose() {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
