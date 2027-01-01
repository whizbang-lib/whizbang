// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Core.Offloads;

/// <summary>
/// A keyring of local key encryption keys: seals under the current key and opens under the current key or any retired
/// one, chosen by the key id the claim names (#2792).
/// </summary>
/// <remarks>
/// <para>
/// A body opens only under the key its claim names, so a rotation needs the old key kept for as long as bodies sealed
/// under it are retained. This wrapper composes <see cref="LocalAesKeyWrapper"/>s: wrap always goes to the current key,
/// unwrap goes to whichever key the claim's id names, and an id the keyring does not hold is a
/// <see cref="CryptographicException"/> naming it, which the receiver dead-letters as an integrity failure rather than
/// a guess. Any number of keys may be retired; a retired key can be dropped once no stored body needs it, which
/// <see cref="AesGcmEnvelopeCipher.RewrapAsync"/> brings about for format 2 bodies.
/// </para>
/// <para>
/// Two keys under one id are rejected at construction: they would make a claim's key id ambiguous.
/// </para>
/// </remarks>
/// <docs>fundamentals/offloads/message-body-store#cipher-from-settings</docs>
/// <docs>fundamentals/security/cryptography#keyring</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/RotatingAesKeyWrapperTests.cs</tests>
/// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs</tests>
public sealed class RotatingAesKeyWrapper : IMessageBodyKeyWrapper {
  private readonly LocalAesKeyWrapper _current;
  private readonly Dictionary<string, LocalAesKeyWrapper> _byKeyId = new(StringComparer.Ordinal);

  /// <summary>
  /// Creates a keyring of the current key and the retired keys that still open what they sealed.
  /// </summary>
  /// <param name="current">The key new bodies are sealed under.</param>
  /// <param name="retiredKeys">Keys that open what they sealed and never seal; none outside a rotation.</param>
  /// <exception cref="ArgumentException">Two keys share an id, or a key is not 32 bytes.</exception>
  public RotatingAesKeyWrapper(AesKeyEncryptionKey current, IEnumerable<AesKeyEncryptionKey> retiredKeys) {
    ArgumentNullException.ThrowIfNull(current);
    ArgumentNullException.ThrowIfNull(retiredKeys);
    _current = new LocalAesKeyWrapper(current.KeyId, current.KeyEncryptionKey);
    _byKeyId.Add(_current.KeyId, _current);
    var retired = new List<string>();
    foreach (var key in retiredKeys) {
      if (key is null) {
        throw new ArgumentException("A retired key is null.", nameof(retiredKeys));
      }
      if (!_byKeyId.TryAdd(key.KeyId, new LocalAesKeyWrapper(key.KeyId, key.KeyEncryptionKey))) {
        throw new ArgumentException(
          $"Two keys use the key id '{key.KeyId}'; two keys under one label would make every claim's key id ambiguous.",
          nameof(retiredKeys));
      }
      retired.Add(key.KeyId);
    }
    RetiredKeyIds = retired;
  }

  /// <summary>
  /// Creates the wrapper for a rotation window of one previous key. <paramref name="previousKeyId"/> and
  /// <paramref name="previousKeyEncryptionKey"/> are given together during a rotation window and omitted together
  /// outside one; <see cref="RotatingAesKeyWrapper(AesKeyEncryptionKey, IEnumerable{AesKeyEncryptionKey})"/> takes
  /// any number of retired keys.
  /// </summary>
  /// <exception cref="ArgumentException">
  /// Half a window was given, or the previous label equals the current one.
  /// </exception>
  public RotatingAesKeyWrapper(
      string currentKeyId,
      ReadOnlyMemory<byte> currentKeyEncryptionKey,
      string? previousKeyId,
      ReadOnlyMemory<byte>? previousKeyEncryptionKey)
    : this(new AesKeyEncryptionKey(currentKeyId, currentKeyEncryptionKey), _previous(previousKeyId, previousKeyEncryptionKey)) { }

  private static AesKeyEncryptionKey[] _previous(string? previousKeyId, ReadOnlyMemory<byte>? previousKeyEncryptionKey) {
    var hasPreviousId = !string.IsNullOrWhiteSpace(previousKeyId);
    if (hasPreviousId != previousKeyEncryptionKey.HasValue) {
      throw new ArgumentException(
        "A rotation window needs both the previous key id and the previous key encryption key, or neither.",
        hasPreviousId ? nameof(previousKeyEncryptionKey) : nameof(previousKeyId));
    }
    return hasPreviousId ? [new AesKeyEncryptionKey(previousKeyId!, previousKeyEncryptionKey!.Value)] : [];
  }

  /// <summary>The ids of the retired keys, in the order given; a key not referenced by any stored body can be dropped.</summary>
  public IReadOnlyList<string> RetiredKeyIds { get; }

  /// <inheritdoc />
  public string KeyId => _current.KeyId;

  /// <inheritdoc />
  public string WrapAlgorithm => LocalAesKeyWrapper.WRAP_ALGORITHM;

  /// <inheritdoc />
  public long? WrapLimit => _current.WrapLimit;

  /// <inheritdoc />
  public ValueTask<ReadOnlyMemory<byte>> WrapAsync(ReadOnlyMemory<byte> dataKey, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default)
    => _current.WrapAsync(dataKey, associatedData, cancellationToken);

  /// <inheritdoc />
  public ValueTask<ReadOnlyMemory<byte>> UnwrapAsync(ReadOnlyMemory<byte> wrappedDataKey, string keyId, ReadOnlyMemory<byte> associatedData, CancellationToken cancellationToken = default) {
    if (_byKeyId.TryGetValue(keyId, out var key)) {
      return key.UnwrapAsync(wrappedDataKey, keyId, associatedData, cancellationToken);
    }
    throw new CryptographicException(
      RetiredKeyIds.Count == 0
        ? $"The claim was sealed under key '{keyId}', but this wrapper holds '{_current.KeyId}' and no retired key."
        : $"The claim was sealed under key '{keyId}', but this wrapper holds '{_current.KeyId}' and the retired keys {string.Join(", ", RetiredKeyIds.Select(static id => $"'{id}'"))}.");
  }
}

/// <summary>A local key encryption key and the id claims record for it.</summary>
/// <param name="KeyId">The rotation label recorded on every claim sealed under the key; never the key.</param>
/// <param name="KeyEncryptionKey">The 32-byte AES-256 key encryption key.</param>
/// <docs>fundamentals/security/cryptography#keyring</docs>
public sealed record AesKeyEncryptionKey(string KeyId, ReadOnlyMemory<byte> KeyEncryptionKey);
