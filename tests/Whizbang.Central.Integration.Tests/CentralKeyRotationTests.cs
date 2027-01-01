// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Tests;
using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3089: rotating the central service's key encryption key. A new configured key, with the old one kept as retired, is a
/// re-wrap through the same operator endpoint and CLI as a backend migration: every subject key, index key and signing key
/// moves under it, and the report counts keys by the key encryption key they are under. Retiring the old key early stops
/// the central service at startup. A new version of the vault's key re-wraps the keys the vault holds, so the old version
/// can be disabled.
/// </summary>
/// <code-under-test>src/Whizbang.Central/CentralKeyMigration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/CentralKeyProtection.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/PostgresCentralDirectory.cs</code-under-test>
/// <code-under-test>src/Whizbang.Central/PostgresCentralVaultKeys.cs</code-under-test>
/// <docs>fundamentals/security/central-service#key-rotation</docs>
[Category("Integration")]
[Category("Postgres")]
public class CentralKeyRotationTests {
  private const string DATA_CLASS = "PersonalData";
  private static readonly string _newKek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

  [Test]
  public async Task ANewConfiguredKeyEncryptionKey_ReWrapsEveryKeyIndexKeyAndSigningKey_CountedByKeyEncryptionKeyAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var refs = Enumerable.Range(0, 6).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).ToList();
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> before;
    await using (var first = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      before = await first.Keys.GetOrCreateManyAsync(refs);
      await first.Keys.GetOrCreateIndexKeysAsync([new ProtectedIndexSlice(DATA_CLASS, null)]);
      await using var orders = await first.EnrollAsync("orders");
    }

    JsonElement started, finished;
    await using (var rotating = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null, keyDatabase: _rotated(database))) {
      started = await rotating.StatusJsonAsync();
      JsonElement? after = null;
      for (var batch = 0; batch < 10; batch++) {
        var report = await rotating.MigrateAsync(4, after);
        after = report.Next;
        if (report.Remaining == 0) {
          break;
        }
      }
      finished = await rotating.StatusJsonAsync();
    }
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> afterwards;
    await using (var newOnly = await MigrationHost.StartAsync(database, clock, localKey: false, vault: null, keyDatabase: _newOnly)) {
      afterwards = await newOnly.Keys.GetManyAsync(refs);
      await using var orders = await newOnly.EnrollAsync("orders");
    }

    await Assert.That(started.GetProperty("keyEncryptionKeyId").GetString()).IsEqualTo("subject-keys-2");
    await Assert.That(started.GetProperty("byKeyEncryptionKey").GetProperty("subject-keys-1").GetInt64()).IsEqualTo(8L)
      .Because("six subject keys, an index key and the signing key");
    await Assert.That(started.GetProperty("remaining").GetInt64()).IsEqualTo(8L);
    await Assert.That(finished.GetProperty("remaining").GetInt64()).IsEqualTo(0L);
    await Assert.That(finished.GetProperty("byKeyEncryptionKey").EnumerateObject().Select(static p => p.Name)).IsEquivalentTo(["subject-keys-2"]);
    await Assert.That(finished.GetProperty("byKeyEncryptionKey").GetProperty("subject-keys-2").GetInt64()).IsEqualTo(8L);
    await Assert.That(afterwards.All(k => k.Value.Material.Span.SequenceEqual(before[k.Key].Material.Span))).IsTrue();
    await Assert.That(afterwards.Count).IsEqualTo(6).Because("the old key encryption key is retired, and every key reads under the new one");
  }

  [Test]
  public async Task RetiringAKeyEncryptionKeyEarly_StopsTheCentralServiceAtStartup_EvenForASigningKeyAloneAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    await using (var first = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null)) {
      await using var orders = await first.EnrollAsync("orders");
    }

    var refused = await Assert.That(async () => await MigrationHost.StartAsync(database, clock, localKey: false, vault: null, keyDatabase: _newOnly))
      .Throws<SubjectKeyEncryptionKeyRetiredException>();

    await Assert.That(refused!.KeyEncryptionKeyId).IsEqualTo("subject-keys-1");
    await Assert.That(refused.Keys).IsEqualTo(1L).Because("the signing key is the only key under it");
  }

  [Test]
  public async Task ANewVaultKeyVersion_ReWrapsTheKeysTheVaultHolds_SoTheOldVersionCanBeDisabledAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = _clock();
    var vault = new FakeVault();
    var refs = Enumerable.Range(0, 3).Select(static _ => new SubjectKeyRef(Guid.CreateVersion7(), DATA_CLASS)).ToList();
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> before;
    await using (var first = await MigrationHost.StartAsync(database, clock, localKey: false, vault)) {
      before = await first.Keys.GetOrCreateManyAsync(refs);
    }
    vault.Rotate();

    JsonElement started, finished;
    await using (var rotating = await MigrationHost.StartAsync(database, clock, localKey: false, vault)) {
      started = await rotating.StatusJsonAsync();
      await rotating.MigrateAsync(100, null);
      finished = await rotating.StatusJsonAsync();
    }
    vault.DisableVersion(1);
    IReadOnlyDictionary<SubjectKeyRef, SubjectKey> afterwards;
    await using (var after = await MigrationHost.StartAsync(database, clock, localKey: false, vault)) {
      afterwards = await after.Keys.GetManyAsync(refs);
    }

    await Assert.That(started.GetProperty("vaultKeyVersion").GetString()).IsEqualTo(vault.CurrentVersion);
    await Assert.That(started.GetProperty("vaultKeysRemaining").GetInt64()).IsEqualTo(1L).Because("the key that wraps every data key");
    await Assert.That(started.GetProperty("remaining").GetInt64()).IsEqualTo(1L);
    await Assert.That(finished.GetProperty("vaultKeysRemaining").GetInt64()).IsEqualTo(0L);
    await Assert.That(finished.GetProperty("remaining").GetInt64()).IsEqualTo(0L);
    await Assert.That(afterwards.All(k => k.Value.Material.Span.SequenceEqual(before[k.Key].Material.Span))).IsTrue();
    await Assert.That(afterwards.Count).IsEqualTo(3).Because("with the old vault key version disabled, every key still reads");
  }

  // The new key encryption key with the old one, the key database's own, kept as retired.
  private static Action<SubjectKeyDatabaseOptions> _rotated(KeyDatabase database) => options => {
    options.KeyEncryptionKey = _newKek;
    options.KeyEncryptionKeyId = "subject-keys-2";
    options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = "subject-keys-1", Key = database.KeyEncryptionKey });
  };

  private static void _newOnly(SubjectKeyDatabaseOptions options) {
    options.KeyEncryptionKey = _newKek;
    options.KeyEncryptionKeyId = "subject-keys-2";
  }

  private static FakeTimeProvider _clock() =>
    new(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
}
