// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="AesGcmFieldCipher"/>.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/AesGcmFieldCipher.cs</code-under-test>
public class AesGcmFieldCipherTests {
  private static readonly byte[] _plaintext = Encoding.UTF8.GetBytes("\"Ada Lovelace\"");

  [Test]
  public async Task Encrypt_ThenDecrypt_ReturnsThePlaintext_AndTheEnvelopeNamesTheKeyAsync() {
    var cipher = new AesGcmFieldCipher();
    var key = SubjectKey.CreateRandom();

    var envelope = cipher.Encrypt(key, _plaintext);

    await Assert.That(envelope.DekId).IsEqualTo(key.DekId);
    await Assert.That(envelope.KeyVersion).IsEqualTo(key.Version);
    await Assert.That(envelope.Algorithm).IsEqualTo(AesGcmFieldCipher.ALGORITHM);
    await Assert.That(envelope.Nonce.Length).IsEqualTo(12);
    await Assert.That(envelope.Ciphertext.Length).IsEqualTo(_plaintext.Length + 16);
    await Assert.That(cipher.Decrypt(key, envelope).AsSpan().SequenceEqual(_plaintext)).IsTrue();
  }

  [Test]
  public async Task Encrypt_TheSameValueTwice_GivesDifferentCiphertextAsync() {
    var cipher = new AesGcmFieldCipher();
    var key = SubjectKey.CreateRandom();

    var first = cipher.Encrypt(key, _plaintext);
    var second = cipher.Encrypt(key, _plaintext);

    await Assert.That(first.Nonce.AsSpan().SequenceEqual(second.Nonce)).IsFalse();
    await Assert.That(first.Ciphertext.AsSpan().SequenceEqual(second.Ciphertext)).IsFalse();
  }

  [Test]
  public async Task Decrypt_WithAnotherKey_FailsAuthenticationAsync() {
    var cipher = new AesGcmFieldCipher();
    var envelope = cipher.Encrypt(SubjectKey.CreateRandom(), _plaintext);
    var other = SubjectKey.CreateRandom();

    await Assert.That(() => cipher.Decrypt(other, envelope)).Throws<CryptographicException>();
  }

  [Test]
  public async Task Decrypt_ATamperedCiphertext_FailsAuthenticationAsync() {
    var cipher = new AesGcmFieldCipher();
    var key = SubjectKey.CreateRandom();
    var envelope = cipher.Encrypt(key, _plaintext);
    envelope.Ciphertext[0] ^= 0xFF;

    await Assert.That(() => cipher.Decrypt(key, envelope)).Throws<CryptographicException>();
  }

  [Test]
  public async Task Decrypt_AnEnvelopeRelabeledWithAnotherVersion_FailsAuthenticationAsync() {
    var cipher = new AesGcmFieldCipher();
    var key = SubjectKey.CreateRandom();
    var envelope = cipher.Encrypt(key, _plaintext) with { KeyVersion = 2 };

    await Assert.That(() => cipher.Decrypt(key, envelope)).Throws<CryptographicException>();
  }

  [Test]
  public async Task Decrypt_AnotherAlgorithm_IsRefusedAsync() {
    var cipher = new AesGcmFieldCipher();
    var key = SubjectKey.CreateRandom();
    var envelope = cipher.Encrypt(key, _plaintext) with { Algorithm = "XC20P" };

    await Assert.That(() => cipher.Decrypt(key, envelope)).Throws<CryptographicException>();
  }
}
