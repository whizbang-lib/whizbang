// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Offloads;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central.Tests;

/// <summary>
/// #3065: the key encryption key the central service's key database wraps every key under. A vault holds it: data keys are
/// wrapped in process under a key the vault wrapped, so a batch of keys costs no vault call, and the vault is asked again
/// once the unwrapped key's lifetime runs out. One backend wraps new keys; every other configured backend is still read,
/// after it, so a migration's source keeps serving the keys not yet re-wrapped.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralKeyProtection.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/ICentralKeyVault.cs</code-under-test>
public class CentralKeyProtectionTests {
  private static readonly byte[] _context = Encoding.UTF8.GetBytes("subject|class|purpose");
  private static readonly DateTimeOffset _start = DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

  [Test]
  public async Task AVaultWrapper_WrapsEveryDataKeyInProcess_AndAsksTheVaultOnlyForItsOwnKeyAsync() {
    var vault = new FakeVault();
    var catalog = new FakeVaultCatalog();
    var clock = new FakeTimeProvider(_start);
    using var first = new VaultKeyWrapper(vault, catalog, TimeSpan.FromHours(1), clock);
    using var second = new VaultKeyWrapper(vault, catalog, TimeSpan.FromHours(1), clock);
    List<(byte[] Key, ReadOnlyMemory<byte> Wrapped)> keys = [];
    for (var i = 0; i < 50; i++) {
      var key = RandomNumberGenerator.GetBytes(32);
      keys.Add((key, await first.WrapAsync(key, _context)));
    }

    var unwrappedHere = await first.UnwrapAsync(keys[7].Wrapped, first.KeyId, _context);
    var wrapsAfterFirst = vault.Wraps;
    var unwrapsAfterFirst = vault.Unwraps;
    List<byte[]> unwrappedElsewhere = [];
    foreach (var (_, wrapped) in keys) {
      unwrappedElsewhere.Add((await second.UnwrapAsync(wrapped, second.KeyId, _context)).ToArray());
    }

    await Assert.That(unwrappedHere.ToArray()).IsEquivalentTo(keys[7].Key);
    await Assert.That(wrapsAfterFirst).IsEqualTo(1).Because("the vault wraps the instance's own key once, never a data key");
    await Assert.That(unwrapsAfterFirst).IsEqualTo(0).Because("the instance that made the key already holds it");
    await Assert.That(vault.Unwraps).IsEqualTo(1).Because("another instance asks the vault once for the stored key, then unwraps fifty keys in process");
    await Assert.That(unwrappedElsewhere.Select(static k => Convert.ToBase64String(k))).IsEquivalentTo(keys.Select(static k => Convert.ToBase64String(k.Key)));
    await Assert.That(catalog.Stored.Count).IsEqualTo(1);
    await Assert.That(catalog.Stored.Keys.Single()).IsEqualTo(first.KeyId);
    await Assert.That(first.KeyId).IsEqualTo("vault:fake-vault:https://vault.example/keys/central");
    await Assert.That(second.KeyId).IsEqualTo(first.KeyId);
    await Assert.That(first.WrapAlgorithm).IsEqualTo(LocalAesKeyWrapper.WRAP_ALGORITHM);
    await Assert.That(((IMessageBodyKeyWrapper)first).WrapLimit).IsEqualTo(LocalAesKeyWrapper.RANDOM_NONCE_WRAP_LIMIT);
  }

  [Test]
  public async Task TheVaultIsAskedAgain_OnceTheUnwrappedKeysLifetimeRunsOut_SoADisabledVaultKeyStopsTheServiceAsync() {
    var vault = new FakeVault();
    var catalog = new FakeVaultCatalog();
    var clock = new FakeTimeProvider(_start);
    using (var maker = new VaultKeyWrapper(vault, catalog, TimeSpan.FromHours(1), clock)) {
      await maker.WrapAsync(RandomNumberGenerator.GetBytes(32), _context);
    }
    using var wrapper = new VaultKeyWrapper(vault, catalog, TimeSpan.FromHours(1), clock);
    var key = RandomNumberGenerator.GetBytes(32);
    var wrapped = await wrapper.WrapAsync(key, _context);

    clock.Advance(TimeSpan.FromMinutes(59));
    await wrapper.UnwrapAsync(wrapped, wrapper.KeyId, _context);
    var withinLifetime = vault.Unwraps;
    clock.Advance(TimeSpan.FromMinutes(1));
    var renewed = await wrapper.UnwrapAsync(wrapped, wrapper.KeyId, _context);
    var afterLifetime = vault.Unwraps;
    vault.Disabled = true;
    clock.Advance(TimeSpan.FromHours(1));

    await Assert.That(withinLifetime).IsEqualTo(1);
    await Assert.That(afterLifetime).IsEqualTo(2);
    await Assert.That(renewed.ToArray()).IsEquivalentTo(key);
    await Assert.That(async () => await wrapper.UnwrapAsync(wrapped, wrapper.KeyId, _context)).Throws<CryptographicException>()
      .Because("a key the vault no longer unwraps is never served from a stale copy");
    await Assert.That(async () => await wrapper.WrapAsync(key, _context)).Throws<CryptographicException>();
  }

  [Test]
  public async Task AKeyAnotherInstanceStoredFirst_IsTheOneUsed_AndOursIsDiscardedAsync() {
    var vault = new FakeVault();
    var catalog = new FakeVaultCatalog();
    var clock = new FakeTimeProvider(_start);
    var otherCatalog = new FakeVaultCatalog();
    using var other = new VaultKeyWrapper(vault, otherCatalog, TimeSpan.FromHours(1), clock);
    var key = RandomNumberGenerator.GetBytes(32);
    var wrappedByOther = await other.WrapAsync(key, _context);
    // The other instance stored its key between this instance's look and its insert.
    var (otherId, otherKey) = otherCatalog.Stored.Single();
    catalog.StoredBeforeAdd = (otherId, otherKey);
    using var wrapper = new VaultKeyWrapper(vault, catalog, TimeSpan.FromHours(1), clock);

    var unwrapped = await wrapper.UnwrapAsync(wrappedByOther, wrapper.KeyId, _context);

    await Assert.That(unwrapped.ToArray()).IsEquivalentTo(key);
    await Assert.That(vault.Unwraps).IsEqualTo(1).Because("the stored key is not the one this instance made, so the vault unwraps it");
  }

  [Test]
  public async Task AVaultWrapper_RefusesAKeyItDidNotWrap_WithoutAskingTheVault_AndBindsTheAssociatedDataAsync() {
    var vault = new FakeVault();
    using var wrapper = new VaultKeyWrapper(vault, new FakeVaultCatalog(), TimeSpan.FromHours(1), new FakeTimeProvider(_start));
    var wrapped = await wrapper.WrapAsync(RandomNumberGenerator.GetBytes(32), _context);
    var calls = vault.Wraps + vault.Unwraps;

    await Assert.That(async () => await wrapper.UnwrapAsync(wrapped, "subject-keys-1", _context)).Throws<CryptographicException>();
    await Assert.That(vault.Wraps + vault.Unwraps).IsEqualTo(calls);
    await Assert.That(async () => await wrapper.UnwrapAsync(wrapped, wrapper.KeyId, Encoding.UTF8.GetBytes("another|row")))
      .Throws<CryptographicException>().Because("a wrapped key moved to another row does not unwrap");
  }

  [Test]
  public async Task AFallbackWrapper_WrapsUnderTheTarget_AndReadsTheTargetFirstThenTheSourceAsync() {
    var target = new LocalAesKeyWrapper("target", RandomNumberGenerator.GetBytes(32));
    var source = new LocalAesKeyWrapper("source", RandomNumberGenerator.GetBytes(32));
    var stranger = new LocalAesKeyWrapper("stranger", RandomNumberGenerator.GetBytes(32));
    var both = new FallbackKeyWrapper(target, source);
    var key = RandomNumberGenerator.GetBytes(32);

    var underTarget = await both.WrapAsync(key, _context);
    var underSource = await source.WrapAsync(key, _context);
    var underStranger = await stranger.WrapAsync(key, _context);

    await Assert.That(both.KeyId).IsEqualTo("target");
    await Assert.That(both.WrapAlgorithm).IsEqualTo(LocalAesKeyWrapper.WRAP_ALGORITHM);
    await Assert.That(((IMessageBodyKeyWrapper)both).WrapLimit).IsEqualTo(LocalAesKeyWrapper.RANDOM_NONCE_WRAP_LIMIT);
    await Assert.That((await target.UnwrapAsync(underTarget, "target", _context)).ToArray()).IsEquivalentTo(key);
    await Assert.That((await both.UnwrapAsync(underTarget, "target", _context)).ToArray()).IsEquivalentTo(key);
    await Assert.That((await both.UnwrapAsync(underSource, "source", _context)).ToArray()).IsEquivalentTo(key);
    await Assert.That(async () => await both.UnwrapAsync(underStranger, "stranger", _context)).Throws<CryptographicException>()
      .Because("a key no configured backend wrapped is refused, never guessed");
  }

  [Test]
  public async Task TheBackend_IsTheRegisteredVault_AndTheKeyDatabasesOwnKeyStaysReadable_UntilItIsRemovedAsync() {
    var vault = new FakeVault();
    var kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var clock = new FakeTimeProvider(_start);
    var local = new LocalAesKeyWrapper("subject-keys-1", Convert.FromBase64String(kek));
    var key = RandomNumberGenerator.GetBytes(32);
    var underLocal = await local.WrapAsync(key, _context);

    var keyDatabaseOnly = new CentralKeyProtection(_keyDatabase(kek), new WhizbangCentralOptions(), null, null, clock);
    var migrating = new CentralKeyProtection(_keyDatabase(kek), new WhizbangCentralOptions(), vault, new FakeVaultCatalog(), clock);
    var vaultOnly = new CentralKeyProtection(_keyDatabase(null), new WhizbangCentralOptions(), vault, new FakeVaultCatalog(), clock);
    var back = new CentralKeyProtection(_keyDatabase(kek), new WhizbangCentralOptions { KeyBackend = WhizbangCentralOptions.KEY_DATABASE_BACKEND },
      vault, new FakeVaultCatalog(), clock);
    var named = new CentralKeyProtection(_keyDatabase(kek), new WhizbangCentralOptions { KeyBackend = "fake-vault" }, vault, new FakeVaultCatalog(), clock);
    var inCode = new CentralKeyProtection(new SubjectKeyDatabaseOptions { KeyWrapper = local }, new WhizbangCentralOptions(), null, null, clock);

    await Assert.That(keyDatabaseOnly.Backend).IsEqualTo(WhizbangCentralOptions.KEY_DATABASE_BACKEND);
    await Assert.That(keyDatabaseOnly.Sources).IsEmpty();
    await Assert.That(keyDatabaseOnly.Wrapper.KeyId).IsEqualTo("subject-keys-1");
    await Assert.That((await keyDatabaseOnly.Wrapper.UnwrapAsync(underLocal, "subject-keys-1", _context)).ToArray()).IsEquivalentTo(key);
    await Assert.That(inCode.Wrapper).IsSameReferenceAs(local);

    await Assert.That(migrating.Backend).IsEqualTo("fake-vault");
    await Assert.That(migrating.Sources).IsEquivalentTo([WhizbangCentralOptions.KEY_DATABASE_BACKEND]);
    await Assert.That(migrating.Wrapper.KeyId).IsEqualTo("vault:fake-vault:https://vault.example/keys/central");
    await Assert.That((await migrating.Wrapper.UnwrapAsync(underLocal, "subject-keys-1", _context)).ToArray()).IsEquivalentTo(key)
      .Because("a key not yet re-wrapped is read under the source");
    await Assert.That(named.Backend).IsEqualTo("fake-vault");

    await Assert.That(vaultOnly.Backend).IsEqualTo("fake-vault");
    await Assert.That(vaultOnly.Sources).IsEmpty();
    await Assert.That(vaultOnly.Wrapper).IsTypeOf<VaultKeyWrapper>();
    await Assert.That(async () => await vaultOnly.Wrapper.UnwrapAsync(underLocal, "subject-keys-1", _context)).Throws<CryptographicException>()
      .Because("once the source is removed, reads go to the target only");

    await Assert.That(back.Backend).IsEqualTo(WhizbangCentralOptions.KEY_DATABASE_BACKEND);
    await Assert.That(back.Sources).IsEquivalentTo(["fake-vault"]);
    await Assert.That(back.Wrapper.KeyId).IsEqualTo("subject-keys-1");
  }

  [Test]
  public async Task ABackendThatIsNotConfigured_IsRefused_NamingWhatIsAsync() {
    var vault = new FakeVault();
    var clock = new FakeTimeProvider(_start);
    var kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    var unknown = await Assert.That(() => new CentralKeyProtection(_keyDatabase(kek), new WhizbangCentralOptions { KeyBackend = "hashicorp-vault" },
      vault, new FakeVaultCatalog(), clock)).Throws<InvalidOperationException>();
    var noKeyDatabaseKey = await Assert.That(() => new CentralKeyProtection(_keyDatabase(null),
      new WhizbangCentralOptions { KeyBackend = WhizbangCentralOptions.KEY_DATABASE_BACKEND }, vault, new FakeVaultCatalog(), clock)).Throws<InvalidOperationException>();
    var nothing = await Assert.That(() => new CentralKeyProtection(_keyDatabase(null), new WhizbangCentralOptions(), null, null, clock))
      .Throws<InvalidOperationException>();
    var vaultNamedButAbsent = await Assert.That(() => new CentralKeyProtection(_keyDatabase(null), new WhizbangCentralOptions { KeyBackend = "fake-vault" },
      null, null, clock)).Throws<InvalidOperationException>();

    await Assert.That(unknown!.Message).Contains("hashicorp-vault");
    await Assert.That(unknown.Message).Contains("fake-vault");
    await Assert.That(noKeyDatabaseKey!.Message).Contains("KeyEncryptionKey");
    await Assert.That(nothing!.Message).Contains("KeyEncryptionKey");
    await Assert.That(vaultNamedButAbsent!.Message).Contains("fake-vault");
    await Assert.That(vaultNamedButAbsent.Message).Contains("none");
  }

  [Test]
  public async Task TheCentralRegistration_WrapsItsSigningKeysUnderTheRegisteredVault_AndReadsTheBackendFromConfigurationAsync() {
    var vault = new FakeVault();
    var directory = new InMemoryCentralDirectory();
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:VaultKeyLifetime"] = "00:30:00",
    }).Build());
    services.AddSingleton<TimeProvider>(new FakeTimeProvider(_start));
    services.AddSingleton<ICentralDirectory>(directory);
    services.AddSingleton<ICentralKeyVault>(vault);
    services.AddSingleton<ICentralVaultKeyCatalog>(new FakeVaultCatalog());
    services.AddWhizbangCentral(keyDatabase: static o => o.ConnectionString = "Host=central-test-unused");
    await using var provider = services.BuildServiceProvider();

    var protection = provider.GetRequiredService<CentralKeyProtection>();
    await provider.GetRequiredService<CentralSigningKeys>().CurrentAsync(CancellationToken.None);
    var store = provider.GetRequiredService<PostgresSubjectKeyStore>();

    await Assert.That(protection.Backend).IsEqualTo("fake-vault");
    await Assert.That(directory.SigningKeys.Single().KekId).IsEqualTo(protection.Wrapper.KeyId);
    await Assert.That(store).IsNotNull();
    await Assert.That(provider.GetRequiredService<WhizbangCentralOptions>().VaultKeyLifetime).IsEqualTo(TimeSpan.FromMinutes(30));
  }

  [Test]
  public async Task TheKeyBackendAndTheVaultKeyLifetime_AreBoundFromConfiguration_WithDefaultsAsync() {
    var options = WhizbangCentralOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:KeyBackend"] = "azure-key-vault",
      ["Whizbang:Central:VaultKeyLifetime"] = "00:10:00",
    }).Build());
    var blank = WhizbangCentralOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Central:KeyBackend"] = "",
    }).Build());

    await Assert.That(options.KeyBackend).IsEqualTo("azure-key-vault");
    await Assert.That(options.VaultKeyLifetime).IsEqualTo(TimeSpan.FromMinutes(10));
    await Assert.That(blank.KeyBackend).IsNull();
    await Assert.That(blank.VaultKeyLifetime).IsEqualTo(TimeSpan.FromHours(1));
  }

  private static SubjectKeyDatabaseOptions _keyDatabase(string? kek) => new() {
    ConnectionString = "Host=central-test-unused",
    KeyEncryptionKey = kek,
  };
}

/// <summary>
/// A vault in process: wraps with AES-GCM under a key of its own, counts its calls, and can be disabled, as a vault key is.
/// </summary>
internal sealed class FakeVault : ICentralKeyVault {
  private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
  private int _version;

  public string Name => "fake-vault";

  public string KeyName => "https://vault.example/keys/central";

  internal int Wraps { get; private set; }

  internal int Unwraps { get; private set; }

  internal bool Disabled { get; set; }

  public ValueTask<CentralVaultWrappedKey> WrapKeyAsync(ReadOnlyMemory<byte> key, CancellationToken cancellationToken) {
    Wraps++;
    _throwIfDisabled();
    var nonce = RandomNumberGenerator.GetBytes(12);
    var sealedKey = new byte[12 + key.Length + 16];
    nonce.CopyTo(sealedKey, 0);
    using var aes = new AesGcm(_key, 16);
    aes.Encrypt(nonce, key.Span, sealedKey.AsSpan(12, key.Length), sealedKey.AsSpan(12 + key.Length));
    return ValueTask.FromResult(new CentralVaultWrappedKey($"{KeyName}/v{++_version}", sealedKey));
  }

  public ValueTask<ReadOnlyMemory<byte>> UnwrapKeyAsync(CentralVaultWrappedKey wrapped, CancellationToken cancellationToken) {
    Unwraps++;
    _throwIfDisabled();
    var span = wrapped.WrappedKey.AsSpan();
    var key = new byte[span.Length - 28];
    using var aes = new AesGcm(_key, 16);
    aes.Decrypt(span[..12], span[12..^16], span[^16..], key);
    return ValueTask.FromResult<ReadOnlyMemory<byte>>(key);
  }

  private void _throwIfDisabled() {
    if (Disabled) {
      throw new CryptographicException("The vault key is disabled.");
    }
  }
}

/// <summary>The key database's vault-wrapped keys, in memory; can store another instance's key just before an insert.</summary>
internal sealed class FakeVaultCatalog : ICentralVaultKeyCatalog {
  internal Dictionary<string, CentralVaultWrappedKey> Stored { get; } = [];

  internal (string KeyId, CentralVaultWrappedKey Key)? StoredBeforeAdd { get; set; }

  public ValueTask<CentralVaultWrappedKey?> FindAsync(string keyId, CancellationToken cancellationToken) =>
    ValueTask.FromResult(Stored.GetValueOrDefault(keyId));

  public ValueTask<CentralVaultWrappedKey> AddIfAbsentAsync(string keyId, CentralVaultWrappedKey key, CancellationToken cancellationToken) {
    if (StoredBeforeAdd is { } first) {
      Stored.TryAdd(first.KeyId, first.Key);
    }
    Stored.TryAdd(keyId, key);
    return ValueTask.FromResult(Stored[keyId]);
  }
}
