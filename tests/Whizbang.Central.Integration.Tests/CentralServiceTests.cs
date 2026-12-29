// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Azure.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Core.OperatingMode;
using Whizbang.Core.Transports;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #2852: a central service over a real key database, with services calling it. Two services share one key store through
/// it; an erasure by the service granted destroy reaches both and is audited; a revoked credential, a missing grant and an
/// unmapped cloud identity are refused; a central service that does not answer is never read as an erasure; and an
/// application service can hold the central role itself, reaching its own keys in process.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class CentralServiceTests {
  private const string ISSUER = "https://login.example/tenant/v2.0";
  private const string AUDIENCE = "api://whizbang-central";
  private static readonly RSA _externalKey = RSA.Create(2048);

  // Every token here is minted, exchanged and checked on this clock: the central service, its directory, the services'
  // clients and the cloud identity all run on it, so no expiry depends on when the test runs.
  private static readonly DateTimeOffset _start = DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  private static async Task<WebApplication> _centralAsync(KeyDatabase database, Action<IServiceCollection>? more = null) {
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    var rsa = _externalKey.ExportParameters(false);
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:TrustedIssuers:0:Issuer"] = ISSUER,
      ["Whizbang:Central:TrustedIssuers:0:Audience"] = AUDIENCE,
      ["Whizbang:Central:TrustedIssuers:0:Jwks"] =
        $$"""{"keys":[{"kty":"RSA","kid":"ext-1","n":"{{Base64Url.EncodeToString(rsa.Modulus)}}","e":"{{Base64Url.EncodeToString(rsa.Exponent)}}"}]}""",
    });
    builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(_start));
    builder.Services.AddWhizbangCentral(keyDatabase: database.Configure);
    more?.Invoke(builder.Services);
    var app = builder.Build();
    app.MapWhizbangCentral();
    await app.StartAsync();
    return app;
  }

  private static ServiceProvider _service(WebApplication central, string service, CentralCredential? credential, ECDsa? key,
      Action<IServiceCollection>? more = null, string address = "http://localhost/") {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:Client:Address"] = address,
      ["Whizbang:Central:Client:Service"] = service,
      ["Whizbang:Central:Client:CredentialId"] = credential?.CredentialId.ToString(),
      ["Whizbang:Central:Client:PrivateKey"] = key?.ExportPkcs8PrivateKeyPem(),
      ["Whizbang:Central:Client:TokenScope"] = key is null ? "api://whizbang-central/.default" : null,
      ["Whizbang:Central:Client:Timeout"] = CentralTestClient.TIMEOUT,
    }).Build());
    services.AddSingleton(central.Services.GetRequiredService<TimeProvider>());
    more?.Invoke(services);
    services.AddWhizbangCentralClient();
    if (address == "http://localhost/") {
      services.AddHttpClient(CentralRoutes.HTTP_CLIENT).ConfigurePrimaryHttpMessageHandler(() => central.GetTestServer().CreateHandler());
    }
    return services.BuildServiceProvider();
  }

  private static async Task<(ServiceProvider Service, CentralCredential Credential)> _enrolledAsync(
      WebApplication central, string service, IReadOnlyCollection<string>? grants = null, Action<IServiceCollection>? more = null) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await central.Services.GetRequiredService<ICentralEnrollment>().EnrollAsync(service, key.ExportSubjectPublicKeyInfoPem(), grants);
    return (_service(central, service, credential, key, more), credential);
  }

  [Test]
  public async Task TwoServices_ShareOneKeyStoreThroughTheCentralService_AndAnErasureReachesBoth_AndIsAuditedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    var (orders, _) = await _enrolledAsync(central, "orders");
    var (billing, _) = await _enrolledAsync(central, "billing");
    var (eraser, eraserCredential) = await _enrolledAsync(central, "eraser", [CentralGrants.KEYS_DESTROY]);
    await using var o = orders;
    await using var b = billing;
    await using var e = eraser;
    var subject = Guid.CreateVersion7();
    var personal = new SubjectKeyRef(subject, "PersonalData");
    var financial = new SubjectKeyRef(subject, "Financial");

    var written = await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([personal, financial]);
    var read = await billing.GetRequiredService<ISubjectKeyStore>().GetManyAsync([personal, financial]);
    var removed = await eraser.GetRequiredService<ISubjectKeyStore>().DestroyAsync(subject, "PersonalData");
    var afterOrders = await orders.GetRequiredService<ISubjectKeyStore>().GetManyAsync([personal, financial]);
    var afterBilling = await billing.GetRequiredService<ISubjectKeyStore>().GetManyAsync([personal, financial]);
    var audit = await central.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync();

    await Assert.That(read[personal].DekId).IsEqualTo(written[personal].DekId);
    await Assert.That(read[personal].Material.ToArray().SequenceEqual(written[personal].Material.ToArray())).IsTrue();
    await Assert.That(removed).IsEquivalentTo([personal]);
    await Assert.That(afterOrders.Keys).IsEquivalentTo([financial]);
    await Assert.That(afterBilling.Keys).IsEquivalentTo([financial]);
    await Assert.That(await database.CountAsync("wh_subjects")).IsEqualTo(1);
    var record = audit.Single();
    await Assert.That(record.Caller).IsEqualTo("eraser");
    await Assert.That(record.Identity).IsEqualTo($"credential:{eraserCredential.CredentialId}");
    await Assert.That(record.Removed).IsEquivalentTo([personal]);
  }

  [Test]
  public async Task ARevokedCredential_StopsNewTokens_AndAMissingGrantIsRefusedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    var (orders, credential) = await _enrolledAsync(central, "orders");
    await using var o = orders;
    var store = orders.GetRequiredService<ISubjectKeyStore>();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData");
    await store.GetOrCreateManyAsync([reference]);

    var describe = await Assert.That(async () => await store.DescribeAsync(SubjectKeySelector.ForSubject(reference.Subject))).Throws<CentralAccessDeniedException>();
    var destroy = await Assert.That(async () => await store.DestroyManyAsync(SubjectKeySelector.ForSubject(reference.Subject))).Throws<CentralAccessDeniedException>();
    await central.Services.GetRequiredService<ICentralEnrollment>().RevokeAsync(credential.CredentialId);
    var revoked = await Assert.That(async () => await orders.GetRequiredService<ICentralTokenSource>().GetAccessTokenAsync(refresh: true))
      .Throws<CentralAccessDeniedException>();

    await Assert.That(describe!.Message).Contains("keys:describe");
    await Assert.That(destroy!.Message).Contains("keys:destroy");
    await Assert.That(revoked!.Message).Contains("revoked");
  }

  [Test]
  public async Task ACloudIdentity_IsAcceptedOnlyOnceMappedToAnEnrolledServiceAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var enrollment = central.Services.GetRequiredService<ICentralEnrollment>();
    await enrollment.EnrollAsync("reports", key.ExportSubjectPublicKeyInfoPem(), [CentralGrants.KEYS_READ]);
    await using var reports = _service(central, "reports", null, null,
      services => services.AddSingleton<TokenCredential>(new ExternalIdentity("workload-reports", central.Services.GetRequiredService<TimeProvider>())));
    var store = reports.GetRequiredService<ISubjectKeyStore>();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData");

    var unmapped = await Assert.That(async () => await store.GetManyAsync([reference])).Throws<CentralAccessDeniedException>();
    await enrollment.MapExternalIdentityAsync(ISSUER, "workload-reports", "reports");
    var keys = await store.GetManyAsync([reference]);

    await Assert.That(reports.GetRequiredService<ICentralTokenSource>()).IsTypeOf<TokenCredentialTokenSource>();
    await Assert.That(unmapped!.Message).Contains("maps to no enrolled service");
    await Assert.That(keys).IsEmpty();
  }

  [Test]
  public async Task ACentralServiceThatDoesNotAnswer_IsUnavailable_NeverAnErasure_ForReadsAndWritesAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await central.Services.GetRequiredService<ICentralEnrollment>().EnrollAsync("orders", key.ExportSubjectPublicKeyInfoPem());
    // Nothing listens on port 1: every connection is refused.
    await using var orders = _service(central, "orders", credential, key, address: "http://127.0.0.1:1/");
    var store = orders.GetRequiredService<ISubjectKeyStore>();
    var cache = orders.GetRequiredService<ISubjectKeyCache>();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData");

    await Assert.That(async () => await store.GetManyAsync([reference])).Throws<CentralServiceUnavailableException>();
    await Assert.That(async () => await store.GetOrCreateManyAsync([reference])).Throws<CentralServiceUnavailableException>();
    await Assert.That(async () => await cache.AcquireAsync([reference])).Throws<CentralServiceUnavailableException>();
    await Assert.That(async () => await cache.AcquireOrCreateAsync([reference])).Throws<CentralServiceUnavailableException>();
  }

  [Test]
  public async Task AnApplicationService_CanHoldTheCentralRole_ReachingItsOwnKeysInProcess_WhileOthersCallItAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    // The application service: its own work, plus the central role and endpoints.
    await using var application = await _centralAsync(database);
    var (orders, _) = await _enrolledAsync(application, "orders");
    await using var o = orders;
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), "PersonalData");

    var own = await application.Services.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([reference]);
    var signingKeysAfterOwnUse = await database.CountAsync("wh_central_signing_keys");
    var theirs = await orders.GetRequiredService<ISubjectKeyStore>().GetManyAsync([reference]);

    // In process: no token was ever issued for the service's own call, so no signing key existed until the other service's.
    await Assert.That(signingKeysAfterOwnUse).IsEqualTo(0);
    await Assert.That(theirs[reference].DekId).IsEqualTo(own[reference].DekId);
    await Assert.That(application.Services.GetRequiredService<ISubjectKeyStore>()).IsNotTypeOf<CentralSubjectKeyStore>();
    await Assert.That(application.Services.GetService<CentralClientOptions>()).IsNull();
    // Holding the role and registering a client to reach keys elsewhere fails, whichever is registered first.
    await Assert.That(() => new ServiceCollection().AddWhizbangCentral().AddWhizbangCentralClient()).Throws<InvalidOperationException>();
    await Assert.That(() => new ServiceCollection().AddWhizbangCentralClient().AddWhizbangCentral()).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task AnErasureThroughOneService_ReachesAnother_AndAServiceThatWasDownCatchesUpWhenItStartsAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    var billingErasures = new Component.Tests.ServiceErasures();
    var reportsErasures = new Component.Tests.ServiceErasures();
    var (orders, _) = await _enrolledAsync(central, "orders");
    var (billing, _) = await _enrolledAsync(central, "billing", more: billingErasures.Register);
    var (privacy, _) = await _enrolledAsync(central, "privacy", [CentralGrants.KEYS_DESTROY]);
    // reports is enrolled, but down: its instances start only after the erasure.
    using var reportsKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var reportsCredential = await central.Services.GetRequiredService<ICentralEnrollment>().EnrollAsync("reports", reportsKey.ExportSubjectPublicKeyInfoPem());
    await using var o = orders;
    await using var b = billing;
    await using var p = privacy;
    var subject = Guid.CreateVersion7();
    var personal = new SubjectKeyRef(subject, "PersonalData");
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([personal]);
    await using (var lease = await billing.GetRequiredService<ISubjectKeyCache>().AcquireAsync([personal])) {
      await Assert.That(lease[personal]).IsNotNull();
    }

    await privacy.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(subject);
    var billingPoll = await billing.GetRequiredService<SubjectErasureFollower>().PollAsync();
    await using var reports = _service(central, "reports", reportsCredential, reportsKey, reportsErasures.Register);
    var reportsFollower = reports.GetRequiredService<SubjectErasureFollower>();
    await reportsFollower.StartAsync(CancellationToken.None);
    var caughtUp = await reportsErasures.CascadedAsync(1);
    await reportsFollower.StopAsync(CancellationToken.None);

    await Assert.That(billingPoll).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1));
    await Assert.That(billingErasures.Cascaded.Single().Removed).IsEquivalentTo([personal]);
    await Assert.That(((SubjectKeyCache)billing.GetRequiredService<ISubjectKeyCache>()).Count).IsEqualTo(0).Because("the erased key left billing's cache");
    await Assert.That(caughtUp.Removed).IsEquivalentTo([personal]);
    await Assert.That(reportsErasures.Cursor).IsEqualTo(1L);
    var audit = (await central.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync()).Single();
    await Assert.That(audit.ErasureSequence).IsEqualTo(1L);
  }

  [Test]
  public async Task AFollowerThatCannotReachTheCentralService_ChangesNothing_AndARevokedCredentialCannotReadTheFeedAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await _centralAsync(database);
    var erasures = new Component.Tests.ServiceErasures();
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var enrollment = central.Services.GetRequiredService<ICentralEnrollment>();
    var credential = await enrollment.EnrollAsync("billing", key.ExportSubjectPublicKeyInfoPem());
    var (privacy, _) = await _enrolledAsync(central, "privacy", [CentralGrants.KEYS_DESTROY]);
    await using var p = privacy;
    var (orders, _) = await _enrolledAsync(central, "orders");
    await using var o = orders;
    var subject = Guid.CreateVersion7();
    await orders.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([new SubjectKeyRef(subject, "PersonalData")]);
    await privacy.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(subject);
    // Nothing listens on port 1: every connection is refused.
    await using var unreachable = _service(central, "billing", credential, key, erasures.Register, address: "http://127.0.0.1:1/");
    var follower = unreachable.GetRequiredService<SubjectErasureFollower>();

    var failed = await Assert.That(async () => await follower.PollAsync()).Throws<CentralServiceUnavailableException>();
    await enrollment.RevokeAsync(credential.CredentialId);
    await using var revoked = _service(central, "billing", credential, key);
    var refused = await Assert.That(async () => await revoked.GetRequiredService<ISubjectKeyStore>().ReadErasuresAsync(0, 10))
      .Throws<CentralAccessDeniedException>();

    await Assert.That(failed).IsNotNull();
    await Assert.That(erasures.Cascaded).IsEmpty().Because("unavailable is not erased");
    await Assert.That(erasures.Cursor).IsEqualTo(0L);
    await Assert.That(follower.EvictedThrough).IsEqualTo(-1L);
    await Assert.That(follower.Fault!.Reason).Contains("could not be reached");
    await Assert.That(refused!.Message).Contains("revoked");
  }

  [Test]
  public async Task AnApplicationServiceHoldingTheRole_FollowsTheFeedInProcessAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var erasures = new Component.Tests.ServiceErasures();
    await using var application = await _centralAsync(database, erasures.Register);
    var (privacy, _) = await _enrolledAsync(application, "privacy", [CentralGrants.KEYS_DESTROY]);
    await using var p = privacy;
    var subject = Guid.CreateVersion7();
    var personal = new SubjectKeyRef(subject, "PersonalData");
    await application.Services.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([personal]);

    await privacy.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(subject);
    var progress = await application.Services.GetRequiredService<SubjectErasureFollower>().PollAsync();

    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, 1));
    await Assert.That(erasures.Cascaded.Single().Removed).IsEquivalentTo([personal]);
    // In process: the application's store is the key database itself, and it registers no client to reach it over HTTP.
    await Assert.That(application.Services.GetRequiredService<ISubjectKeyStore>()).IsNotTypeOf<CentralSubjectKeyStore>();
    await Assert.That(application.Services.GetService<ICentralTokenSource>()).IsNull();
  }

  [Test]
  public async Task AnIdleService_LearnsOfAnErasureThroughTheBrokerPushAlone_OverARealKeyDatabaseAsync() {
    // #3066: the service makes no key call after its first poll and its poll interval never elapses on the shared fake
    // clock, so only the central service's notification, published after the destroy committed, can wake its follower.
    await using var database = await KeyDatabase.CreateAsync();
    var broker = new InProcessTransport();
    await using var central = await _centralAsync(database, services => services.AddWhizbangTransport(_ => broker));
    var erasures = new Component.Tests.ServiceErasures();
    var (billing, _) = await _enrolledAsync(central, "billing", more: services => {
      services.AddWhizbangTransport(_ => broker);
      erasures.Register(services);
    });
    var (privacy, _) = await _enrolledAsync(central, "privacy", [CentralGrants.KEYS_DESTROY]);
    await using var b = billing;
    await using var p = privacy;
    var subject = Guid.CreateVersion7();
    var personal = new SubjectKeyRef(subject, "PersonalData");
    await billing.GetRequiredService<ISubjectKeyStore>().GetOrCreateManyAsync([personal]);
    var follower = billing.GetRequiredService<SubjectErasureFollower>();
    var worker = billing.GetRequiredService<SubjectErasureNoticeWorker>();
    var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.Polled += _ => firstPoll.TrySetResult();
    // A poll that fails is retried only at the poll interval, which never passes here: it fails the test at once instead.
    var pollFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    follower.PollFailed += ex => pollFailed.TrySetException(ex);
    await follower.StartAsync(CancellationToken.None);
    await worker.StartAsync(CancellationToken.None);
    SubjectErasure cascaded;
    try {
      await firstPoll.Task;
      await worker.WhenSubscribed;

      await privacy.GetRequiredService<ISubjectKeyStore>().DestroyAllAsync(subject);
      var cascading = erasures.CascadedAsync(1);
      await await Task.WhenAny(cascading, pollFailed.Task);
      cascaded = await cascading;
    } finally {
      await follower.StopAsync(CancellationToken.None);
      await worker.StopAsync(CancellationToken.None);
    }

    await Assert.That(cascaded.Removed).IsEquivalentTo([personal]);
    await Assert.That(central.Services.GetRequiredService<TimeProvider>().GetUtcNow()).IsEqualTo(_start).Because("no poll interval passed");
    await Assert.That(central.Services.GetRequiredService<SubjectDataProtectionMetrics>().NoticesPublished).IsEqualTo(1L);
    await Assert.That(billing.GetRequiredService<SubjectDataProtectionMetrics>().NoticesReceived).IsEqualTo(1L);
  }

  /// <summary>A cloud identity whose tokens the trusted issuer signs: RS256, for the configured audience.</summary>
  private sealed class ExternalIdentity(string subject, TimeProvider clock) : TokenCredential {
    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) {
      var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"RS256","kid":"ext-1"}"""));
      var expires = clock.GetUtcNow().AddHours(1);
      var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(
        $$"""{"iss":"{{ISSUER}}","aud":"{{AUDIENCE}}","sub":"{{subject}}","exp":{{expires.ToUnixTimeSeconds()}}}"""));
#pragma warning disable S5542 // RS256 is PKCS #1 v1.5 by definition (RFC 7518): the external issuer signs this way.
      var signature = _externalKey.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
#pragma warning restore S5542
      return new AccessToken($"{header}.{payload}.{Base64Url.EncodeToString(signature)}", expires);
    }

    public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      ValueTask.FromResult(GetToken(requestContext, cancellationToken));
  }
}
