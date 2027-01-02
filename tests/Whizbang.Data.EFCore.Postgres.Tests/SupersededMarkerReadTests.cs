// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>A superseding event whose older copies keep their envelope: the value of a key, replaced as a whole.</summary>
[Superseding(Layout = SupersedeLayout.EnvelopeOnly)]
public sealed record MarkerProbeValueSet : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid SubjectId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public string Name { get; init; } = "";

  /// <summary>The whole value for the key, which differs from copy to copy.</summary>
  public int Revision { get; init; }
}

/// <summary>The first type of a superseding group: an older copy of it is superseded by a copy of the other type.</summary>
[Superseding(Group = "marker-probe-profile", Layout = SupersedeLayout.EnvelopeOnly)]
public sealed record MarkerProbeProfileCreated : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid SubjectId { get; init; }

  /// <summary>The whole value.</summary>
  public int Revision { get; init; }
}

/// <summary>The second type of the group.</summary>
[Superseding(Group = "marker-probe-profile", Layout = SupersedeLayout.EnvelopeOnly)]
public sealed record MarkerProbeProfileReplaced : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public Guid SubjectId { get; init; }

  /// <summary>The whole value.</summary>
  public int Revision { get; init; }
}

/// <summary>
/// Every read resolves an event's body through the one resolver (#2435). An event that gave up its body to a newer copy
/// of its key keeps its place in the stream: it is read as the newest copy of its key that is stored whole, at its own
/// position, id, version and metadata, with the marker context set, or passed over when its type skips markers. The
/// stream has no hole, a replay gives the model the live run gave, and an event with its own body is read as before.
/// </summary>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/EventBodyLocatorSql.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public partial class SupersededMarkerReadTests : EFCoreTestBase {
  private static readonly string _valueType = TypeNameFormatter.Format(typeof(MarkerProbeValueSet));
  private static readonly string _createdType = TypeNameFormatter.Format(typeof(MarkerProbeProfileCreated));
  private static readonly string _replacedType = TypeNameFormatter.Format(typeof(MarkerProbeProfileReplaced));
  private static readonly Type[] _valueTypes = [typeof(MarkerProbeValueSet)];

  [Test]
  public async Task Read_AMarker_ReplaysTheNewerBodyAtItsOwnPosition_WithTheMarkerContextSetAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    var hopsBefore = (await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0)))[0].Hops.Count;
    await _convertAsync(context, _valueType, expected: 1);

    var read = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));

    await Assert.That(read.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [older.MessageId.Value, other.MessageId.Value, newer.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the superseded event keeps its place: the stream is read whole, in its order");
    await Assert.That(read.Select(e => e.LocalStreamVersion)).IsEquivalentTo(new long?[] { 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("no version is missing");
    await Assert.That(read[0].Payload.Revision).IsEqualTo(2).Because("a marker replays as the event it points at: the newer value");
    await Assert.That(read[0].BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer.MessageId.Value, _valueType))
      .Because("the marker context says the body is another event's, and names it");
    await Assert.That(read[0].Hops.Count).IsEqualTo(hopsBefore).Because("the envelope is the marker's own");
    await Assert.That(read[1].BodyMarker).IsNull();
    await Assert.That(read[1].Payload.Revision).IsEqualTo(10);
    await Assert.That(read[2].BodyMarker).IsNull().Because("the newest copy is read with its own body");
    await Assert.That(read[2].Payload.Revision).IsEqualTo(2);
  }

  [Test]
  public async Task EveryRead_ResolvesAMarkerTheSameWayAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    Guid[] expected = [older.MessageId.Value, other.MessageId.Value, newer.MessageId.Value];

    var bySequence = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));
    var byEventId = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, (Guid?)null));
    var polymorphic = await _listAsync(store.ReadPolymorphicAsync(stream, null, _valueTypes));
    var many = (await store.ReadPolymorphicManyAsync([(stream, (Guid?)null)], _valueTypes))![stream];
    var manyAfter = (await store.ReadPolymorphicManyAsync([(stream, (Guid?)older.MessageId.Value)], _valueTypes))![stream];
    var between = await store.GetEventsBetweenAsync<MarkerProbeValueSet>(stream, null, Guid.Empty);
    var betweenPolymorphic = await store.GetEventsBetweenPolymorphicAsync(stream, null, Guid.Empty, _valueTypes);

    foreach (var (name, ids, revision, marker) in new (string, IEnumerable<Guid>, int, EventBodyMarker?)[] {
      ("ReadAsync by sequence", bySequence.Select(e => e.MessageId.Value), bySequence[0].Payload.Revision, bySequence[0].BodyMarker),
      ("ReadAsync by event id", byEventId.Select(e => e.MessageId.Value), byEventId[0].Payload.Revision, byEventId[0].BodyMarker),
      ("ReadPolymorphicAsync", polymorphic.Select(e => e.MessageId.Value), ((MarkerProbeValueSet)polymorphic[0].Payload).Revision, polymorphic[0].BodyMarker),
      ("ReadPolymorphicManyAsync", many.Select(e => e.MessageId.Value), ((MarkerProbeValueSet)many[0].Payload).Revision, many[0].BodyMarker),
      ("GetEventsBetweenAsync", between.Select(e => e.MessageId.Value), between[0].Payload.Revision, between[0].BodyMarker),
      ("GetEventsBetweenPolymorphicAsync", betweenPolymorphic.Select(e => e.MessageId.Value),
        ((MarkerProbeValueSet)betweenPolymorphic[0].Payload).Revision, betweenPolymorphic[0].BodyMarker),
    }) {
      await Assert.That(ids).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching).Because(name);
      await Assert.That(revision).IsEqualTo(2).Because(name);
      await Assert.That(marker?.SourceEventId).IsEqualTo(newer.MessageId.Value).Because(name);
    }
    await Assert.That(manyAfter.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [other.MessageId.Value, newer.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a marker is an anchor like any event: the read after it starts at the next version");
  }

  /// <summary>An "as of" read between the two copies returns the marker, not a hole.</summary>
  [Test]
  public async Task AnAsOfRead_BetweenTheTwoCopies_ReturnsTheMarker_NotAHoleAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, _) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);

    var asOf = await store.GetEventsBetweenPolymorphicAsync(stream, null, other.MessageId.Value, _valueTypes);

    await Assert.That(asOf.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [older.MessageId.Value, other.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the history up to the point holds every event stored up to it");
    await Assert.That(asOf[0].BodyMarker).IsNotNull().Because("and says which of them is read as a later value");
    await Assert.That(asOf[0].LocalStreamVersion).IsEqualTo(1L);
  }

  /// <summary>A replay gives the same model as the live run: the newest value of each key, whatever was converted.</summary>
  [Test]
  public async Task AReplay_AfterAConversion_GivesTheModelTheLiveRunGaveAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    foreach (var (name, revision) in new[] { ("a", 1), ("b", 10), ("a", 2), ("c", 20), ("b", 11), ("a", 3) }) {
      await store.AppendAsync(stream, _envelope(new MarkerProbeValueSet { SubjectId = stream, Name = name, Revision = revision }));
    }
    var live = _fold(await _listAsync(store.ReadPolymorphicAsync(stream, null, _valueTypes)));
    await _convertAsync(context, _valueType, expected: 3);

    var replayed = await _listAsync(store.ReadPolymorphicAsync(stream, null, _valueTypes));

    await Assert.That(replayed.Count).IsEqualTo(6).Because("every event is still read, at its position");
    await Assert.That(replayed.Count(e => e.BodyMarker is not null)).IsEqualTo(3);
    await Assert.That(_fold(replayed)).IsEquivalentTo(live).Because("a superseding type is latest-wins, so the newer value applied early folds to the same model");
    await Assert.That(replayed.Where(e => e.BodyMarker is not null).Select(e => ((MarkerProbeValueSet)e.Payload).Revision))
      .IsEquivalentTo([3, 11, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each marker reads as the newest copy of its own key, however many copies were converted before it");
  }

  [Test]
  public async Task AMarkerInAGroup_IsReadAsTheNewerCopysType_WhichAPolymorphicReadMatchesAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var created = _envelope(new MarkerProbeProfileCreated { SubjectId = stream, Revision = 1 });
    var replaced = _envelope(new MarkerProbeProfileReplaced { SubjectId = stream, Revision = 2 });
    await store.AppendAsync(stream, created);
    await store.AppendAsync(stream, replaced);
    await _convertAsync(context, _createdType, expected: 1);

    var read = await _listAsync(store.ReadPolymorphicAsync(stream, null, [typeof(MarkerProbeProfileReplaced)]));

    await Assert.That(read.Select(e => e.MessageId.Value)).IsEquivalentTo(
      [created.MessageId.Value, replaced.MessageId.Value], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the marker replays as the event it points at, so a reader of the newer type receives it at the older position");
    await Assert.That(read[0].Payload).IsTypeOf<MarkerProbeProfileReplaced>();
    await Assert.That(read[0].BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, replaced.MessageId.Value, _replacedType));
  }

  [Test]
  public async Task AMarkerWhoseTypeSkips_IsPassedOverByEveryReadAsync() {
    await using var context = CreateDbContext();
    var stream = (Guid)TrackedGuid.New();
    var (_, other, newer) = await _appendKeyReplacedOnceAsync(_store(context), stream);
    await _convertAsync(context, _valueType, expected: 1);
    var options = new SupersedingLayoutOptions();
    options.Types[TypeNameFormatter.FormatClrTypeName(typeof(MarkerProbeValueSet))] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };
    var skipping = _store(context, SupersedeLayouts.Resolve(options, _valueTypes, SupersedingEvents.DeclaredLayoutOf));
    Guid[] expected = [other.MessageId.Value, newer.MessageId.Value];

    var typed = await _listAsync(skipping.ReadAsync<MarkerProbeValueSet>(stream, 0));
    var polymorphic = await _listAsync(skipping.ReadPolymorphicAsync(stream, null, _valueTypes));
    var between = await skipping.GetEventsBetweenPolymorphicAsync(stream, null, Guid.Empty, _valueTypes);

    await Assert.That(typed.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(polymorphic.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(between.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(typed.TrueForAll(e => e.BodyMarker is null)).IsTrue();
  }

  [Test]
  public async Task AMarkerWithNoCopyOfItsKeyStoredWhole_IsPassedOver_AndNamedInTheLogAsync() {
    await using var context = CreateDbContext();
    var logs = new ListLogger();
    var store = new EFCoreEventStore<WorkCoordinationDbContext>(context, JsonContextRegistry.CreateCombinedOptions(), logs);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var conn = await _openAsync(context);
    // As a cut that removed the newest copy and left the marker.
    await _executeAsync(conn, "DELETE FROM wh_event_body WHERE event_id = @e", ("e", newer.MessageId.Value));
    await _executeAsync(conn, "DELETE FROM wh_event_store WHERE event_id = @e", ("e", newer.MessageId.Value));

    var read = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));

    await Assert.That(read.Select(e => e.MessageId.Value)).IsEquivalentTo([other.MessageId.Value])
      .Because("a marker with nothing to read is passed over, as a reaped body is");
    var warning = logs.Entries.Single(e => e.Level == LogLevel.Warning).Message;
    await Assert.That(warning).Contains(older.MessageId.Value.ToString())
      .Because("the read never passes over a stored event silently");
  }

  [Test]
  public async Task ALocatorOfAKindThisReleaseDoesNotKnow_StopsTheRead_NeverReadsAsInlineAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, _, _) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    // As a later release writes a kind of its own.
    await _executeAsync(await _openAsync(context), "UPDATE wh_event_body SET locator_kind = 2 WHERE event_id = @e", ("e", older.MessageId.Value));

    var thrown = await Assert.That(async () => await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0)))
      .Throws<UnknownEventBodyLocatorException>();

    await Assert.That(thrown!.EventId).IsEqualTo(older.MessageId.Value);
    await Assert.That(thrown.LocatorKind).IsEqualTo((short)2);
  }

  [Test]
  public async Task AStreamWithNoLocator_IsReadWithOneStatementAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(store, stream);
    var conn = await _openAsync(context);
    await _executeAsync(conn, "CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
    var before = await _scalarAsync(conn, LOCATOR_STATEMENTS);

    var read = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));
    var afterInline = await _scalarAsync(conn, LOCATOR_STATEMENTS);
    await _convertAsync(context, _valueType, expected: 1);
    _ = await _listAsync(store.ReadAsync<MarkerProbeValueSet>(stream, 0));
    var afterMarker = await _scalarAsync(conn, LOCATOR_STATEMENTS);

    await Assert.That(read.Count).IsEqualTo(3);
    await Assert.That(afterInline - before).IsEqualTo(0L)
      .Because("an inline body pays nothing: the locator statement runs only for a read that met a body not stored inline");
    await Assert.That(afterMarker - afterInline).IsEqualTo(1L)
      .Because("the control: the same read over a stream that holds a marker runs it, once for the whole read");
  }

  // The locator statement's calls in this database, as pg_stat_statements keeps them.
  private const string LOCATOR_STATEMENTS = """
    SELECT COALESCE(SUM(s.calls), 0)::bigint
    FROM pg_stat_statements s
    WHERE s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
      AND s.query LIKE '%WITH asked AS (%' AND s.query NOT LIKE '%pg_stat_statements%'
    """;

  [Test]
  public async Task TheLocatorRead_AnswersForEveryIdAsked_AndRunsNothingForAnEmptyAskAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var conn = await _openAsync(context);
    var gone = (Guid)TrackedGuid.New();
    var logs = new ListLogger();
    Guid[] asked = [older.MessageId.Value, other.MessageId.Value, gone];

    Dictionary<Guid, Whizbang.Data.Postgres.LocatedEventBody> located;
    await using (var command = conn.CreateCommand()) {
      located = await Whizbang.Data.Postgres.EventBodyLocatorSql.ResolveAsync(command, string.Empty, asked, null, logs, CancellationToken.None);
    }
    await using var unused = conn.CreateCommand();
    var nothing = await Whizbang.Data.Postgres.EventBodyLocatorSql.FetchAsync(unused, string.Empty, [], CancellationToken.None);

    await Assert.That(located.Keys).IsEquivalentTo(asked).Because("every id asked for has an answer, so no caller has to ask whether one is missing");
    await Assert.That(located[older.MessageId.Value].Body.Resolution).IsEqualTo(EventBodyResolution.Marker);
    await Assert.That(located[older.MessageId.Value].Stored.SourceEventId).IsEqualTo(newer.MessageId.Value);
    await Assert.That(located[older.MessageId.Value].Stored.LocatorKind).IsEqualTo((short)EventBodyLocatorKind.Superseded);
    await Assert.That(located[other.MessageId.Value].Body.Resolution).IsEqualTo(EventBodyResolution.Inline)
      .Because("an event stored whole is answered with its own body");
    await Assert.That(located[gone].Body.Resolution).IsEqualTo(EventBodyResolution.Unresolvable)
      .Because("an event the store no longer holds has no body to read");
    await Assert.That(logs.Entries).IsEmpty().Because("only a marker with nothing to read is named in the log");
    await Assert.That(nothing).IsEmpty();
    await Assert.That(unused.CommandText).IsEqualTo(string.Empty).Because("an empty ask runs no statement");
    await Assert.That(async () => await Whizbang.Data.Postgres.EventBodyLocatorSql.FetchAsync(null!, string.Empty, asked, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await Whizbang.Data.Postgres.EventBodyLocatorSql.FetchAsync(unused, string.Empty, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
    await Assert.That(async () => await Whizbang.Data.Postgres.EventBodyLocatorSql.ResolveAsync(unused, string.Empty, asked, null, null!, CancellationToken.None))
      .Throws<ArgumentNullException>();
  }

  // ===== The drain, the read by id and the redelivery selection =====

  [Test]
  public async Task TheDrainFetch_ReadsAMarkerAsTheNewerBody_WithTheMarkerContext_AndPassesOverOneItsTypeSkipsAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, _, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var conn = await _openAsync(context);
    var instanceId = (Guid)TrackedGuid.New();
    await _registerInstanceAsync(conn, instanceId);
    var workId = await _leaseWorkRowAsync(conn, instanceId, stream, older.MessageId.Value);
    var options = new SupersedingLayoutOptions();
    options.Types[TypeNameFormatter.FormatClrTypeName(typeof(MarkerProbeValueSet))] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };
    var skip = SupersedeLayouts.Resolve(options, _valueTypes, SupersedingEvents.DeclaredLayoutOf);

    var delivered = (await _coordinator(context, null).GetStreamEventsAsync(instanceId, [stream])).Single();
    var skipped = (await _coordinator(context, skip).GetStreamEventsAsync(instanceId, [stream])).Single();

    await Assert.That(delivered.EventWorkId).IsEqualTo(workId);
    await Assert.That(delivered.EventId).IsEqualTo(older.MessageId.Value).Because("the row is the marker's own: its event, its work row, its version");
    await Assert.That(delivered.UnreadableReason).IsNull();
    await Assert.That(delivered.BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer.MessageId.Value, _valueType));
    var envelope = store.DeserializeStreamEvents([delivered], _valueTypes).Single();
    await Assert.That(((MarkerProbeValueSet)envelope.Payload).Revision).IsEqualTo(2);
    await Assert.That(envelope.BodyMarker).IsEqualTo(delivered.BodyMarker).Because("the drain carries the marker context onto the envelope");
    await Assert.That(envelope.MessageId.Value).IsEqualTo(older.MessageId.Value);
    await Assert.That(skipped.UnreadableReason).IsEqualTo(StreamEventData.MARKER_PASSED_OVER)
      .Because("a marker its type skips is named as passed over, which the worker completes without applying");
    await Assert.That(skipped.BodyMarker).IsNull();
  }

  [Test]
  public async Task TheReadByEventId_ReturnsAMarkerResolved_AndLeavesOutOneItPassesOverAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (older, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);
    var options = new SupersedingLayoutOptions();
    options.Types[TypeNameFormatter.FormatClrTypeName(typeof(MarkerProbeValueSet))] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };
    var skip = SupersedeLayouts.Resolve(options, _valueTypes, SupersedingEvents.DeclaredLayoutOf);
    Guid[] ids = [older.MessageId.Value, other.MessageId.Value];

    var delivered = await _coordinator(context, null).FetchEventsByIdsAsync(ids);
    var skipped = await _coordinator(context, skip).FetchEventsByIdsAsync(ids);

    await Assert.That(delivered.Select(r => r.EventId)).IsEquivalentTo(ids);
    await Assert.That(delivered.Single(r => r.EventId == older.MessageId.Value).BodyMarker?.SourceEventId).IsEqualTo(newer.MessageId.Value);
    await Assert.That(delivered.Single(r => r.EventId == other.MessageId.Value).BodyMarker).IsNull();
    await Assert.That(skipped.Select(r => r.EventId)).IsEquivalentTo([other.MessageId.Value]);
  }

  [Test]
  public async Task Redelivery_LeavesOutAMarker_AndSendsTheNewestCopyOfItsKeyWholeAsync() {
    await using var context = CreateDbContext();
    var store = _store(context);
    var stream = (Guid)TrackedGuid.New();
    var (_, other, newer) = await _appendKeyReplacedOnceAsync(store, stream);
    await _convertAsync(context, _valueType, expected: 1);

    var selected = await _coordinator(context, null).SelectRedeliveryEventsAsync(
      new RedeliveryRequest { StreamIds = [stream], MaxEvents = 100 });

    await Assert.That(selected.Select(e => e.EventId)).IsEquivalentTo([other.MessageId.Value, newer.MessageId.Value])
      .Because("another service always receives a full event: a marker has no body of its own, and the newest copy carries its key");
    await Assert.That(selected.All(e => (e.Flags & (int)EventFlags.BodyNotInline) == 0)).IsTrue()
      .Because("the locator is local storage, so its flag never leaves the service");
  }

  // ── helpers ─────────────────────────────────────────────────────────────────────────────────

  private static EFCoreEventStore<WorkCoordinationDbContext> _store(WorkCoordinationDbContext context, SupersedeLayouts? layouts = null) =>
    new(context, JsonContextRegistry.CreateCombinedOptions(), NullLogger<EFCoreEventStore<WorkCoordinationDbContext>>.Instance,
      supersedeLayouts: layouts);

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext context, SupersedeLayouts? layouts) =>
    new(context, JsonContextRegistry.CreateCombinedOptions(), supersedeLayouts: layouts);

  private static async Task<List<T>> _listAsync<T>(IAsyncEnumerable<T> read) {
    var list = new List<T>();
    await foreach (var item in read) {
      list.Add(item);
    }
    return list;
  }

  private static MessageEnvelope<TMessage> _envelope<TMessage>(TMessage payload) => new() {
    MessageId = MessageId.New(),
    Payload = payload,
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
  };

  // A key written, another key, then the first key replaced: versions 1, 2 and 3.
  private static async Task<(MessageEnvelope<MarkerProbeValueSet> Older, MessageEnvelope<MarkerProbeValueSet> Other, MessageEnvelope<MarkerProbeValueSet> Newer)>
      _appendKeyReplacedOnceAsync(EFCoreEventStore<WorkCoordinationDbContext> store, Guid stream) {
    var older = _envelope(new MarkerProbeValueSet { SubjectId = stream, Name = "a", Revision = 1 });
    var other = _envelope(new MarkerProbeValueSet { SubjectId = stream, Name = "b", Revision = 10 });
    var newer = _envelope(new MarkerProbeValueSet { SubjectId = stream, Name = "a", Revision = 2 });
    await store.AppendAsync(stream, older);
    await store.AppendAsync(stream, other);
    await store.AppendAsync(stream, newer);
    return (older, other, newer);
  }

  // The reaper, with the type on EnvelopeOnly as the host's layout step writes it.
  private static async Task _convertAsync(WorkCoordinationDbContext context, string eventType, int expected) {
    var conn = await _openAsync(context);
    await SupersedeLayoutSql.SetAsync(conn, SupersedeLayoutSql.ENVELOPE_ONLY, eventType);
    await _executeAsync(conn, "SELECT stamp_pending_commit_sequences(1000)");
    await Assert.That(await _scalarAsync(conn, "SELECT rows_affected FROM wh_reap_superseded_events(5000)")).IsEqualTo((long)expected)
      .Because("precondition: the older copies are converted");
  }

  // The newest value of each key, as a latest-wins perspective folds the stream.
  private static Dictionary<string, int> _fold(IEnumerable<MessageEnvelope<IEvent>> events) {
    var model = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var value in events.Select(e => (MarkerProbeValueSet)e.Payload)) {
      model[value.Name] = value.Revision;
    }
    return model;
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext context) {
    var conn = (NpgsqlConnection)context.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }

  private static async Task _registerInstanceAsync(NpgsqlConnection conn, Guid instanceId) =>
    await _executeAsync(conn, """
      INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
      VALUES (@id, 'marker-read-svc', 'marker-read-host', 1, NOW(), NOW(), '{}'::jsonb)
      ON CONFLICT (instance_id) DO UPDATE SET last_heartbeat_at = EXCLUDED.last_heartbeat_at
      """, ("id", instanceId));

  // A work row for the event, leased to the instance: as a perspective asked to apply the event again.
  private static async Task<Guid> _leaseWorkRowAsync(NpgsqlConnection conn, Guid instanceId, Guid stream, Guid eventId) {
    var workId = (Guid)TrackedGuid.New();
    await _executeAsync(conn, """
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
      VALUES (@work, @sid, 'MarkerProbe+Projection', @eid, @inst, NOW() + INTERVAL '5 minutes', 0, 1, 0, NOW() - INTERVAL '1 hour')
      """, ("work", workId), ("sid", stream), ("eid", eventId), ("inst", instanceId));
    return workId;
  }

  private static async Task<long> _scalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (name, value) in parameters) {
      cmd.Parameters.AddWithValue(name, value);
    }
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private sealed class ListLogger : ILogger<EFCoreEventStore<WorkCoordinationDbContext>> {
    public List<(LogLevel Level, string Message)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception)));
  }
}
