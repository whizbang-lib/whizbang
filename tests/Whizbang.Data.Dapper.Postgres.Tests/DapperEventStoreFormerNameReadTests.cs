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
}
