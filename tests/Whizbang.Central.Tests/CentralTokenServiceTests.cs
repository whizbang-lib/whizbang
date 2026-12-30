// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Text;
using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;

namespace Whizbang.Central.Tests;
using Whizbang.Core.Security;

/// <summary>
/// #2852: the token issuer. An enrolled, unrevoked credential's fresh, unused assertion, or a trusted issuer's token for an
/// identity mapped to an enrolled service, is exchanged for a 15-minute ES256 access token naming the service and carrying
/// its grants; anything else is refused with why. Only the issuer's own unexpired tokens validate.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralTokenService.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralTrustedIssuers.cs</code-under-test>
public class CentralTokenServiceTests {
  [Test]
  public async Task AnAssertion_IsExchangedForAnAccessToken_NamingTheServiceAndItsGrants_ThatValidatesAsync() {
    using var central = new CentralFixture();
    var credential = await central.EnrollAsync();

    var (token, refusal) = await central.Tokens.ExchangeAsync(new TokenRequest(central.Assertion(credential.CredentialId), null), CancellationToken.None);
    var caller = await central.Tokens.ValidateAsync(token!.AccessToken, CancellationToken.None);

    await Assert.That(refusal).IsNull();
    await Assert.That(token.ExpiresIn).IsEqualTo(900);
    await Assert.That(token.TokenType).IsEqualTo("Bearer");
    await Assert.That(caller!.Service).IsEqualTo("orders");
    await Assert.That(caller.Grants).IsEquivalentTo([CentralGrants.KEYS_READ, CentralGrants.KEYS_CREATE]);
    await Assert.That(caller.Identity).IsEqualTo($"credential:{credential.CredentialId}");
    await Assert.That(caller.Holds(CentralGrants.KEYS_DESTROY)).IsFalse();
    using var parsed = CompactJwt.Parse(token.AccessToken)!;
    await Assert.That(parsed.Algorithm).IsEqualTo("ES256");
    await Assert.That(parsed.Time("exp")).IsEqualTo(central.Clock.GetUtcNow().AddMinutes(15));
  }

  [Test]
  public async Task ARevokedCredential_GetsNoNewToken_ButItsLastTokenLivesOutItsLifetimeAsync() {
    using var central = new CentralFixture();
    var credential = await central.EnrollAsync();
    var (token, _) = await central.Tokens.ExchangeAsync(new TokenRequest(central.Assertion(credential.CredentialId), null), CancellationToken.None);

    await central.Registry.RevokeAsync(credential.CredentialId);
    var (refused, why) = await central.Tokens.ExchangeAsync(new TokenRequest(central.Assertion(credential.CredentialId), null), CancellationToken.None);
    var stillValid = await central.Tokens.ValidateAsync(token!.AccessToken, CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromMinutes(16));
    var expired = await central.Tokens.ValidateAsync(token.AccessToken, CancellationToken.None);

    await Assert.That(refused).IsNull();
    await Assert.That(why).Contains("revoked");
    await Assert.That(stillValid).IsNotNull();
    await Assert.That(expired).IsNull();
  }

  [Test]
  public async Task AnAssertionThatIsNotValid_IsRefused_WithWhyAsync() {
    using var central = new CentralFixture();
    var credential = await central.EnrollAsync();
    await central.EnrollAsync("billing");
    var id = credential.CredentialId;
    using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var now = central.Clock.GetUtcNow();
    var reused = central.Assertion(id, claims: new() { ["jti"] = "once" });
    await central.Tokens.ExchangeAsync(new TokenRequest(reused, null), CancellationToken.None);
    var cases = new (string Assertion, string Why)[] {
      ("not-a-token", "not a token"),
      (central.Assertion(id, keyId: "not-a-guid"), "no enrolled credential"),
      (central.Assertion(Guid.CreateVersion7()), "no enrolled credential"),
      (central.Assertion(id, key: stranger), "not signed by"),
      (central.Assertion(id, service: "billing"), "does not name orders"),
      (central.Assertion(id, claims: new() { ["sub"] = "billing" }), "does not name orders"),
      (central.Assertion(id, claims: new() { ["aud"] = "elsewhere" }), "not addressed"),
      (central.Assertion(id, claims: new() { ["exp"] = now.AddMinutes(-2).ToUnixTimeSeconds() }), "expired"),
      (central.Assertion(id, claims: new() { ["exp"] = null }), "expired"),
      (central.Assertion(id, claims: new() { ["exp"] = now.AddMinutes(30).ToUnixTimeSeconds() }), "longer than 5 minutes"),
      (central.Assertion(id, claims: new() { ["nbf"] = now.AddMinutes(10).ToUnixTimeSeconds() }), "expired"),
      (central.Assertion(id, claims: new() { ["jti"] = null }), "no id"),
      (reused, "already used"),
    };

    foreach (var (assertion, why) in cases) {
      var (token, refusal) = await central.Tokens.ExchangeAsync(new TokenRequest(assertion, null), CancellationToken.None);
      await Assert.That(token).IsNull();
      await Assert.That(refusal).Contains(why);
    }
    var (neither, both) = (await central.Tokens.ExchangeAsync(new TokenRequest(null, null), CancellationToken.None),
      await central.Tokens.ExchangeAsync(new TokenRequest(reused, "x"), CancellationToken.None));
    await Assert.That(neither.Refusal).Contains("exactly one");
    var (_, emptyAssertion) = await central.Tokens.ExchangeAsync(new TokenRequest("", null), CancellationToken.None);
    var (_, emptyExternal) = await central.Tokens.ExchangeAsync(new TokenRequest(null, ""), CancellationToken.None);
    await Assert.That(emptyAssertion).Contains("exactly one");
    await Assert.That(emptyExternal).Contains("exactly one");
    await Assert.That(both.Refusal).Contains("exactly one");
  }

  [Test]
  public async Task AnAssertionWithinTheSkew_IsAccepted_AndOnlyThenAsync() {
    using var central = new CentralFixture();
    var credential = await central.EnrollAsync();
    var now = central.Clock.GetUtcNow();

    var (lateToken, _) = await central.Tokens.ExchangeAsync(new TokenRequest(central.Assertion(credential.CredentialId,
      claims: new() { ["exp"] = now.AddSeconds(-30).ToUnixTimeSeconds(), ["nbf"] = now.AddSeconds(30).ToUnixTimeSeconds() }), null), CancellationToken.None);

    await Assert.That(lateToken).IsNotNull();
  }

  [Test]
  public async Task ATrustedIssuersToken_ForAMappedIdentity_IsExchanged_WithTheMappedServicesGrantsAsync() {
    using var central = new CentralFixture();
    await central.EnrollAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await central.Registry.MapExternalIdentityAsync(CentralFixture.EXTERNAL_ISSUER, "workload-1", "eraser");

    var (token, refusal) = await central.Tokens.ExchangeAsync(new TokenRequest(null, central.External()), CancellationToken.None);
    var caller = await central.Tokens.ValidateAsync(token!.AccessToken, CancellationToken.None);

    await Assert.That(refusal).IsNull();
    await Assert.That(caller!.Service).IsEqualTo("eraser");
    await Assert.That(caller.Grants).IsEquivalentTo([CentralGrants.KEYS_DESTROY]);
    await Assert.That(caller.Identity).IsEqualTo($"external:{CentralFixture.EXTERNAL_ISSUER}|workload-1");
  }

  [Test]
  public async Task AnExternalTokenThatIsNotValid_OrForAnUnmappedIdentity_IsRefusedAsync() {
    using var central = new CentralFixture();
    await central.EnrollAsync("eraser");
    await central.Registry.MapExternalIdentityAsync(CentralFixture.EXTERNAL_ISSUER, "workload-1", "eraser");
    using var stranger = RSA.Create(2048);
    var now = central.Clock.GetUtcNow();
    var cases = new (string Token, string Why)[] {
      ("garbage", "not a token"),
      (central.External(claims: new() { ["iss"] = "https://evil.example" }), "not a trusted issuer"),
      (central.External(claims: new() { ["iss"] = null }), "not a trusted issuer"),
      (central.External(keyId: "unknown"), "not signed by a key"),
      (central.External(keyId: null), "not signed by a key"),
      (central.External(key: stranger), "not signed by a key"),
      (central.External(algorithm: "HS256"), "not signed by a key"),
      (central.External(claims: new() { ["aud"] = "api://other" }), "not addressed"),
      (central.External(claims: new() { ["exp"] = now.AddHours(-1).ToUnixTimeSeconds() }), "expired"),
      (central.External(subject: "workload-2"), "maps to no enrolled service"),
      (central.External(claims: new() { ["sub"] = null }), "maps to no enrolled service"),
    };

    foreach (var (external, why) in cases) {
      var (token, refusal) = await central.Tokens.ExchangeAsync(new TokenRequest(null, external), CancellationToken.None);
      await Assert.That(token).IsNull();
      await Assert.That(refusal).Contains(why);
    }
    await central.Registry.UnmapExternalIdentityAsync(CentralFixture.EXTERNAL_ISSUER, "workload-1");
    var (_, unmappedRefusal) = await central.Tokens.ExchangeAsync(new TokenRequest(null, central.External()), CancellationToken.None);
    await Assert.That(unmappedRefusal).Contains("maps to no enrolled service");
  }

  [Test]
  public async Task TheSubjectClaim_IsConfigurable_ForAnIssuerThatNamesIdentitiesOtherwiseAsync() {
    using var central = new CentralFixture(static o => o.TrustedIssuers[0].SubjectClaim = "oid");
    await central.EnrollAsync("eraser");
    await central.Registry.MapExternalIdentityAsync(CentralFixture.EXTERNAL_ISSUER, "object-7", "eraser");

    var (token, _) = await central.Tokens.ExchangeAsync(new TokenRequest(null, central.External(claims: new() { ["oid"] = "object-7" })), CancellationToken.None);

    await Assert.That(token).IsNotNull();
  }

  [Test]
  public async Task AnIssuersKeys_AreFetchedFromItsAddress_AndFetchedAgainForANewKey_AtMostOnceAMinuteAsync() {
    using var probe = new CentralFixture();
    var rsa = probe.ExternalKey.ExportParameters(false);
    var withKey = $$"""{"keys":[{"kty":"RSA","kid":"ext-1","n":"{{Base64Url.EncodeToString(rsa.Modulus)}}","e":"{{Base64Url.EncodeToString(rsa.Exponent)}}"}]}""";
    var keys = new IssuerKeys("""{"keys":[]}""", withKey);
    using var central = new CentralFixture(o => {
      o.TrustedIssuers[0].Jwks = null;
      o.TrustedIssuers[0].JwksUri = new Uri("https://login.example/keys");
    }, keys);
    await central.EnrollAsync("eraser");
    await central.Registry.MapExternalIdentityAsync(CentralFixture.EXTERNAL_ISSUER, "workload-1", "eraser");
    // The same key pair the probe signs with: the fixture under test trusts the key served at the address.
    var token = probe.External();

    var (firstToken, _) = await central.Tokens.ExchangeAsync(new TokenRequest(null, token), CancellationToken.None);
    var (tooSoonToken, _) = await central.Tokens.ExchangeAsync(new TokenRequest(null, token), CancellationToken.None);
    central.Clock.Advance(TimeSpan.FromMinutes(1));
    var (refetchedToken, _) = await central.Tokens.ExchangeAsync(new TokenRequest(null, token), CancellationToken.None);

    await Assert.That(firstToken).IsNull();
    await Assert.That(tooSoonToken).IsNull();
    await Assert.That(refetchedToken).IsNotNull();
    await Assert.That(keys.Fetched).IsEqualTo(2);
  }

  [Test]
  public async Task AnIssuerWithNoKeysConfigured_FailsNamingTheSetting_AndAnEmptyKeySetHoldsNoKeyAsync() {
    using var central = new CentralFixture(static o => o.TrustedIssuers[0].Jwks = null);
    using var empty = new CentralFixture(static o => o.TrustedIssuers[0].Jwks = "null");
    using var emptyAtAddress = new CentralFixture(static o => {
      o.TrustedIssuers[0].Jwks = null;
      o.TrustedIssuers[0].JwksUri = new Uri("https://login.example/keys");
    }, new IssuerKeys("null"));

    var refused = await Assert.That(async () => await central.Tokens.ExchangeAsync(new TokenRequest(null, central.External()), CancellationToken.None))
      .Throws<InvalidOperationException>();
    var (_, noneRefusal) = await empty.Tokens.ExchangeAsync(new TokenRequest(null, empty.External()), CancellationToken.None);

    await Assert.That(refused!.Message).Contains("Whizbang:Central:TrustedIssuers");
    await Assert.That(noneRefusal).Contains("not signed by a key");
    var (_, noneAtAddress) = await emptyAtAddress.Tokens.ExchangeAsync(new TokenRequest(null, emptyAtAddress.External()), CancellationToken.None);
    await Assert.That(noneAtAddress).Contains("not signed by a key");
  }

  [Test]
  public async Task OnlyTheIssuersOwnValidTokens_ValidateAsync() {
    using var central = new CentralFixture();
    using var other = new CentralFixture(static o => o.Issuer = "another-central");
    var credential = await central.EnrollAsync();
    var otherCredential = await other.EnrollAsync();
    var (token, _) = await central.Tokens.ExchangeAsync(new TokenRequest(central.Assertion(credential.CredentialId), null), CancellationToken.None);
    var (foreign, _) = await other.Tokens.ExchangeAsync(new TokenRequest(other.Assertion(otherCredential.CredentialId, claims: new() { ["aud"] = "another-central" }), null), CancellationToken.None);
    async Task<string> SignedAsync(Action<System.Text.Json.Utf8JsonWriter> claims) => await central.SigningKeys.SignAsync(claims, CancellationToken.None);
    var exp = central.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds();

    await Assert.That(await central.Tokens.ValidateAsync(null, CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync("e30.e30.c2ln", CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(token!.AccessToken + "x", CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(foreign!.AccessToken, CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(central.Assertion(credential.CredentialId), CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(await SignedAsync(w => { w.WriteString("iss", "whizbang-central"); w.WriteString("aud", "other"); w.WriteNumber("exp", exp); w.WriteString("sub", "x"); }), CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(await SignedAsync(w => { w.WriteString("iss", "other"); w.WriteString("aud", "whizbang-central"); w.WriteNumber("exp", exp); w.WriteString("sub", "x"); }), CancellationToken.None)).IsNull();
    await Assert.That(await central.Tokens.ValidateAsync(await SignedAsync(w => { w.WriteString("iss", "whizbang-central"); w.WriteString("aud", "whizbang-central"); w.WriteNumber("exp", exp); }), CancellationToken.None)).IsNull();
    var bare = await central.Tokens.ValidateAsync(await SignedAsync(w => { w.WriteString("iss", "whizbang-central"); w.WriteString("aud", "whizbang-central"); w.WriteNumber("exp", exp); w.WriteString("sub", "x"); }), CancellationToken.None);
    await Assert.That(bare!.Grants).IsEmpty();
    await Assert.That(bare.Identity).IsEqualTo("x");
  }
}
