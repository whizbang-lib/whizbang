// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: who may post to the webhook source. A Microsoft Entra token is accepted when a key the tenant publishes signed it
/// and it is of the tenant, for the audience, to the allowed application and in its lifetime, in either token version. Keys
/// are read again for a key id not seen yet, no more often than the bound, and a token that cannot be checked is not
/// refused. The shared secret is accepted while it is the current one or the one before.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobWebhookAuthentication.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#who-may-post</docs>
public class AzureBlobWebhookAuthenticationTests {
  private const string TENANT = "11111111-1111-1111-1111-111111111111";
  private const string AUDIENCE = "api://storage-events";
  private const string EVENT_GRID = "22222222-2222-2222-2222-222222222222";
  private const string V2_ISSUER = "https://login.microsoftonline.com/" + TENANT + "/v2.0";
  private const string V1_ISSUER = "https://sts.windows.net/" + TENANT + "/";

  /// <summary>A tenant's published metadata and keys, answering the two reads each token version takes.</summary>
  private sealed class Tenant : HttpMessageHandler, IHttpClientFactory {
    public Dictionary<string, RSA> Keys { get; } = new(StringComparer.Ordinal) { ["k1"] = RSA.Create(2048) };
    public List<string> Asked { get; } = [];
    public bool Away { get; set; }
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    public FakeLogger Logger { get; } = new();

    public EntraTokenAuthentication Authentication() => new(new AzureBlobWebhookOptions {
      TenantId = TENANT,
      Audience = AUDIENCE,
      AllowedApplicationId = EVENT_GRID,
    }, this, Time, Logger);

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      var address = request.RequestUri!.AbsoluteUri;
      Asked.Add(address);
      if (Away) {
        throw new HttpRequestException("the tenant cannot be reached");
      }
      var json = address switch {
        "https://login.microsoftonline.com/" + TENANT + "/v2.0/.well-known/openid-configuration" =>
          $$"""{"issuer":"{{V2_ISSUER}}","jwks_uri":"https://login.microsoftonline.com/{{TENANT}}/discovery/v2.0/keys"}""",
        "https://login.microsoftonline.com/" + TENANT + "/.well-known/openid-configuration" =>
          $$"""{"issuer":"{{V1_ISSUER}}","jwks_uri":"https://login.microsoftonline.com/{{TENANT}}/discovery/keys"}""",
        _ => $$"""{"keys":[{{string.Join(',', Keys.Select(static k => _jwk(k.Key, k.Value)))}}]}""",
      };
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private static string _jwk(string id, RSA key) {
      var parameters = key.ExportParameters(includePrivateParameters: false);
      return $$"""{"kty":"RSA","use":"sig","kid":"{{id}}","n":"{{Base64Url.EncodeToString(parameters.Modulus)}}","e":"{{Base64Url.EncodeToString(parameters.Exponent)}}"}""";
    }

    /// <summary>A token as the tenant issues it, with any claim changed or, given null, left out.</summary>
    public string Token(string key = "k1", string? signedBy = null, (string Name, string? Json)[]? changed = null) {
      var now = Time.GetUtcNow().ToUnixTimeSeconds();
      var claims = new Dictionary<string, string?>(StringComparer.Ordinal) {
        ["ver"] = "\"2.0\"",
        ["iss"] = $"\"{V2_ISSUER}\"",
        ["aud"] = $"\"{AUDIENCE}\"",
        ["azp"] = $"\"{EVENT_GRID}\"",
        ["nbf"] = $"{now}",
        ["exp"] = $"{now + 3600}",
      };
      foreach (var (name, json) in changed ?? []) {
        claims[name] = json;
      }
      var input = _part($$"""{"alg":"RS256","typ":"JWT","kid":"{{key}}"}""") + "."
        + _part($"{{{string.Join(',', claims.Where(static c => c.Value is not null).Select(static c => $"\"{c.Key}\":{c.Value}"))}}}");
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518): the tenant signs this way.
      var signature = Keys[signedBy ?? key].SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542
      return input + "." + Base64Url.EncodeToString(signature);
    }

    private static string _part(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
  }

  [Test]
  public async Task EventGridsToken_IsAccepted_InEitherVersion_AndTheKeysAreReadOnceAsync() {
    using var tenant = new Tenant();
    using var authentication = tenant.Authentication();
    var v1 = tenant.Token(changed: [("ver", "\"1.0\""), ("iss", $"\"{V1_ISSUER}\""), ("azp", null), ("appid", $"\"{EVENT_GRID.ToUpperInvariant()}\"")]);

    await Assert.That(await authentication.RefusalAsync(tenant.Token(), default)).IsNull();
    await Assert.That(await authentication.RefusalAsync(tenant.Token(), default)).IsNull();
    await Assert.That(await authentication.RefusalAsync(v1, default)).IsNull();
    await Assert.That(await authentication.RefusalAsync(v1, default)).IsNull();

    await Assert.That(tenant.Asked.Count).IsEqualTo(4).Because("each version's metadata and keys are read once");
  }

  [Test]
  [Arguments("iss", "\"https://login.microsoftonline.com/33333333-3333-3333-3333-333333333333/v2.0\"", "another issuer")]
  [Arguments("ver", "\"1.0\"", "another issuer")]
  [Arguments("aud", "\"api://something-else\"", "another audience")]
  [Arguments("aud", null, "another audience")]
  [Arguments("azp", "\"33333333-3333-3333-3333-333333333333\"", "another application")]
  [Arguments("azp", null, "another application")]
  [Arguments("exp", "1766000000", "not in its lifetime")]
  [Arguments("exp", null, "not in its lifetime")]
  [Arguments("nbf", "9999999999", "not in its lifetime")]
  public async Task ATokenWithAClaimThatIsNotEventGrids_IsRefusedAsync(string claim, string? json, string reason) {
    using var tenant = new Tenant();
    using var authentication = tenant.Authentication();

    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [(claim, json)]), default)).Contains(reason);
  }

  [Test]
  public async Task ATokensLifetime_AllowsForClocksThatDiffer_AndNeedsNoStartAsync() {
    using var tenant = new Tenant();
    using var authentication = tenant.Authentication();
    var now = tenant.Time.GetUtcNow().ToUnixTimeSeconds();

    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [("exp", $"{now - 299}")]), default)).IsNull();
    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [("exp", $"{now - 300}")]), default)).IsNotNull();
    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [("nbf", $"{now + 300}")]), default)).IsNull();
    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [("nbf", $"{now + 301}")]), default)).IsNotNull();
    await Assert.That(await authentication.RefusalAsync(tenant.Token(changed: [("nbf", null)]), default)).IsNull();
  }

  [Test]
  public async Task WhatIsNotATokenOfTheTenant_IsRefusedAsync() {
    using var tenant = new Tenant();
    using var other = new Tenant();
    using var authentication = tenant.Authentication();
    var unsigned = tenant.Token().Split('.');

    await Assert.That(await authentication.RefusalAsync(null, default)).Contains("no token");
    await Assert.That(await authentication.RefusalAsync("not a token", default)).Contains("no token");
    await Assert.That(await authentication.RefusalAsync(
      $"{Base64Url.EncodeToString("""{"alg":"none"}"""u8)}.{unsigned[1]}.", default)).Contains("no token");
    await Assert.That(tenant.Asked).IsEmpty().Because("a request that names no key costs no read");
    await Assert.That(await authentication.RefusalAsync(other.Token(), default)).Contains("not signed by a key of the tenant");
    await Assert.That(await authentication.RefusalAsync(
      $"{Base64Url.EncodeToString("""{"alg":"none","kid":"k1"}"""u8)}.{unsigned[1]}.", default)).Contains("not signed by a key of the tenant");
  }

  [Test]
  public async Task AKeyNotSeenYet_IsReadFor_NoMoreOftenThanTheBound_AndUntilThenNobodyIsRefusedAsync() {
    using var tenant = new Tenant();
    using var authentication = tenant.Authentication();
    _ = await authentication.RefusalAsync(tenant.Token(), default);
    tenant.Keys["k2"] = RSA.Create(2048);
    var rotated = tenant.Token("k2");

    tenant.Time.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(async () => await authentication.RefusalAsync(rotated, default)).Throws<InvalidOperationException>()
      .Because("a refused event is lost, and this token may well be signed by a key the tenant now publishes");
    tenant.Time.Advance(EntraTokenAuthentication.RetryAfter);
    await Assert.That(await authentication.RefusalAsync(rotated, default)).IsNull();
    tenant.Time.Advance(EntraTokenAuthentication.RetryAfter);
    await Assert.That(await authentication.RefusalAsync(tenant.Token("made-up", signedBy: "k1"), default)).Contains("not signed by a key of the tenant")
      .Because("keys just read do not have it");

    await Assert.That(tenant.Asked.Count).IsEqualTo(6);
  }

  [Test]
  public async Task KeysThatCannotBeRead_RefuseNobody_AndAreAskedForAgainAfterTheBoundAsync() {
    using var tenant = new Tenant { Away = true };
    using var authentication = tenant.Authentication();

    await Assert.That(async () => await authentication.RefusalAsync(tenant.Token(), default)).Throws<HttpRequestException>();
    tenant.Away = false;
    tenant.Time.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(async () => await authentication.RefusalAsync(tenant.Token(), default)).Throws<InvalidOperationException>();
    tenant.Time.Advance(EntraTokenAuthentication.RetryAfter);

    await Assert.That(await authentication.RefusalAsync(tenant.Token(), default)).IsNull();
  }

  [Test]
  public async Task KeysAreReadAgainOnceADay_SoAWithdrawnOneStopsWorking_AndTheKnownOnesServeMeanwhileAsync() {
    using var tenant = new Tenant();
    using var authentication = tenant.Authentication();
    _ = await authentication.RefusalAsync(tenant.Token(), default);
    tenant.Keys["k2"] = RSA.Create(2048);

    tenant.Time.Advance(EntraTokenAuthentication.RefreshAfter);
    tenant.Away = true;
    var whileAway = await authentication.RefusalAsync(tenant.Token(), default);
    using var gone = new CancellationTokenSource();
    await gone.CancelAsync();
    tenant.Time.Advance(EntraTokenAuthentication.RetryAfter);
    await Assert.That(async () => await authentication.RefusalAsync(tenant.Token(), gone.Token)).Throws<OperationCanceledException>();
    tenant.Away = false;
    var withdrawn = tenant.Token();
    tenant.Keys.Remove("k1");
    var afterwards = await authentication.RefusalAsync(withdrawn, default);

    await Assert.That(whileAway).IsNull();
    await Assert.That(tenant.Logger.Collector.GetSnapshot().Single().Level).IsEqualTo(LogLevel.Warning);
    await Assert.That(afterwards).Contains("not signed by a key of the tenant");
  }

  [Test]
  public async Task TheSharedSecret_IsAccepted_AsIsTheOneBeforeItAsync() {
    var one = new SharedSecretAuthentication("the-secret", null);
    var changing = new SharedSecretAuthentication("the-new-secret", "the-secret");

    await Assert.That(await one.RefusalAsync("the-secret", default)).IsNull();
    await Assert.That(await changing.RefusalAsync("the-new-secret", default)).IsNull();
    await Assert.That(await changing.RefusalAsync("the-secret", default)).IsNull();
    foreach (var wrong in new[] { null, "", "the-secre", "the-secret-and-more", "THE-SECRET" }) {
      await Assert.That(await changing.RefusalAsync(wrong, default)).IsEqualTo("it does not carry the shared secret");
    }
  }
}
