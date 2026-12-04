// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Security.Cryptography;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;
using Whizbang.Offloads.InMemory;

namespace Whizbang.Offloads.InMemory.Tests;

/// <summary>
/// The in-memory store keeps the cipher descriptor beside the body (#2792): it returns it with the download, lists it for
/// a re-wrap, and replaces it only when the body has not changed since it was listed, never touching the bytes.
/// </summary>
/// <code-under-test>src/Whizbang.Offloads.InMemory/InMemoryMessageBodyStore.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
public class InMemoryStoredDescriptorTests {
  private static readonly byte[] _k1 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k2 = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _cipher(IMessageBodyKeyWrapper wrapper) =>
    new("kv", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 });

  [Test]
  public async Task Upload_KeepsTheDescriptor_AndDownloadReturnsItWithTheBytesAsync() {
    var store = new InMemoryMessageBodyStore("memory");
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray());

    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor });
    var download = await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim);

    await Assert.That(((IMessageBodyStore)store).StoresCipherDescriptors).IsTrue();
    await Assert.That(download.Body.ToArray()).IsEquivalentTo(sealedBody.Bytes.ToArray());
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-1");
    await Assert.That(download.StoredCipher.WrappedKey.ToArray()).IsEquivalentTo(sealedBody.Descriptor.WrappedKey.ToArray());
  }

  [Test]
  public async Task Upload_WithoutADescriptor_DownloadsNoneAsync() {
    var store = new InMemoryMessageBodyStore("memory");

    var claim = await store.UploadAsync("plain"u8.ToArray(), "application/json");
    var download = await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim);

    await Assert.That(download.StoredCipher).IsNull();
    await Assert.That(download.Body.ToArray()).IsEquivalentTo("plain"u8.ToArray());
  }

  [Test]
  public async Task DownloadWithDescriptor_HonorsTheSizeCap_AndAMissingBodyAsync() {
    var store = new InMemoryMessageBodyStore("memory");
    var claim = await store.UploadAsync(new byte[10], "application/json");

    await Assert.That(async () => await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim, new MessageBodyDownloadOptions { MaxBytes = 5 }))
      .Throws<InvalidOperationException>();
    await Assert.That(async () => await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim with { StorageKey = "inmemory://gone" }))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Rewrap_OverTheStore_MovesTheDescriptor_LeavesTheBytes_AndTheBodyOpensWithoutTheOldKeyAsync() {
    var store = new InMemoryMessageBodyStore("memory");
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray());
    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor });
    await store.UploadAsync("plain"u8.ToArray(), "application/json");
    var keyring = new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]);

    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(keyring), CancellationToken.None);
    var download = await ((IMessageBodyStore)store).DownloadWithDescriptorAsync(claim);
    var opened = await _cipher(new LocalAesKeyWrapper("kek-2", _k2)).OpenAsync(download.Body, download.StoredCipher!);

    await Assert.That(report.Rewrapped).IsEqualTo(1);
    await Assert.That(report.NoStoredDescriptor).IsEqualTo(1);
    await Assert.That(download.Body.ToArray()).IsEquivalentTo(sealedBody.Bytes.ToArray());
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-2");
    await Assert.That(opened.ToArray()).IsEquivalentTo("body"u8.ToArray());
  }

  [Test]
  public async Task Replace_ABodyChangedOrGoneSinceItWasListed_IsRefusedAsync() {
    IMessageBodyStore store = new InMemoryMessageBodyStore("memory");
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray());
    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor });
    var listed = new List<StoredMessageBody>();
    await foreach (var body in store.ListStoredBodiesAsync()) {
      listed.Add(body);
    }

    var first = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor with { KeyId = "kek-x" });
    var second = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor with { KeyId = "kek-y" });
    await store.DeleteAsync(claim);
    var gone = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor);

    await Assert.That(first).IsTrue();
    await Assert.That(second).IsFalse().Because("the listed version is stale once the first replacement landed");
    var plain = await store.UploadAsync("plain"u8.ToArray(), "application/json");
    var unsealed = await store.ReplaceCipherDescriptorAsync(new StoredMessageBody(plain.StorageKey, null, "0"), sealedBody.Descriptor);

    await Assert.That(gone).IsFalse();
    await Assert.That(unsealed).IsFalse().Because("a body stored without a descriptor is never given one");
    await Assert.That(async () => await store.ReplaceCipherDescriptorAsync(null!, sealedBody.Descriptor)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.ReplaceCipherDescriptorAsync(listed[0], null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task List_StopsWhenCanceledAsync() {
    IMessageBodyStore store = new InMemoryMessageBodyStore("memory");
    await store.UploadAsync("a"u8.ToArray(), "application/json");
    using var cts = new CancellationTokenSource();
    await cts.CancelAsync();

    var seen = 0;
    await Assert.That(async () => {
      await foreach (var _ in store.ListStoredBodiesAsync(cts.Token)) {
        seen++;
      }
    }).Throws<OperationCanceledException>();
    await Assert.That(seen).IsEqualTo(0);
  }
}
