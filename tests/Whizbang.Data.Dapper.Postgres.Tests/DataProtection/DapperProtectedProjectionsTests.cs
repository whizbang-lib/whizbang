// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>A perspective model with protected members, as an application declares it (#2918).</summary>
public sealed record DapperProtectedChart {
  /// <summary>The patient, and the subject the protected members belong to.</summary>
  [StreamId, DataSubjectId]
  public Guid PatientId { get; init; }

  /// <summary>Stored in the service's default storage (shipped: ciphertext).</summary>
  [Protected(DataClass.Health)]
  public string? Diagnosis { get; init; }

  /// <summary>Stored plaintext.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? Initials { get; init; }

  /// <summary>Not protected.</summary>
  public string Ward { get; init; } = "";
}

/// <summary>Admits a patient.</summary>
public sealed record DapperChartOpened([property: StreamId] Guid PatientId, string Diagnosis) : IEvent;

/// <summary>Makes <see cref="DapperProtectedChart"/> a perspective model.</summary>
public sealed class DapperProtectedChartPerspective : IPerspectiveFor<DapperProtectedChart, DapperChartOpened> {
  /// <inheritdoc />
  public DapperProtectedChart Apply(DapperProtectedChart currentData, DapperChartOpened @event) =>
    currentData with { PatientId = @event.PatientId, Diagnosis = @event.Diagnosis };
}

/// <summary>
/// Protected perspective documents on the Dapper driver (#2918): the store writes a ciphertext member sealed and a
/// plaintext one as written, reads both back in plaintext in the perspective pipeline, reads a destroyed class redacted,
/// reads a row written under the other default, and refuses to write a protected model outside the pipeline.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedDocuments.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class DapperProtectedProjectionsTests : PostgresTestBase {
  private const string TABLE = "wh_per_dapper_protected_chart__store";
  private const string DIAGNOSIS = "influenza";
  private PerTestDatabase _keys;

  [Before(Test)]
  public async Task CreateDatabasesAsync() {
    _keys = await PerTestDatabaseFactory.CreateAsync("keys");
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.ExecuteAsync($"""
      CREATE TABLE IF NOT EXISTS {TABLE} (
        id UUID PRIMARY KEY, data JSONB NOT NULL, metadata JSONB NOT NULL, scope JSONB NOT NULL,
        created_at TIMESTAMPTZ NOT NULL, updated_at TIMESTAMPTZ NOT NULL, version INTEGER NOT NULL);
      """);
  }

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keys.Name is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }

  [Test]
  public async Task TheStore_SealsACiphertextMember_KeepsAPlaintextOne_AndReadsBothBackAsync() {
    var (leases, _, _) = await _leasesAsync(ProtectedStorage.Ciphertext);
    var chart = _chart();

    var read = await _inThePipelineAsync(leases, async store => {
      await store.UpsertAsync(chart.PatientId, chart);
      return await store.GetByStreamIdAsync(chart.PatientId);
    });

    var row = await _rowTextAsync(chart.PatientId);
    await Assert.That(row).DoesNotContain(DIAGNOSIS).And.Contains("\"Initials\": \"AL\"").And.Contains("\"ct\"");
    await Assert.That(read).IsEqualTo(chart);
  }

  [Test]
  public async Task AReadOfASealedRow_ByAnInstanceThatCachedNothing_ResolvesItsKeysFirst_AndNeverWaitsAsync() {
    var (writer, store, _) = await _leasesAsync(ProtectedStorage.Ciphertext);
    var chart = _chart();
    await _inThePipelineAsync(writer, async perspectives => {
      await perspectives.UpsertAsync(chart.PatientId, chart);
      return chart;
    });
    var reader = new ProtectedPayloadLeases(
      new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider()), new AesGcmFieldCipher());

    var read = await _inThePipelineAsync(reader, perspectives => perspectives.GetByStreamIdAsync(chart.PatientId));

    await Assert.That(read).IsEqualTo(chart);
    await Assert.That(reader.BlockingFetches).IsEqualTo(0)
      .Because("the store resolves the keys the row's sealed values name before the converter reads them (#2918)");
  }

  [Test]
  public async Task AfterAClassIsDestroyed_TheStoreReadsItRedacted_AndTheRestIntactAsync() {
    var (leases, store, cache) = await _leasesAsync(ProtectedStorage.Ciphertext);
    var chart = _chart();
    await _inThePipelineAsync(leases, async perspectives => {
      await perspectives.UpsertAsync(chart.PatientId, chart);
      return chart;
    });
    cache.Revoke(await store.DestroyManyAsync(SubjectKeySelector.ForClass(chart.PatientId, DataClass.Health)));

    var read = await _inThePipelineAsync(leases, perspectives => perspectives.GetByStreamIdAsync(chart.PatientId));

    await Assert.That(read).IsEqualTo(chart with { Diagnosis = null });
  }

  [Test]
  public async Task ARowWrittenUnderOneDefault_ReadsUnderTheOther_AndIsRewrittenInItAsync() {
    var (sealing, _, cache) = await _leasesAsync(ProtectedStorage.Ciphertext);
    var plain = new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()) { DefaultProjectionStorage = ProtectedStorage.Plaintext };
    var chart = _chart();
    await _inThePipelineAsync(sealing, async perspectives => {
      await perspectives.UpsertAsync(chart.PatientId, chart);
      return chart;
    });

    var read = await _inThePipelineAsync(plain, async perspectives => {
      var stored = await perspectives.GetByStreamIdAsync(chart.PatientId);
      await perspectives.UpsertAsync(chart.PatientId, stored!);
      return stored;
    });

    await Assert.That(read).IsEqualTo(chart);
    await Assert.That(await _rowTextAsync(chart.PatientId)).Contains(DIAGNOSIS);
  }

  [Test]
  public async Task AProtectedModel_WrittenOutsideThePipeline_Throws_AndNothingIsStoredAsync() {
    var chart = _chart();

    await Assert.That(async () => await Task.Run(() => _store().UpsertAsync(chart.PatientId, chart)))
      .Throws<ProtectedDataException>();
    await Assert.That(await _rowTextAsync(chart.PatientId)).IsEqualTo(string.Empty);
  }

  private static DapperProtectedChart _chart() =>
    new() { PatientId = Guid.CreateVersion7(), Diagnosis = DIAGNOSIS, Initials = "AL", Ward = "B4" };

  private DapperPostgresPerspectiveStore<DapperProtectedChart> _store() =>
    new(ConnectionString, TABLE, JsonContextRegistry.CreateCombinedOptions(SerializationProfile.Persistence));

  // The perspective pipeline names the service's keys for the flow it applies models in; each call is a flow of its own.
  private Task<T> _inThePipelineAsync<T>(ProtectedPayloadLeases leases, Func<DapperPostgresPerspectiveStore<DapperProtectedChart>, Task<T>> work) =>
    Task.Run(async () => {
      ProtectedDocuments.Use(leases);
      return await work(_store());
    });

  private async Task<(ProtectedPayloadLeases Leases, PostgresSubjectKeyStore Store, SubjectKeyCache Cache)> _leasesAsync(ProtectedStorage defaultStorage) {
    var store = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _keys.ConnectionString,
      KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    });
    await store.EnsureSchemaAsync();
    var cache = new SubjectKeyCache(store, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    return (new ProtectedPayloadLeases(cache, new AesGcmFieldCipher()) { DefaultProjectionStorage = defaultStorage }, store, cache);
  }

  private async Task<string> _rowTextAsync(Guid id) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    return await connection.ExecuteScalarAsync<string>($"SELECT data::text FROM {TABLE} WHERE id = @id", new { id }) ?? "";
  }
}
