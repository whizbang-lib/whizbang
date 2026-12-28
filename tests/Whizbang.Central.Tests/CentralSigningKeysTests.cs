// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.Offloads;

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

    var first = await _signWithAsync(central.SigningKeys);
    central.Clock.Advance(TimeSpan.FromHours(23));
    var same = await _signWithAsync(central.SigningKeys);
    central.Clock.Advance(TimeSpan.FromHours(1));
    var second = await _signWithAsync(central.SigningKeys);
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

    using var token = CompactJwt.Parse(await central.SigningKeys.SignAsync(static w => w.WriteString("sub", "orders"), CancellationToken.None))!;
    var keyId = token.KeyId!;
    var stored = central.Registry.SigningKeys.Single();

    await Assert.That(stored.KeyId).IsEqualTo(keyId);
    await Assert.That(stored.KekId).IsEqualTo("central-test");
    var unwrapped = await central.Wrapper.UnwrapAsync(stored.WrappedPrivateKey, stored.KekId,
      Encoding.UTF8.GetBytes($"whizbang-central-signing-key|{keyId}"));
    using var key = ECDsa.Create();
    key.ImportPkcs8PrivateKey(unwrapped.Span, out _);
    await Assert.That(CompactJwt.VerifyEs256(token, key)).IsTrue().Because("what is stored is the wrapped half of the key that signed");
    await Assert.That(stored.WrappedPrivateKey.AsSpan().IndexOf(unwrapped.Span)).IsEqualTo(-1);
    await Assert.That(async () => await central.Wrapper.UnwrapAsync(stored.WrappedPrivateKey, stored.KekId,
      Encoding.UTF8.GetBytes("whizbang-central-signing-key|another"))).Throws<CryptographicException>();
  }

  [Test]
  public async Task AKeyAnotherInstanceCreated_IsFound_AndSignedWith_WithoutCreatingAnotherAsync() {
    using var central = new CentralFixture();
    using var other = new CentralSigningKeys(central.Registry, central.Wrapper, central.Options, central.Clock);
    var mine = await _signWithAsync(central.SigningKeys);
    central.Clock.Advance(TimeSpan.FromDays(1));

    var theirs = await _signWithAsync(other);
    var found = await central.SigningKeys.FindAsync(theirs, CancellationToken.None);
    var adopted = await _signWithAsync(central.SigningKeys);

    await Assert.That(theirs).IsNotEqualTo(mine);
    await Assert.That(found!.Kid).IsEqualTo(theirs);
    await Assert.That(adopted).IsEqualTo(theirs);
    await Assert.That(central.Registry.SigningKeys.Count).IsEqualTo(2);
    await Assert.That(await central.SigningKeys.FindAsync("unknown", CancellationToken.None)).IsNull();
  }
  // #3361: the claims are written once a signature has its key and before the key signs, so a rotation run there falls
  // exactly between the two.
  [Test]
  public async Task ASignatureWhoseKeyIsRotatedAwayBeforeItSigns_StillSigns_WithTheKeyItNamesAsync() {
    using var central = new CentralFixture();
    var first = await _signWithAsync(central.SigningKeys);
    Task<string>? rotation = null;

    var signed = await central.SigningKeys.SignAsync(writer => {
      writer.WriteString("sub", "held");
      if (rotation is null) {
        central.Clock.Advance(TimeSpan.FromDays(1));
        rotation = _signWithAsync(central.SigningKeys);
      }
    }, CancellationToken.None);

    await Assert.That(rotation!.IsCompletedSuccessfully).IsTrue().Because("the rotation finished before the held signature was made");
    var second = await rotation;
    using var token = CompactJwt.Parse(signed)!;
    var named = await central.SigningKeys.FindAsync(token.KeyId!, CancellationToken.None);
    await Assert.That(second).IsNotEqualTo(first);
    await Assert.That(token.KeyId).IsEqualTo(second).Because("a retired key signs nothing more");
    await Assert.That(CompactJwt.Verify(token, named!)).IsTrue();
    await Assert.That(token.Claim("sub")).IsEqualTo("held");
  }

  [Test]
  public async Task TwoFirstSignaturesAtOnce_LoadOneKey_AndBothSignWithItAsync() {
    using var central = new CentralFixture();
    var wrapper = new HeldWrapper(central.Wrapper);
    using var keys = new CentralSigningKeys(central.Registry, wrapper, central.Options, central.Clock);

    // The first is held unwrapping the key it created, so the second finds none loaded and waits for the first.
    var first = _signWithAsync(keys);
    var second = _signWithAsync(keys);
    await Assert.That(second.IsCompleted).IsFalse();
    wrapper.Release.SetResult();

    await Assert.That(await second).IsEqualTo(await first);
    await Assert.That(wrapper.Unwrapped).IsEqualTo(1);
    await Assert.That(central.Registry.SigningKeys.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ASignatureStillWaitingWhenTheKeysAreDisposed_FailsAsDisposedAsync() {
    using var central = new CentralFixture();

    await Assert.That(async () => await central.SigningKeys.SignAsync(_ => central.SigningKeys.Dispose(), CancellationToken.None))
      .Throws<ObjectDisposedException>();
  }

  // The id of the key that signs now, as the token it signs names it.
  private static async Task<string> _signWithAsync(CentralSigningKeys keys) {
    using var token = CompactJwt.Parse(await keys.SignAsync(static w => w.WriteString("sub", "orders"), CancellationToken.None))!;
    return token.KeyId!;
  }

  /// <summary>A wrapper that holds every unwrap until released, counting them.</summary>
  private sealed class HeldWrapper(LocalAesKeyWrapper inner) : IMessageBodyKeyWrapper {
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal int Unwrapped { get; private set; }

    public string KeyId => inner.KeyId;

    public string WrapAlgorithm => inner.WrapAlgorithm;

    public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) =>
      inner.WrapAsync(dataKey, associatedData, cancellationToken);

    public async ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) {
      Unwrapped++;
      await Release.Task;
      return await inner.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken);
    }
  }
}
