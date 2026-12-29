// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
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
using Whizbang.Testing.Contracts;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3009: retention through a real central service. A service that reaches its keys through the central service sweeps a
/// retention policy: the age bound and the origin travel with each selector, the central service applies the bound in
/// its key database, and only the keys older than the period go. A younger key of the same class and purpose stays, the
/// feed records why the erasure ran, and the service's own cascade is handed an erasure recorded as retention's.
/// </summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central.Client/CentralWire.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralEndpoints.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#an-age-bound-is-honored-or-refused</docs>
[Category("Integration")]
[Category("Postgres")]
public class CentralRetentionTests {
  private const string DATA_CLASS = "PersonalData";
  private static readonly TimeSpan _period = TimeSpan.FromDays(30);

  [Test]
  public async Task ARetentionSweepThroughTheCentralClient_ErasesOnlyKeysOlderThanTheBound_AndIsRecordedAsRetentionAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    await using var central = await CentralHost.StartAsync(database);
    var erasures = new Component.Tests.ServiceErasures();
    await using var orders = await central.EnrollAsync("orders");
    await using var privacy = await central.EnrollAsync("privacy", CentralGrants.All, services => {
      erasures.Register(services);
      // The sweep's erasures ask which of this service's streams hold the subjects: none, here.
      services.AddSingleton<ISubjectStreamLocator>(new NoStreams());
      services.AddWhizbangSubjectRetention(retention => retention.Policies.Add(new SubjectRetentionPolicy(DATA_CLASS, null, _period)));
    });
    SubjectKeyRef older = new(Guid.CreateVersion7(), DATA_CLASS);
    SubjectKeyRef olderOtherPurpose = new(older.Subject, DATA_CLASS, "Marketing");
    SubjectKeyRef younger = new(Guid.CreateVersion7(), DATA_CLASS);
    var keys = orders.GetRequiredService<ISubjectKeyStore>();
    await keys.GetOrCreateManyAsync([older, olderOtherPurpose]);
    central.Clock.Advance(TimeSpan.FromDays(31));
    await keys.GetOrCreateManyAsync([younger]);
    var sweeper = privacy.GetRequiredService<ISubjectRetentionSweeper>();

    var preview = await sweeper.SweepAsync(dryRun: true);
    var heldAfterPreview = await database.CountAsync("wh_subjects");
    var effect = await sweeper.SweepAsync();
    var progress = await privacy.GetRequiredService<SubjectErasureFollower>().PollAsync();

    await Assert.That(preview.AllKeys()).IsEquivalentTo([older]);
    await Assert.That(heldAfterPreview).IsEqualTo(3L);
    await Assert.That(effect.AllKeys()).IsEquivalentTo([older]).Because("the dry run equals the effect, through the central service too");
    await Assert.That((await keys.GetManyAsync([older, olderOtherPurpose, younger])).Keys).IsEquivalentTo([olderOtherPurpose, younger])
      .Because("a younger key of the same class and purpose stays, and so does a purpose the policy does not name");
    var entry = (await keys.ReadErasuresAsync(0, 10)).Single();
    await Assert.That(entry.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
    await Assert.That(entry.Selector.CreatedBefore).IsEqualTo(central.Clock.GetUtcNow() - _period);
    await Assert.That(entry.Removed).IsEquivalentTo([older]);
    await Assert.That(progress.Cursor).IsEqualTo(1L);
    await Assert.That(erasures.Cascaded.Single().Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention)
      .Because("the erasure the service records as cascaded names why it ran");
  }
}

/// <summary>A service with no streams of its own.</summary>
internal sealed class NoStreams : ISubjectStreamLocator {
  public ValueTask<IReadOnlyList<Guid>> FindStreamsAsync(IReadOnlyCollection<Guid> subjects, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<IReadOnlyList<Guid>>([]);
}

/// <summary>The age-bound contract every key store provider runs (#3009), over the central service's client.</summary>
/// <code-under-test>src/Whizbang.Central.Client/CentralSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[InheritsTests]
public sealed class CentralSubjectKeyStoreContractTests : SubjectKeyStoreContractTests, IAsyncDisposable {
  private KeyDatabase? _database;
  private CentralHost? _central;
  private ServiceProvider? _service;

  protected override DateTimeOffset Now => _central!.Clock.GetUtcNow();

  protected override async Task<ISubjectKeyStore> CreateStoreAsync() {
    _database = await KeyDatabase.CreateAsync();
    _central = await CentralHost.StartAsync(_database);
    _service = await _central.EnrollAsync("contract", CentralGrants.All);
    // The provider itself, as the client's registration builds it; the contract registers it as a service does.
    return new CentralSubjectKeyStore(_service.GetRequiredService<IHttpClientFactory>(), _service.GetRequiredService<ICentralTokenSource>());
  }

  protected override Task AdvanceAsync(TimeSpan by) {
    _central!.Clock.Advance(by);
    return Task.CompletedTask;
  }

  /// <summary>Stops the service and the central service, and drops the key database.</summary>
  public async ValueTask DisposeAsync() {
    if (_service is not null) {
      await _service.DisposeAsync();
    }
    if (_central is not null) {
      await _central.DisposeAsync();
    }
    if (_database is not null) {
      await _database.DisposeAsync();
    }
  }
}

/// <summary>A central service over a key database, on a clock the test drives, and the services enrolled with it.</summary>
internal sealed class CentralHost : IAsyncDisposable {
  private readonly WebApplication _app;

  private CentralHost(WebApplication app, FakeTimeProvider clock) {
    _app = app;
    Clock = clock;
  }

  /// <summary>The clock the central service, its key database and its services' tokens run on.</summary>
  internal FakeTimeProvider Clock { get; }

  internal static async Task<CentralHost> StartAsync(KeyDatabase database) {
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseTestServer();
    builder.Services.AddSingleton<TimeProvider>(clock);
    builder.Services.AddWhizbangCentral(keyDatabase: database.Configure);
    var app = builder.Build();
    app.MapWhizbangCentral();
    await app.StartAsync();
    return new CentralHost(app, clock);
  }

  /// <summary>Enrolls <paramref name="service"/> with a credential of its own and builds its services.</summary>
  internal async Task<ServiceProvider> EnrollAsync(string service, IReadOnlyCollection<string>? grants = null, Action<IServiceCollection>? more = null) {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var credential = await _app.Services.GetRequiredService<ICentralEnrollment>().EnrollAsync(service, key.ExportSubjectPublicKeyInfoPem(), grants);
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:Client:Address"] = "http://localhost/",
      ["Whizbang:Central:Client:Service"] = service,
      ["Whizbang:Central:Client:CredentialId"] = credential.CredentialId.ToString(),
      ["Whizbang:Central:Client:PrivateKey"] = key.ExportPkcs8PrivateKeyPem(),
      ["Whizbang:Central:Client:Timeout"] = CentralTestClient.TIMEOUT,
    }).Build());
    services.AddSingleton<TimeProvider>(Clock);
    more?.Invoke(services);
    services.AddWhizbangCentralClient();
    services.AddHttpClient(CentralRoutes.HTTP_CLIENT).ConfigurePrimaryHttpMessageHandler(() => _app.GetTestServer().CreateHandler());
    return services.BuildServiceProvider();
  }

  public ValueTask DisposeAsync() => _app.DisposeAsync();
}
