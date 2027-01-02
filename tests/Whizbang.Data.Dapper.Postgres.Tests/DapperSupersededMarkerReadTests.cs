// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Data;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// The Dapper store and coordinator resolve an event's body through the one resolver, as the EF Core driver does (#2435):
/// an event that gave up its body to a newer copy of its key is read as that copy at its own position, with the marker
/// context, or passed over when its type skips markers; an event with its own body is read as before.
/// </summary>
/// <docs>fundamentals/events/body-locator#the-read-path</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresEventStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/EventBodyLocatorSql.cs</code-under-test>
public class DapperSupersededMarkerReadTests : PostgresTestBase {
  private static readonly string _type = TypeNameFormatter.Format(typeof(DapperSupersedingProbeKept));
  private static readonly Type[] _types = [typeof(DapperSupersedingProbeKept)];

  [Test]
  public async Task EveryRead_ReturnsAMarkerAsTheNewerBodyAtItsOwnPosition_WithTheMarkerContextAsync() {
    var store = _eventStore(null);
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(store, stream);
    var (older, other, newer) = await _convertAsync(stream);
    Guid[] expected = [older, other, newer];

    var bySequence = await _listAsync(store.ReadAsync<DapperSupersedingProbeKept>(stream, 0));
    var byEventId = await _listAsync(store.ReadAsync<DapperSupersedingProbeKept>(stream, (Guid?)null));
    var polymorphic = await _listAsync(store.ReadPolymorphicAsync(stream, null, _types));
    var between = await store.GetEventsBetweenAsync<DapperSupersedingProbeKept>(stream, null, Guid.Empty);
    var asOf = await store.GetEventsBetweenPolymorphicAsync(stream, null, other, _types);

    foreach (var (name, ids, revision, marker) in new (string, IEnumerable<Guid>, int, EventBodyMarker?)[] {
      ("ReadAsync by sequence", bySequence.Select(e => e.MessageId.Value), bySequence[0].Payload.Revision, bySequence[0].BodyMarker),
      ("ReadAsync by event id", byEventId.Select(e => e.MessageId.Value), byEventId[0].Payload.Revision, byEventId[0].BodyMarker),
      ("ReadPolymorphicAsync", polymorphic.Select(e => e.MessageId.Value), ((DapperSupersedingProbeKept)polymorphic[0].Payload).Revision, polymorphic[0].BodyMarker),
      ("GetEventsBetweenAsync", between.Select(e => e.MessageId.Value), between[0].Payload.Revision, between[0].BodyMarker),
    }) {
      await Assert.That(ids).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"{name}: the superseded event keeps its place, so the stream is read whole, in its order");
      await Assert.That(revision).IsEqualTo(2).Because($"{name}: a marker replays as the newer value");
      await Assert.That(marker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer, _type)).Because(name);
    }
    await Assert.That(bySequence.Select(e => e.LocalStreamVersion)).IsEquivalentTo(new long?[] { 1, 2, 3 }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(bySequence[1].BodyMarker).IsNull();
    await Assert.That(bySequence[2].BodyMarker).IsNull().Because("the newest copy is read with its own body");
    await Assert.That(asOf.Select(e => e.MessageId.Value)).IsEquivalentTo([older, other], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("an as-of read between the two copies returns the marker, not a hole");
    await Assert.That(asOf[0].BodyMarker).IsNotNull();
  }

  [Test]
  public async Task AMarkerWhoseTypeSkips_IsPassedOverByEveryReadAsync() {
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(_eventStore(null), stream);
    var (_, other, newer) = await _convertAsync(stream);
    var skipping = _eventStore(_skip());
    Guid[] expected = [other, newer];

    var typed = await _listAsync(skipping.ReadAsync<DapperSupersedingProbeKept>(stream, 0));
    var polymorphic = await _listAsync(skipping.ReadPolymorphicAsync(stream, null, _types));
    var between = await skipping.GetEventsBetweenPolymorphicAsync(stream, null, Guid.Empty, _types);

    await Assert.That(typed.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(polymorphic.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(between.Select(e => e.MessageId.Value)).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStreamWithNoLocator_IsReadAsBeforeAsync() {
    var store = _eventStore(null);
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(store, stream);

    var read = await _listAsync(store.ReadAsync<DapperSupersedingProbeKept>(stream, 0));

    await Assert.That(read.Select(e => e.Payload.Revision)).IsEquivalentTo([1, 10, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(read.TrueForAll(e => e.BodyMarker is null)).IsTrue();
  }

  /// <summary>
  /// An event with no body row at all (a body a reap deleted) has nothing to read: the read passes over it, as the EF
  /// Core store does, and returns the rest of the stream.
  /// </summary>
  [Test]
  public async Task AnEventWithNoBodyRow_IsPassedOver_AndTheRestOfTheStreamIsReadAsync() {
    var store = _eventStore(null);
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(store, stream);
    Guid bodiless;
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      bodiless = await conn.ExecuteScalarAsync<Guid>("SELECT event_id FROM wh_event_store WHERE stream_id = @stream AND version = 2", new { stream });
      _ = await conn.ExecuteAsync("DELETE FROM wh_event_body WHERE event_id = @bodiless", new { bodiless });
    }

    var read = await _listAsync(store.ReadAsync<DapperSupersedingProbeKept>(stream, 0));

    await Assert.That(read.Select(e => e.Payload.Revision)).IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(read.Select(e => e.MessageId.Value)).DoesNotContain(bodiless);
  }

  [Test]
  public async Task TheDrainFetch_ReadsAMarkerAsTheNewerBody_WithTheMarkerContextAsync() {
    var store = _eventStore(null);
    var stream = (Guid)TrackedGuid.New();
    await _appendKeyReplacedOnceAsync(store, stream);
    var (older, _, newer) = await _convertAsync(stream);
    var instanceId = (Guid)TrackedGuid.New();
    var workId = (Guid)TrackedGuid.New();
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync();
      _ = await conn.ExecuteAsync("""
        INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
        VALUES (@instanceId, 'marker-read-svc', 'marker-read-host', 1, NOW(), NOW(), '{}'::jsonb);
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, instance_id, lease_expiry, partition_number, status, attempts, created_at)
        VALUES (@workId, @stream, 'MarkerProbe+Projection', @older, @instanceId, NOW() + INTERVAL '5 minutes', 0, 1, 0, NOW() - INTERVAL '1 hour')
        """, new { instanceId, workId, stream, older });
    }
    var jsonOptions = Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions();

    var delivered = (await new DapperWorkCoordinator(ConnectionString, jsonOptions).GetStreamEventsAsync(instanceId, [stream])).Single();
    var skipped = (await new DapperWorkCoordinator(ConnectionString, jsonOptions, supersedeLayouts: _skip())
      .GetStreamEventsAsync(instanceId, [stream])).Single();
    var byId = await new DapperWorkCoordinator(ConnectionString, jsonOptions).FetchEventsByIdsAsync([older, newer]);
    var byIdSkipping = await new DapperWorkCoordinator(ConnectionString, jsonOptions, supersedeLayouts: _skip()).FetchEventsByIdsAsync([older, newer]);

    await Assert.That(delivered.EventWorkId).IsEqualTo(workId);
    await Assert.That(delivered.EventId).IsEqualTo(older).Because("the row is the marker's own: its event, its work row");
    await Assert.That(delivered.UnreadableReason).IsNull();
    await Assert.That(delivered.BodyMarker).IsEqualTo(new EventBodyMarker(EventBodyLocatorKind.Superseded, newer, _type));
    var envelope = store.DeserializeStreamEvents([delivered], _types).Single();
    await Assert.That(((DapperSupersedingProbeKept)envelope.Payload).Revision).IsEqualTo(2);
    await Assert.That(envelope.BodyMarker).IsEqualTo(delivered.BodyMarker).Because("the drain carries the marker context onto the envelope");
    await Assert.That(skipped.UnreadableReason).IsEqualTo(StreamEventData.MARKER_PASSED_OVER);
    await Assert.That(byId.Select(r => r.EventId)).IsEquivalentTo([older, newer]);
    await Assert.That(byId.Single(r => r.EventId == older).BodyMarker?.SourceEventId).IsEqualTo(newer);
    await Assert.That(byIdSkipping.Select(r => r.EventId)).IsEquivalentTo([newer])
      .Because("a read by id leaves out a marker it passes over");
  }

  // ── helpers ─────────────────────────────────────────────────────────────────────────────────

  private static SupersedeLayouts _skip() {
    var options = new SupersedingLayoutOptions();
    options.Types[TypeNameFormatter.FormatClrTypeName(typeof(DapperSupersedingProbeKept))] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };
    return SupersedeLayouts.Resolve(options, _types, SupersedingEvents.DeclaredLayoutOf);
  }

  // A key written, another key, then the first key replaced: versions 1, 2 and 3.
  private static async Task _appendKeyReplacedOnceAsync(DapperPostgresEventStore store, Guid stream) {
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "a", Revision = 1 });
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "b", Revision = 10 });
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "a", Revision = 2 });
  }

  // The reaper, with the type on EnvelopeOnly as the host's layout step writes it. Returns the stream's event ids in order.
  private async Task<(Guid Older, Guid Other, Guid Newer)> _convertAsync(Guid stream) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    _ = await conn.ExecuteAsync(
      "INSERT INTO wh_supersede_layouts (event_type, layout) VALUES (@type, 3) ON CONFLICT (event_type) DO UPDATE SET layout = 3",
      new { type = _type });
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    var converted = await conn.ExecuteScalarAsync<long>("SELECT rows_affected FROM wh_reap_superseded_events(5000)");
    await Assert.That(converted).IsEqualTo(1L).Because("precondition: the older copy is converted");
    var ids = (await conn.QueryAsync<Guid>("SELECT event_id FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    return (ids[0], ids[1], ids[2]);
  }

  private static async Task<List<T>> _listAsync<T>(IAsyncEnumerable<T> read) {
    var list = new List<T>();
    await foreach (var item in read) {
      list.Add(item);
    }
    return list;
  }

  private DapperPostgresEventStore _eventStore(SupersedeLayouts? layouts) {
    var jsonOptions = Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance,
      supersedeLayouts: layouts);
  }
}
