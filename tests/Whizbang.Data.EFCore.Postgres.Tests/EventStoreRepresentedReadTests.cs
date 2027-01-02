// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>What this service needs of version 2 of an event whose type it doesn't have.</summary>
[RepresentsMessage("Elsewhere.StoreProbe, Elsewhere.Contracts", Version = 2)]
public record RepresentedProbeV2 : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
  public required string Note { get; init; }
}

/// <summary>What it needs of any other version.</summary>
[RepresentsMessage("Elsewhere.StoreProbe, Elsewhere.Contracts")]
public record RepresentedProbe : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
}

/// <summary>
/// #3373: every read of the event store, over a stream another service wrote: this service has two types of its own that
/// represent the event. The first event is version 1, the second version 2, and a third is one neither type can hold.
/// </summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
[Category("Integration")]
[Category("Shard5")]
public class EventStoreRepresentedReadTests : EFCoreTestBase {
  private const string SENDERS_NAME = "Elsewhere.StoreProbe, Elsewhere.Contracts";
  private static readonly Type[] _both = [typeof(RepresentedProbeV2), typeof(RepresentedProbe)];
  private static readonly Type[] _onlyOld = [typeof(RepresentedProbe)];

  [Test]
  public async Task EveryPolymorphicRead_ReadsEachEventAsTheTypeThatHoldsItAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, last) = await _seedAsync(context, store);

    await Assert.That(await _polymorphicAsync(store, stream, _both)).IsEqualTo("RepresentedProbe 1, RepresentedProbeV2 2");
    await Assert.That(await _polymorphicAsync(store, stream, _onlyOld)).IsEqualTo("RepresentedProbe 1").Because("the second event belongs to the readers of version 2");
    await Assert.That(_told(await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, last, _both))).IsEqualTo("RepresentedProbe 1, RepresentedProbeV2 2");
    var many = await store.ReadPolymorphicManyAsync([(stream, null)], _both);
    await Assert.That(_told(many![stream])).IsEqualTo("RepresentedProbe 1, RepresentedProbeV2 2");
  }

  [Test]
  public async Task TheStoredRow_KeepsTheSendersNameAndEveryFieldAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedAsync(context, store);
    await _polymorphicAsync(store, stream, _both);

    var names = await context.Set<EventStoreRecord>().AsNoTracking().Where(e => e.StreamId == stream).Select(e => e.EventType).Distinct().ToListAsync();

    await Assert.That(names.ToArray()).IsEquivalentTo([SENDERS_NAME]);
  }

  [Test]
  public async Task TypedReads_ReadOnlyWhatTheirTypeHoldsAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, last) = await _seedAsync(context, store);

    await Assert.That((await _listAsync(store.ReadAsync<RepresentedProbeV2>(stream, fromSequence: 0))).Select(static e => e.Payload.Note).ToArray()).IsEquivalentTo(["new"]);
    await Assert.That((await _listAsync(store.ReadAsync<RepresentedProbe>(stream, fromEventId: null))).Select(static e => e.Payload.Ordinal).ToArray()).IsEquivalentTo([1]);
    await Assert.That((await store.GetEventsBetweenAsync<RepresentedProbe>(stream, afterEventId: null, last)).Select(static e => e.Payload.Ordinal).ToArray()).IsEquivalentTo([1]);
  }

  [Test]
  public async Task AnEventNoTypeCanHold_FailsTheRead_AndTheDrainsReadToo_ButNoOtherRowsAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedAsync(context, store);
    var unreadable = await _appendAsync(store, stream, 3);
    await _rewriteAsync(context, unreadable, $$"""{ "StreamId": "{{stream}}" }""");

    await Assert.That(async () => await _polymorphicAsync(store, stream, _both)).Throws<MessageRepresentationRefusedException>();

    StreamEventData row(string data) => new() { StreamId = stream, EventId = Guid.CreateVersion7(), EventType = SENDERS_NAME, EventData = data, EventWorkId = Guid.CreateVersion7() };
    var good = row($$"""{ "StreamId": "{{stream}}", "Ordinal": 1 }""");
    var refused = row("{}");
    // Left out, a refused row looks like one another local type reads. The drain reads row by row after a throw.
    await Assert.That(() => store.DeserializeStreamEvents([good, refused], _both)).Throws<MessageRepresentationRefusedException>();
    await Assert.That(_told(store.DeserializeStreamEvents([good], _both))).IsEqualTo("RepresentedProbe 1");
    await Assert.That(store.DeserializeStreamEvents([refused], [typeof(HistoryProbeContracts.HandledEvent)])).IsEmpty().Because("nobody asked for it");
  }

  private static async Task<(Guid Stream, Guid Last)> _seedAsync(WorkCoordinationDbContext context, EFCoreEventStore<WorkCoordinationDbContext> store) {
    var stream = Guid.CreateVersion7();
    var first = await _appendAsync(store, stream, 1);
    var second = await _appendAsync(store, stream, 2);
    await _rewriteAsync(context, first, $$"""{ "StreamId": "{{stream}}", "Ordinal": 1, "OnlyTheSenderKnows": true }""");
    await _rewriteAsync(context, second, $$"""{ "StreamId": "{{stream}}", "Ordinal": 2, "Note": "new", "OnlyTheSenderKnows": true }""");
    return (stream, second);
  }

  private static async Task<Guid> _appendAsync(EFCoreEventStore<WorkCoordinationDbContext> store, Guid streamId, int ordinal) {
    var id = MessageId.New();
    await store.AppendAsync(streamId, new MessageEnvelope<RepresentedProbe> {
      MessageId = id,
      Payload = new RepresentedProbe { StreamId = streamId, Ordinal = ordinal },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });
    return id.Value;
  }

  // The row as it is when it came from the sender.
  private static async Task _rewriteAsync(WorkCoordinationDbContext context, Guid eventId, string payload) {
    var named = await context.Database.ExecuteSqlRawAsync("UPDATE wh_event_store SET event_type = {0} WHERE event_id = {1}", SENDERS_NAME, eventId);
    var filled = await context.Database.ExecuteSqlRawAsync("UPDATE wh_event_body SET event_data = {0}::jsonb WHERE event_id = {1}", payload, eventId);
    await Assert.That((named, filled)).IsEqualTo((1, 1)).Because("the row must really be the sender's");
  }

  private static async Task<string> _polymorphicAsync(EFCoreEventStore<WorkCoordinationDbContext> store, Guid stream, Type[] asked) =>
    _told(await _listAsync(store.ReadPolymorphicAsync(stream, fromEventId: null, asked, CancellationToken.None)));

  private static string _told(IEnumerable<MessageEnvelope<IEvent>> read) => string.Join(", ", read.Select(static e => e.Payload switch {
    RepresentedProbeV2 v2 => $"RepresentedProbeV2 {v2.Ordinal}",
    RepresentedProbe any => $"RepresentedProbe {any.Ordinal}",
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
