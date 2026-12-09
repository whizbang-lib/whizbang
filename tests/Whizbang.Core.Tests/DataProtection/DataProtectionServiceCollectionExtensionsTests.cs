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
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Whizbang:DataProtection:KeyCache:Ttl"] = "00:00:42" }).Build());
    configured.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    var bare = new ServiceCollection();
    bare.AddWhizbangSubjectKeyStore(_ => new FakeSubjectKeyStore());
    await using var withTtl = configured.BuildServiceProvider();
    await using var withoutConfiguration = bare.BuildServiceProvider();

    await Assert.That(withTtl.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.Ttl).IsEqualTo(TimeSpan.FromSeconds(42));
    await Assert.That(withoutConfiguration.GetRequiredService<IOptions<SubjectKeyCacheOptions>>().Value.Ttl).IsEqualTo(TimeSpan.FromMinutes(5));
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
}
