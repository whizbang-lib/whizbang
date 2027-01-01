// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Core.Offloads;

/// <summary>
/// Wraps and unwraps per-body data keys with a key encryption key the body store never holds
/// (envelope encryption). The built-in <see cref="AesGcmEnvelopeCipher"/> mints a fresh data key
/// per body, seals the body with it, and carries the data key on the claim only in wrapped form.
/// Implement this over a vault or a cloud key service (the key never leaves it) or use
/// <see cref="LocalAesKeyWrapper"/> with a key you supply.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/AesGcmEnvelopeCipherTests.cs</tests>
public interface IMessageBodyKeyWrapper {
  /// <summary>Identifies the key encryption key on the claim; a vault key URI or a rotation label, never the key.</summary>
  string KeyId { get; }

  /// <summary>
  /// Names the wrap scheme (for example <see cref="LocalAesKeyWrapper.WRAP_ALGORITHM"/>), recorded on every descriptor
  /// so a cipher holding several wrappers opens each body with the one that wrapped it. One value per scheme, never per
  /// key: the key is <see cref="KeyId"/>.
  /// </summary>
  string WrapAlgorithm { get; }

  /// <summary>
  /// How many data keys one key encryption key may wrap before it must be rotated, or null when the scheme sets no
  /// such limit (a vault or key service that manages its own nonces). Every wrap is counted against it by
  /// <see cref="MessageBodyKeyWrapBudget"/>, which raises a health warning as the count approaches it.
  /// </summary>
  long? WrapLimit => null;

  /// <summary>Wraps a data key under the current key encryption key.</summary>
  /// <param name="dataKey">The per-body data key.</param>
  /// <param name="associatedData">What the wrap must authenticate beside the key id (the cipher binds its name and
  /// algorithms here); empty for a format 1 seal. A scheme that supports associated data binds it, so unwrapping with
  /// different associated data fails.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default);

  /// <summary>
  /// Unwraps a data key wrapped under the key encryption key identified by <paramref name="keyId"/>.
  /// Throws <see cref="CryptographicException"/> when the key is unknown or the wrapped key does not
  /// authenticate.
  /// </summary>
  /// <param name="wrappedDataKey">The wrapped data key from the claim.</param>
  /// <param name="keyId">The key identifier from the claim.</param>
  /// <param name="associatedData">The associated data the key was wrapped with.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default);
}

/// <summary>
/// A key wrapper over a key encryption key held in process: 32 bytes the host supplies (from its
/// secret store, never from source). Data keys are wrapped with AES-256-GCM under that key, so the
/// wrapped form authenticates and a wrong or rotated key fails to unwrap instead of yielding
/// garbage. Suitable for development and for hosts that manage their own key material; a vault
/// wrapper keeps the key out of the process entirely.
/// </summary>
/// <docs>fundamentals/offloads/message-body-store</docs>
public sealed class LocalAesKeyWrapper : IMessageBodyKeyWrapper {
#pragma warning disable CA1707
  /// <summary>
  /// The wrap algorithm this wrapper records: AES-256-GCM key wrapping with a random 96-bit nonce (the JOSE name).
  /// </summary>
  public const string WRAP_ALGORITHM = "A256GCMKW";
  /// <summary>
  /// The most data keys one key encryption key may wrap: 2^32, the NIST SP 800-38D limit for AES-GCM with random 96-bit
  /// nonces, past which the chance of a repeated nonce under one key is no longer negligible.
  /// </summary>
  public const long RANDOM_NONCE_WRAP_LIMIT = 1L << 32;
#pragma warning restore CA1707

  private const int KEY_BYTES = 32;
  private const int NONCE_BYTES = 12;
  private const int TAG_BYTES = 16;
  private readonly byte[] _keyEncryptionKey;

  /// <summary>Creates the wrapper over a 32-byte key encryption key.</summary>
  /// <param name="keyId">The identifier recorded on claims for this key.</param>
  /// <param name="keyEncryptionKey">The 32-byte key encryption key.</param>
  public LocalAesKeyWrapper(string keyId, ReadOnlyMemory<byte> keyEncryptionKey) {
    ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
    if (keyEncryptionKey.Length != KEY_BYTES) {
      throw new ArgumentException($"The key encryption key must be {KEY_BYTES} bytes (AES-256); got {keyEncryptionKey.Length}.", nameof(keyEncryptionKey));
    }
    KeyId = keyId;
    _keyEncryptionKey = keyEncryptionKey.ToArray();
  }

  /// <inheritdoc />
  public string KeyId { get; }

  /// <inheritdoc />
  public string WrapAlgorithm => WRAP_ALGORITHM;

  /// <inheritdoc />
  public long? WrapLimit => RANDOM_NONCE_WRAP_LIMIT;

  /// <inheritdoc />
  public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    var wrapped = new byte[NONCE_BYTES + dataKey.Length + TAG_BYTES];
    var nonce = wrapped.AsSpan(0, NONCE_BYTES);
    RandomNumberGenerator.Fill(nonce);
    using var aes = new AesGcm(_keyEncryptionKey, TAG_BYTES);
    aes.Encrypt(nonce, dataKey.Span, wrapped.AsSpan(NONCE_BYTES, dataKey.Length), wrapped.AsSpan(NONCE_BYTES + dataKey.Length, TAG_BYTES), _associatedData(associatedData));
    return ValueTask.FromResult<ReadOnlyMemory<byte>>(wrapped);
  }

  /// <inheritdoc />
  public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) {
    cancellationToken.ThrowIfCancellationRequested();
    if (!string.Equals(keyId, KeyId, StringComparison.Ordinal)) {
      throw new CryptographicException($"The claim was sealed under key '{keyId}', but this wrapper holds '{KeyId}'.");
    }
    if (wrappedDataKey.Length <= NONCE_BYTES + TAG_BYTES) {
      throw new CryptographicException("The wrapped data key is too short to carry a nonce, a key, and a tag.");
    }
    var span = wrappedDataKey.Span;
    var keyLength = span.Length - NONCE_BYTES - TAG_BYTES;
    var dataKey = new byte[keyLength];
    using var aes = new AesGcm(_keyEncryptionKey, TAG_BYTES);
    aes.Decrypt(span[..NONCE_BYTES], span.Slice(NONCE_BYTES, keyLength), span[(NONCE_BYTES + keyLength)..], dataKey, _associatedData(associatedData));
    return ValueTask.FromResult<ReadOnlyMemory<byte>>(dataKey);
  }

  // The key id alone for a format 1 seal (exactly the previous release's wrap); otherwise the key id, a zero byte, and
  // the caller's associated data.
  private byte[] _associatedData(ReadOnlyMemory<byte> associatedData) {
    var keyLabel = System.Text.Encoding.UTF8.GetBytes("whizbang.body-key:" + KeyId);
    if (associatedData.IsEmpty) {
      return keyLabel;
    }
    var bound = new byte[keyLabel.Length + 1 + associatedData.Length];
    keyLabel.CopyTo(bound, 0);
    associatedData.Span.CopyTo(bound.AsSpan(keyLabel.Length + 1));
    return bound;
  }
}
