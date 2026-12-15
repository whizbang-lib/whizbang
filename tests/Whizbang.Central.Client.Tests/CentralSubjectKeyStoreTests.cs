// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Client.Tests;

/// <summary>
/// #2852: the central-service key store as a service sees it. Every operation is one batched, authenticated call; a key the
/// central service answers is absent is erased; a central service that does not answer is a transient failure, never an
/// empty answer, so nothing is redacted and no protected value is written in plaintext.
/// </summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralHttp.cs</code-under-test>
public class CentralSubjectKeyStoreTests {
  private static readonly Guid _subject = Guid.Parse("0193b0a0-0000-7000-8000-000000000001");
  private static readonly SubjectKeyRef _personal = new(_subject, "PersonalData");
  private static readonly SubjectKeyRef _marketing = new(_subject, "PersonalData", "Marketing");
  private static readonly byte[] _material = [.. Enumerable.Range(0, 32).Select(static i => (byte)i)];

  private static string _keyJson(SubjectKeyRef reference, Guid dekId) =>
    $$"""{"ref":{"subject":"{{reference.Subject}}","class":"{{reference.DataClass}}","purpose":{{(reference.Purpose is null ? "null" : $"\"{reference.Purpose}\"")}}},"dekId":"{{dekId}}","version":1,"material":"{{Convert.ToBase64String(_material)}}"}""";

  private static (CentralSubjectKeyStore Store, FakeCentral Central, CountingTokens Tokens) _store(Action<long>? sequenceSeen = null) {
    var central = new FakeCentral();
    var tokens = new CountingTokens();
    return (new CentralSubjectKeyStore(new FakeHttpClients(central), tokens) { ErasureSequenceSeen = sequenceSeen }, central, tokens);
  }

  [Test]
  public async Task TheFeedsHead_IsReadWithAToken_AndHandedOnAsync() {
    List<long> seen = [];
    var (store, central, _) = _store(seen.Add);
    central.OnJson(CentralRoutes.ERASURE_SEQUENCE, """{"erasureSequence":7}""");

    var head = await store.GetErasureSequenceAsync();

    await Assert.That(head).IsEqualTo(7L);
    await Assert.That(seen).IsEquivalentTo([7L]);
    await Assert.That(central.Requests[0].Method).IsEqualTo(HttpMethod.Get);
    await Assert.That(central.Requests[0].Authorization).IsEqualTo("Bearer cached");
    await Assert.That(central.Requests[0].Version).IsEqualTo(HttpVersion.Version20);
  }

  [Test]
  public async Task TheFeed_IsReadAfterACursor_InPagesOfAtMostMax_AsTheErasuresItHoldsAsync() {
    var (store, central, _) = _store();
    central.OnJson(CentralRoutes.ERASURES,
      $$"""{"erasures":[{"sequence":4,"selector":{"subjects":["{{_subject}}"],"classes":["PersonalData"]},"removed":[{"subject":"{{_subject}}","class":"PersonalData","purpose":"Marketing"}],"erasedAt":"2031-06-01T12:00:00+00:00"}],"erasureSequence":9}""");

    var erasures = await store.ReadErasuresAsync(3, 2);

    var erasure = erasures.Single();
    await Assert.That(central.Requests[0].Query).IsEqualTo("?after=3&max=2");
    await Assert.That(erasure.Sequence).IsEqualTo(4L);
    await Assert.That(erasure.Removed).IsEquivalentTo([_marketing]);
    await Assert.That(erasure.Selector.Subjects).IsEquivalentTo([_subject]);
    await Assert.That(erasure.Selector.Purposes).IsNull();
    await Assert.That(erasure.ErasedAt).IsEqualTo(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(async () => await store.ReadErasuresAsync(0, 0)).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task AFeedTheCentralServiceDoesNotAnswerFor_IsUnavailable_NeverNoErasuresAsync() {
    var (store, central, _) = _store();
    central.On(CentralRoutes.ERASURE_SEQUENCE, static (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    central.On(CentralRoutes.ERASURES, static (_, _) => throw new HttpRequestException("connection refused"));

    await Assert.That(async () => await store.GetErasureSequenceAsync()).Throws<CentralServiceUnavailableException>();
    await Assert.That(async () => await store.ReadErasuresAsync(0, 10)).Throws<CentralServiceUnavailableException>();
  }

  [Test]
  public async Task EveryKeyAnswer_HandsOnTheFeedsHeadItCarries_AndWithNoListenerItIsIgnoredAsync() {
    List<long> seen = [];
    var (store, central, _) = _store(seen.Add);
    var (quiet, quietCentral, _) = _store();
    var personal = Guid.CreateVersion7();
    central.OnJson(CentralRoutes.GET, $$"""{"keys":[{{_keyJson(_personal, personal)}}],"erasureSequence":5}""");
    central.OnJson(CentralRoutes.DESTROY, """{"refs":[],"erasureSequence":6}""");
    quietCentral.OnJson(CentralRoutes.GET, """{"keys":[],"erasureSequence":5}""");

    await store.GetManyAsync([_personal]);
    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject));
    await quiet.GetManyAsync([_personal]);

    await Assert.That(seen).IsEquivalentTo([5L, 6L]);
  }

  [Test]
  public async Task GetOrCreateMany_SendsTheRefsOnce_InOneAuthenticatedHttp2Call_AndReturnsTheKeysAsync() {
    var (store, central, tokens) = _store();
    var personal = Guid.CreateVersion7();
    var marketing = Guid.CreateVersion7();
    central.OnJson(CentralRoutes.GET_OR_CREATE, $$"""{"keys":[{{_keyJson(_personal, personal)}},{{_keyJson(_marketing, marketing)}}]}""");

    var keys = await store.GetOrCreateManyAsync([_personal, _marketing, _personal]);

    await Assert.That(keys.Count).IsEqualTo(2);
    await Assert.That(keys[_personal].DekId).IsEqualTo(personal);
    await Assert.That(keys[_marketing].DekId).IsEqualTo(marketing);
    await Assert.That(keys[_marketing].Material.ToArray().SequenceEqual(_material)).IsTrue();
    await Assert.That(central.Requests.Count).IsEqualTo(1);
    await Assert.That(central.Requests[0].Authorization).IsEqualTo("Bearer cached");
    await Assert.That(central.Requests[0].Version).IsEqualTo(HttpVersion.Version20);
    var refs = central.Body(0).GetProperty("refs");
    await Assert.That(refs.GetArrayLength()).IsEqualTo(2);
    await Assert.That(refs[1].GetProperty("purpose").GetString()).IsEqualTo("Marketing");
    await Assert.That(tokens.Calls).IsEquivalentTo([false]);
  }

  [Test]
  public async Task GetMany_AKeyTheCentralServiceDoesNotReturn_IsAbsent_WhichIsErasedAsync() {
    var (store, central, _) = _store();
    var personal = Guid.CreateVersion7();
    central.OnJson(CentralRoutes.GET, $$"""{"keys":[{{_keyJson(_personal, personal)}}]}""");

    var keys = await store.GetManyAsync([_personal, _marketing]);

    await Assert.That(keys.ContainsKey(_personal)).IsTrue();
    await Assert.That(keys.ContainsKey(_marketing)).IsFalse();
    await Assert.That(central.Requests[0].Path).IsEqualTo(CentralRoutes.GET);
  }

  [Test]
  public async Task NoRefs_MakeNoCallAsync() {
    var (store, central, tokens) = _store();

    await Assert.That((await store.GetOrCreateManyAsync([])).Count).IsEqualTo(0);
    await Assert.That((await store.GetManyAsync([])).Count).IsEqualTo(0);

    await Assert.That(central.Requests.Count).IsEqualTo(0);
    await Assert.That(tokens.Calls.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Unreachable_IsUnavailable_NeverAnEmptyAnswerAsync() {
    var (store, central, _) = _store();
    central.On(CentralRoutes.GET, static (_, _) => throw new HttpRequestException("connection refused"));
    central.On(CentralRoutes.GET_OR_CREATE, static (_, _) => throw new HttpRequestException("connection refused"));

    var read = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<CentralServiceUnavailableException>();
    var write = await Assert.That(async () => await store.GetOrCreateManyAsync([_personal])).Throws<CentralServiceUnavailableException>();

    await Assert.That(read!.Message).Contains("could not be reached");
    await Assert.That(read.InnerException).IsTypeOf<HttpRequestException>();
    await Assert.That(write!.Message).Contains(FakeCentral.Address.Host);
  }

  [Test]
  [Arguments(HttpStatusCode.InternalServerError)]
  [Arguments(HttpStatusCode.ServiceUnavailable)]
  [Arguments(HttpStatusCode.BadGateway)]
  [Arguments(HttpStatusCode.RequestTimeout)]
  [Arguments(HttpStatusCode.TooManyRequests)]
  public async Task AServerThatFails_IsUnavailable_WithItsReasonAsync(HttpStatusCode status) {
    var (store, central, _) = _store();
    central.OnJson(CentralRoutes.GET, """{"error":"backend","message":"the key database is down"}""", status);

    var thrown = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<CentralServiceUnavailableException>();

    await Assert.That(thrown!.Message).Contains(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(thrown.Message).Contains("the key database is down");
  }

  [Test]
  public async Task ATimeout_IsUnavailable_ButTheCallersCancellationIsNotAsync() {
    var (store, central, _) = _store();
    central.On(CentralRoutes.GET, static (_, _) => throw new TaskCanceledException("timed out"));

    var timedOut = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<CentralServiceUnavailableException>();
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();
    var stopped = await Assert.That(async () => await store.GetManyAsync([_personal], canceled.Token)).Throws<OperationCanceledException>();

    await Assert.That(timedOut!.Message).Contains("in time");
    await Assert.That(stopped).IsNotTypeOf<CentralServiceUnavailableException>();
  }

  [Test]
  public async Task ABodyThatIsNotTheProtocol_IsUnavailable_NeverAnEmptyAnswerAsync() {
    var (store, central, _) = _store();
    central.OnJson(CentralRoutes.GET, "<html>proxy</html>");
    central.OnJson(CentralRoutes.GET_OR_CREATE, "null");

    var garbled = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<CentralServiceUnavailableException>();
    var empty = await Assert.That(async () => await store.GetOrCreateManyAsync([_personal])).Throws<CentralServiceUnavailableException>();

    await Assert.That(garbled!.Message).Contains("not its protocol");
    await Assert.That(empty!.Message).Contains("no body");
  }

  [Test]
  public async Task ARefusedToken_IsRefreshedOnce_AndTheCallRepeatedAsync() {
    var (store, central, tokens) = _store();
    central.On(CentralRoutes.GET, static (_, token) => token == "cached"
      ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
      : FakeCentral.Json("""{"keys":[]}"""));

    var keys = await store.GetManyAsync([_personal]);

    await Assert.That(keys.Count).IsEqualTo(0);
    await Assert.That(tokens.Calls).IsEquivalentTo([false, true]);
    await Assert.That(central.Requests.Select(static r => r.Authorization ?? string.Empty)).IsEquivalentTo(["Bearer cached", "Bearer refreshed-2"]);
  }

  [Test]
  public async Task ATokenRefusedTwice_OrAMissingGrant_IsAccessDeniedAsync() {
    var (store, central, _) = _store();
    central.On(CentralRoutes.GET, static (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
    central.OnJson(CentralRoutes.DESCRIBE, """{"error":"forbidden","message":"orders lacks keys:describe"}""", HttpStatusCode.Forbidden);

    var unauthorized = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<CentralAccessDeniedException>();
    var forbidden = await Assert.That(async () => await store.DescribeAsync(SubjectKeySelector.ForSubject(_subject))).Throws<CentralAccessDeniedException>();

    await Assert.That(unauthorized!.Message).Contains("401");
    await Assert.That(forbidden!.Message).Contains("orders lacks keys:describe");
  }

  [Test]
  public async Task ABadRequest_IsAnArgumentError_WithTheCentralServicesReason_OrItsStatusAsync() {
    var (store, central, _) = _store();
    central.OnJson(CentralRoutes.DESCRIBE, """{"error":"bad_request","message":"no subject"}""", HttpStatusCode.BadRequest);
    central.OnJson(CentralRoutes.GET, "not json", HttpStatusCode.BadRequest);
    central.On(CentralRoutes.GET_OR_CREATE, static (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest));

    var described = await Assert.That(async () => await store.DescribeAsync(SubjectKeySelector.ForSubject(_subject))).Throws<ArgumentException>();
    var read = await Assert.That(async () => await store.GetManyAsync([_personal])).Throws<ArgumentException>();
    var created = await Assert.That(async () => await store.GetOrCreateManyAsync([_personal])).Throws<ArgumentException>();

    await Assert.That(described!.Message).Contains("no subject");
    await Assert.That(read!.Message).Contains("400");
    await Assert.That(created!.Message).Contains("400");
  }

  /// <summary>
  /// #3009: a selector's age bound and origin travel with it. A request that carries an age bound goes to a route of its
  /// own, which a central service that predates the bound does not serve: that service answers "not found" and nothing
  /// is read or destroyed, where on the plain route it would have ignored the bound and matched every key.
  /// </summary>
  [Test]
  public async Task ASelectorsAgeBoundAndOrigin_TravelWithIt_OnRoutesOnlyAServiceThatAppliesTheBoundServesAsync() {
    var (store, central, _) = _store();
    var bound = new DateTimeOffset(2031, 5, 1, 0, 0, 0, TimeSpan.Zero);
    var aged = new SubjectKeySelector { Classes = ["PersonalData"], Purposes = [null], CreatedBefore = bound, Origin = SubjectErasureOrigin.Retention };
    central.OnJson(CentralRoutes.GET_AGED, """{"keys":[]}""");
    central.OnJson(CentralRoutes.DESCRIBE_AGED, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData"}]}""");
    central.OnJson(CentralRoutes.DESTROY_AGED, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData"}]}""");
    central.OnJson(CentralRoutes.DESTROY, """{"refs":[]}""");

    await store.GetManyAsync(aged);
    var described = await store.DescribeAsync(aged);
    var previewed = await store.DestroyManyAsync(aged, dryRun: true);
    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(_subject) with { Origin = SubjectErasureOrigin.Scheduled });

    await Assert.That(store.SupportsCreatedBefore).IsTrue();
    await Assert.That(described).IsEquivalentTo([_personal]);
    await Assert.That(previewed).IsEquivalentTo([_personal]);
    await Assert.That(central.Requests.Select(r => r.Path)).IsEquivalentTo(
      [CentralRoutes.GET_AGED, CentralRoutes.DESCRIBE_AGED, CentralRoutes.DESTROY_AGED, CentralRoutes.DESTROY]);
    foreach (var index in new[] { 0, 1, 2 }) {
      var selector = central.Body(index).GetProperty("selector");
      await Assert.That(selector.GetProperty("createdBefore").GetDateTimeOffset()).IsEqualTo(bound);
      await Assert.That(selector.GetProperty("origin").GetString()).IsEqualTo("retention");
    }
    await Assert.That(central.Body(2).GetProperty("dryRun").GetBoolean()).IsTrue();
    var plain = central.Body(3).GetProperty("selector");
    await Assert.That(plain.GetProperty("origin").GetString()).IsEqualTo("scheduled");
    await Assert.That(plain.TryGetProperty("createdBefore", out _)).IsFalse();
  }

  [Test]
  public async Task ACentralServiceThatPredatesTheAgeBound_RefusesIt_AndNothingIsDestroyedAsync() {
    var (store, central, _) = _store();
    var aged = new SubjectKeySelector { Classes = ["PersonalData"], CreatedBefore = DateTimeOffset.UnixEpoch };
    // The earlier service serves the plain routes only; it would have read this selector as "every PersonalData key".
    central.OnJson(CentralRoutes.DESTROY, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData"}]}""");
    central.OnJson(CentralRoutes.DESCRIBE, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData"}]}""");

    await Assert.That(async () => await store.DestroyManyAsync(aged)).Throws<CentralAccessDeniedException>();
    await Assert.That(async () => await store.DescribeAsync(aged)).Throws<CentralAccessDeniedException>();

    await Assert.That(central.Requests.Select(r => r.Path)).IsEquivalentTo([CentralRoutes.DESTROY_AGED, CentralRoutes.DESCRIBE_AGED])
      .Because("the plain routes were never called with a bound they would have dropped");
  }

  [Test]
  public async Task Selectors_GetDescribeAndDestroy_CarryTheSelectorAndTheDryRunAsync() {
    var (store, central, _) = _store();
    var personal = Guid.CreateVersion7();
    central.OnJson(CentralRoutes.GET, $$"""{"keys":[{{_keyJson(_personal, personal)}}]}""");
    central.OnJson(CentralRoutes.DESCRIBE, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData"}]}""");
    central.OnJson(CentralRoutes.DESTROY, $$"""{"refs":[{"subject":"{{_subject}}","class":"PersonalData","purpose":"Marketing"}]}""");

    var warmed = await store.GetManyAsync(SubjectKeySelector.ForClass(_subject, "PersonalData"));
    var described = await store.DescribeAsync(new SubjectKeySelector { Classes = ["PersonalData"] });
    var previewed = await store.DestroyManyAsync(SubjectKeySelector.ForPurpose(_subject, "PersonalData", "Marketing"), dryRun: true);

    await Assert.That(warmed[_personal].DekId).IsEqualTo(personal);
    await Assert.That(described).IsEquivalentTo([_personal]);
    await Assert.That(previewed).IsEquivalentTo([_marketing]);
    var get = central.Body(0).GetProperty("selector");
    await Assert.That(get.GetProperty("subjects")[0].GetGuid()).IsEqualTo(_subject);
    await Assert.That(get.TryGetProperty("purposes", out _)).IsFalse();
    await Assert.That(central.Body(1).GetProperty("selector").TryGetProperty("subjects", out _)).IsFalse();
    await Assert.That(central.Body(2).GetProperty("dryRun").GetBoolean()).IsTrue();
    await Assert.That(central.Body(2).GetProperty("selector").GetProperty("purposes")[0].GetString()).IsEqualTo("Marketing");
  }

  [Test]
  public async Task AFullyOpenSelector_IsRefusedBeforeAnyCall_ForAReadOrADestroyAsync() {
    var (store, central, _) = _store();

    await Assert.That(async () => await store.GetManyAsync(new SubjectKeySelector())).Throws<ArgumentException>();
    await Assert.That(async () => await store.DestroyManyAsync(new SubjectKeySelector())).Throws<ArgumentException>();

    await Assert.That(central.Requests.Count).IsEqualTo(0);
  }

  [Test]
  public async Task IndexKeys_AreFetchedPerSliceOnce_AndReturnedBySliceAsync() {
    var (store, central, _) = _store();
    var dek = Guid.CreateVersion7();
    central.OnJson(CentralRoutes.INDEX_KEYS,
      $$"""{"keys":[{"slice":{"class":"PersonalData","purpose":null},"dekId":"{{dek}}","version":1,"material":"{{Convert.ToBase64String(_material)}}"}]}""");

    var keys = await store.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice("PersonalData", null), new ProtectedIndexSlice("PersonalData", null)]);

    await Assert.That(keys[new ProtectedIndexSlice("PersonalData", null)].DekId).IsEqualTo(dek);
    await Assert.That(central.Body(0).GetProperty("slices").GetArrayLength()).IsEqualTo(1);
  }

  [Test]
  public async Task ThroughTheKeyCache_AnUnavailableCentralService_NeitherRedactsAReadNorLetsAWriteThroughAsync() {
    // The pipeline reads and writes through the cache; a key the cache could not fetch must not become a redaction.
    var (store, central, _) = _store();
    central.On(CentralRoutes.GET, static (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    central.On(CentralRoutes.GET_OR_CREATE, static (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());

    await Assert.That(async () => await cache.AcquireAsync([_personal])).Throws<CentralServiceUnavailableException>();
    await Assert.That(async () => await cache.AcquireOrCreateAsync([_personal])).Throws<CentralServiceUnavailableException>();
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    var (store, _, tokens) = _store();

    await Assert.That(() => new CentralSubjectKeyStore(null!, tokens)).Throws<ArgumentNullException>();
    await Assert.That(() => new CentralSubjectKeyStore(new FakeHttpClients(new FakeCentral()), null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.GetOrCreateManyAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.GetManyAsync((IReadOnlyCollection<SubjectKeyRef>)null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.GetManyAsync((SubjectKeySelector)null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.DescribeAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.DestroyManyAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await store.GetOrCreateIndexKeysAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(JsonSerializer.Serialize(new ErrorResponse("e", "m"), CentralJsonContext.Default.ErrorResponse)).Contains("\"message\":\"m\"");
  }
}
