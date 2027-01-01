// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Startup;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// The separate-database subject key store on a real PostgreSQL server (#2850): keys live in a database of their own,
/// wrapped under the key encryption key; a destroy deletes them and its dry run previews exactly that; and the store refuses
/// the database that holds the service's event store.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/SubjectKeyDatabaseStartupStep.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class PostgresSubjectKeyStoreTests : PostgresTestBase {
  private static readonly string _kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private string? _keyDatabaseName;
  private string _keyConnectionString = null!;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() {
    var database = await PerTestDatabaseFactory.CreateAsync("keys");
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

  private PostgresSubjectKeyStore _store(string? schema = null, string? kek = null) => new(new SubjectKeyDatabaseOptions {
    ConnectionString = _keyConnectionString,
    Schema = schema ?? "public",
    KeyEncryptionKey = kek ?? _kek,
  });

  private async Task<PostgresSubjectKeyStore> _readyStoreAsync(string? schema = null) {
    var store = _store(schema);
    await store.EnsureSchemaAsync();
    return store;
  }

  private async Task<long> _rowsAsync(string schema = "public") {
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    return await connection.ExecuteScalarAsync<long>($"SELECT count(*) FROM \"{schema}\".wh_subjects");
  }

  [Test]
  public async Task GetOrCreate_KeepsAnIndependentWrappedKeyPerTriple_AndReturnsItAgainAsync() {
    await using var store = await _readyStoreAsync();
    var subject = Guid.CreateVersion7();
    SubjectKeyRef[] refs = [
      new(subject, DataClass.PersonalData), new(subject, DataClass.PersonalData, "Marketing"), new(subject, DataClass.Financial)];

    var created = await store.GetOrCreateManyAsync(refs);
    var again = await store.GetOrCreateManyAsync(refs);
    var read = await store.GetManyAsync(refs);

    await Assert.That(created.Count).IsEqualTo(3);
    await Assert.That(created.Values.Select(k => k.DekId).Distinct().Count()).IsEqualTo(3);
    foreach (var reference in refs) {
      await Assert.That(again[reference].DekId).IsEqualTo(created[reference].DekId);
      await Assert.That(read[reference].Material.Span.SequenceEqual(created[reference].Material.Span)).IsTrue();
    }
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    var stored = (await connection.QueryAsync<byte[]>("SELECT wrapped_key FROM wh_subjects")).ToList();
    await Assert.That(stored.Count).IsEqualTo(3);
    await Assert.That(stored.Any(bytes => created.Values.Any(k => bytes.AsSpan().IndexOf(k.Material.Span) >= 0))).IsFalse()
      .Because("a data key is stored wrapped, never as itself");
  }

  [Test]
  public async Task IndexKeys_AreOnePerClassAndPurpose_KeptWrappedApart_AndNoSubjectDestroyReachesThemAsync() {
    await using var store = await _readyStoreAsync();
    ProtectedIndexSlice[] slices = [new(DataClass.PersonalData, "Contact"), new(DataClass.PersonalData, null), new(DataClass.PersonalData, "Contact")];

    var created = await store.GetOrCreateIndexKeysAsync(slices);
    var again = await store.GetOrCreateIndexKeysAsync([slices[1]]);
    await store.DestroyManyAsync(SubjectKeySelector.ForClass(Guid.CreateVersion7(), DataClass.PersonalData));
    var afterDestroy = await store.GetOrCreateIndexKeysAsync([slices[0]]);

    await Assert.That(created.Count).IsEqualTo(2);
    await Assert.That(again[slices[1]].DekId).IsEqualTo(created[slices[1]].DekId);
    await Assert.That(afterDestroy[slices[0]].Material.Span.SequenceEqual(created[slices[0]].Material.Span)).IsTrue();
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    var stored = (await connection.QueryAsync<byte[]>("SELECT wrapped_key FROM wh_index_keys")).ToList();
    await Assert.That(stored.Count).IsEqualTo(2);
    await Assert.That(stored.Any(bytes => created.Values.Any(k => bytes.AsSpan().IndexOf(k.Material.Span) >= 0))).IsFalse()
      .Because("an index key is stored wrapped, never as itself");
    await Assert.That(await _rowsAsync()).IsEqualTo(0).Because("index keys are not subject keys");
  }

  [Test]
  public async Task GetMany_LeavesOutKeysThatDoNotExist_AndAnEmptyRequestTouchesNothingAsync() {
    await using var store = await _readyStoreAsync();
    var held = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    await store.GetOrCreateManyAsync([held]);

    var read = await store.GetManyAsync([held, new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)]);

    await Assert.That(read.Keys).IsEquivalentTo([held]);
    await Assert.That((await store.GetManyAsync([])).Count).IsEqualTo(0);
    await Assert.That((await store.GetOrCreateManyAsync([])).Count).IsEqualTo(0);
  }

  [Test]
  public async Task Selectors_ReadDescribeAndDestroyOnEveryAxisAsync() {
    await using var store = await _readyStoreAsync();
    var alice = Guid.CreateVersion7();
    var bob = Guid.CreateVersion7();
    SubjectKeyRef alicePersonal = new(alice, DataClass.PersonalData), aliceMarketing = new(alice, DataClass.PersonalData, "Marketing"),
      aliceFinancial = new(alice, DataClass.Financial), bobMarketing = new(bob, DataClass.Other, "Marketing");
    await store.GetOrCreateManyAsync([alicePersonal, aliceMarketing, aliceFinancial, bobMarketing]);

    await Assert.That((await store.GetManyAsync(SubjectKeySelector.ForSubject(alice))).Keys)
      .IsEquivalentTo([alicePersonal, aliceMarketing, aliceFinancial]);
    await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Purposes = ["Marketing"] }))
      .IsEquivalentTo([aliceMarketing, bobMarketing]);
    await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Classes = [DataClass.Financial] }))
      .IsEquivalentTo([aliceFinancial]);
    await Assert.That(await store.DescribeAsync(SubjectKeySelector.ForPurpose(alice, DataClass.PersonalData, null)))
      .IsEquivalentTo([alicePersonal]);
    await Assert.That((await store.DescribeAsync(new SubjectKeySelector())).Count).IsEqualTo(4)
      .Because("describing everything is an inventory, not a destroy");
  }

  [Test]
  public async Task DryRun_ReturnsExactlyWhatTheDestroyThenRemoves_AndTheDestroyDeletesTheRowsAsync() {
    await using var store = await _readyStoreAsync();
    var subject = Guid.CreateVersion7();
    SubjectKeyRef personal = new(subject, DataClass.PersonalData), marketing = new(subject, DataClass.PersonalData, "Marketing"),
      financial = new(subject, DataClass.Financial);
    await store.GetOrCreateManyAsync([personal, marketing, financial]);

    ISubjectKeyStore keys = store;
    var preview = await keys.DestroyAsync(subject, DataClass.PersonalData, dryRun: true);
    await Assert.That(await _rowsAsync()).IsEqualTo(3).Because("a dry run changes nothing");
    var removed = await keys.DestroyAsync(subject, DataClass.PersonalData);
    var again = await keys.DestroyAsync(subject, DataClass.PersonalData);

    await Assert.That(preview).IsEquivalentTo(removed);
    await Assert.That(removed).IsEquivalentTo([personal, marketing]);
    await Assert.That(again.Count).IsEqualTo(0).Because("destroying is idempotent");
    await Assert.That(await _rowsAsync()).IsEqualTo(1);
    await Assert.That((await store.GetManyAsync([financial])).Count).IsEqualTo(1).Because("the Financial key is kept");
    await Assert.That(async () => await store.DestroyManyAsync(new SubjectKeySelector())).Throws<ArgumentException>();
  }

  [Test]
  public async Task AnotherKeyEncryptionKey_CannotUnwrapTheKeysAsync() {
    var reference = new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health);
    await using (var store = await _readyStoreAsync()) {
      await store.GetOrCreateManyAsync([reference]);
    }
    await using var other = _store(kek: Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

    await Assert.That(async () => await other.GetManyAsync([reference])).Throws<CryptographicException>();
  }

  [Test]
  public async Task ANamedSchema_IsCreated_AndEnsuringItTwiceIsHarmlessAsync() {
    await using var store = await _readyStoreAsync("keys");
    await store.EnsureSchemaAsync();
    await store.GetOrCreateManyAsync([new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Other)]);

    await Assert.That(store.Schema).IsEqualTo("keys");
    await Assert.That(await _rowsAsync("keys")).IsEqualTo(1);
  }

  [Test]
  public async Task TheStore_RefusesTheServicesOwnDatabase_AndAcceptsASeparateOneAsync() {
    var sameDatabase = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions { ConnectionString = ConnectionString, KeyEncryptionKey = _kek });
    await using (sameDatabase) {
      var refused = await Assert.That(async () => await sameDatabase.VerifySeparateFromAsync(_openService))
        .Throws<SubjectKeyDatabaseRefusedException>();
      await Assert.That(refused!.Message).Contains("event store");
    }

    await using var separate = _store();
    await separate.VerifySeparateFromAsync(_openService);
  }

  [Test]
  public async Task TheStartupStep_CreatesTheTable_AndFailsStartOnTheServicesOwnDatabaseAsync() {
    await using var store = _store();
    var service = new PostgresArchiveConnection(_openService, null);

    var report = await new SubjectKeyDatabaseStartupStep(store, service).ExecuteAsync(CancellationToken.None);
    var uncompared = await new SubjectKeyDatabaseStartupStep(store, null).ExecuteAsync(CancellationToken.None);

    await Assert.That(report.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(uncompared.Outcome).IsEqualTo(StartupStepOutcome.Completed);
    await Assert.That(await _rowsAsync()).IsEqualTo(0);
    await using var own = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions { ConnectionString = ConnectionString, KeyEncryptionKey = _kek });
    var step = new SubjectKeyDatabaseStartupStep(own, service);
    await Assert.That(step.Descriptor.Name).IsEqualTo(SubjectKeyDatabaseStartupStep.STEP_NAME);
    await Assert.That(async () => await step.ExecuteAsync(CancellationToken.None)).Throws<SubjectKeyDatabaseRefusedException>();
  }

  private async ValueTask<NpgsqlConnection> _openService(CancellationToken cancellationToken) {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync(cancellationToken);
    return connection;
  }
}
