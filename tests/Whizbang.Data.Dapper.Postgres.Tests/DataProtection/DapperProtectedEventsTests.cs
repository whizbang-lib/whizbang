// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Data;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.Dapper.Postgres.Tests.DataProtection;

/// <summary>A protected event as an application declares it.</summary>
public sealed record DapperProtectedPatientAdmitted(
    [DataSubjectId, StreamId] Guid PatientId,
    [Protected(DataClass.Health)] string Diagnosis,
    [Protected(DataClass.Financial)] string? InsuranceNumber,
    string Ward) : IEvent;

/// <summary>
/// Subject-scoped data protection on the Dapper driver (#2850): a direct append stores ciphertext tagged with its subjects
/// and reads back plaintext; a destroyed class reads redacted while the other class is intact; the outbox and inbox emit
/// chains copy the subjects the metadata carries into <c>wh_event_store.subject_ids</c>.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/EventEnvelopeJsonbAdapter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/931_AProtectedEventIsFoundByItsSubjects.sql</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class DapperProtectedEventsTests : PostgresTestBase {
  private PerTestDatabase _keys;

  [Before(Test)]
  public async Task CreateKeyDatabaseAsync() => _keys = await PerTestDatabaseFactory.CreateAsync("keys");

  [After(Test)]
  public async Task DropKeyDatabaseAsync() {
    if (_keys.Name is not null) {
      NpgsqlConnection.ClearAllPools();
      await PerTestDatabaseFactory.DropAsync(_keys.Name);
    }
  }

  [Test]
  public async Task DirectAppend_StoresCiphertext_TaggedWithItsSubjects_AndReadsBackAsync() {
    await using var keyStore = new PostgresSubjectKeyStore(new SubjectKeyDatabaseOptions {
      ConnectionString = _keys.ConnectionString,
      KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
    });
    await keyStore.EnsureSchemaAsync();
    var cache = new SubjectKeyCache(keyStore, Options.Create(new SubjectKeyCacheOptions()), new FakeTimeProvider());
    var leases = new ProtectedPayloadLeases(cache, new AesGcmFieldCipher());
    var patient = Guid.CreateVersion7();
    var admitted = new DapperProtectedPatientAdmitted(patient, "influenza", "INS-77", "B4");
    var eventStore = _eventStore(leases);

    await eventStore.AppendAsync(patient, new MessageEnvelope<DapperProtectedPatientAdmitted> {
      MessageId = MessageId.New(),
      Payload = admitted,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
    });

    await Assert.That(await _rowsAsync("wh_event_store") + await _rowsAsync("wh_event_body"))
      .DoesNotContain("influenza").And.DoesNotContain("INS-77").And.Contains("B4");
    await Assert.That(await _subjectIdsAsync(patient)).IsEquivalentTo([patient]);
    await Assert.That(await _readAsync(eventStore, patient)).IsEqualTo(admitted);

    var removed = await ((ISubjectKeyStore)keyStore).DestroyAsync(patient, DataClass.Health);
    cache.Revoke(removed);

    await Assert.That(await _readAsync(eventStore, patient)).IsEqualTo(admitted with { Diagnosis = null! });
    await Assert.That(async () => await _eventStore(ProtectedPayloadLeases.None).AppendAsync(patient,
      new MessageEnvelope<DapperProtectedPatientAdmitted> { MessageId = MessageId.New(), Payload = admitted, Hops = [], DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local } }))
      .Throws<ProtectedDataException>();
  }

  [Test]
  public async Task SubjectIds_AbsentEmptyOrPresent_AreReadFromTheMetadataAsync() {
    var subject = Guid.CreateVersion7();
    await using var connection = new NpgsqlConnection(ConnectionString);

    var absent = await connection.ExecuteScalarAsync<Guid[]?>("SELECT _wh_subject_ids('{}'::jsonb)");
    var empty = await connection.ExecuteScalarAsync<Guid[]?>("SELECT _wh_subject_ids('{\"ds\":[]}'::jsonb)");
    var present = await connection.ExecuteScalarAsync<Guid[]?>($"SELECT _wh_subject_ids('{{\"ds\":[\"{subject}\"]}}'::jsonb)");

    await Assert.That(absent).IsNull();
    await Assert.That(empty).IsNull();
    await Assert.That(present).IsEquivalentTo([subject]);
  }

  [Test]
  public async Task AnOutboxCopy_IsStoredTaggedWithTheSubjectsItsMetadataCarriesAsync() {
    var sent = Guid.CreateVersion7();
    var coordinator = new DapperWorkCoordinator(ConnectionString,
      new JsonSerializerOptions { TypeInfoResolver = InfrastructureJsonContext.Default }, NullLogger<DapperWorkCoordinator>.Instance);

    await coordinator.StoreOutboxMessagesAsync([new OutboxMessage {
      MessageId = Guid.CreateVersion7(), Destination = "protected-topic", Envelope = _envelope(), EnvelopeType = ENVELOPE_TYPE,
      MessageType = "Test.Admitted, Test", Metadata = _metadata(sent), StreamId = sent, IsEvent = true,
    }], partitionCount: 100);

    await Assert.That(await _subjectIdsAsync(sent)).IsEquivalentTo([sent]);
  }

  private const string ENVELOPE_TYPE = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Admitted, Test]], Whizbang.Core";

  private static MessageEnvelope<JsonElement> _envelope() => new(MessageId.New(), JsonElement.Parse("{\"k\":1}"), []);

  private static EnvelopeMetadata _metadata(Guid subject) => new() { MessageId = MessageId.New(), Hops = [], SubjectIds = [subject] };

  private DapperPostgresEventStore _eventStore(ProtectedPayloadLeases leases) {
    var jsonOptions = Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory, Executor, jsonOptions, new EventEnvelopeJsonbAdapter(jsonOptions, leases),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance), new PolicyEngine(), null,
      NullLogger<DapperPostgresEventStore>.Instance, protectedPayloads: leases);
  }

  private static async Task<DapperProtectedPatientAdmitted?> _readAsync(DapperPostgresEventStore eventStore, Guid streamId) {
    var read = new List<DapperProtectedPatientAdmitted>();
    await foreach (var envelope in eventStore.ReadAsync<DapperProtectedPatientAdmitted>(streamId, (Guid?)null)) {
      read.Add(envelope.Payload);
    }
    return read.Count == 0 ? null : read[0];
  }

  private async Task<string> _rowsAsync(string table) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    return string.Concat(await connection.QueryAsync<string>($"SELECT row_to_json(t)::text FROM {table} t"));
  }

  private async Task<Guid[]> _subjectIdsAsync(Guid streamId) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    return await connection.ExecuteScalarAsync<Guid[]>("SELECT subject_ids FROM wh_event_store WHERE stream_id = @streamId", new { streamId }) ?? [];
  }
}
