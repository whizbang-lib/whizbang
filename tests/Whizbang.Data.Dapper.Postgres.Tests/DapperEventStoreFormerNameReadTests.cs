// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Core.Data;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>An event whose type was renamed after some of its events were stored.</summary>
public record DapperFormerNameProbeEvent : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
}

/// <summary>Another event of the same stream, whose body has none of <see cref="DapperFormerNameProbeEvent"/>'s own members.</summary>
public record DapperFormerNameProbeEventNeighbor : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Note { get; init; }
}

/// <summary>
/// The Dapper driver's polymorphic reads over a stream whose first event is stored under its type's former name, as
/// <c>EventStoreFormerNameReadTests</c> holds for the EF Core driver (scenario E5 of the message versioning plan).
/// </summary>
[Category("Integration")]
public class DapperEventStoreFormerNameReadTests : PostgresTestBase {
  private const string FORMER = "Legacy.Contracts.DapperFormerNameProbeEvent, Legacy.Contracts";
  private static readonly Type[] _asked = [typeof(DapperFormerNameProbeEvent)];
  private static readonly int[] _both = [1, 2];

  [Before(Class)]
  public static void RegisterTheFormerName() =>
    JsonContextRegistry.RegisterTypeName(
      FORMER, typeof(DapperFormerNameProbeEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);

  private DapperPostgresEventStore _store() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory, options, new EventEnvelopeJsonbAdapter(options),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance), new PolicyEngine(), null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }

  private async Task<(Guid Stream, Guid Last)> _seedAsync(DapperPostgresEventStore store) {
    var stream = Guid.CreateVersion7();
    var ids = new List<Guid>();
    foreach (var ordinal in _both) {
      var id = MessageId.New();
      await store.AppendAsync(stream, new MessageEnvelope<DapperFormerNameProbeEvent> {
        MessageId = id,
        Payload = new DapperFormerNameProbeEvent { StreamId = stream, Ordinal = ordinal },
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      });
      ids.Add(id.Value);
    }
    await using var conn = new NpgsqlConnection(ConnectionString);
    var renamed = await conn.ExecuteAsync(
      "UPDATE wh_event_store SET event_type = @FORMER WHERE event_id = @id", new { FORMER, id = ids[0] });
    await Assert.That(renamed).IsEqualTo(1).Because("the row must really carry the former name");
    return (stream, ids[1]);
  }

  private static int[] _ordinals(IEnumerable<MessageEnvelope<IEvent>> read) =>
    [.. read.Select(e => ((DapperFormerNameProbeEvent)e.Payload).Ordinal)];

  [Test]
  public async Task ReadPolymorphicAsync_ReadsAnEventStoredUnderAFormerNameAsync() {
    var store = _store();
    var (stream, _) = await _seedAsync(store);

    var read = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in store.ReadPolymorphicAsync(stream, fromEventId: null, _asked, CancellationToken.None)) {
      read.Add(envelope);
    }

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_ReadsAnEventStoredUnderAFormerNameAsync() {
    var store = _store();
    var (stream, last) = await _seedAsync(store);

    var read = await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, last, _asked);

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task DeserializeStreamEvents_ReadsAnEventStoredUnderAFormerNameAsync() {
    var store = _store();
    var stream = Guid.CreateVersion7();
    var body = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(DapperFormerNameProbeEvent));

    var read = store.DeserializeStreamEvents([.. new[] { FORMER, TypeNameFormatter.Format(typeof(DapperFormerNameProbeEvent)) }
      .Select((name, i) => new StreamEventData {
        StreamId = stream,
        EventId = Guid.CreateVersion7(),
        EventType = name,
        EventData = JsonSerializer.Serialize(new DapperFormerNameProbeEvent { StreamId = stream, Ordinal = i + 1 }, body),
        Metadata = "{}",   // a row with none is skipped as unreadable, whatever its name
        EventWorkId = Guid.CreateVersion7(),
      })], _asked);

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  // A stream of three: the asked type under its former name, another type, and the asked type under its current name.
  private async Task<(Guid Stream, Guid Last)> _seedMixedAsync(DapperPostgresEventStore store) {
    var stream = Guid.CreateVersion7();
    var old = await _appendAsync(store, stream, new DapperFormerNameProbeEvent { StreamId = stream, Ordinal = 1 });
    await _appendAsync(store, stream, new DapperFormerNameProbeEventNeighbor { StreamId = stream, Note = "not asked for" });
    var last = await _appendAsync(store, stream, new DapperFormerNameProbeEvent { StreamId = stream, Ordinal = 2 });
    await using var conn = new NpgsqlConnection(ConnectionString);
    var renamed = await conn.ExecuteAsync(
      "UPDATE wh_event_store SET event_type = @FORMER WHERE event_id = @old", new { FORMER, old });
    await Assert.That(renamed).IsEqualTo(1).Because("the row must really carry the former name");
    return (stream, last);
  }

  private static async Task<Guid> _appendAsync<TEvent>(DapperPostgresEventStore store, Guid stream, TEvent payload)
      where TEvent : notnull {
    var id = MessageId.New();
    await store.AppendAsync(stream, new MessageEnvelope<TEvent> {
      MessageId = id,
      Payload = payload,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });
    return id.Value;
  }

  private static int[] _typedOrdinals(IEnumerable<MessageEnvelope<DapperFormerNameProbeEvent>> read) => [.. read.Select(e => e.Payload.Ordinal)];

  private static async Task<List<MessageEnvelope<DapperFormerNameProbeEvent>>> _listAsync(IAsyncEnumerable<MessageEnvelope<DapperFormerNameProbeEvent>> read) {
    var list = new List<MessageEnvelope<DapperFormerNameProbeEvent>>();
    await foreach (var envelope in read) {
      list.Add(envelope);
    }
    return list;
  }

  [Test]
  public async Task ReadAsync_BySequence_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    var store = _store();
    var (stream, _) = await _seedMixedAsync(store);

    var read = await _listAsync(store.ReadAsync<DapperFormerNameProbeEvent>(stream, fromSequence: 0));

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task ReadAsync_ByEventId_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    var store = _store();
    var (stream, _) = await _seedMixedAsync(store);

    var read = await _listAsync(store.ReadAsync<DapperFormerNameProbeEvent>(stream, fromEventId: null));

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task GetEventsBetweenAsync_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    var store = _store();
    var (stream, last) = await _seedMixedAsync(store);

    var read = await store.GetEventsBetweenAsync<DapperFormerNameProbeEvent>(stream, afterEventId: null, last);

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }
}
