// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The built-in <see cref="IFieldCipher"/>: AES-256-GCM with a random 96-bit nonce per value and a 128-bit tag. The key
/// id, version and algorithm are bound as associated data, so an envelope cannot be opened as if another key had sealed it.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/AesGcmFieldCipherTests.cs</tests>
public sealed class AesGcmFieldCipher : IFieldCipher {
#pragma warning disable CA1707
  /// <summary>The algorithm this cipher records (the JOSE name).</summary>
  public const string ALGORITHM = "A256GCM";
#pragma warning restore CA1707

  private const int NONCE_BYTES = 12;
  private const int TAG_BYTES = 16;

  /// <inheritdoc />
  public ProtectedFieldEnvelope Encrypt(SubjectKey key, ReadOnlySpan<byte> plaintext) {
    ArgumentNullException.ThrowIfNull(key);
    var nonce = RandomNumberGenerator.GetBytes(NONCE_BYTES);
    var sealedBytes = new byte[plaintext.Length + TAG_BYTES];
    using var aes = new AesGcm(key.Material.Span, TAG_BYTES);
    aes.Encrypt(nonce, plaintext, sealedBytes.AsSpan(0, plaintext.Length), sealedBytes.AsSpan(plaintext.Length),
      _associatedData(key.DekId, key.Version, ALGORITHM));
    return new ProtectedFieldEnvelope(key.DekId, key.Version, ALGORITHM, nonce, sealedBytes);
  }

  /// <inheritdoc />
  public byte[] Decrypt(SubjectKey key, ProtectedFieldEnvelope envelope) {
    ArgumentNullException.ThrowIfNull(key);
    ArgumentNullException.ThrowIfNull(envelope);
    if (!string.Equals(envelope.Algorithm, ALGORITHM, StringComparison.Ordinal) || envelope.Ciphertext.Length < TAG_BYTES) {
      throw new CryptographicException($"A protected value sealed with '{envelope.Algorithm}' cannot be opened by {ALGORITHM}.");
    }
    var length = envelope.Ciphertext.Length - TAG_BYTES;
    var plaintext = new byte[length];
    using var aes = new AesGcm(key.Material.Span, TAG_BYTES);
    aes.Decrypt(envelope.Nonce, envelope.Ciphertext.AsSpan(0, length), envelope.Ciphertext.AsSpan(length), plaintext,
      _associatedData(envelope.DekId, envelope.KeyVersion, envelope.Algorithm));
    return plaintext;
  }

  // The key id, version and algorithm as the tag authenticates them: 16 bytes of id, 4 of version, then the name.
  private static byte[] _associatedData(Guid dekId, int version, string algorithm) {
    var name = System.Text.Encoding.UTF8.GetBytes(algorithm);
    var data = new byte[20 + name.Length];
    dekId.TryWriteBytes(data);
    System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), version);
    name.CopyTo(data, 20);
    return data;
  }
}
