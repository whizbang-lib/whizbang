// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Offloads;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Offloads;

/// <summary>
/// The cipher descriptor stored beside the body (#2792): the sender hands it to the store with the upload, a receiver
/// prefers the store's copy over the claim's (so a re-wrapped body opens once its retired key is gone), falls back to the
/// claim's when the store holds none, and dead-letters a stored copy that describes a different body. The re-wrap engine
/// walks a store's bodies, re-wraps each format 2 descriptor under the current key without touching the body, and reports
/// what it could not move and which retired keys are still referenced.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Offloads/IMessageBodyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/BodyClaimRehydrator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/BodyOffloadPostSerializeHook.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/MessageBodyCipherDescriptorCodec.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/MessageBodyKeyRewrapper.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
[Category("Unit")]
[Category("Offloads")]
public class StoredCipherDescriptorTests {
  private static readonly byte[] _k1 = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _k2 = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _cipher(IMessageBodyKeyWrapper wrapper, int format = 2) =>
    new("kv", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = format });

  private static RotatingAesKeyWrapper _keyring() =>
    new(new AesKeyEncryptionKey("kek-2", _k2), [new AesKeyEncryptionKey("kek-1", _k1)]);

  // ---------------------------------------------------------------------------------------------
  // The send side stores the descriptor with the body
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Hook_HandsTheDescriptorToTheStore_WithTheUploadAsync() {
    var store = new DescriptorStore("memory");
    var services = new ServiceCollection();
    services.AddKeyedSingleton<IMessageBodyStore>("memory", (_, _) => store);
    services.AddWhizbangAesGcmBodyCipher("kv", "kek-1", _k1);
    services.AddOptions<MessageBodyOffloadOptions>().Configure(o => { o.ProviderName = "memory"; o.CipherName = "kv"; o.SizeThresholdBytes = 10; });
    await using var sp = services.BuildServiceProvider();
    var hook = new BodyOffloadPostSerializeHook(sp, sp.GetRequiredService<IOptionsMonitor<MessageBodyOffloadOptions>>());

    var result = await hook.RunAsync(_context(new byte[500]), CancellationToken.None);

    var claim = ((MessageEnvelope<BodyClaimEnvelopePayload>)result.NewEnvelope!).Payload.Claim;
    await Assert.That(store.LastUploadCipher).IsNotNull();
    await Assert.That(store.LastUploadCipher!.WrappedKey.ToArray()).IsEquivalentTo(claim.Cipher!.WrappedKey.ToArray());
    await Assert.That(store.LastUploadCipher.KeyId).IsEqualTo(claim.Cipher.KeyId);
  }

  [Test]
  public async Task Hook_WithoutACipher_HandsTheStoreNoDescriptorAsync() {
    var store = new DescriptorStore("memory");
    var services = new ServiceCollection();
    services.AddKeyedSingleton<IMessageBodyStore>("memory", (_, _) => store);
    services.AddOptions<MessageBodyOffloadOptions>().Configure(o => { o.ProviderName = "memory"; o.SizeThresholdBytes = 10; });
    await using var sp = services.BuildServiceProvider();
    var hook = new BodyOffloadPostSerializeHook(sp, sp.GetRequiredService<IOptionsMonitor<MessageBodyOffloadOptions>>());

    await hook.RunAsync(_context(new byte[500]), CancellationToken.None);

    await Assert.That(store.UploadCount).IsEqualTo(1);
    await Assert.That(store.LastUploadCipher).IsNull();
  }

  // ---------------------------------------------------------------------------------------------
  // The receive side prefers the stored descriptor
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Rehydrate_PrefersTheStoredDescriptor_SoARewrappedBodyOpensWithTheRetiredKeyGoneAsync() {
    var store = new DescriptorStore("memory");
    var (claim, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(_keyring()), CancellationToken.None);
    var receiverWithoutK1 = _receiver(store, _cipher(new LocalAesKeyWrapper("kek-2", _k2)));

    var result = await _rehydrateAsync(claim, receiverWithoutK1);

    await Assert.That(report.Rewrapped).IsEqualTo(1);
    await Assert.That(result.IsDeadLetter).IsFalse()
      .Because("the claim still names kek-1, but the store's copy names kek-2, and the store's copy wins");
  }

  [Test]
  public async Task Rehydrate_TheStoreHoldsNoDescriptor_UsesTheClaimsAsync() {
    // A body uploaded by a sender on an earlier release: nothing beside it but the bytes.
    var store = new DescriptorStore("memory");
    var (claim, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)), storeDescriptor: false);

    var result = await _rehydrateAsync(claim, _receiver(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1))));

    await Assert.That(result.IsDeadLetter).IsFalse();
  }

  [Test]
  public async Task Rehydrate_AStoreWithoutStoredDescriptors_UsesTheClaimsAsync() {
    var store = new BytesOnlyStore("memory");
    var cipher = _cipher(new LocalAesKeyWrapper("kek-1", _k1));
    var sealedBody = await cipher.SealAsync(_body());
    var claim = (await store.UploadAsync(sealedBody.Bytes, "application/json")) with { Cipher = sealedBody.Descriptor };

    var result = await _rehydrateAsync(claim, _receiver(store, cipher));

    await Assert.That(result.IsDeadLetter).IsFalse()
      .Because("a custom store that keeps no descriptor downloads exactly as before");
  }

  [Test]
  [Arguments("nonce")]
  [Arguments("wrap")]
  [Arguments("format")]
  [Arguments("cipher")]
  [Arguments("algorithm")]
  public async Task Rehydrate_AStoredDescriptorForAnotherBody_DeadLettersAsAnIntegrityFailureAsync(string altered) {
    var store = new DescriptorStore("memory");
    var cipher = _cipher(new LocalAesKeyWrapper("kek-1", _k1));
    var (claim, stored) = await _sealAndStoreAsync(store, cipher);
    store.Overwrite(claim.StorageKey, altered switch {
      "nonce" => stored with { Nonce = RandomNumberGenerator.GetBytes(12) },
      "wrap" => stored with { WrapAlgorithm = "OTHER" },
      "format" => stored with { FormatVersion = 1 },
      "cipher" => stored with { CipherName = "other" },
      _ => stored with { Algorithm = "AES-128-GCM" },
    });

    var result = await _rehydrateAsync(claim, _receiver(store, cipher));

    await Assert.That(result.IsDeadLetter).IsTrue();
    await Assert.That(result.FailureReason).IsEqualTo(MessageFailureReason.BodyClaimIntegrityFailure);
    await Assert.That(result.FailureDescription!).Contains("stored");
  }

  [Test]
  public async Task Rehydrate_AnUnreadableStoredDescriptor_DeadLettersAsAnIntegrityFailureAsync() {
    var store = new DescriptorStore("memory");
    var cipher = _cipher(new LocalAesKeyWrapper("kek-1", _k1));
    var (claim, _) = await _sealAndStoreAsync(store, cipher);
    store.CorruptDescriptor(claim.StorageKey);

    var result = await _rehydrateAsync(claim, _receiver(store, cipher));

    await Assert.That(result.IsDeadLetter).IsTrue();
    await Assert.That(result.FailureReason).IsEqualTo(MessageFailureReason.BodyClaimIntegrityFailure);
  }

  [Test]
  public async Task Rehydrate_AnUnsealedClaim_IgnoresAnythingStoredAsync() {
    var store = new DescriptorStore("memory");
    var claim = await store.UploadAsync(_body(), "application/json");

    var result = await _rehydrateAsync(claim, _receiver(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1))));

    await Assert.That(result.IsDeadLetter).IsFalse();
  }

  // ---------------------------------------------------------------------------------------------
  // Mixed fleet
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task MixedFleet_AReceiverThatIgnoresTheStoredDescriptor_StillOpensWhileTheRetiredKeyIsKeptAsync() {
    // A receiver on the previous release downloads the bytes and opens them with the claim's descriptor, never reading
    // the store's copy. After a re-wrap that still works for as long as its keyring keeps the retired key, which is why
    // the docs say to drop a retired key only once every receiver reads stored descriptors.
    var store = new DescriptorStore("memory");
    var (claim, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(_keyring()), CancellationToken.None);

    var bytes = await store.DownloadAsync(claim);
    var opened = await _cipher(_keyring()).OpenAsync(bytes, claim.Cipher!);

    await Assert.That(opened.ToArray()).IsEquivalentTo(_body());
  }

  // ---------------------------------------------------------------------------------------------
  // The stored form
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Codec_RoundTripsADescriptor_AndRefusesGarbageAsync() {
    var descriptor = (await _cipher(new LocalAesKeyWrapper("kek-1", _k1)).SealAsync("x"u8.ToArray())).Descriptor;

    var back = MessageBodyCipherDescriptorCodec.Decode(MessageBodyCipherDescriptorCodec.Encode(descriptor));

    await Assert.That(back).IsNotNull();
    await Assert.That(back!.KeyId).IsEqualTo(descriptor.KeyId);
    await Assert.That(back.FormatVersion).IsEqualTo(2);
    await Assert.That(back.WrapAlgorithm).IsEqualTo(descriptor.WrapAlgorithm);
    await Assert.That(back.WrappedKey.ToArray()).IsEquivalentTo(descriptor.WrappedKey.ToArray());
    await Assert.That(MessageBodyCipherDescriptorCodec.Decode(null)).IsNull();
    await Assert.That(MessageBodyCipherDescriptorCodec.Decode("")).IsNull();
    await Assert.That(() => MessageBodyCipherDescriptorCodec.Decode("not base64!")).Throws<CryptographicException>();
    await Assert.That(() => MessageBodyCipherDescriptorCodec.Decode(Convert.ToBase64String("{not json"u8))).Throws<CryptographicException>();
    await Assert.That(() => MessageBodyCipherDescriptorCodec.Decode(Convert.ToBase64String("null"u8))).Throws<CryptographicException>();
    await Assert.That(() => MessageBodyCipherDescriptorCodec.Encode(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Store_TheDefaultMembers_KeepNoDescriptorAsync() {
    IMessageBodyStore store = new BytesOnlyStore("memory");
    var claim = await store.UploadAsync("x"u8.ToArray(), "application/json");

    var download = await store.DownloadWithDescriptorAsync(claim);

    await Assert.That(store.StoresCipherDescriptors).IsFalse();
    await Assert.That(download.StoredCipher).IsNull();
    await Assert.That(download.Body.ToArray()).IsEquivalentTo("x"u8.ToArray());
    await Assert.That(() => store.ListStoredBodiesAsync()).Throws<NotSupportedException>();
    await Assert.That(async () => await store.ReplaceCipherDescriptorAsync(new StoredMessageBody(claim.StorageKey, null, "v"), new MessageBodyCipherDescriptor("kv", "a", "k", new byte[12], new byte[1])))
      .Throws<NotSupportedException>();
  }

  // ---------------------------------------------------------------------------------------------
  // The re-wrap engine
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Rewrap_MovesEveryFormat2BodyToTheCurrentKey_AndReportsWhatItCouldNotAsync() {
    var store = new DescriptorStore("memory");
    var (underK1, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    var (underK2, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-2", _k2)));
    var (format1, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1), format: 1));
    var (gone, _) = await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-0", RandomNumberGenerator.GetBytes(32))));
    await _sealAndStoreAsync(store, new AesGcmEnvelopeCipher("other-cipher", new LocalAesKeyWrapper("kek-1", _k1), new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 }));
    await store.UploadAsync(_body(), "application/json");   // unsealed
    var bodyBytesBefore = store.BytesOf(underK1.StorageKey);

    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(_keyring()), CancellationToken.None);

    await Assert.That(report.ProviderName).IsEqualTo("memory");
    await Assert.That(report.CipherName).IsEqualTo("kv");
    await Assert.That(report.StoreSupported).IsTrue();
    await Assert.That(report.CipherSupported).IsTrue();
    await Assert.That(report.Rewrapped).IsEqualTo(1);
    await Assert.That(report.AlreadyCurrent).IsEqualTo(1);
    await Assert.That(report.Format1Skipped).IsEqualTo(1);
    await Assert.That(report.Failed).IsEqualTo(1);
    await Assert.That(report.OtherCipher).IsEqualTo(1);
    await Assert.That(report.NoStoredDescriptor).IsEqualTo(1);
    await Assert.That(report.Conflicts).IsEqualTo(0);
    await Assert.That(report.RetiredKeysStillReferenced).IsEquivalentTo(new Dictionary<string, int> { ["kek-1"] = 1, ["kek-0"] = 1 })
      .Because("the format 1 body keeps kek-1 referenced, and the body under a key the keyring lacks keeps kek-0");
    await Assert.That(report.Failures.Single().KeyId).IsEqualTo("kek-0");
    await Assert.That(report.Failures.Single().StorageKey).IsEqualTo(gone.StorageKey);
    await Assert.That(store.DescriptorOf(underK1.StorageKey)!.KeyId).IsEqualTo("kek-2");
    await Assert.That(store.BytesOf(underK1.StorageKey)).IsEquivalentTo(bodyBytesBefore)
      .Because("a re-wrap never touches the body's ciphertext");
    await Assert.That(store.DescriptorOf(format1.StorageKey)!.KeyId).IsEqualTo("kek-1");
    await Assert.That(store.DescriptorOf(gone.StorageKey)!.KeyId).IsEqualTo("kek-0");
    await Assert.That(underK2.Cipher!.KeyId).IsEqualTo("kek-2");
  }

  [Test]
  public async Task Rewrap_ABodyChangedSinceItWasListed_IsAConflict_NotAnOverwriteAsync() {
    var store = new DescriptorStore("memory");
    await _sealAndStoreAsync(store, _cipher(new LocalAesKeyWrapper("kek-1", _k1)));
    store.RefuseReplacements = true;

    var report = await MessageBodyKeyRewrapper.RewrapAsync(store, _cipher(_keyring()), CancellationToken.None);

    await Assert.That(report.Conflicts).IsEqualTo(1);
    await Assert.That(report.Rewrapped).IsEqualTo(0);
  }

  [Test]
  public async Task Rewrap_AStoreThatKeepsNoDescriptors_OrACipherThatCannotRewrap_IsReportedNotRunAsync() {
    var unsupportedStore = await MessageBodyKeyRewrapper.RewrapAsync(new BytesOnlyStore("memory"), _cipher(_keyring()), CancellationToken.None);
    var unsupportedCipher = await MessageBodyKeyRewrapper.RewrapAsync(new DescriptorStore("memory"), new OpaqueCipher(), CancellationToken.None);

    await Assert.That(unsupportedStore.StoreSupported).IsFalse();
    await Assert.That(unsupportedStore.CipherSupported).IsTrue();
    await Assert.That(unsupportedCipher.StoreSupported).IsTrue();
    await Assert.That(unsupportedCipher.CipherSupported).IsFalse();
    await Assert.That(async () => await MessageBodyKeyRewrapper.RewrapAsync(null!, new OpaqueCipher(), CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(async () => await MessageBodyKeyRewrapper.RewrapAsync(new DescriptorStore("m"), null!, CancellationToken.None)).Throws<ArgumentNullException>();
  }

  // ---------------------------------------------------------------------------------------------

  // One body for the whole class, so a test can compare what it opens with what was sealed.
  private static readonly byte[] _bodyBytes = _serializeBody();

  private static byte[] _body() => _bodyBytes;

  private static byte[] _serializeBody() =>
    JsonSerializer.SerializeToUtf8Bytes(new MessageEnvelope<JsonElement> {
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{\"x\":1}"),
      Hops = [],
    }, _jsonOptions().GetTypeInfo(typeof(MessageEnvelope<JsonElement>)));

  private static async Task<(MessageBodyClaim Claim, MessageBodyCipherDescriptor Descriptor)> _sealAndStoreAsync(
      IMessageBodyStore store, AesGcmEnvelopeCipher cipher, bool storeDescriptor = true) {
    var sealedBody = await cipher.SealAsync(_body());
    var claim = await store.UploadAsync(sealedBody.Bytes, "application/json",
      storeDescriptor ? new MessageBodyUploadOptions { Cipher = sealedBody.Descriptor } : null);
    return (claim with { Cipher = sealedBody.Descriptor }, sealedBody.Descriptor);
  }

  private static ServiceProvider _receiver(IMessageBodyStore store, IMessageBodyCipher cipher) {
    var services = new ServiceCollection();
    services.AddKeyedSingleton("memory", (_, _) => store);
    services.AddKeyedSingleton("kv", (_, _) => cipher);
    return services.BuildServiceProvider();
  }

  private static async Task<RehydrateResult> _rehydrateAsync(MessageBodyClaim claim, ServiceProvider receiver) {
    var envelope = new MessageEnvelope<BodyClaimEnvelopePayload> {
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      MessageId = MessageId.New(),
      Payload = new BodyClaimEnvelopePayload(claim, "application/json", typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!),
      Hops = [new MessageHop { Type = HopType.Current, Timestamp = StoredCipherDescriptorTestClock.SentAt, ServiceInstance = ServiceInstanceInfo.Unknown }],
    };
    await using (receiver) {
      return await BodyClaimRehydrator.MaybeRehydrateAsync(envelope, envelope.GetType().AssemblyQualifiedName, _jsonOptions(), receiver, CancellationToken.None);
    }
  }

  private static JsonSerializerOptions _jsonOptions() => Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions();

  private static PostSerializeContext _context(byte[] bytes) {
    var envelope = new MessageEnvelope<JsonElement> {
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [new MessageHop { Type = HopType.Current, Timestamp = StoredCipherDescriptorTestClock.SentAt, ServiceInstance = ServiceInstanceInfo.Unknown }],
    };
    return new PostSerializeContext(envelope, envelope.GetType().AssemblyQualifiedName!, bytes, "application/json", null,
      new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() }, new TransportDestination("test"));
  }

  /// <summary>A store that keeps the descriptor beside the body, the way the built-in stores do, in its stored form.</summary>
  private sealed class DescriptorStore(string providerName) : IMessageBodyStore {
    private readonly ConcurrentDictionary<string, (byte[] Bytes, string? Cipher, int Version)> _bodies = new();
    public string ProviderName { get; } = providerName;
    public int UploadCount { get; private set; }
    public MessageBodyCipherDescriptor? LastUploadCipher { get; private set; }
    public bool RefuseReplacements { get; set; }
    public bool StoresCipherDescriptors => true;

    public Task<MessageBodyClaim> UploadAsync(ReadOnlyMemory<byte> body, string contentType, MessageBodyUploadOptions? options = null, CancellationToken cancellationToken = default) {
      var key = $"test://{Guid.NewGuid():N}";
      var copy = body.ToArray();
      _bodies[key] = (copy, options?.Cipher is { } c ? MessageBodyCipherDescriptorCodec.Encode(c) : null, 1);
      UploadCount++;
      LastUploadCipher = options?.Cipher;
      return Task.FromResult(new MessageBodyClaim(ProviderName, key, copy.Length, "sha256-" + Convert.ToHexString(SHA256.HashData(copy)), contentType, StoredCipherDescriptorTestClock.SentAt));
    }

    public Task<ReadOnlyMemory<byte>> DownloadAsync(MessageBodyClaim claim, MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) =>
      Task.FromResult<ReadOnlyMemory<byte>>(_bodies[claim.StorageKey].Bytes);

    public Task<MessageBodyDownload> DownloadWithDescriptorAsync(MessageBodyClaim claim, MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) {
      var entry = _bodies[claim.StorageKey];
      return Task.FromResult(new MessageBodyDownload(entry.Bytes, MessageBodyCipherDescriptorCodec.Decode(entry.Cipher)));
    }

    public async IAsyncEnumerable<StoredMessageBody> ListStoredBodiesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) {
      foreach (var (key, entry) in _bodies.ToArray()) {
        await Task.Yield();
        yield return new StoredMessageBody(key, MessageBodyCipherDescriptorCodec.Decode(entry.Cipher), entry.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
      }
    }

    public Task<bool> ReplaceCipherDescriptorAsync(StoredMessageBody body, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default) {
      var entry = _bodies[body.StorageKey];
      if (RefuseReplacements || entry.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) != body.Version) {
        return Task.FromResult(false);
      }
      _bodies[body.StorageKey] = (entry.Bytes, MessageBodyCipherDescriptorCodec.Encode(descriptor), entry.Version + 1);
      return Task.FromResult(true);
    }

    public Task DeleteAsync(MessageBodyClaim claim, MessageBodyDeleteOptions? options = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Overwrite(string key, MessageBodyCipherDescriptor descriptor) => _bodies[key] = _bodies[key] with { Cipher = MessageBodyCipherDescriptorCodec.Encode(descriptor) };
    public void CorruptDescriptor(string key) => _bodies[key] = _bodies[key] with { Cipher = "%%%" };
    public byte[] BytesOf(string key) => _bodies[key].Bytes;
    public MessageBodyCipherDescriptor? DescriptorOf(string key) => MessageBodyCipherDescriptorCodec.Decode(_bodies[key].Cipher);
  }

  /// <summary>A store written before stored descriptors existed: bytes only, every new member left at its default.</summary>
  private sealed class BytesOnlyStore(string providerName) : IMessageBodyStore {
    private readonly ConcurrentDictionary<string, byte[]> _bodies = new();
    public string ProviderName { get; } = providerName;

    public Task<MessageBodyClaim> UploadAsync(ReadOnlyMemory<byte> body, string contentType, MessageBodyUploadOptions? options = null, CancellationToken cancellationToken = default) {
      var key = $"test://{Guid.NewGuid():N}";
      var copy = body.ToArray();
      _bodies[key] = copy;
      return Task.FromResult(new MessageBodyClaim(ProviderName, key, copy.Length, "sha256-" + Convert.ToHexString(SHA256.HashData(copy)), contentType, StoredCipherDescriptorTestClock.SentAt));
    }

    public Task<ReadOnlyMemory<byte>> DownloadAsync(MessageBodyClaim claim, MessageBodyDownloadOptions? options = null, CancellationToken cancellationToken = default) =>
      Task.FromResult<ReadOnlyMemory<byte>>(_bodies[claim.StorageKey]);

    public Task DeleteAsync(MessageBodyClaim claim, MessageBodyDeleteOptions? options = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
  }

  private sealed class OpaqueCipher : IMessageBodyCipher {
    public string CipherName => "kv";
    public ValueTask<SealedBody> SealAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> sealedBody, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}

/// <summary>A fixed instant for hop and claim timestamps, so no test reads the real clock.</summary>
internal static class StoredCipherDescriptorTestClock {
  public static readonly DateTimeOffset SentAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
}
