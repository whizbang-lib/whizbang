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
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>
/// The key database's erasure feed (#2980): every destroy that removes a key appends one entry, in the same statement that
/// deletes the keys, numbered gap-free in commit order; a dry run and a destroy that matched nothing append nothing; and a
/// failure to append leaves the keys in place.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class PostgresSubjectKeyStoreErasureFeedTests {
  private static readonly string _kek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
  private string? _keyDatabaseName;
  private string _keyConnectionString = null!;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("feed");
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

  private static readonly DateTimeOffset _start = new(2026, 12, 9, 9, 30, 0, TimeSpan.Zero);
  private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _clock = new(_start);

  private async Task<PostgresSubjectKeyStore> _readyStoreAsync(string schema = "public") {
    var store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _keyConnectionString,
      Schema = schema,
      KeyEncryptionKey = _kek,
    }, _clock);
    await store.EnsureSchemaAsync();
    return store;
  }

  [Test]
  public async Task TheStore_SaysWhenItsTablesExistAsync() {
    await using var store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _keyConnectionString,
      KeyEncryptionKey = _kek,
    }, _clock);

    var before = store.WhenSchemaEnsuredAsync();
    var pendingBefore = before.IsCompleted;
    await store.EnsureSchemaAsync();
    await before;

    await Assert.That(pendingBefore).IsFalse();
    await Assert.That(store.WhenSchemaEnsuredAsync().IsCompletedSuccessfully).IsTrue();
    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(0L);
  }

  [Test]
  public async Task AnEmptyFeed_HasHeadZero_AndReadsNothingAsync() {
    await using var store = await _readyStoreAsync();

    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(0L);
    await Assert.That(await store.ReadErasuresAsync(0, 10)).IsEmpty();
  }

  [Test]
  public async Task EachDestroy_AppendsOneEntry_WithItsSelectorAndRemovedKeys_NumberedGapFreeAsync() {
    await using var store = await _readyStoreAsync();
    var alice = Guid.CreateVersion7();
    var bob = Guid.CreateVersion7();
    SubjectKeyRef aliceContact = new(alice, DataClass.PersonalData, "Contact");
    SubjectKeyRef aliceDefault = new(alice, DataClass.PersonalData);
    SubjectKeyRef aliceFinancial = new(alice, DataClass.Financial);
    SubjectKeyRef bobDefault = new(bob, DataClass.PersonalData);
    await store.GetOrCreateManyAsync([aliceContact, aliceDefault, aliceFinancial, bobDefault]);

    await store.DestroyManyAsync(SubjectKeySelector.ForPurpose(alice, DataClass.PersonalData, null));
    _clock.Advance(TimeSpan.FromMinutes(3));
    await store.DestroyManyAsync(new SubjectKeySelector { Subjects = [alice, bob], Classes = [DataClass.PersonalData], Purposes = ["Contact", null] });

    var feed = await store.ReadErasuresAsync(0, 10);
    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(2L);
    await Assert.That(feed.Select(e => e.Sequence)).IsEquivalentTo([1L, 2L]);
    await Assert.That(feed[0].Removed).IsEquivalentTo([aliceDefault]);
    await Assert.That(feed[0].Selector.Subjects).IsEquivalentTo([alice]);
    await Assert.That(feed[0].Selector.Classes).IsEquivalentTo([DataClass.PersonalData]);
    await Assert.That(feed[0].Selector.Purposes).IsEquivalentTo(new string?[] { null });
    await Assert.That(feed[0].ErasedAt).IsEqualTo(_start).Because("an erasure is dated on the store's clock");
    await Assert.That(feed[1].Removed).IsEquivalentTo([aliceContact, bobDefault]);
    await Assert.That(feed[1].Selector.Purposes).IsEquivalentTo(["Contact", null]);
    await Assert.That(feed[1].ErasedAt).IsEqualTo(_start.AddMinutes(3));
  }

  [Test]
  public async Task AKeysAge_IsDatedOnTheStoresClock_AndAnAgeBoundSelectsOnlyOlderKeysAsync() {
    await using var store = await _readyStoreAsync();
    SubjectKeyRef older = new(Guid.CreateVersion7(), DataClass.PersonalData);
    SubjectKeyRef newer = new(Guid.CreateVersion7(), DataClass.PersonalData);
    await store.GetOrCreateManyAsync([older]);
    _clock.Advance(TimeSpan.FromDays(30));
    await store.GetOrCreateManyAsync([newer, older]);
    var bound = new SubjectKeySelector { Classes = [DataClass.PersonalData], Purposes = [null], CreatedBefore = _start.AddDays(30) };

    var described = await store.DescribeAsync(bound);
    var fetched = await store.GetManyAsync(bound);
    var atItsCreation = await store.DescribeAsync(bound with { CreatedBefore = _start });
    var preview = await store.DestroyManyAsync(bound, dryRun: true);
    var removed = await store.DestroyManyAsync(bound with { Origin = SubjectErasureOrigin.Retention });

    await Assert.That(described).IsEquivalentTo([older]).Because("the newer key was created at the bound, not before it");
    await Assert.That(fetched.Keys).IsEquivalentTo([older]);
    await Assert.That(atItsCreation).IsEmpty().Because("asking for a key again never makes it younger, and 'before' is strict");
    await Assert.That(preview).IsEquivalentTo([older]);
    await Assert.That(removed).IsEquivalentTo([older]);
    await Assert.That(await store.DescribeAsync(new SubjectKeySelector { Classes = [DataClass.PersonalData] })).IsEquivalentTo([newer]);
    var entry = (await store.ReadErasuresAsync(0, 10)).Single();
    await Assert.That(entry.Selector.CreatedBefore).IsEqualTo(_start.AddDays(30));
    await Assert.That(entry.Selector.Origin).IsEqualTo(SubjectErasureOrigin.Retention);
  }

  [Test]
  public async Task AnEntry_RecordsWhyItsErasureRan_AndOnDemandWhenNothingSaysOtherwiseAsync() {
    await using var store = await _readyStoreAsync();
    var alice = Guid.CreateVersion7();
    var bob = Guid.CreateVersion7();
    await store.GetOrCreateManyAsync([new SubjectKeyRef(alice, DataClass.PersonalData), new SubjectKeyRef(bob, DataClass.PersonalData)]);

    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(alice));
    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(bob) with { Origin = SubjectErasureOrigin.Scheduled });

    var feed = await store.ReadErasuresAsync(0, 10);
    await Assert.That(feed.Select(e => e.Selector.Origin)).IsEquivalentTo([SubjectErasureOrigin.OnDemand, SubjectErasureOrigin.Scheduled]);
    await Assert.That(feed.All(e => e.Selector.CreatedBefore is null)).IsTrue();
  }

  [Test]
  public async Task AFeedCreatedBeforeOriginsWereRecorded_GainsTheColumns_AndItsEntriesReadAsOnDemandAsync() {
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    var subject = Guid.CreateVersion7();
    // The feed table as the release before this one created it, holding one entry.
    await connection.ExecuteAsync("""
      CREATE TABLE wh_subject_erasures (
        sequence BIGINT PRIMARY KEY, selector_subjects UUID[], selector_classes TEXT[], selector_purposes TEXT[],
        removed_subjects UUID[] NOT NULL, removed_classes TEXT[] NOT NULL, removed_purposes TEXT[] NOT NULL,
        erased_at TIMESTAMPTZ NOT NULL DEFAULT now());
      CREATE TABLE wh_subject_erasure_head (id BOOLEAN PRIMARY KEY DEFAULT true CHECK (id), sequence BIGINT NOT NULL);
      INSERT INTO wh_subject_erasure_head (id, sequence) VALUES (true, 1);
      INSERT INTO wh_subject_erasures (sequence, selector_subjects, removed_subjects, removed_classes, removed_purposes)
      VALUES (1, ARRAY[@subject], ARRAY[@subject], ARRAY['PersonalData'], ARRAY['']);
      """, new { subject });

    await using var store = await _readyStoreAsync();
    await store.EnsureSchemaAsync();
    var earlier = (await store.ReadErasuresAsync(0, 10)).Single();

    await Assert.That(earlier.Selector.Origin).IsEqualTo(SubjectErasureOrigin.OnDemand);
    await Assert.That(earlier.Selector.CreatedBefore).IsNull();
    await Assert.That(earlier.Removed).IsEquivalentTo([new SubjectKeyRef(subject, DataClass.PersonalData)]);
  }

  [Test]
  public async Task AnOpenAxis_IsKeptOpen_InTheRecordedSelectorAsync() {
    await using var store = await _readyStoreAsync();
    var subject = Guid.CreateVersion7();
    await store.GetOrCreateManyAsync([new SubjectKeyRef(subject, DataClass.Health)]);

    await store.DestroyManyAsync(new SubjectKeySelector { Classes = [DataClass.Health] });

    var entry = (await store.ReadErasuresAsync(0, 10)).Single();
    await Assert.That(entry.Selector.Subjects).IsNull();
    await Assert.That(entry.Selector.Purposes).IsNull();
    await Assert.That(entry.Selector.Classes).IsEquivalentTo([DataClass.Health]);
  }

  [Test]
  public async Task ADryRun_AndADestroyThatMatchesNothing_AppendNothingAsync() {
    await using var store = await _readyStoreAsync();
    var subject = Guid.CreateVersion7();
    await store.GetOrCreateManyAsync([new SubjectKeyRef(subject, DataClass.PersonalData)]);

    var preview = await store.DestroyManyAsync(SubjectKeySelector.ForSubject(subject), dryRun: true);
    var nothing = await store.DestroyManyAsync(SubjectKeySelector.ForSubject(Guid.CreateVersion7()));

    await Assert.That(preview).Count().IsEqualTo(1);
    await Assert.That(nothing).IsEmpty();
    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(0L);
    await Assert.That(await store.ReadErasuresAsync(0, 10)).IsEmpty();
  }

  [Test]
  public async Task ReadErasures_PagesFromTheCursor_OldestFirstAsync() {
    await using var store = await _readyStoreAsync();
    for (var i = 0; i < 5; i++) {
      var subject = Guid.CreateVersion7();
      await store.GetOrCreateManyAsync([new SubjectKeyRef(subject, DataClass.PersonalData)]);
      await store.DestroyManyAsync(SubjectKeySelector.ForSubject(subject));
    }

    var page = await store.ReadErasuresAsync(1, 2);
    var tail = await store.ReadErasuresAsync(4, 10);

    await Assert.That(page.Select(e => e.Sequence)).IsEquivalentTo([2L, 3L]);
    await Assert.That(tail.Select(e => e.Sequence)).IsEquivalentTo([5L]);
  }

  [Test]
  public async Task AFailedAppend_LeavesTheKeysInPlace_AndTheFeedUnchangedAsync() {
    await using var store = await _readyStoreAsync();
    var subject = Guid.CreateVersion7();
    var reference = new SubjectKeyRef(subject, DataClass.PersonalData);
    await store.GetOrCreateManyAsync([reference]);
    // Fault injection between the delete and the append: the append fails after the keys were deleted in the statement.
    await using (var connection = new NpgsqlConnection(_keyConnectionString)) {
      await connection.ExecuteAsync("""
        CREATE FUNCTION refuse_erasure() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'append refused'; END $$;
        CREATE TRIGGER refuse_erasure BEFORE INSERT ON public.wh_subject_erasures FOR EACH ROW EXECUTE FUNCTION refuse_erasure();
        """);
    }

    await Assert.That(async () => await store.DestroyManyAsync(SubjectKeySelector.ForSubject(subject))).Throws<PostgresException>();

    await Assert.That((await store.GetManyAsync([reference])).ContainsKey(reference)).IsTrue()
      .Because("the destroy and its feed entry commit together or not at all");
    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(0L);
  }

  [Test]
  public async Task ConcurrentDestroys_TakeDistinctGapFreeSequencesAsync() {
    await using var store = await _readyStoreAsync();
    var subjects = Enumerable.Range(0, 8).Select(_ => Guid.CreateVersion7()).ToArray();
    await store.GetOrCreateManyAsync([.. subjects.Select(s => new SubjectKeyRef(s, DataClass.PersonalData))]);

    await Task.WhenAll(subjects.Select(s => store.DestroyManyAsync(SubjectKeySelector.ForSubject(s)).AsTask()));

    var feed = await store.ReadErasuresAsync(0, 100);
    await Assert.That(feed.Select(e => e.Sequence)).IsEquivalentTo(Enumerable.Range(1, 8).Select(i => (long)i));
    await Assert.That(feed.SelectMany(e => e.Removed).Select(r => r.Subject)).IsEquivalentTo(subjects);
  }

  [Test]
  public async Task ANamedSchema_KeepsItsOwnFeedAsync() {
    await using var store = await _readyStoreAsync("keys");
    var subject = Guid.CreateVersion7();
    await store.GetOrCreateManyAsync([new SubjectKeyRef(subject, DataClass.PersonalData)]);

    await store.DestroyManyAsync(SubjectKeySelector.ForSubject(subject));
    await store.EnsureSchemaAsync();

    await Assert.That(await store.GetErasureSequenceAsync()).IsEqualTo(1L)
      .Because("ensuring the schema again keeps the head");
    await using var connection = new NpgsqlConnection(_keyConnectionString);
    await Assert.That(await connection.ExecuteScalarAsync<long>("SELECT count(*) FROM keys.wh_subject_erasures")).IsEqualTo(1L);
  }
}

/// <summary>The age-bound contract every key store provider runs (#3009), over the key database.</summary>
/// <code-under-test>src/Whizbang.Data.Postgres/DataProtection/PostgresSubjectKeyStore.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[InheritsTests]
public sealed class PostgresSubjectKeyStoreContractTests : Whizbang.Testing.Contracts.SubjectKeyStoreContractTests, IAsyncDisposable {
  private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 9, 9, 30, 0, TimeSpan.Zero));
  private string? _keyDatabaseName;
  private PostgresSubjectKeyStore? _created;

  protected override DateTimeOffset Now => _clock.GetUtcNow();

  protected override async Task<ISubjectKeyStore> CreateStoreAsync() {
    await SharedPostgresContainer.InitializeAsync();
    var database = await PerTestDatabaseFactory.CreateAsync("keycontract");
    _keyDatabaseName = database.Name;
    var store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = database.ConnectionString,
      KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    }, _clock);
    _created = store;
    await store.EnsureSchemaAsync();
    return store;
  }

  protected override Task AdvanceAsync(TimeSpan by) {
    _clock.Advance(by);
    return Task.CompletedTask;
  }

  /// <summary>Closes the store and drops its key database.</summary>
  public async ValueTask DisposeAsync() {
    if (_created is not null) {
      await _created.DisposeAsync();
    }
    if (_keyDatabaseName is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keyDatabaseName);
    }
  }
}

