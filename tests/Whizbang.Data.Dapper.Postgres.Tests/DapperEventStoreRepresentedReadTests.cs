// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>What this service needs of version 2 of an event whose type it doesn't have.</summary>
[RepresentsMessage("Elsewhere.DapperStoreProbe, Elsewhere.Contracts", Version = 2)]
public record DapperRepresentedProbeV2 : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
  public required string Note { get; init; }
}

/// <summary>What it needs of any other version.</summary>
[RepresentsMessage("Elsewhere.DapperStoreProbe, Elsewhere.Contracts")]
public record DapperRepresentedProbe : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
}

/// <summary>
/// #3373: the Dapper driver's reads over a stream another service wrote, as <c>EventStoreRepresentedReadTests</c> holds for
/// the EF Core driver: the first event is version 1, the second version 2.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
[Category("Integration")]
public class DapperEventStoreRepresentedReadTests : PostgresTestBase {
  private const string SENDERS_NAME = "Elsewhere.DapperStoreProbe, Elsewhere.Contracts";
  private static readonly Type[] _both = [typeof(DapperRepresentedProbeV2), typeof(DapperRepresentedProbe)];

  [Test]
  public async Task EveryPolymorphicRead_ReadsEachEventAsTheTypeThatHoldsItAsync() {
    var store = _store();
    var (stream, last) = await _seedAsync(store);

    await Assert.That(_told(await _listAsync(store.ReadPolymorphicAsync(stream, fromEventId: null, _both, CancellationToken.None))))
      .IsEqualTo("DapperRepresentedProbe 1, DapperRepresentedProbeV2 2");
    await Assert.That(_told(await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, last, _both)))
      .IsEqualTo("DapperRepresentedProbe 1, DapperRepresentedProbeV2 2");
    await Assert.That(_told(await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, last, [typeof(DapperRepresentedProbe)])))
      .IsEqualTo("DapperRepresentedProbe 1").Because("the second event belongs to the readers of version 2");
  }

  [Test]
  public async Task TypedReads_ReadOnlyWhatTheirTypeHoldsAsync() {
    var store = _store();
    var (stream, last) = await _seedAsync(store);

    await Assert.That((await _listAsync(store.ReadAsync<DapperRepresentedProbeV2>(stream, fromSequence: 0))).Select(static e => e.Payload.Note).ToArray()).IsEquivalentTo(["new"]);
    await Assert.That((await _listAsync(store.ReadAsync<DapperRepresentedProbe>(stream, fromEventId: null))).Select(static e => e.Payload.Ordinal).ToArray()).IsEquivalentTo([1]);
    await Assert.That((await store.GetEventsBetweenAsync<DapperRepresentedProbe>(stream, afterEventId: null, last)).Select(static e => e.Payload.Ordinal).ToArray()).IsEquivalentTo([1]);
  }

  [Test]
  public async Task AnEventNoTypeCanHold_FailsTheRead_AndTheDrainsReadToo_ButNoOtherRowsAsync() {
    var store = _store();
    var (stream, last) = await _seedAsync(store);
    await _rewriteAsync(last, $$"""{ "StreamId": "{{stream}}" }""");

    await Assert.That(async () => await _listAsync(store.ReadPolymorphicAsync(stream, fromEventId: null, _both, CancellationToken.None)))
      .Throws<MessageRepresentationRefusedException>();

    // With metadata, as every stored row has: this driver skips one without any, which would hide what is asked here.
    StreamEventData row(string data) => new() { StreamId = stream, EventId = Guid.CreateVersion7(), EventType = SENDERS_NAME, EventData = data, Metadata = "{}", EventWorkId = Guid.CreateVersion7() };
    var good = row($$"""{ "StreamId": "{{stream}}", "Ordinal": 1 }""");
    var refused = row("{}");
    // Left out, a refused row looks like one another local type reads. The drain reads row by row after a throw.
    await Assert.That(() => store.DeserializeStreamEvents([good, refused], _both)).Throws<MessageRepresentationRefusedException>();
    await Assert.That(_told(store.DeserializeStreamEvents([good], _both))).IsEqualTo("DapperRepresentedProbe 1");
    await Assert.That(store.DeserializeStreamEvents([refused], [typeof(HistoryProbeContracts.HandledEvent)])).IsEmpty().Because("nobody asked for it");
  }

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
    foreach (var ordinal in new[] { 1, 2 }) {
      var id = MessageId.New();
      await store.AppendAsync(stream, new MessageEnvelope<DapperRepresentedProbe> {
        MessageId = id,
        Payload = new DapperRepresentedProbe { StreamId = stream, Ordinal = ordinal },
        Hops = [],
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      });
      ids.Add(id.Value);
    }
    await _rewriteAsync(ids[0], $$"""{ "StreamId": "{{stream}}", "Ordinal": 1, "OnlyTheSenderKnows": true }""");
    await _rewriteAsync(ids[1], $$"""{ "StreamId": "{{stream}}", "Ordinal": 2, "Note": "new", "OnlyTheSenderKnows": true }""");
    return (stream, ids[1]);
  }

  // The row as it is when it came from the sender.
  private async Task _rewriteAsync(Guid id, string payload) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    var named = await conn.ExecuteAsync("UPDATE wh_event_store SET event_type = @SENDERS_NAME WHERE event_id = @id", new { SENDERS_NAME, id });
    var filled = await conn.ExecuteAsync("UPDATE wh_event_body SET event_data = @payload::jsonb WHERE event_id = @id", new { payload, id });
    await Assert.That((named, filled)).IsEqualTo((1, 1)).Because("the row must really be the sender's");
  }

  private static string _told(IEnumerable<MessageEnvelope<IEvent>> read) => string.Join(", ", read.Select(static e => e.Payload switch {
    DapperRepresentedProbeV2 v2 => $"DapperRepresentedProbeV2 {v2.Ordinal}",
    DapperRepresentedProbe any => $"DapperRepresentedProbe {any.Ordinal}",
    var other => other.GetType().ToString(),
  }));

  private static async Task<List<MessageEnvelope<T>>> _listAsync<T>(IAsyncEnumerable<MessageEnvelope<T>> read) {
    var list = new List<MessageEnvelope<T>>();
    await foreach (var envelope in read) {
      list.Add(envelope);
    }
    return list;
  }
}
