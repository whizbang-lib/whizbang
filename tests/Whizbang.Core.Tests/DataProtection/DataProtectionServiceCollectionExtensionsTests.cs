// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for the turnkey registration of a subject key store and the pipeline defaults every service gets.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/DataProtectionServiceCollectionExtensions.cs</code-under-test>
public class DataProtectionServiceCollectionExtensionsTests {
  [Test]
  public async Task TheDefaults_GiveEveryServiceLeasesThatRefuseProtectedPayloads_AndTheStartupCheckAsync() {
    await using var provider = new ServiceCollection().AddWhizbang().Services.BuildServiceProvider();

    var leases = provider.GetRequiredService<ProtectedPayloadLeases>();

    await Assert.That(provider.GetRequiredService<IFieldCipher>()).IsTypeOf<AesGcmFieldCipher>();
    await Assert.That(async () => await leases.AcquireForWriteAsync(new GeneratedProtectionRegistered(Guid.CreateVersion7(), "a", null, null, "GB")))
      .Throws<ProtectedDataException>();
    await Assert.That(provider.GetServices<IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task AddWhizbangSubjectKeyStore_WiresTheCache_TheLeases_AndADestroyThatRevokesLocallyAsync() {
    var backing = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbang();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var subject = Guid.CreateVersion7();
    var reference = new SubjectKeyRef(subject, DataClass.PersonalData);
    var cache = provider.GetRequiredService<ISubjectKeyCache>();
    var store = provider.GetRequiredService<ISubjectKeyStore>();
    await using var lease = await cache.AcquireOrCreateAsync([reference]);

    var preview = await store.DestroyAllAsync(subject, dryRun: true);
    await Assert.That(lease[reference]).IsNotNull().Because("a dry run changes nothing, here or in the store");
    var removed = await store.DestroyAllAsync(subject);

    await Assert.That(preview).IsEquivalentTo([reference]);
    await Assert.That(removed).IsEquivalentTo([reference]);
    await Assert.That(lease[reference]).IsNull().Because("a destroy through the registered store revokes the key in this instance at once");
    await using var write = await provider.GetRequiredService<ProtectedPayloadLeases>()
      .AcquireForWriteAsync(new GeneratedProtectionRegistered(subject, "a", null, null, "GB"));
    await Assert.That(backing.GetOrCreateManyCalls).IsEqualTo(2);
  }

  [Test]
  public async Task TheRegisteredStore_PassesReadsAndDescribesThroughAsync() {
    var backing = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var store = provider.GetRequiredService<ISubjectKeyStore>();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);

    var created = await store.GetOrCreateManyAsync([reference]);
    var read = await store.GetManyAsync([reference]);
    var selected = await store.GetManyAsync(SubjectKeySelector.ForSubject(reference.Subject));
    var described = await store.DescribeAsync(SubjectKeySelector.ForSubject(reference.Subject));

    await Assert.That(read[reference]).IsSameReferenceAs(created[reference]);
    await Assert.That(selected[reference]).IsSameReferenceAs(created[reference]);
    await Assert.That(described).IsEquivalentTo([reference]);
  }

  [Test]
  public async Task AddWhizbangSubjectKeyStore_RegistersTheEraser_AndHostsTheFeedFollowerAsync() {
    var backing = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbang();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    await backing.GetOrCreateManyAsync([reference]);

    var eraser = provider.GetRequiredService<ISubjectEraser>();
    var erased = await eraser.EraseSubjectAsync(reference.Subject);
    var follower = provider.GetRequiredService<SubjectErasureFollower>();
    var progress = await follower.PollAsync();

    await Assert.That(eraser).IsTypeOf<SubjectEraser>();
    await Assert.That(erased.Keys).IsEquivalentTo([reference]);
    await Assert.That(progress).IsEqualTo(new SubjectErasureFollowerProgress(1, 1, null))
      .Because("with no storage driver there is no ledger: the follower only drops cached keys");
    var hostOnly = new ServiceCollection();
    hostOnly.AddWhizbangSubjectKeyStore(_ => backing);
    await using var host = hostOnly.BuildServiceProvider();
    await Assert.That(host.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
      .OfType<Startup.StartupStageGatedService<SubjectErasureFollower>>().Single().Stage).IsEqualTo(Startup.StartupStage.Coordinate);
    await Assert.That(provider.GetServices<Whizbang.Core.Health.IWhizbangHealthSource>().OfType<SubjectErasureHealthSource>().Count())
      .IsEqualTo(1).Because("a stalled cascade shows in the service's health");
    await Assert.That(provider.GetRequiredService<IOptions<SubjectErasureFollowerOptions>>().Value.PollInterval)
      .IsEqualTo(TimeSpan.FromSeconds(30));
  }

  [Test]
  public async Task WithADriversLedgerAndRows_TheFollowerCascades_AndTheEraserNamesTheStreamsAsync() {
    var backing = new FakeSubjectKeyStore();
    var ledger = new FakeErasureLedger();
    var stream = Guid.CreateVersion7();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    var services = new ServiceCollection();
    services.AddWhizbang();
    services.AddSingleton<ISubjectErasureLedger>(ledger);
    services.AddSingleton<ISubjectStreamLocator>(new FakeStreamLocator(new() { [reference.Subject] = [stream] }));
    services.AddSingleton<ISubjectErasureRows>(new NoRows());
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    await backing.GetOrCreateManyAsync([reference]);

    var erased = await provider.GetRequiredService<ISubjectEraser>().EraseSubjectAsync(reference.Subject);
    var progress = await provider.GetRequiredService<SubjectErasureFollower>().PollAsync();

    await Assert.That(erased.Streams).IsEquivalentTo([stream]);
    await Assert.That(progress.Cursor).IsEqualTo(1L);
    await Assert.That(ledger.Tombstones.Single().Outcome.StreamsLocated).IsEqualTo(1);
    await Assert.That(provider.GetRequiredService<ISubjectErasureCascade>()).IsTypeOf<SubjectErasureCascade>();
  }

  /// <summary>A service database with no perspective rows.</summary>
  private sealed class NoRows : ISubjectErasureRows {
    public ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, IReadOnlyCollection<Guid>? subjects, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<Guid>>([]);

    public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);

    public ValueTask<int> ClearIndexHashesAsync(string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> rows, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);

    public ValueTask<int> RedactRowsAsync(string table, IReadOnlyCollection<Guid> rows, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);

    public ValueTask<int> RedactSnapshotsAsync(string perspectiveName, IReadOnlyCollection<Guid> streams, IReadOnlyList<ProtectedMemberRedaction> redactions, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult(0);
  }

  [Test]
  public async Task TheRegisteredStore_PassesTheErasureFeedThroughAsync() {
    var backing = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var store = provider.GetRequiredService<ISubjectKeyStore>();
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    await store.GetOrCreateManyAsync([reference]);
    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(reference.Subject));

    var head = await store.GetErasureSequenceAsync();
    var feed = await store.ReadErasuresAsync(0, 10);

    await Assert.That(head).IsEqualTo(1L);
    await Assert.That(feed).Count().IsEqualTo(1);
    await Assert.That(feed[0].Removed).IsEquivalentTo([reference]);
  }

  [Test]
  public async Task AnApplicationsOwnCipher_IsKept_AndArgumentsAreCheckedAsync() {
    var own = new AesGcmFieldCipher();
    var services = new ServiceCollection();
    services.AddSingleton<IFieldCipher>(own);
    services.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IFieldCipher>()).IsSameReferenceAs(own);
    await Assert.That(() => ((IServiceCollection)null!).AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore())).Throws<ArgumentNullException>();
    await Assert.That(() => new ServiceCollection().AddWhizbangSubjectKeyStore(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheCacheTtl_IsReadFromConfiguration_OrDefaultsAsync() {
    var configured = new ServiceCollection();
    configured.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> {
        ["Whizbang:DataProtection:KeyCache:Ttl"] = "00:00:42",
        ["Whizbang:DataProtection:KeyCache:MaxAge"] = "00:20:00",
      }).Build());
    configured.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    var bare = new ServiceCollection();
    bare.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var withTtl = configured.BuildServiceProvider();
    await using var withoutConfiguration = bare.BuildServiceProvider();

    await Assert.That(withTtl.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.Ttl).IsEqualTo(TimeSpan.FromSeconds(42));
    await Assert.That(withoutConfiguration.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.Ttl).IsEqualTo(TimeSpan.FromMinutes(5));
    await Assert.That(withTtl.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.MaxAge).IsEqualTo(TimeSpan.FromMinutes(20))
      .Because("#3089: the maximum age binds beside the TTL");
    await Assert.That(withoutConfiguration.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.MaxAge).IsEqualTo(TimeSpan.FromMinutes(15));
  }

  [Test]
  public async Task TheRegisteredStore_PassesIndexKeysThrough_AndTheLeasesLoadThemFromItAsync() {
    var backing = new FakeSubjectKeyStore();
    var services = new ServiceCollection();
    services.AddWhizbang();
    services.AddWhizbangSubjectKeyStore(_ => backing);
    await using var provider = services.BuildServiceProvider();
    var slice = new ProtectedIndexSlice(DataClass.Other, "Pass");

    var keys = await provider.GetRequiredService<ISubjectKeyStore>().GetOrCreateIndexKeysAsync([slice]);
    var leases = provider.GetRequiredService<ProtectedPayloadLeases>();
    await leases.LoadIndexKeysAsync([slice]);

    await Assert.That(keys[slice]).IsNotNull();
    await Assert.That(backing.IndexKeyCalls).IsEqualTo(2);
    await Assert.That(leases.KeyFetchTimeout).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(provider.GetServices<IStartupStep>().OfType<SubjectKeyStoreStartupStep>().Single().Leases).IsSameReferenceAs(leases);
  }

  [Test]
  public async Task AKeyStoreRegistration_BringsScheduling_AndRetentionFromConfigurationAndCodeAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      [$"{SubjectRetentionOptions.SECTION}:Policies:0:DataClass"] = DataClass.PersonalData,
      [$"{SubjectRetentionOptions.SECTION}:Policies:0:Period"] = "30.00:00:00",
    }).Build());
    services.AddLogging();
    services.AddWhizbangSubjectRetention(options => {
      options.BatchSize = 25;
      options.Policies.Add(new SubjectRetentionPolicy(DataClass.Financial, null, TimeSpan.FromDays(3650)));
    });
    services.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<SubjectRetentionOptions>>().Value;
    var preview = await provider.GetRequiredService<ISubjectRetentionSweeper>().SweepAsync(dryRun: true);

    await Assert.That(options.BatchSize).IsEqualTo(25);
    await Assert.That(options.Policies.Select(p => p.DataClass)).IsEquivalentTo([DataClass.PersonalData, DataClass.Financial])
      .Because("policies set in code are added to the configured ones");
    await Assert.That(preview.Policies.Count).IsEqualTo(2);
    await Assert.That(provider.GetRequiredService<ISubjectErasureScheduler>()).IsTypeOf<SubjectErasureScheduler>();
    await Assert.That(async () => await provider.GetRequiredService<ISubjectErasureScheduler>().ListAsync()).Throws<InvalidOperationException>()
      .Because("with no storage driver there is no temporal engine, and the scheduler says so");
    await Assert.That(provider.GetRequiredService<SubjectRetentionWorker>()).IsNotNull();
    await Assert.That(services.Count(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService))).IsGreaterThanOrEqualTo(2)
      .Because("the erasure follower and the retention worker are hosted by the registration itself");
    await Assert.That(() => services.AddWhizbangSubjectRetention(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => DataProtectionServiceCollectionExtensions.AddWhizbangSubjectRetention(null!, _ => { })).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TwoPoliciesForTheSameKeys_AcrossConfigurationAndCode_StopTheServiceAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangSubjectRetention(options => {
      options.Policies.Add(new SubjectRetentionPolicy(DataClass.PersonalData, null, TimeSpan.FromDays(30)));
      options.Policies.Add(new SubjectRetentionPolicy(DataClass.PersonalData, null, TimeSpan.FromDays(60)));
    });
    services.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var provider = services.BuildServiceProvider();

    await Assert.That(() => provider.GetRequiredService<IOptions<SubjectRetentionOptions>>()).Throws<InvalidOperationException>();
  }
}
