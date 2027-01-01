// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.AzureKeyVault;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;
using Whizbang.Testing.Containers;
using Whizbang.Testing.Contracts;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3065: the central service with its key encryption key in Azure Key Vault (an emulator in a container), over a real key
/// database. The vault holds one key, the key encryption key, and is asked once per instance, never per data key; a destroy
/// never reaches it, and its erasure and audit record are written in the key database together; another instance reads
/// every key through the vault; and the backend passes the key store contract, age bound included.
/// </summary>
/// <code-under-test>src/Whizbang.Central.AzureKeyVault/AzureKeyVaultCentralKeyVault.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralKeyProtection.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/PostgresCentralVaultKeys.cs</code-under-test>
/// <docs>fundamentals/security/central-service#azure-key-vault</docs>
[Category("Integration")]
[Category("Postgres")]
public class AzureKeyVaultCentralTests {
  private const string DATA_CLASS = "PersonalData";

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task TheVaultHoldsOnlyTheKeyEncryptionKey_ADestroyNeverReachesIt_AndTheFeedAndAuditStayInTheKeyDatabaseAsync(CancellationToken cancellationToken) {
    await using var database = await KeyDatabase.CreateAsync();
    var key = await LowkeyVault.CreateKeyAsync(cancellationToken);
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    var refs = Enumerable.Range(0, 20).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).ToList();
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> created;
    IReadOnlyList<SubjectKeyRef> destroyed;
    int callsBeforeDestroy, callsAfterDestroy;
    IReadOnlyList<SubjectErasure> feed;
    CentralDestroyRecord audit;
    var (central, counted) = await StartAsync(database, clock, key);
    await using (central) {
      await using var privacy = await central.EnrollAsync("privacy", CentralGrants.All);
      var client = privacy.GetRequiredService<ISubjectKeyStore>();
      created = await client.GetOrCreateManyAsync(refs, cancellationToken);
      await client.GetManyAsync(refs, cancellationToken);
      callsBeforeDestroy = counted.Calls;
      destroyed = await client.DestroyAllAsync(refs[0].Subject, cancellationToken: cancellationToken);
      callsAfterDestroy = counted.Calls;
      feed = await client.ReadErasuresAsync(0, 10, cancellationToken);
      audit = (await central.Services.GetRequiredService<ICentralEnrollment>().ReadDestroyAuditAsync(cancellationToken: cancellationToken)).Single();
    }
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> elsewhere;
    int callsElsewhere;
    var (another, anotherVault) = await StartAsync(database, clock, key);
    await using (another) {
      elsewhere = await another.Keys.GetManyAsync(refs, cancellationToken);
      callsElsewhere = anotherVault.Calls;
    }

    await Assert.That(callsBeforeDestroy).IsEqualTo(1).Because("one wrap of the instance's own key, then twenty keys created and read in process");
    await Assert.That(callsAfterDestroy).IsEqualTo(callsBeforeDestroy).Because("a destroy deletes the key's row and never waits on the vault");
    await Assert.That(destroyed).IsEquivalentTo([refs[0]]);
    await Assert.That(feed.Single().Removed).IsEquivalentTo([refs[0]]);
    await Assert.That(audit.ErasureSequence).IsEqualTo(feed.Single().Sequence).Because("the audit record and the feed are written together");
    // Other tests share the emulator and add keys of their own (central-...); the central service adds none.
    await Assert.That((await LowkeyVault.KeyNamesAsync()).All(static n => n.StartsWith("central-", StringComparison.Ordinal))).IsTrue()
      .Because("no subject key is a vault object");
    await Assert.That(await database.CountAsync("wh_central_vault_keys")).IsEqualTo(1L);
    await Assert.That(callsElsewhere).IsEqualTo(1).Because("another instance unwraps the stored key once");
    await Assert.That(elsewhere.Count).IsEqualTo(19);
    await Assert.That(elsewhere.All(k => k.Value.Material.Span.SequenceEqual(created[k.Key].Material.Span))).IsTrue();
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task AKeyNamedWithOrWithoutAVersion_WrapsUnderAnExactVersion_ThatUnwrapsItAsync(CancellationToken cancellationToken) {
    var key = await LowkeyVault.CreateKeyAsync(cancellationToken);
    var versionless = _vault(key);
    var material = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    var wrapped = await versionless.WrapKeyAsync(material, CancellationToken.None);
    var pinned = _vault(new Uri(wrapped.KeyVersion));
    var wrappedPinned = await pinned.WrapKeyAsync(material, CancellationToken.None);

    await Assert.That(wrapped.KeyVersion).StartsWith(key.AbsoluteUri + "/").Because("the exact version is recorded with the key it wraps");
    await Assert.That(wrappedPinned.KeyVersion).IsEqualTo(wrapped.KeyVersion);
    await Assert.That((await versionless.UnwrapKeyAsync(wrappedPinned, CancellationToken.None)).ToArray()).IsEquivalentTo(material);
    await Assert.That((await pinned.UnwrapKeyAsync(wrapped, CancellationToken.None)).ToArray()).IsEquivalentTo(material);
  }

  [Test]
  [ContainerStartTimeout(300_000)]
  public async Task ANewKeyVersion_BecomesTheCurrentVersion_AndWhatTheOldOneWrappedStillUnwrapsAsync(CancellationToken cancellationToken) {
    var key = await LowkeyVault.CreateKeyAsync(cancellationToken);
    var vault = _vault(key);
    var material = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    var before = await vault.GetCurrentKeyVersionAsync(CancellationToken.None);
    var wrapped = await vault.WrapKeyAsync(material, CancellationToken.None);

    await LowkeyVault.RotateKeyAsync(key);
    var after = await vault.GetCurrentKeyVersionAsync(CancellationToken.None);
    var rewrapped = await vault.WrapKeyAsync(material, CancellationToken.None);
    var pinned = await _vault(new Uri(before)).GetCurrentKeyVersionAsync(CancellationToken.None);

    await Assert.That(wrapped.KeyVersion).IsEqualTo(before);
    await Assert.That(after).IsNotEqualTo(before).And.StartsWith(key.AbsoluteUri + "/");
    await Assert.That(rewrapped.KeyVersion).IsEqualTo(after).Because("a wrap takes the current version");
    await Assert.That(pinned).IsEqualTo(before).Because("a key named with its version stays on it");
    await Assert.That((await vault.UnwrapKeyAsync(wrapped, CancellationToken.None)).ToArray()).IsEquivalentTo(material);
  }

  private static ICentralKeyVault _vault(Uri key) {
    var services = new ServiceCollection();
    services.AddSingleton(LowkeyVault.Credential);
    services.AddWhizbangCentralAzureKeyVault(options => {
      options.KeyId = key;
      options.CryptographyClientOptions = LowkeyVault.Options(new CryptographyClientOptions { DisableChallengeResourceVerification = true });
      options.KeyClientOptions = LowkeyVault.Options(new KeyClientOptions { DisableChallengeResourceVerification = true });
    });
    return services.BuildServiceProvider().GetRequiredService<ICentralKeyVault>();
  }

  internal static async Task<(MigrationHost Host, CountingVault Vault)> StartAsync(KeyDatabase database, FakeTimeProvider clock, Uri key) {
    var vault = new CountingVault(_vault(key));
    return (await MigrationHost.StartAsync(database, clock, localKey: false, vault), vault);
  }
}

/// <summary>The key store contract (#3009) over the central service with its key encryption key in Azure Key Vault.</summary>
/// <code-under-test>src/Whizbang.Central.AzureKeyVault/AzureKeyVaultCentralKeyVault.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[InheritsTests]
[ContainerStartTimeout(300_000)] // every inherited test creates its store, and so waits on the emulator, in its own body
public sealed class AzureKeyVaultSubjectKeyStoreContractTests : SubjectKeyStoreContractTests, IAsyncDisposable {
  private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
  private KeyDatabase? _database;
  private MigrationHost? _central;
  private ServiceProvider? _service;

  protected override DateTimeOffset Now => _clock.GetUtcNow();

  protected override async Task<ISubjectKeyStore> CreateStoreAsync() {
    _database = await KeyDatabase.CreateAsync();
    (_central, _) = await AzureKeyVaultCentralTests.StartAsync(_database, _clock, await LowkeyVault.CreateKeyAsync(CancellationToken.None));
    _service = await _central.EnrollAsync("contract", CentralGrants.All);
    return new CentralSubjectKeyStore(_service.GetRequiredService<IHttpClientFactory>(), _service.GetRequiredService<ICentralTokenSource>());
  }

  protected override Task AdvanceAsync(TimeSpan by) {
    _clock.Advance(by);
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

/// <summary>A vault that counts every call it passes on.</summary>
internal sealed class CountingVault(ICentralKeyVault inner) : ICentralKeyVault {
  private int _calls;

  internal int Calls => _calls;

  public string Name => inner.Name;

  public string KeyName => inner.KeyName;

  public ValueTask<string> GetCurrentKeyVersionAsync(CancellationToken cancellationToken) => inner.GetCurrentKeyVersionAsync(cancellationToken);

  public ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) {
    Interlocked.Increment(ref _calls);
    return inner.WrapKeyAsync(key, cancellationToken);
  }

  public ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) {
    Interlocked.Increment(ref _calls);
    return inner.UnwrapKeyAsync(wrapped, cancellationToken);
  }
}
