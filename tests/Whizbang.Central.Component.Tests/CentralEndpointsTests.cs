// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;
using Whizbang.Hosting.AspNet;

namespace Whizbang.Central.Component.Tests;

/// <summary>
/// #2852: the central service's endpoints, called by the real client over an in-process server. A service exchanges its
/// credential for a token and reaches keys in batches; every key operation needs a valid token and its grant (none is
/// open); a fully open selector is refused; every destroy is audited with its caller; a destroy follows the operating
/// mode's rule for writes; and the operator's enrollment endpoints enroll, revoke and map identities.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralServiceCollectionExtensions.cs</code-under-test>
public class CentralEndpointsTests {
  private static readonly Guid _subject = Guid.Parse("0193b0a0-0000-7000-8000-0000000000a1");

  private static StringContent _json(string json) => new(json, Encoding.UTF8, "application/json");

  private static async Task<string> _tokenAsync(ServiceProvider services) =>
    await services.GetRequiredService<ICentralTokenSource>().GetAccessTokenAsync();

  private static async Task<HttpResponseMessage> _postAsync(CentralHost central, string path, string json, string? token) {
    using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = _json(json) };
    if (token is not null) {
      request.Headers.Authorization = new("Bearer", token);
    }
    return await central.Http.SendAsync(request);
  }

  [Test]
  public async Task AService_ReachesItsKeysThroughTheCentralService_WithAnExchangedTokenAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var store = orders.GetRequiredService<ISubjectKeyStore>();
    SubjectKeyRef[] refs = [new(_subject, "PersonalData"), new(_subject, "PersonalData", "Marketing")];

    var created = await store.GetOrCreateManyAsync(refs);
    var read = await store.GetManyAsync(refs);
    var warmed = await store.GetManyAsync(SubjectKeySelector.ForSubject(_subject));
    var index = await store.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice("PersonalData", null)]);

    await Assert.That(created.Count).IsEqualTo(2);
    await Assert.That(read[refs[1]].DekId).IsEqualTo(created[refs[1]].DekId);
    await Assert.That(read[refs[1]].Material.ToArray().SequenceEqual(created[refs[1]].Material.ToArray())).IsTrue();
    await Assert.That(warmed.Count).IsEqualTo(2);
    await Assert.That(index.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AKeyOperation_WithoutAValidToken_IsRefused_AndNoneIsOpenAsync() {
    await using var central = await CentralHost.StartAsync();
    string[] routes = [CentralRoutes.GET_OR_CREATE, CentralRoutes.GET, CentralRoutes.DESCRIBE, CentralRoutes.DESTROY, CentralRoutes.INDEX_KEYS];

    foreach (var route in routes) {
      using var none = await _postAsync(central, route, "{}", token: null);
      using var forged = await _postAsync(central, route, "{}", token: "not-a-token");
      await Assert.That(none.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
      await Assert.That(none.Headers.WwwAuthenticate.ToString()).IsEqualTo("Bearer");
      await Assert.That(forged.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }
    using var basic = new HttpRequestMessage(HttpMethod.Post, CentralRoutes.GET) { Content = _json("{}") };
    basic.Headers.Authorization = new("Basic", "eDp5");
    await Assert.That((await central.Http.SendAsync(basic)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    await Assert.That(central.Store.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task AGrantTheCallerDoesNotHold_IsRefused_ForEveryOperationAsync() {
    await using var central = await CentralHost.StartAsync();
    var (reader, _) = await central.EnrollServiceAsync("reader", [CentralGrants.KEYS_READ]);
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    var readerStore = reader.GetRequiredService<ISubjectKeyStore>();
    var eraserStore = eraser.GetRequiredService<ISubjectKeyStore>();
    var selector = SubjectKeySelector.ForSubject(_subject);

    var create = await Assert.That(async () => await readerStore.GetOrCreateManyAsync([new SubjectKeyRef(_subject, "PersonalData")])).Throws<CentralAccessDeniedException>();
    var describe = await Assert.That(async () => await readerStore.DescribeAsync(selector)).Throws<CentralAccessDeniedException>();
    var destroy = await Assert.That(async () => await readerStore.DestroyManyAsync(selector)).Throws<CentralAccessDeniedException>();
    var read = await Assert.That(async () => await eraserStore.GetManyAsync([new SubjectKeyRef(_subject, "PersonalData")])).Throws<CentralAccessDeniedException>();
    await readerStore.GetManyAsync([new SubjectKeyRef(_subject, "PersonalData")]);
    await eraserStore.DestroyManyAsync(selector);

    await Assert.That(create!.Message).Contains("keys:create");
    await Assert.That(describe!.Message).Contains("keys:describe");
    await Assert.That(destroy!.Message).Contains("keys:destroy");
    await Assert.That(read!.Message).Contains("keys:read");
  }

  [Test]
  public async Task ADestroy_IsAuditedWithItsCallerAndTheKeysRemoved_ADryRunIsNot_AndAnOpenSelectorIsRefusedAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var (eraser, eraserCredential) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY, CentralGrants.KEYS_DESCRIBE]);
    var personal = new SubjectKeyRef(_subject, "PersonalData");
    var marketing = new SubjectKeyRef(_subject, "PersonalData", "Marketing");
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([personal, marketing]);
    var store = eraser.GetRequiredService<ISubjectKeyStore>();

    var preview = await store.DestroyManyAsync(SubjectKeySelector.ForPurpose(_subject, "PersonalData", "Marketing"), dryRun: true);
    var auditedAfterPreview = central.Registry.Destroys.Count;
    var removed = await store.DestroyManyAsync(SubjectKeySelector.ForPurpose(_subject, "PersonalData", "Marketing"));
    var left = await store.DescribeAsync(SubjectKeySelector.ForSubject(_subject));
    using var open = await _postAsync(central, CentralRoutes.DESTROY, """{"selector":{}}""", await _tokenAsync(eraser));
    var audit = await central.Http.GetFromJsonAsync<JsonElement>($"{CentralRoutes.ENROLLMENT}/destroys?limit=5");
    // A destroy that never completed is listed with no removed set.
    await central.Registry.BeginDestroyAsync(new CentralCaller("eraser", [], "credential:pending"), SubjectKeySelector.ForSubject(_subject), CancellationToken.None);
    var unlimited = await central.Http.GetFromJsonAsync<JsonElement>($"{CentralRoutes.ENROLLMENT}/destroys");
    var zero = await central.Http.GetFromJsonAsync<JsonElement>($"{CentralRoutes.ENROLLMENT}/destroys?limit=0");

    await Assert.That(preview).IsEquivalentTo([marketing]);
    await Assert.That(auditedAfterPreview).IsEqualTo(0);
    await Assert.That(removed).IsEquivalentTo([marketing]);
    await Assert.That(left).IsEquivalentTo([personal]);
    await Assert.That(open.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    var record = central.Registry.Destroys[0];
    await Assert.That(record.Caller).IsEqualTo("eraser");
    await Assert.That(record.Identity).IsEqualTo($"credential:{eraserCredential.CredentialId}");
    await Assert.That(record.Removed).IsEquivalentTo([marketing]);
    await Assert.That(record.Selector).Contains(_subject.ToString());
    await Assert.That(unlimited.GetArrayLength()).IsEqualTo(2);
    await Assert.That(zero.GetArrayLength()).IsEqualTo(2);
    await Assert.That(unlimited[0].TryGetProperty("removed", out _)).IsFalse();
    var listed = audit.EnumerateArray().Single();
    await Assert.That(listed.GetProperty("caller").GetString()).IsEqualTo("eraser");
    await Assert.That(listed.GetProperty("removed")[0].GetProperty("purpose").GetString()).IsEqualTo("Marketing");
    await Assert.That(listed.GetProperty("selector").GetProperty("subjects")[0].GetGuid()).IsEqualTo(_subject);
  }

  [Test]
  public async Task TheAudit_ListsADestroyThatNeverCompleted_WithNoRemovedKeys_AndOneThatMatchedNothing_WithNoneRemovedAsync() {
    // A record has no removed set only while its destroy has not completed and appended no erasure: still running, or
    // stopped before its transaction committed. A destroy that matched nothing completed, with nothing removed.
    await using var central = await CentralHost.StartAsync();
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [CentralGrants.KEYS_DESTROY]);
    await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(_subject);
    var pending = await central.Registry.BeginDestroyAsync(
      new CentralCaller("eraser", [CentralGrants.KEYS_DESTROY], "credential:stopped"), SubjectKeySelector.ForSubject(_subject), CancellationToken.None);

    var listed = await central.Http.GetFromJsonAsync<JsonElement>($"{CentralRoutes.ENROLLMENT}/destroys");

    var neverCompleted = listed.EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == pending);
    var matchedNothing = listed.EnumerateArray().Single(r => r.GetProperty("id").GetInt64() != pending);
    await Assert.That(neverCompleted.TryGetProperty("removed", out _)).IsFalse();
    await Assert.That(neverCompleted.TryGetProperty("completedAt", out _)).IsFalse();
    await Assert.That(neverCompleted.TryGetProperty("erasureSequence", out _)).IsFalse();
    await Assert.That(neverCompleted.GetProperty("identity").GetString()).IsEqualTo("credential:stopped");
    await Assert.That(matchedNothing.GetProperty("removed").GetArrayLength()).IsEqualTo(0);
    await Assert.That(matchedNothing.TryGetProperty("completedAt", out _)).IsTrue();
  }

  [Test]
  public async Task ARequestThatIsNotTheProtocol_IsABadRequest_WithWhyAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders", [.. CentralGrants.All]);
    var token = await _tokenAsync(orders);
    var cases = new (string Route, string Body)[] {
      (CentralRoutes.GET, "not json"),
      (CentralRoutes.GET, "null"),
      (CentralRoutes.GET, """{"refs":[],"selector":{"subjects":[]}}"""),
      (CentralRoutes.GET, "{}"),
      (CentralRoutes.GET, """{"selector":{}}"""),
      (CentralRoutes.GET_OR_CREATE, """{"refs":[{"subject":"0193b0a0-0000-7000-8000-0000000000a1","class":""}]}"""),
      (CentralRoutes.TOKEN, "[]"),
    };

    foreach (var (route, body) in cases) {
      using var response = await _postAsync(central, route, body, token);
      var error = await response.Content.ReadFromJsonAsync<JsonElement>();
      await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
      await Assert.That(error.GetProperty("error").GetString()).IsEqualTo("bad_request");
    }
  }

  [Test]
  public async Task ARefusedTokenRequest_IsUnauthorized_WithWhy_AndTheKeysArePublishedAnonymouslyAsync() {
    await using var central = await CentralHost.StartAsync();
    var (orders, _) = await central.EnrollServiceAsync("orders");
    await _tokenAsync(orders);

    using var refused = await _postAsync(central, CentralRoutes.TOKEN, """{"assertion":"not-a-token"}""", token: null);
    var keys = await central.Http.GetFromJsonAsync<JsonElement>(CentralRoutes.JWKS);

    await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    await Assert.That((await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()).Contains("not a token");
    var key = keys.GetProperty("keys").EnumerateArray().Single();
    await Assert.That(key.GetProperty("kty").GetString()).IsEqualTo("EC");
    await Assert.That(key.TryGetProperty("d", out _)).IsFalse();
  }

  [Test]
  public async Task ATrustedIssuerWhoseKeysCannotBeFetched_IsServiceUnavailable_NotARefusalAsync() {
    await using var central = await CentralHost.StartAsync(services => services.AddHttpClient(CentralTrustedIssuers.HTTP_CLIENT)
      .ConfigurePrimaryHttpMessageHandler(static () => new DownHandler()), settings: new() {
        ["Whizbang:Central:TrustedIssuers:0:Issuer"] = "https://login.example/t/v2.0",
        ["Whizbang:Central:TrustedIssuers:0:Audience"] = "api://central",
        ["Whizbang:Central:TrustedIssuers:0:JwksUri"] = "https://login.example/t/keys",
      });
    var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"alg":"RS256","kid":"k"}""")).TrimEnd('=');
    var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"iss":"https://login.example/t/v2.0"}""")).TrimEnd('=');

    using var response = await _postAsync(central, CentralRoutes.TOKEN, $$"""{"externalToken":"{{header}}.{{payload}}.c2ln"}""", token: null);

    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
  }

  [Test]
  public async Task ADestroy_FollowsTheOperatingModesRuleForWrites_WhileReadsAndDryRunsGoOnAsync() {
    await using var central = await CentralHost.StartAsync(static services => services.AddWhizbangOperatingState(),
      settings: new() { [OperatingModeOptions.MODE_KEY] = OperatingModes.READ_ONLY });
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [.. CentralGrants.All]);
    var store = eraser.GetRequiredService<ISubjectKeyStore>();
    var personal = new SubjectKeyRef(_subject, "PersonalData");
    await store.GetOrCreateManyAsync([personal]);

    var preview = await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject), dryRun: true);
    using var refused = await _postAsync(central, CentralRoutes.DESTROY, $$$"""{"selector":{"subjects":["{{{_subject}}}"]}}""", await _tokenAsync(eraser));
    var held = await Assert.That(async () => await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject))).Throws<CentralServiceUnavailableException>();

    await Assert.That(preview).IsEquivalentTo([personal]);
    await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
    await Assert.That(refused.Headers.GetValues(OperatingModeHttpHandler.HEADER).Single()).IsEqualTo(OperatingModes.READ_ONLY);
    await Assert.That(held!.Message).Contains("accepts no writes");
    await Assert.That((await store.GetManyAsync([personal])).Count).IsEqualTo(1);
    await Assert.That(central.Registry.Destroys).IsEmpty();
  }

  [Test]
  public async Task ADestroy_RunsInAModeThatAcceptsWritesAsync() {
    await using var central = await CentralHost.StartAsync(static services => services.AddWhizbangOperatingState());
    var (eraser, _) = await central.EnrollServiceAsync("eraser", [.. CentralGrants.All]);
    var store = eraser.GetRequiredService<ISubjectKeyStore>();
    var personal = new SubjectKeyRef(_subject, "PersonalData");
    await store.GetOrCreateManyAsync([personal]);

    var removed = await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject));

    await Assert.That(removed).IsEquivalentTo([personal]);
    await Assert.That(central.Registry.Destroys.Count).IsEqualTo(1);
  }

  [Test]
  public async Task Enrollment_EnrollsRevokesAndMapsIdentities_AndARevokedCredentialGetsNoNewTokenAsync() {
    await using var central = await CentralHost.StartAsync();
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var enrollment = $$"""{"service":"billing","publicKey":{{JsonSerializer.Serialize(key.ExportSubjectPublicKeyInfoPem())}},"grants":["keys:read"]}""";

    using var enrolled = await central.Http.PostAsync(CentralRoutes.ENROLLMENT, _json(enrollment));
    var credential = await enrolled.Content.ReadFromJsonAsync<JsonElement>();
    var credentialId = credential.GetProperty("credentialId").GetGuid();
    using var badKey = await central.Http.PostAsync(CentralRoutes.ENROLLMENT, _json("""{"service":"billing","publicKey":"nope"}"""));
    using var badBody = await central.Http.PostAsync(CentralRoutes.ENROLLMENT, _json("[]"));
    using var mapped = await central.Http.PostAsync($"{CentralRoutes.ENROLLMENT}/external-identities",
      _json("""{"issuer":"https://login.example","subject":"w-1","service":"billing"}"""));
    using var unknown = await central.Http.PostAsync($"{CentralRoutes.ENROLLMENT}/external-identities",
      _json("""{"issuer":"https://login.example","subject":"w-2","service":"nobody"}"""));
    using var badMap = await central.Http.PostAsync($"{CentralRoutes.ENROLLMENT}/external-identities", _json("1"));
    using var noSubject = await central.Http.PostAsync($"{CentralRoutes.ENROLLMENT}/external-identities",
      _json("""{"issuer":"https://login.example","subject":" ","service":"billing"}"""));
    using var unmapped = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/external-identities?issuer=https://login.example&subject=w-1");
    using var unmappedAgain = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/external-identities?issuer=https://login.example&subject=w-1");
    using var unnamed = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/external-identities?issuer=x");
    using var noIssuer = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/external-identities?subject=x");

    await Assert.That(enrolled.StatusCode).IsEqualTo(HttpStatusCode.Created);
    await Assert.That(credential.GetProperty("service").GetString()).IsEqualTo("billing");
    await Assert.That(credential.GetProperty("grants").EnumerateArray().Select(static g => g.GetString()!)).IsEquivalentTo(["keys:read"]);
    await Assert.That(badKey.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(badBody.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(mapped.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(badMap.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(noSubject.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(unmapped.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    await Assert.That(unmappedAgain.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    await Assert.That(unnamed.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    await Assert.That(noIssuer.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

    // A revoked credential: its cached token lives out its lifetime, but no new token is issued.
    var (orders, ordersCredential) = await central.EnrollServiceAsync("orders");
    var tokens = orders.GetRequiredService<ICentralTokenSource>();
    await tokens.GetAccessTokenAsync();
    using var revoked = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/credentials/{ordersCredential.CredentialId}");
    using var revokedAgain = await central.Http.DeleteAsync($"{CentralRoutes.ENROLLMENT}/credentials/{ordersCredential.CredentialId}");
    await orders.GetRequiredService<ISubjectKeyStore>().GetManyAsync([new SubjectKeyRef(_subject, "PersonalData")]);
    var denied = await Assert.That(async () => await tokens.GetAccessTokenAsync(refresh: true)).Throws<CentralAccessDeniedException>();
    await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    await Assert.That(revokedAgain.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    await Assert.That(denied!.Message).Contains("revoked");
    await Assert.That(credentialId).IsNotEqualTo(Guid.Empty);
  }

  [Test]
  public async Task KeyAccess_IsCountedPerCallingService_AndTokenExchangesByOutcomeAsync() {
    await using var central = await CentralHost.StartAsync(static services => services.AddMetrics());
    var meters = central.App.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
    using var requests = new MetricCollector<long>(meters, CentralMetrics.METER_NAME, "whizbang.central.key_requests");
    using var served = new MetricCollector<long>(meters, CentralMetrics.METER_NAME, "whizbang.central.keys_served");
    using var tokens = new MetricCollector<long>(meters, CentralMetrics.METER_NAME, "whizbang.central.token_exchanges");
    var (orders, _) = await central.EnrollServiceAsync("orders");
    var store = orders.GetRequiredService<ISubjectKeyStore>();

    await store.GetOrCreateManyAsync([new SubjectKeyRef(_subject, "PersonalData"), new SubjectKeyRef(_subject, "Financial")]);
    await Assert.That(async () => await store.DescribeAsync(SubjectKeySelector.ForSubject(_subject))).Throws<CentralAccessDeniedException>();
    using var anonymous = await _postAsync(central, CentralRoutes.GET, "{}", token: null);
    using var refused = await _postAsync(central, CentralRoutes.TOKEN, """{"assertion":"x"}""", token: null);

    var byOutcome = requests.GetMeasurementSnapshot().Select(static m => $"{m.Tags["caller"]}/{m.Tags["operation"]}/{m.Tags["outcome"]}");
    await Assert.That(byOutcome).IsEquivalentTo(["orders/get-or-create/ok", "orders/describe/forbidden", "anonymous/get/unauthenticated"]);
    var keys = served.GetMeasurementSnapshot().Single();
    await Assert.That(keys.Value).IsEqualTo(2);
    await Assert.That(keys.Tags["caller"]).IsEqualTo("orders");
    await Assert.That(tokens.GetMeasurementSnapshot().Select(static m => (string)m.Tags["outcome"]!)).IsEquivalentTo(["issued", "refused"]);
  }

  [Test]
  public async Task MappingNeedsTheCentralService_AndTheRoutesAreExemptFromTheAvailabilityGateAsync() {
    var exemptions = new WhizbangAvailabilityExemptions();
    await using var central = await CentralHost.StartAsync(services => services.AddSingleton(exemptions),
      map: static app => app.MapWhizbangCentralEnrollment("/ops/central"));
    var bare = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder().Build();

    await Assert.That(exemptions.IsExempt("/whizbang/central/keys/get")).IsTrue();
    await Assert.That(exemptions.IsExempt("/ops/central/credentials")).IsTrue();
    await Assert.That(() => bare.MapWhizbangCentral()).Throws<InvalidOperationException>();
    await Assert.That(() => bare.MapWhizbangCentralEnrollment()).Throws<InvalidOperationException>();
    await Assert.That(() => bare.MapWhizbangCentralEnrollment("")).Throws<ArgumentException>();
    await Assert.That(() => CentralEndpoints.MapWhizbangCentral(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => CentralEndpoints.MapWhizbangCentralEnrollment(null!)).Throws<ArgumentNullException>();
    await bare.DisposeAsync();
  }

  private sealed class DownHandler : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      throw new HttpRequestException("the issuer is down");
  }
}
