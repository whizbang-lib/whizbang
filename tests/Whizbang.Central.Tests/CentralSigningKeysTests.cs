// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Central.Tests;

/// <summary>
/// #2852: the issuer's signing keys rotate with an overlap. One key signs for the rotation period; the next signature after
/// it creates a new key; a retired key stays published until every token it signed has expired. Private halves are stored
/// wrapped under the key encryption key, bound to their key id.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralSigningKeys.cs</code-under-test>
public class CentralSigningKeysTests {
  [Test]
  public async Task OneKeySigns_ForTheRotationPeriod_ThenANewOneTakesOver_AndTheOldStaysPublishedUntilItsTokensExpireAsync() {
    using var central = new CentralFixture();

    var (first, _) = await central.SigningKeys.CurrentAsync(CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromHours(23));
    var (same, _) = await central.SigningKeys.CurrentAsync(CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromHours(1));
    var (second, _) = await central.SigningKeys.CurrentAsync(CancellationToken.None);
    var overlap = await central.SigningKeys.PublishedAsync(CancellationToken.None);
    // The first key signed until hour 24: its last token lives 15 minutes, plus a minute of skew.
    central.Clock.Advance(TimeSpan.FromMinutes(15));
    var stillPublished = await central.SigningKeys.PublishedAsync(CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromMinutes(1));
    var retired = await central.SigningKeys.PublishedAsync(CancellationToken.None);

    await Assert.That(same).IsEqualTo(first);
    await Assert.That(second).IsNotEqualTo(first);
    await Assert.That(overlap.Keys.Select(static k => k.Kid!)).IsEquivalentTo([second, first]);
    await Assert.That(stillPublished.Keys.Select(static k => k.Kid!)).Contains(first);
    await Assert.That(retired.Keys.Select(static k => k.Kid!)).IsEquivalentTo([second]);
    await Assert.That(central.Registry.SigningKeys.Count).IsEqualTo(2);
  }

  [Test]
  public async Task APrivateKey_IsStoredWrapped_BoundToItsKeyIdAsync() {
    using var central = new CentralFixture();

    var (keyId, key) = await central.SigningKeys.CurrentAsync(CancellationToken.None);
    var stored = central.Registry.SigningKeys.Single();

    await Assert.That(stored.KeyId).IsEqualTo(keyId);
    await Assert.That(stored.KekId).IsEqualTo("central-test");
    await Assert.That(stored.WrappedPrivateKey.AsSpan().IndexOf(key.ExportPkcs8PrivateKey())).IsEqualTo(-1);
    var unwrapped = await central.Wrapper.UnwrapAsync(stored.WrappedPrivateKey, stored.KekId,
      Encoding.UTF8.GetBytes($"whizbang-central-signing-key|{keyId}"));
    await Assert.That(unwrapped.ToArray().SequenceEqual(key.ExportPkcs8PrivateKey())).IsTrue();
    await Assert.That(async () => await central.Wrapper.UnwrapAsync(stored.WrappedPrivateKey, stored.KekId,
      Encoding.UTF8.GetBytes("whizbang-central-signing-key|another"))).Throws<CryptographicException>();
  }

  [Test]
  public async Task AKeyAnotherInstanceCreated_IsFound_AndSignedWith_WithoutCreatingAnotherAsync() {
    using var central = new CentralFixture();
    using var other = new CentralSigningKeys(central.Registry, central.Wrapper, central.Options, central.Clock);
    var (mine, _) = await central.SigningKeys.CurrentAsync(CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromDays(1));

    var (theirs, _) = await other.CurrentAsync(CancellationToken.None);
    var found = await central.SigningKeys.FindAsync(theirs, CancellationToken.None);
    var (adopted, _) = await central.SigningKeys.CurrentAsync(CancellationToken.None);

    await Assert.That(theirs).IsNotEqualTo(mine);
    await Assert.That(found!.Kid).IsEqualTo(theirs);
    await Assert.That(adopted).IsEqualTo(theirs);
    await Assert.That(central.Registry.SigningKeys.Count).IsEqualTo(2);
    await Assert.That(await central.SigningKeys.FindAsync("unknown", CancellationToken.None)).IsNull();
  }
}
