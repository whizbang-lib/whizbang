// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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

  /// <inheritdoc />
  public ProtectedFieldEnvelope Encrypt(SubjectKey key, ReadOnlySpan<byte> plaintext) => throw new NotImplementedException();

  /// <inheritdoc />
  public byte[] Decrypt(SubjectKey key, ProtectedFieldEnvelope envelope) => throw new NotImplementedException();
}
