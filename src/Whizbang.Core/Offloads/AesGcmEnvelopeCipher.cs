// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Whizbang.Core.Offloads;

/// <summary>
/// The built-in body cipher (issue #704): AES-256-GCM with envelope encryption. Every body gets a
/// fresh 32-byte data key and a fresh 12-byte nonce; the data key is wrapped by an
/// <see cref="IMessageBodyKeyWrapper"/> and travels on the claim in wrapped form only. The stored
/// bytes are ciphertext followed by the 16-byte authentication tag, so the body's integrity is
/// checked by the tag when it is opened, after the claim hash has already verified the stored
/// bytes.
/// </summary>
/// <remarks>
/// <para>
/// The descriptor is versioned (#2793). Format 1 binds the cipher name and key identifier into the
/// body's tag, so a sealed body cannot be replayed under a different cipher registration or key
/// label. Format 2 binds the cipher name, the body algorithm and the key-wrap algorithm into both the
/// body's tag and the wrapped key, so every algorithm a stored body names is authenticated, and
/// leaves the key identifier out of the body's tag so the data key can be re-wrapped under a newer
/// key encryption key without touching the body. Both formats open; which one new seals use is
/// <see cref="AesGcmEnvelopeCipherOptions.SealFormatVersion"/>.
/// </para>
/// <para>
/// One cipher can hold several key wrappers, one per wrap algorithm: it seals with the wrapper it was
/// created with and opens with whichever wrapper the descriptor names, so a deployment can move to a
/// new wrap scheme (a vault, a post-quantum key encapsulation) while bodies sealed under the old one
/// still open. A format 1 descriptor written by a release that did not record the wrap algorithm is
/// tried under each wrapper, the sealing one first, and the tag decides.
/// </para>
/// <para>
/// Allocation-light and trim-safe: <see cref="AesGcm"/> is a platform primitive, the descriptor is
/// a plain record, no reflection anywhere. Size overhead per body is the 16-byte tag.
/// </para>
/// </remarks>
/// <docs>fundamentals/offloads/message-body-store</docs>
/// <docs>fundamentals/security/cryptography#descriptor-format</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/AesGcmEnvelopeCipherTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/Offloads/BodyCipherDescriptorFormatTests.cs</tests>
public sealed class AesGcmEnvelopeCipher : IMessageBodyCipher {
#pragma warning disable CA1707
  /// <summary>The algorithm identifier recorded on descriptors this cipher produces.</summary>
  public const string ALGORITHM = "AES-256-GCM";
#pragma warning restore CA1707

  private const int DATA_KEY_BYTES = 32;
  private const int NONCE_BYTES = 12;
  private const int TAG_BYTES = 16;
  private readonly IMessageBodyKeyWrapper _keyWrapper;
  private readonly IMessageBodyKeyWrapper[] _wrappers;
  private readonly int _sealFormatVersion;
  private readonly MessageBodyKeyWrapBudget? _wrapBudget;

  /// <summary>Creates the cipher under a registered name with the wrapper that protects data keys, sealing format 1.</summary>
  /// <param name="cipherName">The name sender and receiver register the cipher under.</param>
  /// <param name="keyWrapper">The key encryption key holder that wraps per-body data keys.</param>
  public AesGcmEnvelopeCipher(string cipherName, IMessageBodyKeyWrapper keyWrapper)
    : this(cipherName, keyWrapper, options: null) { }

  /// <summary>Creates the cipher under a registered name with the wrapper that protects data keys.</summary>
  /// <param name="cipherName">The name sender and receiver register the cipher under.</param>
  /// <param name="keyWrapper">The key encryption key holder that wraps per-body data keys; new seals use it.</param>
  /// <param name="options">The seal format and any further wrappers that open older bodies; null for the defaults.</param>
  /// <exception cref="ArgumentException">A further wrapper is null, or two wrappers share a wrap algorithm.</exception>
  /// <exception cref="ArgumentOutOfRangeException">The seal format is not one this release writes.</exception>
  public AesGcmEnvelopeCipher(string cipherName, IMessageBodyKeyWrapper keyWrapper, AesGcmEnvelopeCipherOptions? options) {
    ArgumentException.ThrowIfNullOrWhiteSpace(cipherName);
    ArgumentNullException.ThrowIfNull(keyWrapper);
    options ??= new AesGcmEnvelopeCipherOptions();
    if (options.EffectiveSealFormatVersion is not (MessageBodyCipherDescriptor.FORMAT_VERSION_1 or MessageBodyCipherDescriptor.FORMAT_VERSION_2)) {
      throw new ArgumentOutOfRangeException(nameof(options), options.EffectiveSealFormatVersion,
        $"The seal format must be {MessageBodyCipherDescriptor.FORMAT_VERSION_1} or {MessageBodyCipherDescriptor.FORMAT_VERSION_2}.");
    }
    var wrappers = new List<IMessageBodyKeyWrapper> { keyWrapper };
    foreach (var wrapper in options.OpenOnlyWrappers) {
      if (wrapper is null) {
        throw new ArgumentException("An open-only key wrapper is null.", nameof(options));
      }
      if (wrappers.Exists(held => string.Equals(held.WrapAlgorithm, wrapper.WrapAlgorithm, StringComparison.Ordinal))) {
        throw new ArgumentException(
          $"Two key wrappers use the wrap algorithm '{wrapper.WrapAlgorithm}'; a descriptor's wrap algorithm must name exactly one. Put every key of one scheme in one wrapper (a keyring).",
          nameof(options));
      }
      wrappers.Add(wrapper);
    }
    CipherName = cipherName;
    _keyWrapper = keyWrapper;
    _wrappers = [.. wrappers];
    _sealFormatVersion = options.EffectiveSealFormatVersion;
    _wrapBudget = options.WrapBudget;
  }

  /// <inheritdoc />
  public string CipherName { get; }

  /// <inheritdoc />
  public async ValueTask<SealedBody> SealAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default) {
    var dataKey = new byte[DATA_KEY_BYTES];
    RandomNumberGenerator.Fill(dataKey);
    var nonce = new byte[NONCE_BYTES];
    RandomNumberGenerator.Fill(nonce);
    var keyId = _keyWrapper.KeyId;
    var wrapAlgorithm = _keyWrapper.WrapAlgorithm;
    var wrappedKey = await _keyWrapper.WrapAsync(dataKey, _wrapContext(_sealFormatVersion, wrapAlgorithm), cancellationToken).ConfigureAwait(false);
    _wrapBudget?.RecordWrap(_keyWrapper);

    var sealedBytes = new byte[body.Length + TAG_BYTES];
    using (var aes = new AesGcm(dataKey, TAG_BYTES)) {
      aes.Encrypt(nonce, body.Span, sealedBytes.AsSpan(0, body.Length), sealedBytes.AsSpan(body.Length, TAG_BYTES),
        _bodyAssociatedData(_sealFormatVersion, keyId, wrapAlgorithm));
    }
    CryptographicOperations.ZeroMemory(dataKey);

    return new SealedBody(sealedBytes,
      new MessageBodyCipherDescriptor(CipherName, ALGORITHM, keyId, nonce, wrappedKey) {
        FormatVersion = _sealFormatVersion,
        WrapAlgorithm = wrapAlgorithm,
      });
  }

  /// <inheritdoc />
  public async ValueTask<ReadOnlyMemory<byte>> OpenAsync(ReadOnlyMemory<byte> sealedBody, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(descriptor);
    if (!string.Equals(descriptor.Algorithm, ALGORITHM, StringComparison.Ordinal)) {
      throw new CryptographicException($"Descriptor algorithm '{descriptor.Algorithm}' is not {ALGORITHM}.");
    }
    if (descriptor.Nonce.Length != NONCE_BYTES) {
      throw new CryptographicException($"Descriptor nonce must be {NONCE_BYTES} bytes; got {descriptor.Nonce.Length}.");
    }
    if (sealedBody.Length < TAG_BYTES) {
      throw new CryptographicException("The sealed body is too short to carry an authentication tag.");
    }

    CryptographicException? firstFailure = null;
    foreach (var wrapper in _wrappersFor(descriptor)) {
      try {
        return await _openWithAsync(wrapper, sealedBody, descriptor, cancellationToken).ConfigureAwait(false);
      } catch (CryptographicException ex) {
        // Only a format 1 descriptor that names no wrap algorithm reaches a second wrapper; the tag decides.
        firstFailure ??= ex;
      }
    }
    throw firstFailure!;
  }

  /// <summary>
  /// Re-wraps a format 2 body's data key under the current key of the wrapper that wrapped it, without touching the
  /// body: the returned descriptor differs only in <see cref="MessageBodyCipherDescriptor.KeyId"/> and
  /// <see cref="MessageBodyCipherDescriptor.WrappedKey"/>, so the stored bytes and their claim hash stay valid. Once no
  /// stored descriptor names a retired key, that key can be dropped from the keyring (#2792).
  /// </summary>
  /// <param name="descriptor">A descriptor this cipher sealed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The re-wrapped descriptor, or <paramref name="descriptor"/> itself when it is already under the current key.</returns>
  /// <exception cref="NotSupportedException">A format 1 descriptor: its body's tag binds the key id, so a new key id would not open it.</exception>
  /// <exception cref="CryptographicException">The descriptor is another cipher's, was altered, or names a key this cipher no longer holds.</exception>
  /// <docs>fundamentals/security/cryptography#keyring</docs>
  /// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs</tests>
  public async ValueTask<MessageBodyCipherDescriptor> RewrapAsync(MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(descriptor);
    if (!string.Equals(descriptor.CipherName, CipherName, StringComparison.Ordinal)
        || !string.Equals(descriptor.Algorithm, ALGORITHM, StringComparison.Ordinal)) {
      throw new CryptographicException(
        $"The descriptor under key '{descriptor.KeyId}' is for cipher '{descriptor.CipherName}' ({descriptor.Algorithm}), not '{CipherName}' ({ALGORITHM}).");
    }
    var wrapper = _wrappersFor(descriptor)[0];
    if (descriptor.FormatVersion == MessageBodyCipherDescriptor.FORMAT_VERSION_1) {
      throw new NotSupportedException(
        $"The body under key '{descriptor.KeyId}' is descriptor format 1, whose tag binds the key id: re-wrapping it under another key would leave it unopenable. Keep key '{descriptor.KeyId}' until the body expires.");
    }
    if (string.Equals(descriptor.KeyId, wrapper.KeyId, StringComparison.Ordinal)) {
      return descriptor;
    }
    var context = _wrapContext(descriptor.FormatVersion, descriptor.WrapAlgorithm!);
    var dataKey = await wrapper.UnwrapAsync(descriptor.WrappedKey, descriptor.KeyId, context, cancellationToken).ConfigureAwait(false);
    try {
      var keyId = wrapper.KeyId;
      var wrappedKey = await wrapper.WrapAsync(dataKey, context, cancellationToken).ConfigureAwait(false);
      _wrapBudget?.RecordWrap(wrapper);
      return descriptor with { KeyId = keyId, WrappedKey = wrappedKey };
    } finally {
      CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(dataKey).Span);
    }
  }

  // The wrappers that may hold the descriptor's data key: the one its wrap algorithm names, or, for a format 1
  // descriptor written before the wrap algorithm was recorded, every wrapper with the sealing one first.
  private IMessageBodyKeyWrapper[] _wrappersFor(MessageBodyCipherDescriptor descriptor) {
    var version = descriptor.FormatVersion;
    if (version is not (MessageBodyCipherDescriptor.FORMAT_VERSION_1 or MessageBodyCipherDescriptor.FORMAT_VERSION_2)) {
      throw new CryptographicException(
        $"The body under key '{descriptor.KeyId}' was sealed in descriptor format {version}; this release reads formats {MessageBodyCipherDescriptor.FORMAT_VERSION_1} and {MessageBodyCipherDescriptor.FORMAT_VERSION_2}. The sender runs a newer release than this receiver.");
    }
    if (descriptor.WrapAlgorithm is null) {
      return version == MessageBodyCipherDescriptor.FORMAT_VERSION_2
        ? throw new CryptographicException($"The format 2 descriptor under key '{descriptor.KeyId}' names no wrap algorithm; format 2 always records one, so the descriptor was altered.")
        : _wrappers;
    }
    var named = Array.Find(_wrappers, wrapper => string.Equals(wrapper.WrapAlgorithm, descriptor.WrapAlgorithm, StringComparison.Ordinal));
    return named is not null ? [named] : throw new CryptographicException(
      $"The body under key '{descriptor.KeyId}' was wrapped with '{descriptor.WrapAlgorithm}', but cipher '{CipherName}' holds no key wrapper for it (it holds {string.Join(", ", _wrappers.Select(static w => $"'{w.WrapAlgorithm}'"))}).");
  }

  private async ValueTask<ReadOnlyMemory<byte>> _openWithAsync(IMessageBodyKeyWrapper wrapper, ReadOnlyMemory<byte> sealedBody, MessageBodyCipherDescriptor descriptor, CancellationToken cancellationToken) {
    var wrapAlgorithm = descriptor.WrapAlgorithm ?? wrapper.WrapAlgorithm;
    var dataKey = await wrapper.UnwrapAsync(descriptor.WrappedKey, descriptor.KeyId, _wrapContext(descriptor.FormatVersion, wrapAlgorithm), cancellationToken).ConfigureAwait(false);
    try {
      // AES-GCM also accepts 16- and 24-byte keys, so the length is the only thing that holds the
      // descriptor's AES-256 claim on the open path (#2789).
      if (dataKey.Length != DATA_KEY_BYTES) {
        throw new CryptographicException(
          $"The data key unwrapped under key '{descriptor.KeyId}' is {dataKey.Length} bytes; {ALGORITHM} needs {DATA_KEY_BYTES}. The key wrapper is misbehaving or the descriptor is not what it claims.");
      }
      var plaintextLength = sealedBody.Length - TAG_BYTES;
      var plaintext = new byte[plaintextLength];
      using var aes = new AesGcm(dataKey.Span, TAG_BYTES);
      aes.Decrypt(descriptor.Nonce.Span, sealedBody.Span[..plaintextLength], sealedBody.Span[plaintextLength..], plaintext,
        _bodyAssociatedData(descriptor.FormatVersion, descriptor.KeyId, wrapAlgorithm));
      return plaintext;
    } finally {
      // The wrapper handed this buffer over for this open alone; zero it in place, not a copy.
      CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(dataKey).Span);
    }
  }

  // Format 1 binds the cipher name and key id. Format 2 binds the cipher name and both algorithms, and leaves the key id
  // out so a re-wrap under a newer key encryption key does not invalidate the tag.
  private byte[] _bodyAssociatedData(int formatVersion, string keyId, string wrapAlgorithm) =>
    formatVersion == MessageBodyCipherDescriptor.FORMAT_VERSION_1
      ? Encoding.UTF8.GetBytes($"whizbang.body:{CipherName}:{keyId}")
      : Encoding.UTF8.GetBytes($"whizbang.body:v2:{CipherName}:{ALGORITHM}:{wrapAlgorithm}");

  // What the wrapper authenticates beside its own key id: nothing for format 1 (exactly the previous release's wrap), the
  // cipher name and both algorithms for format 2.
  private ReadOnlyMemory<byte> _wrapContext(int formatVersion, string wrapAlgorithm) =>
    formatVersion == MessageBodyCipherDescriptor.FORMAT_VERSION_1
      ? ReadOnlyMemory<byte>.Empty
      : Encoding.UTF8.GetBytes($"whizbang.body-key:v2:{CipherName}:{ALGORITHM}:{wrapAlgorithm}");
}

/// <summary>How an <see cref="AesGcmEnvelopeCipher"/> seals, and which further key wrappers it opens with.</summary>
/// <docs>fundamentals/security/cryptography#descriptor-format</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/BodyCipherDescriptorFormatTests.cs</tests>
public sealed class AesGcmEnvelopeCipherOptions {
  /// <summary>
  /// The descriptor format every seal uses when <see cref="SealFormatVersion"/> is not set: format 2, which authenticates
  /// the algorithms a descriptor names and lets data keys be re-wrapped under a newer key. While
  /// <see cref="RELEASE_COMPATIBILITY_SEAL_FORMAT_PIN"/> is set, it is not yet effective.
  /// </summary>
  public const int DEFAULT_SEAL_FORMAT_VERSION = MessageBodyCipherDescriptor.FORMAT_VERSION_2;

  /// <summary>
  /// RELEASE-COMPATIBILITY PIN: the format an unset <see cref="SealFormatVersion"/> seals in this release, so a rolling
  /// deploy never sends format 2 to a receiver on an earlier release, which cannot open it. The next release sets this to
  /// null, and <see cref="DEFAULT_SEAL_FORMAT_VERSION"/> becomes effective. An explicit <see cref="SealFormatVersion"/> is
  /// never pinned.
  /// </summary>
  internal static readonly int? RELEASE_COMPATIBILITY_SEAL_FORMAT_PIN = MessageBodyCipherDescriptor.FORMAT_VERSION_1;

  /// <summary>
  /// The descriptor format new seals use: <see cref="MessageBodyCipherDescriptor.FORMAT_VERSION_1"/>, which every
  /// receiver opens including releases that predate format 2, or <see cref="MessageBodyCipherDescriptor.FORMAT_VERSION_2"/>,
  /// which authenticates the algorithms a descriptor names and allows re-wrap. DEFAULT: null, meaning
  /// <see cref="DEFAULT_SEAL_FORMAT_VERSION"/> (2), which this release still seals as format 1; see
  /// <see cref="EffectiveSealFormatVersion"/>. Set 2 explicitly once every receiver of this sender runs a release that
  /// reads it: a receiver that predates it fails closed on a format 2 body and dead-letters it as an integrity failure.
  /// </summary>
  public int? SealFormatVersion { get; init; }

  /// <summary>
  /// The format a seal actually uses: <see cref="SealFormatVersion"/> when set; otherwise the release-compatibility pin
  /// (format 1 in this release); otherwise <see cref="DEFAULT_SEAL_FORMAT_VERSION"/>.
  /// </summary>
  public int EffectiveSealFormatVersion => ResolveSealFormatVersion(SealFormatVersion, RELEASE_COMPATIBILITY_SEAL_FORMAT_PIN);

  /// <summary>The configured format, else the pin, else the declared default.</summary>
  internal static int ResolveSealFormatVersion(int? configured, int? pin) => configured ?? pin ?? DEFAULT_SEAL_FORMAT_VERSION;

  /// <summary>
  /// Further key wrappers, each with its own wrap algorithm, that open bodies sealed under them but never seal; for a
  /// move from one wrap scheme to another. DEFAULT: none.
  /// </summary>
  public IReadOnlyList<IMessageBodyKeyWrapper> OpenOnlyWrappers { get; init; } = [];

  /// <summary>
  /// Where every wrap this cipher makes is counted against its key's limit; the registrations pass the shared
  /// <see cref="MessageBodyKeyWrapBudget"/>. DEFAULT: null (not counted).
  /// </summary>
  public MessageBodyKeyWrapBudget? WrapBudget { get; init; }
}
