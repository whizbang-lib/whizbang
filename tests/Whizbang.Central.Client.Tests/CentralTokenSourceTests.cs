// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Central.Client.Tests;
using Whizbang.Core.Security;

/// <summary>
/// #2852: how a service gets the access token it presents. By default it proves possession of its enrolled key pair with a
/// short-lived ES256 assertion and exchanges it; with a cloud identity it exchanges the identity's token. Either way the
/// token is kept until four fifths of its life has passed, and replaced at once when the central service refuses it.
/// </summary>
/// <code-under-test>src/Whizbang.Central.Client/CredentialExchangeTokenSource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/TokenCredentialTokenSource.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/ICentralTokenSource.cs</code-under-test>
public class CentralTokenSourceTests {
  private static readonly Guid _credential = Guid.Parse("0193b0a0-0000-7000-8000-0000000000c1");

  private static (CredentialExchangeTokenSource Source, FakeCentral Central, FakeTimeProvider Clock, ECDsa Key) _source() {
    var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var central = new FakeCentral();
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var source = new CredentialExchangeTokenSource(new FakeHttpClients(central), new CentralClientOptions {
      Address = FakeCentral.Address,
      Service = "orders",
      CredentialId = _credential,
      PrivateKey = key.ExportPkcs8PrivateKeyPem(),
    }, clock);
    return (source, central, clock, key);
  }

  [Test]
  public async Task TheAssertion_IsAnEs256Jwt_NamingTheServiceCredentialAndCentralService_SignedByThePrivateKeyAsync() {
    var (source, _, clock, key) = _source();
    using var owned = source;

    using var assertion = CompactJwt.Parse(source.CreateAssertion())!;
    using var other = CompactJwt.Parse(source.CreateAssertion())!;

    await Assert.That(CompactJwt.VerifyEs256(assertion, key)).IsTrue();
    await Assert.That(assertion.Algorithm).IsEqualTo("ES256");
    await Assert.That(assertion.KeyId).IsEqualTo(_credential.ToString("D"));
    await Assert.That(assertion.Claim("iss")).IsEqualTo("orders");
    await Assert.That(assertion.Claim("sub")).IsEqualTo("orders");
    await Assert.That(assertion.Claim("aud")).IsEqualTo("whizbang-central");
    await Assert.That(assertion.Time("iat")).IsEqualTo(clock.GetUtcNow());
    await Assert.That(assertion.Time("exp")).IsEqualTo(clock.GetUtcNow().Add(CredentialExchangeTokenSource.AssertionLifetime));
    await Assert.That(assertion.Claim("jti")).IsNotEqualTo(other.Claim("jti"));
    using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    await Assert.That(CompactJwt.VerifyEs256(assertion, stranger)).IsFalse();
  }

  [Test]
  public async Task TheToken_IsKeptForFourFifthsOfItsLife_ThenExchangedAgain_AndARefreshExchangesAtOnceAsync() {
    var (source, central, clock, _) = _source();
    using var owned = source;
    central.OnToken("access-1", expiresIn: 100).OnToken("access-2", expiresIn: 100).OnToken("access-3", expiresIn: 100);

    var first = await source.GetAccessTokenAsync();
    clock.Advance(TimeSpan.FromSeconds(79));
    var cached = await source.GetAccessTokenAsync();
    clock.Advance(TimeSpan.FromSeconds(1));
    var renewed = await source.GetAccessTokenAsync();
    var refreshed = await source.GetAccessTokenAsync(refresh: true);

    await Assert.That(first).IsEqualTo("access-1");
    await Assert.That(cached).IsEqualTo("access-1");
    await Assert.That(renewed).IsEqualTo("access-2");
    await Assert.That(refreshed).IsEqualTo("access-3");
    await Assert.That(central.Requests.Count).IsEqualTo(3);
    await Assert.That(central.Requests[0].Path).IsEqualTo(CentralRoutes.TOKEN);
    await Assert.That(central.Requests[0].Authorization).IsNull();
    await Assert.That(central.Body(0).GetProperty("assertion").GetString()).IsNotNull();
    await Assert.That(central.Body(0).TryGetProperty("externalToken", out _)).IsFalse();
  }

  [Test]
  public async Task CallersWaitingOnAnExchange_TakeItsToken_RatherThanExchangingAgainAsync() {
    var (source, central, _, _) = _source();
    using var owned = source;
    central.OnToken("shared");
    central.Gate = new TaskCompletionSource();

    // The first caller's exchange waits on the gate; the second waits for that exchange rather than starting its own.
    var first = source.GetAccessTokenAsync();
    var second = source.GetAccessTokenAsync();
    central.Gate.SetResult();

    await Assert.That(await first).IsEqualTo("shared");
    await Assert.That(await second).IsEqualTo("shared");
    await Assert.That(central.Requests.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ARefusedCredential_IsAccessDenied_AndAnAbsentCentralService_IsUnavailableAsync() {
    var (source, central, _, _) = _source();
    using var owned = source;
    central.OnJson(CentralRoutes.TOKEN, """{"error":"revoked","message":"credential revoked"}""", HttpStatusCode.Unauthorized)
      .On(CentralRoutes.TOKEN, static (_, _) => throw new HttpRequestException("refused"));

    var denied = await Assert.That(async () => await source.GetAccessTokenAsync()).Throws<CentralAccessDeniedException>();
    var unavailable = await Assert.That(async () => await source.GetAccessTokenAsync()).Throws<CentralServiceUnavailableException>();

    await Assert.That(denied!.Message).Contains("credential revoked");
    await Assert.That(unavailable).IsNotNull();
  }

  [Test]
  public async Task WithoutAnEnrolledCredential_TheSourceRefusesToStart_NamingTheSettingsAsync() {
    var clients = new FakeHttpClients(new FakeCentral());
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var pem = key.ExportPkcs8PrivateKeyPem();

    var noService = await Assert.That(() => new CredentialExchangeTokenSource(clients,
      new CentralClientOptions { CredentialId = _credential, PrivateKey = pem }, new FakeTimeProvider())).Throws<InvalidOperationException>();
    await Assert.That(() => new CredentialExchangeTokenSource(clients,
      new CentralClientOptions { Service = "orders", PrivateKey = pem }, new FakeTimeProvider())).Throws<InvalidOperationException>();
    await Assert.That(() => new CredentialExchangeTokenSource(clients,
      new CentralClientOptions { Service = "orders", CredentialId = _credential }, new FakeTimeProvider())).Throws<InvalidOperationException>();
    await Assert.That(() => new CredentialExchangeTokenSource(null!, new CentralClientOptions(), new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new CredentialExchangeTokenSource(clients, null!, new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new CredentialExchangeTokenSource(clients, new CentralClientOptions(), null!)).Throws<ArgumentNullException>();

    await Assert.That(noService!.Message).Contains("Whizbang:Central:Client:PrivateKey");
  }

  [Test]
  public async Task ACloudIdentity_IsExchangedForAnAccessToken_WithItsScopeAsync() {
    var central = new FakeCentral().OnToken("access-cloud");
    var credential = new FakeTokenCredential("entra-token");
    using var source = new TokenCredentialTokenSource(new FakeHttpClients(central), credential, "api://central/.default", new FakeTimeProvider());

    var token = await source.GetAccessTokenAsync();
    var again = await source.GetAccessTokenAsync();

    await Assert.That(token).IsEqualTo("access-cloud");
    await Assert.That(again).IsEqualTo("access-cloud");
    await Assert.That(central.Requests.Count).IsEqualTo(1);
    await Assert.That(central.Body(0).GetProperty("externalToken").GetString()).IsEqualTo("entra-token");
    await Assert.That(central.Body(0).TryGetProperty("assertion", out _)).IsFalse();
    await Assert.That(credential.Scopes.Single()).IsEquivalentTo(["api://central/.default"]);
  }

  [Test]
  public async Task TheCloudIdentitySource_ChecksItsArgumentsAsync() {
    var clients = new FakeHttpClients(new FakeCentral());
    var credential = new FakeTokenCredential("t");

    await Assert.That(() => new TokenCredentialTokenSource(null!, credential, "s", new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new TokenCredentialTokenSource(clients, null!, "s", new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new TokenCredentialTokenSource(clients, credential, " ", new FakeTimeProvider())).Throws<ArgumentException>();
    await Assert.That(() => new TokenCredentialTokenSource(clients, credential, "s", null!)).Throws<ArgumentNullException>();
  }
}
