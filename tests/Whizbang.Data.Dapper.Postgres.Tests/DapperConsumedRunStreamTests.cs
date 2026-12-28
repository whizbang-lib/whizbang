// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// A service that only receives another service's runs protects them too (#3359). It registers no saga; it references the
/// contracts, whose generated message catalog says which events are a run's (<see cref="ConsumedSagaContracts"/>). End to
/// end from the generated registration: no declaration is written here by hand. Such a service never holds a run's closed
/// claim, so its own run policy ends a run without one, as before.
/// </summary>
/// <docs>fundamentals/events/stream-end-of-life#runs-typed-as-something-else</docs>
/// <code-under-test>src/Whizbang.Generators/MessageTypeCatalogGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1790_ARunIsNeverEndedByAnotherTypesPolicy.sql</code-under-test>
public class DapperConsumedRunStreamTests : PostgresTestBase {
  // Every stream is years past any idle time by then.
  private static readonly DateTimeOffset _now = new(2090, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private static string _name<T>() => TypeNameFormatter.FormatClrTypeName(typeof(T));

  [Test]
  public async Task AReceivedRunWhoseFirstStoredEventIsAnItemEvent_IsNotPurgedAsAnItem_AndIsArchivedByItsOwnPolicyWithoutAClosedClaimAsync() {
    // The run also holds an event of a type its contracts have since dropped; the opening event is enough.
    var run = await _storeAsync(_name<ConsumedSagaContracts.ItemBegan>(), _name<ConsumedSagaContracts.RunOpened>(), "Contracts.RetiredProgress");
    var item = await _storeAsync(_name<ConsumedSagaContracts.ItemBegan>());
    var clock = new FakeTimeProvider(_now);

    await _cycleAsync(clock);
    var afterFirst = await _ledgerAsync(run);
    var itemEvents = await _hotEventsAsync(item);
    clock.Advance(TimeSpan.FromDays(1));
    await _cycleAsync(clock);

    await Assert.That(afterFirst).IsEqualTo($"{_name<ConsumedSagaContracts.RunOpened>()}|Active")
      .Because("the contracts say the event opens a run, so the stream is a run in every service that stores it");
    await Assert.That(itemEvents).IsEqualTo(0L).Because("an ordinary item's stream is still purged on time");
    await Assert.That(await _ledgerAsync(run)).IsEqualTo($"{_name<ConsumedSagaContracts.RunOpened>()}|Archived")
      .Because("a consumer has no closed claim for a run it does not own, so its run policy asks for none");
    await using var conn = await _openAsync();
    await Assert.That(await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_archive WHERE stream_id = @run", new { run })).IsEqualTo(3L);
  }

  [Test]
  public async Task ARunOpenedByADerivedEvent_IsARunOfItsOwnType_AndAnotherRunEventAloneKeepsTheStreamAsync() {
    var typed = await _storeAsync(_name<ConsumedSagaContracts.ItemBegan>(), _name<ConsumedSagaContracts.TypedRunOpened>());
    // Only the completion reached this service: several sagas share it, so whose run it is cannot be told.
    var unknown = await _storeAsync(_name<ConsumedSagaContracts.ItemBegan>(), _name<ConsumedSagaContracts.RunFinished>());

    await _cycleAsync(new FakeTimeProvider(_now));

    await Assert.That(await _ledgerAsync(typed)).IsEqualTo($"{_name<ConsumedSagaContracts.TypedRunOpened>()}|Active")
      .Because("the event that opened the run is its stream type, not the one it derives from");
    await Assert.That(await _hotEventsAsync(typed)).IsEqualTo(2L);
    await Assert.That(await _hotEventsAsync(unknown)).IsEqualTo(2L).Because("a stream that holds a run's completion is a run, so it is kept");
  }

  [Test]
  public async Task KnowingARunOnlyFromItsContracts_ChangesNoSettingOfItsTypeAsync() {
    var options = _lifecycle();

    await Assert.That(options.Types[_name<ConsumedSagaContracts.RunOpened>()].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.Refuse)
      .Because("only the service that runs the saga restores an archived run for the run's own events");
    await Assert.That(options.Types[_name<ConsumedSagaContracts.RunOpened>()].ClosedClaimKeyPrefixes).IsEmpty();
    await Assert.That(options.Types.ContainsKey(_name<ConsumedSagaContracts.TypedRunOpened>())).IsFalse();
  }

  // ===== Helpers =====

  private static readonly Dictionary<string, string?> _settings = new() {
    ["Whizbang:StreamLifecycle:Enabled"] = "true",
    [$"Whizbang:StreamLifecycle:Types:{_name<ConsumedSagaContracts.ItemBegan>()}:IdleTtl"] = "30.00:00:00",
    [$"Whizbang:StreamLifecycle:Types:{_name<ConsumedSagaContracts.ItemBegan>()}:Action"] = "Purge",
    [$"Whizbang:StreamLifecycle:Types:{_name<ConsumedSagaContracts.RunOpened>()}:IdleTtl"] = "60.00:00:00",
    [$"Whizbang:StreamLifecycle:Types:{_name<ConsumedSagaContracts.RunOpened>()}:Action"] = "Archive",
  };

  // A consumer's host: the driver and the workers, configured, with no saga.
  private ServiceProvider _host(TimeProvider clock) {
    var services = new ServiceCollection().AddWhizbangPostgres(ConnectionString, new JsonSerializerOptions(), false, (string?)null, null);
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(_settings).Build());
    services.AddLogging();
    services.AddWhizbangWorkers();
    services.AddSingleton(clock);
    return services.BuildServiceProvider();
  }

  private StreamLifecycleOptions _lifecycle() {
    using var host = _host(new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
    return host.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;
  }

  private async Task _cycleAsync(TimeProvider clock) {
    await using var host = _host(clock);
    await using var scope = host.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<StreamDispositionStep>().Single();
    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
  }

  // A stream of one event per type name, each stored in a batch of its own, in order.
  private async Task<Guid> _storeAsync(params string[] types) {
    var coordinator = new DapperWorkCoordinator(
      ConnectionString, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(), NullLogger<DapperWorkCoordinator>.Instance);
    var stream = (Guid)TrackedGuid.New();
    foreach (var type in types) {
      var id = (Guid)TrackedGuid.New();
      await coordinator.StoreOutboxMessagesAsync([new OutboxMessage {
        MessageId = id,
        Destination = "run-topic",
        Envelope = new MessageEnvelope<JsonElement>(MessageId.From(id), JsonElement.Parse("{\"k\":1}"), []),
        EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[" + type + ", Contracts]], Whizbang.Core",
        MessageType = type + ", Contracts",
        Metadata = new EnvelopeMetadata { MessageId = MessageId.From(id), Hops = [] },
        StreamId = stream,
        IsEvent = true,
      }], partitionCount: 10000);
    }
    return stream;
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    return conn;
  }

  private async Task<long> _hotEventsAsync(Guid stream) {
    await using var conn = await _openAsync();
    return await conn.ExecuteScalarAsync<long>("SELECT count(*) FROM wh_event_store WHERE stream_id = @stream", new { stream });
  }

  private async Task<string?> _ledgerAsync(Guid stream) {
    await using var conn = await _openAsync();
    return await conn.ExecuteScalarAsync<string>("SELECT stream_type || '|' || state FROM wh_stream_lifecycle WHERE stream_id = @stream", new { stream });
  }
}
