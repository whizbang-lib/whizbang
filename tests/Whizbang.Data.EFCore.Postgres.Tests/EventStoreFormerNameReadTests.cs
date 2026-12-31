// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>An event whose type was renamed after some of its events were stored.</summary>
public record FormerNameProbeEvent : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required int Ordinal { get; init; }
}

/// <summary>Another event of the same stream, whose body has none of <see cref="FormerNameProbeEvent"/>'s own members.</summary>
public record FormerNameProbeEventNeighbor : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Note { get; init; }
}

/// <summary>
/// Every polymorphic read of the event store, over a stream whose first event is stored under its type's former name and
/// whose second is stored under the current one (scenario E5 of the message versioning plan). A read that skips the first
/// looks the same to its caller as a stream that never had it, so the read model silently loses that history.
/// </summary>
[Category("Integration")]
[Category("Shard5")]
public class EventStoreFormerNameReadTests : EFCoreTestBase {
  private const string FORMER = "Legacy.Contracts.FormerNameProbeEvent, Legacy.Contracts";
  private static readonly Type[] _asked = [typeof(FormerNameProbeEvent)];
  private static readonly int[] _both = [1, 2];

  [Before(Class)]
  public static void RegisterTheFormerName() =>
    JsonContextRegistry.RegisterTypeName(
      FORMER, typeof(FormerNameProbeEvent), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);

  private static async Task<Guid> _appendAsync(EFCoreEventStore<WorkCoordinationDbContext> store, Guid streamId, int ordinal) {
    var id = MessageId.New();
    await store.AppendAsync(streamId, new MessageEnvelope<FormerNameProbeEvent> {
      MessageId = id,
      Payload = new FormerNameProbeEvent { StreamId = streamId, Ordinal = ordinal },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });
    return id.Value;
  }

  private static async Task<(Guid Stream, Guid Last)> _seedAsync(
      WorkCoordinationDbContext context, EFCoreEventStore<WorkCoordinationDbContext> store) {
    var stream = Guid.CreateVersion7();
    var old = await _appendAsync(store, stream, 1);
    var last = await _appendAsync(store, stream, 2);
    var renamed = await context.Database.ExecuteSqlRawAsync(
      "UPDATE wh_event_store SET event_type = {0} WHERE event_id = {1}", FORMER, old);
    await Assert.That(renamed).IsEqualTo(1).Because("the row must really carry the former name");
    return (stream, last);
  }

  private static int[] _ordinals(IEnumerable<MessageEnvelope<IEvent>> read) =>
    [.. read.Select(e => ((FormerNameProbeEvent)e.Payload).Ordinal)];

  [Test]
  public async Task ReadPolymorphicAsync_ReadsAnEventStoredUnderAFormerNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedAsync(context, store);

    var read = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in store.ReadPolymorphicAsync(stream, fromEventId: null, _asked, CancellationToken.None)) {
      read.Add(envelope);
    }

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task GetEventsBetweenPolymorphicAsync_ReadsAnEventStoredUnderAFormerNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, last) = await _seedAsync(context, store);

    var read = await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, last, _asked);

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task DeserializeStreamEvents_ReadsAnEventStoredUnderAFormerNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedAsync(context, store);
    var rows = await context.Set<EventStoreRecord>().AsNoTracking()
      .Where(e => e.StreamId == stream).OrderBy(e => e.Version).ToListAsync();

    // The drain's query joins each row to its body, which is stored apart from it; this gives the read the same input.
    var body = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(FormerNameProbeEvent));
    var read = store.DeserializeStreamEvents([.. rows.Select((r, i) => new StreamEventData {
      StreamId = r.StreamId,
      EventId = r.Id,
      EventType = r.EventType,
      EventData = JsonSerializer.Serialize(new FormerNameProbeEvent { StreamId = stream, Ordinal = i + 1 }, body),
      EventWorkId = Guid.CreateVersion7(),
    })], _asked);

    await Assert.That(_ordinals(read)).IsEquivalentTo(_both);
  }

  // A stream of three: the asked type under its former name, another type, and the asked type under its current name.
  private static async Task<(Guid Stream, Guid Last)> _seedMixedAsync(
      WorkCoordinationDbContext context, EFCoreEventStore<WorkCoordinationDbContext> store) {
    var stream = Guid.CreateVersion7();
    var old = await _appendAsync(store, stream, 1);
    await store.AppendAsync(stream, new MessageEnvelope<FormerNameProbeEventNeighbor> {
      MessageId = MessageId.New(),
      Payload = new FormerNameProbeEventNeighbor { StreamId = stream, Note = "not asked for" },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });
    var last = await _appendAsync(store, stream, 2);
    var renamed = await context.Database.ExecuteSqlRawAsync(
      "UPDATE wh_event_store SET event_type = {0} WHERE event_id = {1}", FORMER, old);
    await Assert.That(renamed).IsEqualTo(1).Because("the row must really carry the former name");
    return (stream, last);
  }

  private static int[] _typedOrdinals(IEnumerable<MessageEnvelope<FormerNameProbeEvent>> read) => [.. read.Select(e => e.Payload.Ordinal)];

  private static async Task<List<MessageEnvelope<FormerNameProbeEvent>>> _listAsync(IAsyncEnumerable<MessageEnvelope<FormerNameProbeEvent>> read) {
    var list = new List<MessageEnvelope<FormerNameProbeEvent>>();
    await foreach (var envelope in read) {
      list.Add(envelope);
    }
    return list;
  }

  [Test]
  public async Task ReadAsync_BySequence_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedMixedAsync(context, store);

    var read = await _listAsync(store.ReadAsync<FormerNameProbeEvent>(stream, fromSequence: 0));

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task ReadAsync_ByEventId_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, _) = await _seedMixedAsync(context, store);

    var read = await _listAsync(store.ReadAsync<FormerNameProbeEvent>(stream, fromEventId: null));

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }

  [Test]
  public async Task GetEventsBetweenAsync_ReadsOnlyTheAskedType_UnderEitherNameAsync() {
    await using var context = CreateDbContext();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context);
    var (stream, last) = await _seedMixedAsync(context, store);

    var read = await store.GetEventsBetweenAsync<FormerNameProbeEvent>(stream, afterEventId: null, last);

    await Assert.That(_typedOrdinals(read)).IsEquivalentTo(_both);
  }
}
