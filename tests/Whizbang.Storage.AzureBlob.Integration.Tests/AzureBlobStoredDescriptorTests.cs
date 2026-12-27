// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;
using Whizbang.Testing.Containers;

namespace Whizbang.Storage.AzureBlob.Integration.Tests;

/// <summary>
/// The Azure Blob body store keeps the cipher descriptor in the blob's metadata (#2792): it comes back with the
/// download in the same request, a re-wrap lists and replaces it with an ETag condition, and the blob's bytes never
/// change. A blob uploaded before stored descriptors existed carries none, and receivers fall back to the claim's.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/AzureBlobMessageBodyStore.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
[Category("AzureBlob")]
[Category("Docker")]
public class AzureBlobStoredDescriptorTests {
  private static readonly byte[] _k1 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k2 = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _cipher(IMessageBodyKeyWrapper wrapper) =>
    new("kv", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 });

  private static async Task<(ServiceProvider Provider, IMessageBodyStore Store)> _storeAsync(CancellationToken cancellationToken) {
    var connectionString = await AzuriteFixture.EnsureStartedAsync(cancellationToken);
    var services = new ServiceCollection();
    services.AddAzuriteOffload("azurite", opts => {
      opts.ConnectionString = connectionString;
      opts.ContainerName = $"descriptors-{Guid.NewGuid():N}";
    });
    var provider = services.BuildServiceProvider();
    return (provider, provider.GetRequiredKeyedService<IMessageBodyStore>("azurite"));
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task Upload_KeepsTheDescriptorInMetadata_AndDownloadReturnsItWithTheBytesAsync(CancellationToken cancellationToken) {
    var (provider, store) = await _storeAsync(cancellationToken);
    await using var _ = provider;
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray(), cancellationToken);

    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor }, cancellationToken);
    var download = await store.DownloadWithDescriptorAsync(claim, cancellationToken: cancellationToken);
    var plain = await store.UploadAsync("plain"u8.ToArray(), "application/json", cancellationToken: cancellationToken);
    var plainDownload = await store.DownloadWithDescriptorAsync(plain, cancellationToken: cancellationToken);

    await Assert.That(store.StoresCipherDescriptors).IsTrue();
    await Assert.That(download.Body.ToArray()).IsEquivalentTo(sealedBody.Bytes.ToArray());
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-1");
    await Assert.That(download.StoredCipher.WrappedKey.ToArray()).IsEquivalentTo(sealedBody.Descriptor.WrappedKey.ToArray());
    await Assert.That(plainDownload.StoredCipher).IsNull();
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task Rewrap_OverTheStore_MovesTheDescriptor_LeavesTheBytes_AndTheBodyOpensWithoutTheOldKeyAsync(CancellationToken cancellationToken) {
    var (provider, store) = await _storeAsync(cancellationToken);
    await using var _ = provider;
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray(), cancellationToken);
    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions {
      Cipher = sealedBody.Descriptor,
      Metadata = new Dictionary<string, string> { ["source_service"] = "orders" },
    }, cancellationToken);
    var keyring = new RotatingAesKeyWrapper(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]);

    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(keyring), CancellationToken.None);
    var download = await store.DownloadWithDescriptorAsync(claim, cancellationToken: cancellationToken);
    var opened = await _cipher(new LocalAesKeyWrapper("kek-2", _k2)).OpenAsync(download.Body, download.StoredCipher!, cancellationToken: cancellationToken);

    await Assert.That(report.Rewrapped).IsEqualTo(1);
    await Assert.That(download.StoredCipher!.KeyId).IsEqualTo("kek-2");
    await Assert.That(download.Body.ToArray()).IsEquivalentTo(sealedBody.Bytes.ToArray())
      .Because("a re-wrap rewrites metadata only; the blob's content and its hash are untouched");
    await Assert.That(opened.ToArray()).IsEquivalentTo("body"u8.ToArray());
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task Replace_ABlobChangedOrGoneSinceItWasListed_IsRefusedAsync(CancellationToken cancellationToken) {
    var (provider, store) = await _storeAsync(cancellationToken);
    await using var _ = provider;
    var sealedBody = await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("body"u8.ToArray(), cancellationToken);
    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json", new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor }, cancellationToken);
    var listed = new List<StoredMessageBody>();
    await foreach (var body in store.ListStoredBodiesAsync(cancellationToken)) {
      listed.Add(body);
    }

    var first = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor with { KeyId = "kek-x" }, cancellationToken);
    var second = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor with { KeyId = "kek-y" }, cancellationToken);
    await store.DeleteAsync(claim, cancellationToken: cancellationToken);
    var gone = await store.ReplaceCipherDescriptorAsync(listed[0], sealedBody.Descriptor, cancellationToken);

    await Assert.That(listed.Count).IsEqualTo(1);
    await Assert.That(listed[0].Cipher!.KeyId).IsEqualTo("kek-1");
    await Assert.That(first).IsTrue();
    await Assert.That(second).IsFalse().Because("the listed ETag is stale once the first replacement landed");
    await Assert.That(gone).IsFalse();
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task List_AnEmptyContainerThatDoesNotExistYet_ListsNothingAsync(CancellationToken cancellationToken) {
    var (provider, store) = await _storeAsync(cancellationToken);
    await using var _ = provider;
    var listed = 0;

    await foreach (var body in store.ListStoredBodiesAsync(cancellationToken)) {
      listed++;
    }

    await Assert.That(listed).IsEqualTo(0);
  }
}
