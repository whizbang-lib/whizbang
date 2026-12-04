// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CA1707

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Offloads;

/// <summary>
/// The versioned, self-describing body cipher descriptor (#2793): a format version and the key-wrap algorithm travel on
/// the descriptor, format 2 binds the body algorithm and the wrap algorithm into both the body's and the wrapped key's
/// associated data, format 1 descriptors keep opening, and one cipher can hold several wrappers keyed by wrap
/// algorithm. The descriptor is stored data, so the mixed-fleet cases are pinned against the exact algorithm the
/// previous release ran (<see cref="PreviousRelease"/>).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Offloads/AesGcmEnvelopeCipher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/IMessageBodyCipher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Offloads/IMessageBodyKeyWrapper.cs</code-under-test>
/// <docs>fundamentals/security/cryptography#descriptor-format</docs>
[Category("Unit")]
[Category("Offloads")]
public class BodyCipherDescriptorFormatTests {
  private static readonly byte[] _kek = RandomNumberGenerator.GetBytes(32);
  private static readonly byte[] _otherKek = RandomNumberGenerator.GetBytes(32);

  private static AesGcmEnvelopeCipher _v2(IMessageBodyKeyWrapper? wrapper = null, params IMessageBodyKeyWrapper[] openOnly) =>
    new("kv-test", wrapper ?? new LocalAesKeyWrapper("kek-1", _kek),
      new AesGcmEnvelopeCipherOptions { SealFormatVersion = MessageBodyCipherDescriptor.FORMAT_VERSION_2, OpenOnlyWrappers = openOnly });

  // ---------------------------------------------------------------------------------------------
  // What a descriptor carries
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Seal_Format2_RecordsTheFormatVersionAndTheWrapAlgorithmAsync() {
    var sealedBody = await _v2().SealAsync("body"u8.ToArray());

    await Assert.That(sealedBody.Descriptor.FormatVersion).IsEqualTo(2);
    await Assert.That(sealedBody.Descriptor.WrapAlgorithm).IsEqualTo(LocalAesKeyWrapper.WRAP_ALGORITHM);
    await Assert.That(sealedBody.Descriptor.Algorithm).IsEqualTo(AesGcmEnvelopeCipher.ALGORITHM);
    await Assert.That((await _v2().OpenAsync(sealedBody.Bytes, sealedBody.Descriptor)).ToArray()).IsEquivalentTo("body"u8.ToArray());
  }

  [Test]
  public async Task Seal_ByDefault_IsFormat1_SoReceiversOnThePreviousReleaseStillOpenItAsync() {
    var cipher = new AesGcmEnvelopeCipher("kv-test", new LocalAesKeyWrapper("kek-1", _kek));

    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    await Assert.That(sealedBody.Descriptor.FormatVersion).IsEqualTo(MessageBodyCipherDescriptor.FORMAT_VERSION_1)
      .Because("a format 2 seal cannot be opened by a receiver that predates it, so sealing format 2 is a switch turned on after the fleet reads it");
    await Assert.That(sealedBody.Descriptor.WrapAlgorithm).IsEqualTo(LocalAesKeyWrapper.WRAP_ALGORITHM)
      .Because("the wrap algorithm is recorded on every new seal; format 1 just does not authenticate it");
  }

  [Test]
  public async Task SealFormat_TheDeclaredDefaultIs2_ButThisReleasePinsAnUnsetFormatTo1Async() {
    var unset = new AesGcmEnvelopeCipherOptions();
    var declaredDefault = AesGcmEnvelopeCipherOptions.DEFAULT_SEAL_FORMAT_VERSION;

    await Assert.That(declaredDefault).IsEqualTo(MessageBodyCipherDescriptor.FORMAT_VERSION_2)
      .Because("format 2 is the long-term default");
    await Assert.That(unset.SealFormatVersion).IsNull();
    await Assert.That(unset.EffectiveSealFormatVersion).IsEqualTo(MessageBodyCipherDescriptor.FORMAT_VERSION_1)
      .Because("this release pins an unset format to 1, so a rolling deploy never sends format 2 to a receiver that cannot read it");
    await Assert.That(new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 }.EffectiveSealFormatVersion).IsEqualTo(2);
    await Assert.That(new AesGcmEnvelopeCipherOptions { SealFormatVersion = 1 }.EffectiveSealFormatVersion).IsEqualTo(1);
  }

  [Test]
  public async Task SealFormat_WithThePinRemoved_AnUnsetFormatSealsTheDeclaredDefaultAsync() {
    await Assert.That(AesGcmEnvelopeCipherOptions.ResolveSealFormatVersion(configured: null, pin: null)).IsEqualTo(2)
      .Because("removing the release-compatibility pin is what makes format 2 effective");
    await Assert.That(AesGcmEnvelopeCipherOptions.ResolveSealFormatVersion(configured: null, pin: 1)).IsEqualTo(1);
    await Assert.That(AesGcmEnvelopeCipherOptions.ResolveSealFormatVersion(configured: 2, pin: 1)).IsEqualTo(2)
      .Because("an operator who sets 2 gets 2, pin or no pin");
    await Assert.That(AesGcmEnvelopeCipherOptions.ResolveSealFormatVersion(configured: 1, pin: null)).IsEqualTo(1);
  }

  [Test]
  public async Task Descriptor_WithoutTheNewFields_DefaultsToFormat1_AndNoWrapAlgorithmAsync() {
    var descriptor = new MessageBodyCipherDescriptor("kv", AesGcmEnvelopeCipher.ALGORITHM, "kek-1", new byte[12], new byte[60]);

    await Assert.That(descriptor.FormatVersion).IsEqualTo(1);
    await Assert.That(descriptor.WrapAlgorithm).IsNull();
  }

  // ---------------------------------------------------------------------------------------------
  // Algorithms bound into associated data (format 2)
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Open_Format2_WithTheAlgorithmAltered_FailsAsync() {
    var cipher = _v2();
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { Algorithm = "AES-128-GCM" }))
      .Throws<CryptographicException>();
  }

  [Test]
  public async Task Open_Format2_WithTheWrapAlgorithmAlteredToAnotherHeldWrapper_FailsAsync() {
    // Both wrappers hold the same key material under the same key id, so only the associated data can tell the
    // relabeled descriptor apart: it must not open.
    var primary = new LocalAesKeyWrapper("kek-1", _kek);
    var twin = new RenamedWrapper(new LocalAesKeyWrapper("kek-1", _kek), "TWIN-A256GCMKW");
    var cipher = _v2(primary, twin);
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { WrapAlgorithm = "TWIN-A256GCMKW" }))
      .Throws<CryptographicException>()
      .Because("the wrap algorithm is authenticated by both the wrapped key and the body tag");
  }

  [Test]
  public async Task Open_Format2_DowngradedToFormat1_FailsAsync() {
    var cipher = _v2();
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { FormatVersion = 1 }))
      .Throws<CryptographicException>()
      .Because("a format 2 body must not be opened under the weaker format 1 binding");
  }

  [Test]
  public async Task Open_Format2_UnderAnotherCipherName_FailsAsync() {
    var wrapper = new LocalAesKeyWrapper("kek-1", _kek);
    var sender = _v2(wrapper);
    var other = new AesGcmEnvelopeCipher("kv-archive", wrapper, new AesGcmEnvelopeCipherOptions { SealFormatVersion = 2 });
    var sealedBody = await sender.SealAsync("body"u8.ToArray());

    await Assert.That(async () => await other.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { CipherName = "kv-archive" }))
      .Throws<CryptographicException>();
  }

  [Test]
  public async Task Open_Format2_TheWrappedKeyAuthenticatesTheAlgorithms_NotOnlyTheBodyAsync() {
    // Unwrapping with format 1 associated data (the key id alone) must fail: the wrap is bound to the algorithms too.
    var wrapper = new LocalAesKeyWrapper("kek-1", _kek);
    var sealedBody = await _v2(wrapper).SealAsync("body"u8.ToArray());

    await Assert.That(async () => await wrapper.UnwrapAsync(sealedBody.Descriptor.WrappedKey, "kek-1", ReadOnlyMemory<byte>.Empty))
      .Throws<CryptographicException>();
  }

  [Test]
  public async Task Open_AFormatNewerThanThisReader_FailsNamingTheVersionAsync() {
    var cipher = _v2();
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    var ex = await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { FormatVersion = 3 }))
      .Throws<CryptographicException>();
    await Assert.That(ex!.Message).Contains("3");
  }

  [Test]
  public async Task Open_Format2_WithoutAWrapAlgorithm_FailsAsync() {
    var cipher = _v2();
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { WrapAlgorithm = null }))
      .Throws<CryptographicException>()
      .Because("format 2 always records the wrap algorithm; a format 2 descriptor without one was altered");
  }

  [Test]
  public async Task Open_AWrapAlgorithmTheCipherDoesNotHold_FailsNamingItAsync() {
    var cipher = _v2();
    var sealedBody = await cipher.SealAsync("body"u8.ToArray());

    var ex = await Assert.That(async () => await cipher.OpenAsync(sealedBody.Bytes, sealedBody.Descriptor with { WrapAlgorithm = "ML-KEM-768" }))
      .Throws<CryptographicException>();
    await Assert.That(ex!.Message).Contains("ML-KEM-768");
  }

  // ---------------------------------------------------------------------------------------------
  // Several wrappers per cipher, keyed by wrap algorithm
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task Composite_SealsWithThePrimary_AndOpensWhatAnOpenOnlyWrapperSealedAsync() {
    var legacy = new LocalAesKeyWrapper("kek-old", _otherKek);
    var vault = new RenamedWrapper(new LocalAesKeyWrapper("vault-key-1", _kek), "VAULT-WRAP");
    var before = _v2(legacy);
    var after = _v2(vault, legacy);
    var sealedBefore = await before.SealAsync("sealed before the migration"u8.ToArray());

    var sealedAfter = await after.SealAsync("sealed after"u8.ToArray());
    var opened = await after.OpenAsync(sealedBefore.Bytes, sealedBefore.Descriptor);

    await Assert.That(sealedAfter.Descriptor.WrapAlgorithm).IsEqualTo("VAULT-WRAP");
    await Assert.That(sealedAfter.Descriptor.KeyId).IsEqualTo("vault-key-1");
    await Assert.That(opened.ToArray()).IsEquivalentTo("sealed before the migration"u8.ToArray());
  }

  [Test]
  public async Task Composite_AFormat1DescriptorWithNoWrapAlgorithm_OpensUnderWhicheverHeldWrapperSealedItAsync() {
    // A descriptor from the previous release names no wrap algorithm. A deployment that has since moved its primary to
    // another wrap scheme still opens it: each held wrapper is tried, primary first, and the tag decides.
    var legacy = new LocalAesKeyWrapper("kek-old", _otherKek);
    var vault = new RenamedWrapper(new LocalAesKeyWrapper("vault-key-1", _kek), "VAULT-WRAP");
    var sealedByPreviousRelease = PreviousRelease.Seal("kv-test", "kek-old", _otherKek, "old body"u8.ToArray());
    var after = _v2(vault, legacy);

    var opened = await after.OpenAsync(sealedByPreviousRelease.Bytes, PreviousRelease.ReadByThisRelease(sealedByPreviousRelease.Descriptor));

    await Assert.That(opened.ToArray()).IsEquivalentTo("old body"u8.ToArray());
  }

  [Test]
  public async Task Composite_AFormat1DescriptorNoHeldWrapperOpens_FailsWithThePrimarysErrorAsync() {
    var sealedByPreviousRelease = PreviousRelease.Seal("kv-test", "kek-gone", RandomNumberGenerator.GetBytes(32), "x"u8.ToArray());
    var cipher = _v2(new LocalAesKeyWrapper("kek-1", _kek), new RenamedWrapper(new LocalAesKeyWrapper("kek-2", _otherKek), "OTHER"));

    var ex = await Assert.That(async () => await cipher.OpenAsync(sealedByPreviousRelease.Bytes, PreviousRelease.ReadByThisRelease(sealedByPreviousRelease.Descriptor)))
      .Throws<CryptographicException>();
    await Assert.That(ex!.Message).Contains("kek-gone");
  }

  [Test]
  public async Task Composite_TwoWrappersWithOneWrapAlgorithm_AreRejectedAsync() {
    await Assert.That(() => _v2(new LocalAesKeyWrapper("kek-1", _kek), new LocalAesKeyWrapper("kek-2", _otherKek)))
      .Throws<ArgumentException>()
      .Because("a descriptor's wrap algorithm must name exactly one wrapper");
    await Assert.That(() => new AesGcmEnvelopeCipher("kv", new LocalAesKeyWrapper("kek-1", _kek), new AesGcmEnvelopeCipherOptions { OpenOnlyWrappers = [null!] }))
      .Throws<ArgumentException>();
  }

  [Test]
  public async Task Options_AnUnknownSealFormat_IsRejectedAsync() {
    await Assert.That(() => new AesGcmEnvelopeCipher("kv", new LocalAesKeyWrapper("kek-1", _kek), new AesGcmEnvelopeCipherOptions { SealFormatVersion = 3 }))
      .Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => new AesGcmEnvelopeCipher("kv", new LocalAesKeyWrapper("kek-1", _kek), new AesGcmEnvelopeCipherOptions { SealFormatVersion = 0 }))
      .Throws<ArgumentOutOfRangeException>();
  }

  // ---------------------------------------------------------------------------------------------
  // Mixed fleet: the previous release and this one, both directions, over the wire form
  // ---------------------------------------------------------------------------------------------

  [Test]
  public async Task MixedFleet_ThisReleaseOpensADescriptorThePreviousReleaseWroteAsync() {
    var sealedByPreviousRelease = PreviousRelease.Seal("kv-test", "kek-1", _kek, "from an old sender"u8.ToArray());
    var json = JsonSerializer.Serialize(sealedByPreviousRelease.Descriptor, PreviousReleaseJsonContext.Default.PreviousReleaseDescriptor);
    var options = JsonContextRegistry.CreateCombinedOptions();

    var descriptor = JsonSerializer.Deserialize<MessageBodyCipherDescriptor>(json, options)!;
    var opened = await new AesGcmEnvelopeCipher("kv-test", new LocalAesKeyWrapper("kek-1", _kek)).OpenAsync(sealedByPreviousRelease.Bytes, descriptor);

    await Assert.That(json).DoesNotContain("FormatVersion");
    await Assert.That(descriptor.FormatVersion).IsEqualTo(1);
    await Assert.That(descriptor.WrapAlgorithm).IsNull();
    await Assert.That(opened.ToArray()).IsEquivalentTo("from an old sender"u8.ToArray());
  }

  [Test]
  public async Task MixedFleet_ThePreviousReleaseOpensWhatThisReleaseSealsByDefault_IgnoringTheNewFieldsAsync() {
    var sealedBody = await new AesGcmEnvelopeCipher("kv-test", new LocalAesKeyWrapper("kek-1", _kek)).SealAsync("from a new sender"u8.ToArray());
    var json = JsonSerializer.Serialize(sealedBody.Descriptor, JsonContextRegistry.CreateCombinedOptions());

    var oldShape = JsonSerializer.Deserialize(json, PreviousReleaseJsonContext.Default.PreviousReleaseDescriptor)!;
    var opened = PreviousRelease.Open(sealedBody.Bytes.ToArray(), oldShape, _kek);

    await Assert.That(json).Contains("FormatVersion");
    await Assert.That(json).Contains("WrapAlgorithm");
    await Assert.That(opened).IsEquivalentTo("from a new sender"u8.ToArray());
  }

  [Test]
  public async Task MixedFleet_ThePreviousReleaseCannotOpenAFormat2Seal_WhichIsWhyFormat2IsOptInAsync() {
    var sealedBody = await _v2().SealAsync("format 2"u8.ToArray());
    var json = JsonSerializer.Serialize(sealedBody.Descriptor, JsonContextRegistry.CreateCombinedOptions());
    var oldShape = JsonSerializer.Deserialize(json, PreviousReleaseJsonContext.Default.PreviousReleaseDescriptor)!;

    await Assert.That(() => PreviousRelease.Open(sealedBody.Bytes.ToArray(), oldShape, _kek))
      .Throws<CryptographicException>()
      .Because("an old receiver fails closed on a format 2 body (an integrity dead letter, never a wrong body), so senders turn format 2 on only after every receiver reads it");
  }

  [Test]
  public async Task MixedFleet_TheWireFormRoundTripsBothFormatsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    foreach (var cipher in new[] { new AesGcmEnvelopeCipher("kv-test", new LocalAesKeyWrapper("kek-1", _kek)), _v2() }) {
      var sealedBody = await cipher.SealAsync("round trip"u8.ToArray());
      var json = JsonSerializer.Serialize(sealedBody.Descriptor, options);
      var back = JsonSerializer.Deserialize<MessageBodyCipherDescriptor>(json, options)!;

      await Assert.That(back.FormatVersion).IsEqualTo(sealedBody.Descriptor.FormatVersion);
      await Assert.That(back.WrapAlgorithm).IsEqualTo(sealedBody.Descriptor.WrapAlgorithm);
      await Assert.That((await cipher.OpenAsync(sealedBody.Bytes, back)).ToArray()).IsEquivalentTo("round trip"u8.ToArray());
    }
  }

  // A wrapper that delegates to another but reports a different wrap algorithm, to model a second wrap scheme.
  private sealed class RenamedWrapper(IMessageBodyKeyWrapper inner, string wrapAlgorithm) : IMessageBodyKeyWrapper {
    public string KeyId => inner.KeyId;
    public string WrapAlgorithm { get; } = wrapAlgorithm;
    public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default)
      => inner.WrapAsync(dataKey, associatedData, cancellationToken);
    public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default)
      => inner.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken);
  }
}

/// <summary>The descriptor exactly as the previous release declared it: five fields, no version, no wrap algorithm.</summary>
public sealed record PreviousReleaseDescriptor(string CipherName, string Algorithm, string KeyId, ReadOnlyMemory<byte> Nonce, ReadOnlyMemory<byte> WrappedKey);

/// <summary>The previous release's serializer for its descriptor, with the infrastructure context's settings.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PreviousReleaseDescriptor))]
public sealed partial class PreviousReleaseJsonContext : JsonSerializerContext;

/// <summary>
/// The body cipher and local key wrapper exactly as the previous release ran them (a55ecfb15), so the mixed-fleet tests
/// compare against the real old algorithm rather than against this release's idea of it.
/// </summary>
internal static class PreviousRelease {
  internal static (byte[] Bytes, PreviousReleaseDescriptor Descriptor) Seal(string cipherName, string keyId, byte[] kek, byte[] body) {
    var dataKey = RandomNumberGenerator.GetBytes(32);
    var nonce = RandomNumberGenerator.GetBytes(12);
    var wrapped = new byte[12 + 32 + 16];
    RandomNumberGenerator.Fill(wrapped.AsSpan(0, 12));
    using (var wrap = new AesGcm(kek, 16)) {
      wrap.Encrypt(wrapped.AsSpan(0, 12), dataKey, wrapped.AsSpan(12, 32), wrapped.AsSpan(44, 16), Encoding.UTF8.GetBytes("whizbang.body-key:" + keyId));
    }
    var sealedBytes = new byte[body.Length + 16];
    using (var aes = new AesGcm(dataKey, 16)) {
      aes.Encrypt(nonce, body, sealedBytes.AsSpan(0, body.Length), sealedBytes.AsSpan(body.Length), Encoding.UTF8.GetBytes($"whizbang.body:{cipherName}:{keyId}"));
    }
    return (sealedBytes, new PreviousReleaseDescriptor(cipherName, "AES-256-GCM", keyId, nonce, wrapped));
  }

  /// <summary>The previous release's descriptor as this release reads it off the wire.</summary>
  internal static MessageBodyCipherDescriptor ReadByThisRelease(PreviousReleaseDescriptor descriptor) =>
    JsonSerializer.Deserialize<MessageBodyCipherDescriptor>(
      JsonSerializer.Serialize(descriptor, PreviousReleaseJsonContext.Default.PreviousReleaseDescriptor),
      JsonContextRegistry.CreateCombinedOptions())!;

  internal static byte[] Open(byte[] sealedBytes, PreviousReleaseDescriptor descriptor, byte[] kek) {
    var wrapped = descriptor.WrappedKey.Span;
    var dataKey = new byte[wrapped.Length - 28];
    using (var unwrap = new AesGcm(kek, 16)) {
      unwrap.Decrypt(wrapped[..12], wrapped.Slice(12, dataKey.Length), wrapped[(12 + dataKey.Length)..], dataKey, Encoding.UTF8.GetBytes("whizbang.body-key:" + descriptor.KeyId));
    }
    var plaintext = new byte[sealedBytes.Length - 16];
    using var aes = new AesGcm(dataKey, 16);
    aes.Decrypt(descriptor.Nonce.Span, sealedBytes.AsSpan(0, plaintext.Length), sealedBytes.AsSpan(plaintext.Length), plaintext, Encoding.UTF8.GetBytes($"whizbang.body:{descriptor.CipherName}:{descriptor.KeyId}"));
    return plaintext;
  }
}
