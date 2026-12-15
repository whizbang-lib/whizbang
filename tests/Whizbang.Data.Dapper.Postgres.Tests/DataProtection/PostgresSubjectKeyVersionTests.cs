// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// #3089: data-key versions in the key database. Rotating a key makes a new version current and keeps the earlier ones,
/// so a value sealed under any of them still opens; a batched read returns every version a key has; retiring a version
/// destroys it alone, and an erasure destroys every version. A key encryption key rotation re-wraps every version.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
[Category("Integration")]
[Category("Postgres")]
public class PostgresSubjectKeyVersionTests {
  private static readonly string _first = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private static readonly string _second = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
  private string? _keyDatabaseName;
  private string _keyConnectionString = null!;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("keyversions");
    _keyDatabaseName = database.Name;
    _keyConnectionString = database.ConnectionString;
  }

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keyDatabaseName is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keyDatabaseName);
    }
  }

  private async Task<PostgresSubjectKeyStore> _storeAsync(bool rotatedKek = false) {
    var options = new SubjectKeyDatabaseOptions {
      ConnectionString = _keyConnectionString,
      KeyEncryptionKey = rotatedKek ? _second : _first,
      KeyEncryptionKeyId = rotatedKek ? "kek-2" : "kek-1",
    };
    if (rotatedKek) {
      options.RetiredKeyEncryptionKeys.Add(new RetiredKeyEncryptionKey { Id = "kek-1", Key = _first });
    }
    var store = new PostgresSubjectKeyStore(options, _clock);
    await store.EnsureSchemaAsync();
    return store;
  }

  private async Task<long> _scalarAsync(string sql) {
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  [Test]
  public async Task Rotating_MakesANewVersionCurrent_AndKeepsTheEarlierOnes_SoEveryValueStillOpensAsync() {
    await using var store = await _storeAsync();
    ISubjectKeyStore keys = store;
    SubjectKeyRef personal = new(Guid.CreateVersion7(), DataClass.PersonalData), financial = new(personal.Subject, DataClass.Financial);
    var created = await keys.GetOrCreateManyAsync([personal, financial]);
    var cipher = new AesGcmFieldCipher();
    var sealedUnderFirst = cipher.Encrypt(created[personal], "first"u8);

    _clock.Advance(TimeSpan.FromDays(1));
    var rotated = await keys.RotateManyAsync([personal, new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)]);
    var current = await keys.GetManyAsync([personal]);
    var again = await keys.GetOrCreateManyAsync([personal]);
    await keys.RotateManyAsync([personal]);
    var versions = await keys.GetKeyVersionsAsync([personal, financial, new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Other)]);

    await Assert.That(rotated.Keys).IsEquivalentTo([personal]).Because("a key that does not exist is not created by a rotation");
    await Assert.That(rotated[personal].Version).IsEqualTo(2);
    await Assert.That(rotated[personal].DekId).IsEqualTo(created[personal].DekId);
    await Assert.That(rotated[personal].CreatedAt).IsEqualTo(_clock.GetUtcNow()).Because("a version is dated when it became current");
    await Assert.That(current[personal].Version).IsEqualTo(2).Because("new writes use the current version");
    await Assert.That(again[personal].Version).IsEqualTo(2);
    await Assert.That(versions.Keys).IsEquivalentTo([personal, financial]);
    await Assert.That(versions[personal].Select(static k => k.Version)).IsEquivalentTo([1, 2, 3]);
    await Assert.That(versions[financial].Select(static k => k.Version)).IsEquivalentTo([1]);
    var first = versions[personal].Single(static k => k.Version == 1);
    await Assert.That(cipher.Decrypt(first, sealedUnderFirst)).IsEquivalentTo("first"u8.ToArray())
      .Because("a value sealed under version 1 still opens with the version its envelope pins");
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_subjects")).IsEqualTo(2L).Because("versions live on the key's own row");
    await Assert.That(await _scalarAsync("SELECT min(created_at) = max(created_at) FROM wh_subjects")).IsEqualTo(1L)
      .Because("a rotation does not change a key's age, which retention measures from its creation");
  }

  [Test]
  public async Task RetiringAVersion_DestroysItAlone_TheDryRunMatches_AndTheCurrentOneIsNeverRetiredAsync() {
    await using var store = await _storeAsync();
    ISubjectKeyStore keys = store;
    SubjectKeyRef personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
    await keys.GetOrCreateManyAsync([personal]);
    await keys.RotateManyAsync([personal]);
    await keys.RotateManyAsync([personal]);
    SubjectKeyVersion[] asked = [new(personal, 1), new(personal, 3), new(personal, 9), new(new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Other), 1)];

    var preview = await keys.RetireVersionsAsync(asked, dryRun: true);
    var afterPreview = await keys.GetKeyVersionsAsync([personal]);
    var retired = await keys.RetireVersionsAsync(asked);
    var again = await keys.RetireVersionsAsync(asked);
    var afterRetire = await keys.GetKeyVersionsAsync([personal]);

    await Assert.That(preview).IsEquivalentTo([new SubjectKeyVersion(personal, 1)]);
    await Assert.That(afterPreview[personal].Count).IsEqualTo(3).Because("a dry run changes nothing");
    await Assert.That(retired).IsEquivalentTo(preview).Because("the dry run is exactly what the retire removes");
    await Assert.That(again.Count).IsEqualTo(0).Because("retiring is idempotent");
    await Assert.That(afterRetire[personal].Select(static k => k.Version)).IsEquivalentTo([2, 3])
      .Because("the current version is never retired, and version 2 was not named");
    await Assert.That((await keys.ReadErasuresAsync(0, 10)).Count).IsEqualTo(0).Because("retiring a version is not an erasure");
  }

  [Test]
  public async Task AnErasure_DestroysEveryVersionOfTheKeyAsync() {
    await using var store = await _storeAsync();
    ISubjectKeyStore keys = store;
    SubjectKeyRef personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
    await keys.GetOrCreateManyAsync([personal]);
    await keys.RotateManyAsync([personal]);

    var removed = await keys.DestroyAllAsync(personal.Subject);
    var versions = await keys.GetKeyVersionsAsync([personal]);

    await Assert.That(removed).IsEquivalentTo([personal]);
    await Assert.That(versions.Count).IsEqualTo(0);
    await Assert.That(await _scalarAsync("SELECT count(*) FROM wh_subjects")).IsEqualTo(0L)
      .Because("no version of an erased key survives in the key database");
  }

  [Test]
  public async Task AKeyEncryptionKeyRotation_ReWrapsEveryVersion_AndCountsThemByKeyEncryptionKeyAsync() {
    SubjectKeyRef personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
    IReadOnlyList<SubjectKey> before;
    await using (var first = await _storeAsync()) {
      ISubjectKeyStore keys = first;
      await keys.GetOrCreateManyAsync([personal]);
      await keys.RotateManyAsync([personal]);
      before = (await keys.GetKeyVersionsAsync([personal]))[personal];
    }

    await using var rotating = await _storeAsync(rotatedKek: true);
    var status = await rotating.GetRewrapStatusAsync();
    // A key whose current version is under the new key encryption key already, with an earlier one still under the old.
    ISubjectKeyStore rotatingKeys = rotating;
    await rotatingKeys.RotateManyAsync([personal]);
    var mixed = await rotating.GetRewrapStatusAsync();
    var batch = await rotating.RewrapAsync(10);
    var after = await rotating.GetRewrapStatusAsync();
    var versions = (await rotatingKeys.GetKeyVersionsAsync([personal]))[personal];
    await using var verify = await _storeAsync(rotatedKek: true);
    await verify.VerifyKeyEncryptionKeysAsync();

    await Assert.That(status.ByKeyEncryptionKey["kek-1"]).IsEqualTo(2L).Because("each version is a key the key encryption key wraps");
    await Assert.That(status.KeysRemaining).IsEqualTo(1L);
    await Assert.That(mixed.ByKeyEncryptionKey["kek-1"]).IsEqualTo(2L);
    await Assert.That(mixed.ByKeyEncryptionKey["kek-2"]).IsEqualTo(1L);
    await Assert.That(mixed.KeysRemaining).IsEqualTo(1L).Because("an earlier version under the old key encryption key is still to re-wrap");
    await Assert.That(batch.Rewrapped).IsEqualTo(1);
    await Assert.That(after.ByKeyEncryptionKey.Keys).IsEquivalentTo(["kek-2"]);
    await Assert.That(after.ByKeyEncryptionKey["kek-2"]).IsEqualTo(3L);
    await Assert.That(versions.Take(2).Select(static k => k.Material.ToArray())).IsEquivalentTo(before.Select(static k => k.Material.ToArray()));
  }

  [Test]
  public async Task AnEarlierVersionUnderARetiredKeyEncryptionKey_IsRefusedAtStartup_EvenWhenTheCurrentOneIsUnderTheNewAsync() {
    SubjectKeyRef personal = new(Guid.CreateVersion7(), DataClass.PersonalData);
    await using (var first = await _storeAsync()) {
      await ((ISubjectKeyStore)first).GetOrCreateManyAsync([personal]);
    }
    await using (var rotating = await _storeAsync(rotatedKek: true)) {
      await ((ISubjectKeyStore)rotating).RotateManyAsync([personal]);
    }
    await using var retiredTooEarly = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _keyConnectionString,
      KeyEncryptionKey = _second,
      KeyEncryptionKeyId = "kek-2",
    });

    var refused = await Assert.That(async () => await retiredTooEarly.VerifyKeyEncryptionKeysAsync())
      .Throws<SubjectKeyEncryptionKeyRetiredException>();

    await Assert.That(refused!.KeyEncryptionKeyId).IsEqualTo("kek-1");
    await Assert.That(refused.Keys).IsEqualTo(1L);
  }
}
