// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The ciphertext of one protected value and what it takes to open it, except the key: the key's opaque id and version,
/// the algorithm and the nonce. The subject, class and purpose are not in it, so a key can move between stores without the
/// data being rewritten.
/// </summary>
/// <param name="DekId">The id of the key the value was sealed under.</param>
/// <param name="KeyVersion">The key's version.</param>
/// <param name="Algorithm">The algorithm, for example <see cref="AesGcmFieldCipher.ALGORITHM"/>.</param>
/// <param name="Nonce">The nonce.</param>
/// <param name="Ciphertext">The ciphertext followed by the authentication tag.</param>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/AesGcmFieldCipherTests.cs</tests>
public sealed record ProtectedFieldEnvelope(Guid DekId, int KeyVersion, string Algorithm, byte[] Nonce, byte[] Ciphertext);

/// <summary>Seals and opens one protected value under a subject key.</summary>
/// <docs>fundamentals/security/subject-data-protection#the-field-envelope</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/AesGcmFieldCipherTests.cs</tests>
public interface IFieldCipher {
  /// <summary>Seals <paramref name="plaintext"/> under <paramref name="key"/>.</summary>
  /// <param name="key">The subject key.</param>
  /// <param name="plaintext">The value's serialized bytes.</param>
  /// <returns>The envelope.</returns>
  ProtectedFieldEnvelope Encrypt(SubjectKey key, ReadOnlySpan<byte> plaintext);

  /// <summary>Opens <paramref name="envelope"/> with <paramref name="key"/>.</summary>
  /// <param name="key">The subject key the envelope names.</param>
  /// <param name="envelope">The envelope.</param>
  /// <returns>The value's serialized bytes.</returns>
  /// <exception cref="System.Security.Cryptography.CryptographicException">The envelope does not authenticate under the key.</exception>
  byte[] Decrypt(SubjectKey key, ProtectedFieldEnvelope envelope);
}
