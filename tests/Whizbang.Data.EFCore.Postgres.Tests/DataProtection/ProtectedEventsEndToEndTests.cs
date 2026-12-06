// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Routing;
using Whizbang.Core.Security;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.DataProtection;
using Whizbang.Testing.Containers;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>A protected event as an application declares it.</summary>
public sealed record ProtectedCustomerRegistered(
    [DataSubjectId, StreamId] Guid CustomerId,
    [Protected(DataClass.PersonalData)] string FullName,
    [Protected(DataClass.Financial)] string? TaxId,
    string Country) : IEvent;

/// <summary>
/// Subject-scoped data protection end to end on the EF Core driver (#2850): a protected event is dispatched through the
/// outbox with its keys in a separate key database; the outbox row, the event store and the transport copy hold only
/// ciphertext, the event store row is tagged with its subjects, the drain's read and the event store's read return
/// plaintext, and after a class of the subject's keys is destroyed the event still reads with that class redacted.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Dispatcher.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/931_AProtectedEventIsFoundByItsSubjects.sql</code-under-test>
[Category("Integration")]
[Category("Postgres")]
[Category("Shard4")]
public class ProtectedEventsEndToEndTests : EFCoreTestBase {
  private const string OWNED = "Whizbang.Data.EFCore.Postgres.Tests.DataProtection";
  private const string NAME = "Ada Lovelace";
  private const string TAX = "TAX-31415";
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
  public async Task AProtectedEvent_IsStoredAndSentAsCiphertext_TaggedWithItsSubjects_AndAPerspectiveAppliesPlaintextAsync() {
    var customer = Guid.CreateVersion7();
    var (provider, jsonOptions) = await _createServiceAsync();
    await using (provider) {
      var @event = new ProtectedCustomerRegistered(customer, NAME, TAX, "GB");
      await provider.GetRequiredService<IDispatcher>().PublishAsync(@event);

      await Assert.That(await _rowsAsync("wh_outbox")).DoesNotContain(NAME).And.DoesNotContain(TAX).And.Contains("GB");
      await Assert.That(await _rowsAsync("wh_event_store") + await _rowsAsync("wh_event_body"))
        .DoesNotContain(NAME).And.DoesNotContain(TAX);
      await Assert.That(await _subjectIdsAsync(customer)).IsEquivalentTo([customer]);

      var outboxId = await _outboxIdAsync();
      await OutboxDrainHarness.LeaseAsync(ConnectionString, provider.GetRequiredService<IServiceInstanceProvider>(), outboxId);
      var sent = await OutboxDrainHarness.DrainAndCaptureAsync(provider, jsonOptions, false, outboxId, customer);
      await Assert.That(sent).Count().IsEqualTo(1);
      await Assert.That(sent[0].Envelope.Payload.GetRawText()).DoesNotContain(NAME).And.DoesNotContain(TAX).And.Contains("\"dek\"");

      // What the perspective drain applies: the rows it fetches, read under the batch's lease.
      await Assert.That(await _drainReadAsync(provider, customer)).IsEqualTo(@event);
      await Assert.That(await _storeReadAsync(provider, customer)).IsEqualTo(@event);
    }
  }

  [Test]
  public async Task AfterAClassIsDestroyed_TheEventReadsWithThatClassRedacted_AndTheOtherIntactAsync() {
    var customer = Guid.CreateVersion7();
    var (provider, _) = await _createServiceAsync();
    await using (provider) {
      await provider.GetRequiredService<IDispatcher>().PublishAsync(new ProtectedCustomerRegistered(customer, NAME, TAX, "GB"));
      var store = provider.GetRequiredService<ISubjectKeyStore>();

      var preview = await store.DestroyAsync(customer, DataClass.PersonalData, dryRun: true);
      await Assert.That(await _storeReadAsync(provider, customer)).IsEqualTo(new ProtectedCustomerRegistered(customer, NAME, TAX, "GB"))
        .Because("a dry run destroys nothing");
      var removed = await store.DestroyAsync(customer, DataClass.PersonalData);

      await Assert.That(preview).IsEquivalentTo(removed);
      await Assert.That(removed).IsEquivalentTo([new SubjectKeyRef(customer, DataClass.PersonalData)]);
      var expected = new ProtectedCustomerRegistered(customer, null!, TAX, "GB");
      await Assert.That(await _storeReadAsync(provider, customer)).IsEqualTo(expected);
      await Assert.That(await _drainReadAsync(provider, customer)).IsEqualTo(expected);
    }
  }

  [Test]
  public async Task AProtectedEvent_InAServiceWithNoKeyStore_IsRefused_AndNothingIsStoredAsync() {
    var (provider, _) = _createService(keyDatabase: null);
    await using (provider) {
      await Assert.That(async () => await provider.GetRequiredService<IDispatcher>()
        .PublishAsync(new ProtectedCustomerRegistered(Guid.CreateVersion7(), NAME, TAX, "GB"))).Throws<ProtectedDataException>();
      await Assert.That(await _rowsAsync("wh_outbox")).IsEqualTo(string.Empty);
    }
  }

  [Test]
  public async Task AReceivedProtectedEvent_IsStoredTaggedWithItsSubjectsAsync() {
    var received = Guid.CreateVersion7();
    var instance = Guid.CreateVersion7();
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    var envelope = new MessageEnvelope<JsonElement>(MessageId.New(), JsonElement.Parse("{\"k\":1}"), []);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), jsonOptions).StoreInboxMessagesAsync([new InboxMessage {
      MessageId = envelope.MessageId.Value, HandlerName = "ProbeHandler", Envelope = envelope,
      EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[Test.Admitted, Test]], Whizbang.Core",
      MessageType = "Test.Admitted, Test", StreamId = received, IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [], SubjectIds = [received] },
    }], partitionCount: 100);
    await using (var connection = new NpgsqlConnection(ConnectionString)) {
      await connection.OpenAsync();
      await connection.ExecuteAsync(
        "INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata) "
        + "VALUES (@instance, 'test', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)", new { instance });
    }

    // The inbox's copy into the event store runs inside the claim.
    _ = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(CreateDbContext(), jsonOptions)
      .ClaimWorkAsync(new ClaimWorkRequest(instance, "test", "test-host", 1, MaxStreams: 1000));

    await Assert.That(await _subjectIdsAsync(received)).IsEquivalentTo([received]);
  }

  private async Task<object?> _drainReadAsync(ServiceProvider provider, Guid streamId) {
    await using var scope = provider.CreateAsyncScope();
    var coordinator = scope.ServiceProvider.GetRequiredService<IWorkCoordinator>();
    var rows = await coordinator.FetchEventsByIdsAsync([await _eventIdAsync(streamId)]);
    var eventStore = _eventStore(provider);
    IReadOnlyList<Type> types = [typeof(ProtectedCustomerRegistered)];
    await using var lease = await provider.GetRequiredService<ProtectedPayloadLeases>().AcquireForStreamEventsAsync(rows, types);
    using (lease.Enter()) {
      return eventStore.DeserializeStreamEvents(rows, types).Single().Payload;
    }
  }

  private async Task<object?> _storeReadAsync(ServiceProvider provider, Guid streamId) {
    var read = new List<object>();
    await foreach (var envelope in _eventStore(provider).ReadPolymorphicAsync(streamId, null, [typeof(ProtectedCustomerRegistered)])) {
      read.Add(envelope.Payload);
    }
    return read.Count == 0 ? null : read[0];
  }

  private EFCoreEventStore<WorkCoordinationDbContext> _eventStore(ServiceProvider provider) =>
    new(CreateDbContext(), JsonContextRegistry.CreateCombinedOptions(), protectedPayloads: provider.GetRequiredService<ProtectedPayloadLeases>());

  private async Task<string> _rowsAsync(string table) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return string.Concat(await connection.QueryAsync<string>($"SELECT row_to_json(t)::text FROM {table} t"));
  }

  private async Task<Guid[]> _subjectIdsAsync(Guid streamId) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<Guid[]>("SELECT subject_ids FROM wh_event_store WHERE stream_id = @streamId", new { streamId }) ?? [];
  }

  private async Task<Guid> _eventIdAsync(Guid streamId) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<Guid>("SELECT event_id FROM wh_event_store WHERE stream_id = @streamId", new { streamId });
  }

  private async Task<Guid> _outboxIdAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return await connection.ExecuteScalarAsync<Guid>("SELECT message_id FROM wh_outbox");
  }

  private async Task<(ServiceProvider Provider, JsonSerializerOptions JsonOptions)> _createServiceAsync() {
    var created = _createService(_keys.ConnectionString);
    await created.Provider.GetRequiredService<PostgresSubjectKeyStore>().EnsureSchemaAsync();
    return created;
  }

  private (ServiceProvider Provider, JsonSerializerOptions JsonOptions) _createService(string? keyDatabase) {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IServiceInstanceProvider>(new ServiceInstanceProvider(Guid.CreateVersion7(), "protected-svc", "protected-host", 1));
    services.AddScoped(_ => CreateDbContext());
    services.Configure<RoutingOptions>(options => options.OwnDomains(OWNED));
    var jsonOptions = JsonContextRegistry.CreateCombinedOptions();
    services.AddSingleton(jsonOptions);
    services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
    services.AddScoped<IWorkCoordinator>(sp =>
      new EFCoreWorkCoordinator<WorkCoordinationDbContext>(sp.GetRequiredService<WorkCoordinationDbContext>(), jsonOptions));
    services.AddScoped<IWorkCoordinatorStrategy>(sp =>
      new ScopedWorkCoordinatorStrategy(
        coordinator: sp.GetRequiredService<IWorkCoordinator>(),
        instanceProvider: sp.GetRequiredService<IServiceInstanceProvider>(),
        workChannelWriter: null,
        options: new WorkCoordinatorOptions { LeaseSeconds = 30, AbandonStaleInstanceThresholdSeconds = 300, PartitionCount = 4 },
        logger: sp.GetRequiredService<ILogger<ScopedWorkCoordinatorStrategy>>(),
        inboxChannelWriter: new InboxChannelWriter(), detachedWork: new DetachedLifecycleWork()));
    if (keyDatabase is not null) {
      services.AddWhizbangSubjectKeyDatabase(options => {
        options.ConnectionString = keyDatabase;
        options.KeyEncryptionKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
      });
    }
    services.AddReceptors();
    services.AddWhizbangDispatcher();
    services.AddWhizbangLifecycleMessageDeserializer();
    services.AddWhizbangMessageSecurity();
    services.AddSingleton<IScopeContextAccessor, ScopeContextAccessor>();
    return (services.BuildServiceProvider(), jsonOptions);
  }
}
