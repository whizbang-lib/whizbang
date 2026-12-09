// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central.Tests;

/// <summary>
/// #2852: what every enrollment checks. Only the public half of an ECDSA P-256 key is accepted, so a private key is never
/// sent to the central service by mistake; a service needs a name; grants are known ones. And the server's settings.
/// </summary>
/// <code-under-test>src/Whizbang.Central/ICentralEnrollment.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/WhizbangCentralOptions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralServiceCollectionExtensions.cs</code-under-test>
public class CentralEnrollmentRulesTests {
  [Test]
  public async Task OnlyAPemP256PublicKey_IsEnrolled_AsItsSubjectPublicKeyInfoAsync() {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
    using var rsa = RSA.Create(2048);

    var enrolled = CentralEnrollmentRules.PublicKey(key.ExportSubjectPublicKeyInfoPem());
    var privateKey = await Assert.That(() => CentralEnrollmentRules.PublicKey(key.ExportPkcs8PrivateKeyPem())).Throws<ArgumentException>();
    var wrongCurve = await Assert.That(() => CentralEnrollmentRules.PublicKey(p384.ExportSubjectPublicKeyInfoPem())).Throws<ArgumentException>();
    var notEc = await Assert.That(() => CentralEnrollmentRules.PublicKey(rsa.ExportSubjectPublicKeyInfoPem())).Throws<ArgumentException>();
    var garbled = await Assert.That(() => CentralEnrollmentRules.PublicKey("-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----")).Throws<ArgumentException>();

    await Assert.That(enrolled.SequenceEqual(key.ExportSubjectPublicKeyInfo())).IsTrue();
    await Assert.That(privateKey!.Message).Contains("private key never leaves the service");
    await Assert.That(wrongCurve!.Message).Contains("384 bits");
    await Assert.That(notEc!.Message).Contains("not a PEM ECDSA key");
    await Assert.That(garbled!.Message).Contains("not a PEM ECDSA key");
    await Assert.That(() => CentralEnrollmentRules.PublicKey("no pem here")).Throws<ArgumentException>();
    var two = await Assert.That(() => CentralEnrollmentRules.PublicKey(key.ExportSubjectPublicKeyInfoPem() + "\n" + p384.ExportSubjectPublicKeyInfoPem()))
      .Throws<ArgumentException>();
    await Assert.That(two!.Message).Contains("not a PEM ECDSA key");
    await Assert.That(() => CentralEnrollmentRules.PublicKey(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task AServiceNeedsAName_AndGrantsAreKnownOnesAsync() {
    await Assert.That(CentralEnrollmentRules.Service(" orders ")).IsEqualTo("orders");
    await Assert.That(() => CentralEnrollmentRules.Service(" ")).Throws<ArgumentException>();
    await Assert.That(CentralEnrollmentRules.Grants(null)).IsEquivalentTo(["keys:read", "keys:create"]);
    await Assert.That(() => CentralEnrollmentRules.Grants(["keys:everything"])).Throws<ArgumentException>();
  }

  [Test]
  public async Task TheServersSettings_AreReadFromConfiguration_WithTheirDefaultsAsync() {
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:Issuer"] = "central-prod",
      ["Whizbang:Central:AccessTokenLifetime"] = "00:10:00",
      ["Whizbang:Central:SigningKeyRotation"] = "12:00:00",
      ["Whizbang:Central:ClockSkew"] = "00:00:30",
      ["Whizbang:Central:TrustedIssuers:0:Issuer"] = "https://login.example/t/v2.0",
      ["Whizbang:Central:TrustedIssuers:0:Audience"] = "api://central",
      ["Whizbang:Central:TrustedIssuers:0:JwksUri"] = "https://login.example/t/keys",
      ["Whizbang:Central:TrustedIssuers:0:SubjectClaim"] = "oid",
      ["Whizbang:Central:TrustedIssuers:1:Jwks"] = """{"keys":[]}""",
    }).Build();

    var options = WhizbangCentralOptions.Read(configuration);
    var defaults = WhizbangCentralOptions.Read(null);

    await Assert.That(options.Issuer).IsEqualTo("central-prod");
    await Assert.That(options.AccessTokenLifetime).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(options.SigningKeyRotation).IsEqualTo(TimeSpan.FromHours(12));
    await Assert.That(options.ClockSkew).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(options.TrustedIssuers.Count).IsEqualTo(2);
    await Assert.That(options.TrustedIssuers[0].Audience).IsEqualTo("api://central");
    await Assert.That(options.TrustedIssuers[0].JwksUri).IsEqualTo(new Uri("https://login.example/t/keys"));
    await Assert.That(options.TrustedIssuers[0].SubjectClaim).IsEqualTo("oid");
    await Assert.That(options.TrustedIssuers[1].Issuer).IsEqualTo(string.Empty);
    await Assert.That(options.TrustedIssuers[1].JwksUri).IsNull();
    await Assert.That(options.TrustedIssuers[1].SubjectClaim).IsEqualTo("sub");
    await Assert.That(defaults.Issuer).IsEqualTo("whizbang-central");
    await Assert.That(defaults.AccessTokenLifetime).IsEqualTo(TimeSpan.FromMinutes(15));
    await Assert.That(defaults.SigningKeyRotation).IsEqualTo(TimeSpan.FromDays(1));
    await Assert.That(defaults.ClockSkew).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(WhizbangCentralOptions.Read(new ConfigurationBuilder().Build()).TrustedIssuers).IsEmpty();
  }

  [Test]
  public async Task TheSigningKeysWrapper_IsTheKeyDatabasesKeyEncryptionKey_AndThereIsNoneWithoutOneAsync() {
    var wrapper = new LocalAesKeyWrapper("vault", RandomNumberGenerator.GetBytes(32));

    var configured = CentralServiceCollectionExtensions.KeyWrapperOf(new SubjectKeyDatabaseOptions { KeyWrapper = wrapper });
    var local = CentralServiceCollectionExtensions.KeyWrapperOf(new SubjectKeyDatabaseOptions {
      KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
      KeyEncryptionKeyId = "kek-7",
    });
    var refused = await Assert.That(() => CentralServiceCollectionExtensions.KeyWrapperOf(new SubjectKeyDatabaseOptions())).Throws<InvalidOperationException>();

    await Assert.That(configured).IsSameReferenceAs(wrapper);
    await Assert.That(local.KeyId).IsEqualTo("kek-7");
    await Assert.That(refused!.Message).Contains("KeyEncryptionKey");
  }
}
