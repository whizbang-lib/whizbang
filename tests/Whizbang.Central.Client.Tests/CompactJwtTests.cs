// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Security;

namespace Whizbang.Central.Client.Tests;

/// <summary>
/// #2852: the token format both sides share. A token that is not three base64url parts of JSON objects does not parse; a
/// signature verifies only under its own algorithm and key, as an EC P-256 or RSA JSON Web Key.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Security/CompactJwt.cs</code-under-test>
public class CompactJwtTests {
  private static string _part(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));

  [Test]
  [Arguments(null)]
  [Arguments("")]
  [Arguments("a.b")]
  [Arguments("a.b.c.d")]
  [Arguments("!!.e30.c2ln")]
  [Arguments("e30.e30.!!")]
  [Arguments("bm90IGpzb24.e30.c2ln")]
  [Arguments("W10.e30.c2ln")]
  [Arguments("e30.W10.c2ln")]
  [Arguments("e30.bm90IGpzb24.c2ln")]
  public async Task WhatIsNotACompactTokenOfJsonObjects_DoesNotParseAsync(string? token) =>
    await Assert.That(CompactJwt.Parse(token)).IsNull();

  [Test]
  public async Task Claims_ReadStringsArraysTimesAndNothingElseAsync() {
    var token = $"{_part("""{"alg":"none"}""")}.{_part("""{"one":"a","many":["b",1,"c"],"num":5,"iat":1700000000,"bad":"x","frac":1.5,"obj":{}}""")}.c2ln";

    using var jwt = CompactJwt.Parse(token)!;

    await Assert.That(jwt.Algorithm).IsEqualTo("none");
    await Assert.That(jwt.KeyId).IsNull();
    await Assert.That(jwt.Claim("one")).IsEqualTo("a");
    await Assert.That(jwt.Claim("num")).IsNull();
    await Assert.That(jwt.Claim("absent")).IsNull();
    await Assert.That(jwt.Claims("one")).IsEquivalentTo(["a"]);
    await Assert.That(jwt.Claims("many")).IsEquivalentTo(["b", "c"]);
    await Assert.That(jwt.Claims("obj")).IsEmpty();
    await Assert.That(jwt.Claims("absent")).IsEmpty();
    await Assert.That(jwt.Time("iat")).IsEqualTo(DateTimeOffset.FromUnixTimeSeconds(1700000000));
    await Assert.That(jwt.Time("bad")).IsNull();
    await Assert.That(jwt.Time("frac")).IsNull();
    await Assert.That(jwt.Time("absent")).IsNull();
  }

  [Test]
  public async Task AnEcSignature_VerifiesAgainstItsPublicJwk_AndNoOtherAsync() {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var jwt = CompactJwt.Parse(CompactJwt.SignEs256(key, "k1", static w => w.WriteString("sub", "orders")))!;

    var jwk = CompactJwt.PublicJwk(key, "k1");

    await Assert.That(jwk.Kty).IsEqualTo("EC");
    await Assert.That(jwk.Kid).IsEqualTo("k1");
    await Assert.That(jwk.Alg).IsEqualTo("ES256");
    await Assert.That(CompactJwt.Verify(jwt, jwk)).IsTrue();
    await Assert.That(CompactJwt.Verify(jwt, CompactJwt.PublicJwk(other, "k1"))).IsFalse();
    await Assert.That(CompactJwt.Verify(jwt, jwk with { Crv = "P-384" })).IsFalse();
    await Assert.That(CompactJwt.Verify(jwt, jwk with { Y = null })).IsFalse();
    await Assert.That(CompactJwt.Verify(jwt, jwk with { Kty = "oct" })).IsFalse();
  }

  [Test]
  public async Task AnRsaSignature_VerifiesAgainstItsJwk_AndOnlyAsRs256Async() {
    using var rsa = RSA.Create(2048);
    var header = _part("""{"alg":"RS256","kid":"r1"}""");
    var payload = _part("""{"sub":"entra-app"}""");
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518): an external issuer's token is signed this way.
    var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542
    var parameters = rsa.ExportParameters(false);
    var jwk = new JwkWire("RSA", "r1", "RS256", "sig", null, null, null,
      Base64Url.EncodeToString(parameters.Modulus), Base64Url.EncodeToString(parameters.Exponent));
    using var jwt = CompactJwt.Parse($"{header}.{payload}.{Base64Url.EncodeToString(signature)}")!;
    using var mislabeled = CompactJwt.Parse($"{_part("""{"alg":"ES256"}""")}.{payload}.{Base64Url.EncodeToString(signature)}")!;

    await Assert.That(CompactJwt.Verify(jwt, jwk)).IsTrue();
    await Assert.That(CompactJwt.Verify(mislabeled, jwk)).IsFalse();
    using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    await Assert.That(CompactJwt.VerifyEs256(jwt, ec)).IsFalse();
    await Assert.That(CompactJwt.Verify(jwt, jwk with { E = null })).IsFalse();
  }
}
