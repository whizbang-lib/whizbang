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

/// <summary>Version 2 of an event named after its type.</summary>
[SchemaVersion(2, Reason = "For the store")]
public record DapperStampedProbe : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
}

/// <summary>An event that never changed.</summary>
public record DapperUnstampedProbe : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
}

/// <summary>
/// #3372: the version an event's payload was written as is stored with it and comes back on every read, and an event that
/// never changed stores nothing new.
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
[Category("Integration")]
public class DapperEventStoreContractStampTests : PostgresTestBase {
  private static readonly MessageContractStamp _second = new() { Version = 2 };
  private static readonly Type[] _types = [typeof(DapperStampedProbe), typeof(DapperUnstampedProbe)];

  [Test]
  public async Task EveryRead_BringsBackTheVersionAnEventWasWrittenAsAsync() {
    var store = _store();
    var stream = Guid.CreateVersion7();
    var stamped = await _appendAsync(store, stream, new DapperStampedProbe { StreamId = stream });
    var unstamped = await _appendAsync(store, stream, new DapperUnstampedProbe { StreamId = stream });

    var polymorphic = await _listAsync(store.ReadPolymorphicAsync(stream, fromEventId: null, _types, CancellationToken.None));
    await Assert.That(polymorphic.Select(static e => e.Contract).ToArray()).IsEquivalentTo([_second, null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    var between = await store.GetEventsBetweenPolymorphicAsync(stream, afterEventId: null, unstamped, _types);
    await Assert.That(between.Select(static e => e.Contract).ToArray()).IsEquivalentTo([_second, null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That((await _listAsync(store.ReadAsync<DapperStampedProbe>(stream, fromSequence: 0))).Single().Contract).IsEqualTo(_second);
    await Assert.That((await _listAsync(store.ReadAsync<DapperStampedProbe>(stream, fromEventId: null))).Single().Contract).IsEqualTo(_second);
    await Assert.That((await store.GetEventsBetweenAsync<DapperStampedProbe>(stream, afterEventId: null, stamped)).Single().Contract).IsEqualTo(_second);
  }

  [Test]
  public async Task TheDrainsRead_BringsItBackFromTheStoredMetadataAsync() {
    var store = _store();
    var stream = Guid.CreateVersion7();
    StreamEventData row(string metadata) => new() {
      StreamId = stream,
      EventId = Guid.CreateVersion7(),
      EventType = TypeNameFormatter.Format(typeof(DapperUnstampedProbe)),
      EventData = $$"""{ "StreamId": "{{stream}}" }""",
      Metadata = metadata,
      EventWorkId = Guid.CreateVersion7(),
    };

    var drained = store.DeserializeStreamEvents([row("""{ "Hops": [], "hops": [], "cv": { "k": "sales/order", "v": 4 } }"""), row("""{ "Hops": [], "hops": [] }""")], _types);

    await Assert.That(drained.Select(static e => e.Contract).ToArray()).IsEquivalentTo(
      [new MessageContractStamp { Key = "sales/order", Version = 4 }, null], TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  private static async Task<Guid> _appendAsync<T>(DapperPostgresEventStore store, Guid stream, T payload) where T : IEvent {
    var id = MessageId.New();
    await store.AppendAsync(stream, new MessageEnvelope<T> {
      MessageId = id,
      Payload = payload,
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
    });
    return id.Value;
  }

  private static async Task<List<T>> _listAsync<T>(IAsyncEnumerable<T> source) {
    var list = new List<T>();
    await foreach (var item in source) {
      list.Add(item);
    }
    return list;
  }

  private DapperPostgresEventStore _store() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory, options, new EventEnvelopeJsonbAdapter(options),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance), new PolicyEngine(), null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }
}
