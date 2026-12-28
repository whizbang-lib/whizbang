// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// The RSA key a trusted external issuer signs with, shared by tests that run at the same time (#3334). It holds the key's
/// material, generated before anyone can use it, and never an <see cref="RSA"/> instance: those are not safe to share. On
/// macOS <see cref="RSA.Create(int)"/> generates the pair on first use, without a lock, so one test could publish a key
/// that another test's first use then replaced.
/// </summary>
internal sealed class ExternalIssuerKey {
  private readonly RSAParameters _privateKey;

  internal ExternalIssuerKey() {
    using var rsa = RSA.Create(2048);
    _privateKey = rsa.ExportParameters(includePrivateParameters: true);
  }

  /// <summary>The public half, as the issuer publishes it.</summary>
  internal RSAParameters PublicKey => new() { Modulus = _privateKey.Modulus, Exponent = _privateKey.Exponent };

  /// <summary>An RS256 signature of <paramref name="data"/>.</summary>
  internal byte[] Sign(byte[] data) {
    using var rsa = RSA.Create(_privateKey);
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518): the external issuer signs this way.
    return rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542
  }
}
