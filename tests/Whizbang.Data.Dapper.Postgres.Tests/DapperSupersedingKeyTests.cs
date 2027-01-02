// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Data;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>A superseding event appended through the Dapper store, keyed by its model.</summary>
[Superseding]
public sealed record DapperSupersedingProbeEmbedded : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public required string Model { get; init; }
}

/// <summary>A superseding event keyed by a value type, whose older events may lack the key (#2123).</summary>
[Superseding]
public sealed record DapperSupersedingProbeRegioned : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public required Guid RegionId { get; init; }
}

/// <summary>The first event of a document's state, in a superseding group (#2124).</summary>
/// <summary>A superseding event whose older copies keep their envelope (#2435), declared on the type.</summary>
[Superseding(Layout = Whizbang.Core.Lifecycle.SupersedeLayout.EnvelopeOnly)]
public sealed record DapperSupersedingProbeKept : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public required string Model { get; init; }

  /// <summary>The whole value for the key, which differs from copy to copy.</summary>
  public int Revision { get; init; }
}

[Superseding(Group = "dapper-group-probe")]
public sealed record DapperSupersedingProbeCreated : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public required string Model { get; init; }
}

/// <summary>A later event of the same state, in the same group.</summary>
[Superseding(Group = "dapper-group-probe")]
public sealed record DapperSupersedingProbeRevised : IEvent {
  /// <summary>The stream.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The key.</summary>
  [SupersedingKey]
  public required string Model { get; init; }
}

/// <summary>
/// The Dapper store's direct append stamps a superseding event's key (#1729): the adapter writes it into the stored
/// metadata as <c>sk</c>, and <c>wh_append_event</c> copies it onto the flagged row and queues the older event of the key.
/// </summary>
/// <docs>fundamentals/events/superseding-events#the-key</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/EventEnvelopeJsonbAdapter.cs</code-under-test>
public class DapperSupersedingKeyTests : PostgresTestBase {
  // #2435: the reaper acts by each type's layout, which a host writes from its declarations and configuration. These
  // tests run it without a host, over every stored superseding type as RemoveOlder: the layout every type had when they
  // were written. The first statement returns no rows, so the scalar reads the reaper's.
  private const string REAP_AS_REMOVE_OLDER = """
    INSERT INTO wh_supersede_layouts (event_type, layout)
    SELECT DISTINCT es.event_type, 5::smallint FROM wh_event_store es WHERE COALESCE(es.flags, 0) & 128 <> 0
    ON CONFLICT (event_type) DO NOTHING;
    SELECT rows_affected FROM wh_reap_superseded_events(5000)
    """;

  [Test]
  public async Task AppendAsync_ASupersedingEvent_IsKeyed_AndTheOlderOfItsKeyIsQueuedAsync() {
    var store = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    await store.AppendAsync(stream, new DapperSupersedingProbeEmbedded { StreamId = stream, Model = "model-a" });
    await store.AppendAsync(stream, new DapperMixedStreamProbeNoted { StreamId = stream });
    await store.AppendAsync(stream, new DapperSupersedingProbeEmbedded { StreamId = stream, Model = "model-a" });

    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var keys = (await conn.QueryAsync<string?>(
      "SELECT supersede_key FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    await Assert.That(keys).IsEquivalentTo(["model-a", null, "model-a"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the superseding events carry their key and the ordinary event none");
    var queued = await conn.ExecuteScalarAsync<long>(
      "SELECT count(*) FROM wh_superseded_events q JOIN wh_event_store es ON es.event_id = q.event_id " +
      "WHERE es.stream_id = @stream AND es.version = 1", new { stream });
    await Assert.That(queued).IsEqualTo(1L).Because("the first event of the key is superseded by the third");
  }

  /// <summary>
  /// #2110: on the Dapper driver too, events stored before their type was declared superseding are stamped and queued by
  /// the registered maintenance step, and the reaper then keeps only the newest of each key once they are consumed.
  /// </summary>
  [Test]
  public async Task HistoryStoredBeforeTheDeclaration_IsReconciledByTheRegisteredStep_AndReapedToTheNewestAsync() {
    var store = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    await store.AppendAsync(stream, new DapperSupersedingProbeEmbedded { StreamId = stream, Model = "model-a" });
    await store.AppendAsync(stream, new DapperSupersedingProbeEmbedded { StreamId = stream, Model = "model-a" });
    await store.AppendAsync(stream, new DapperSupersedingProbeEmbedded { StreamId = stream, Model = "model-b" });
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    // As the rows were stored before the declaration: no flag, no key, nothing queued.
    _ = await conn.ExecuteAsync("UPDATE wh_event_store SET flags = flags & ~128, supersede_key = NULL WHERE stream_id = @stream", new { stream });
    _ = await conn.ExecuteAsync("DELETE FROM wh_superseded_events");
    var services = new ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var steps = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<SupersedingHistoryReconcileStep>().ToList();
    // History is numbered by the commit-order stamper; the walk reads the type's events in that order.
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    await steps.Single().RunAsync(scope.ServiceProvider, CancellationToken.None);
    var reaped = await conn.ExecuteScalarAsync<long>(REAP_AS_REMOVE_OLDER);

    var kept = (await conn.QueryAsync<int>("SELECT version FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    await Assert.That(reaped).IsEqualTo(1L);
    await Assert.That(kept).IsEquivalentTo([2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the older event of key model-a goes; the newest of each key stays");
  }

  /// <summary>
  /// #2123: on the Dapper driver, events stored before their value-type key existed lack it in the stored payload. The
  /// reconcile stamps them without a key rather than as the type's default, so the reaper keeps every one of them.
  /// </summary>
  [Test]
  public async Task HistoryMissingAValueTypeKey_IsReconciledUnkeyed_AndNoneIsReapedAsync() {
    var store = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    for (var i = 0; i < 3; i++) {
      await store.AppendAsync(stream, new DapperSupersedingProbeRegioned { StreamId = stream, RegionId = TrackedGuid.New() });
    }
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    // As the rows were stored before the key property existed: no flag, no key, no key in the payload, nothing queued.
    _ = await conn.ExecuteAsync("UPDATE wh_event_store SET flags = flags & ~128, supersede_key = NULL WHERE stream_id = @stream", new { stream });
    _ = await conn.ExecuteAsync(
      "UPDATE wh_event_body b SET event_data = b.event_data - 'RegionId' FROM wh_event_store es " +
      "WHERE es.event_id = b.event_id AND es.stream_id = @stream", new { stream });
    _ = await conn.ExecuteAsync("DELETE FROM wh_superseded_events");
    var services = new ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();

    var steps = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<SupersedingHistoryReconcileStep>().ToList();
    // History is numbered by the commit-order stamper; the walk reads the type's events in that order.
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    await steps.Single().RunAsync(scope.ServiceProvider, CancellationToken.None);
    var reaped = await conn.ExecuteScalarAsync<long>(REAP_AS_REMOVE_OLDER);

    var rows = (await conn.QueryAsync<(int Version, int Flags, string? Key)>(
      "SELECT version, COALESCE(flags, 0)::int, supersede_key FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    await Assert.That(reaped).IsEqualTo(0L).Because("an event whose key is unknown is never superseded");
    await Assert.That(rows.Select(r => r.Version)).IsEquivalentTo([1, 2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(rows.All(r => (r.Flags & 128) == 128 && r.Key is null)).IsTrue()
      .Because("each is stamped superseding without a key, not with the Guid default they would all share");
  }

  /// <summary>
  /// #2124: on the Dapper driver, as on EF Core, the adapter writes the group into the stored metadata ("sg") and
  /// wh_append_event stamps it, so a newer event of another type in the group supersedes the older one and the reaper
  /// keeps only the newest of the group and key.
  /// </summary>
  [Test]
  public async Task AppendAsync_GroupedTypes_SupersedeEachOther_AndTheOlderIsReapedAsync() {
    var store = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    await store.AppendAsync(stream, new DapperSupersedingProbeCreated { StreamId = stream, Model = "m" });
    await store.AppendAsync(stream, new DapperSupersedingProbeRevised { StreamId = stream, Model = "other" });
    await store.AppendAsync(stream, new DapperSupersedingProbeRevised { StreamId = stream, Model = "m" });
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();

    var groups = (await conn.QueryAsync<string?>(
      "SELECT supersede_group FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    await Assert.That(groups.All(g => g == "dapper-group-probe")).IsTrue().Because("every grouped event carries its group");
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    var reaped = await conn.ExecuteScalarAsync<long>(
      REAP_AS_REMOVE_OLDER);
    var kept = (await conn.QueryAsync<int>("SELECT version FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();

    await Assert.That(reaped).IsEqualTo(1L);
    await Assert.That(kept).IsEquivalentTo([2, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the Created event of key m is superseded by the newer Revised event of key m; key other is its own state");
  }

  /// <summary>
  /// #2435: on the Dapper driver too, the registered maintenance step writes each superseding type's resolved layout, and
  /// the reaper then keeps the envelope of an older copy of a type declared <c>EnvelopeOnly</c>, which the store reads as
  /// the newer value at the older position.
  /// </summary>
  [Test]
  public async Task TheRegisteredLayoutStep_WritesTheResolvedLayout_AndTheReaperKeepsTheEnvelopeAsync() {
    var store = _eventStore();
    var stream = (Guid)TrackedGuid.New();
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "m", Revision = 1 });
    await store.AppendAsync(stream, new DapperSupersedingProbeKept { StreamId = stream, Model = "m", Revision = 2 });
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var services = new ServiceCollection().AddWhizbangPostgres(
      ConnectionString, Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions(), false, (string?)null, null);
    services.AddLogging();
    await using var provider = services.BuildServiceProvider();
    await using var scope = provider.CreateAsyncScope();
    var step = scope.ServiceProvider.GetServices<IMaintenanceStep>().OfType<SupersedeLayoutStep>().Single();

    await step.RunAsync(scope.ServiceProvider, CancellationToken.None);
    var rewritten = await step.SyncAsync(scope.ServiceProvider, CancellationToken.None);
    _ = await conn.ExecuteAsync("SELECT stamp_pending_commit_sequences(1000)");
    var converted = await conn.ExecuteScalarAsync<long>("SELECT rows_affected FROM wh_reap_superseded_events(5000)");

    await Assert.That(rewritten).IsEqualTo(0).Because("the step writes only what differs");
    await Assert.That(await conn.ExecuteScalarAsync<int>(
      "SELECT layout FROM wh_supersede_layouts WHERE event_type = @type",
      new { type = TypeNameFormatter.Format(typeof(DapperSupersedingProbeKept)) })).IsEqualTo(3)
      .Because("the type's attribute declares EnvelopeOnly, and nothing configured overrides it");
    await Assert.That(await conn.ExecuteScalarAsync<int>(
      "SELECT layout FROM wh_supersede_layouts WHERE event_type = @type",
      new { type = TypeNameFormatter.Format(typeof(DapperSupersedingProbeEmbedded)) })).IsEqualTo(0)
      .Because("a type that names no layout is on the default, which keeps every copy whole");
    await Assert.That(converted).IsEqualTo(1L);
    var kept = (await conn.QueryAsync<int>("SELECT version FROM wh_event_store WHERE stream_id = @stream ORDER BY version", new { stream })).ToList();
    await Assert.That(kept).IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the older copy keeps its envelope: the stream has no hole");
    var read = new List<Whizbang.Core.Observability.MessageEnvelope<DapperSupersedingProbeKept>>();
    await foreach (var envelope in store.ReadAsync<DapperSupersedingProbeKept>(stream, 0)) {
      read.Add(envelope);
    }
    await Assert.That(read.Select(e => e.Payload.Revision)).IsEquivalentTo([2, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the older copy is read as the newer value, at its own position");
    await Assert.That(read[0].BodyMarker?.Kind).IsEqualTo(Whizbang.Core.Messaging.EventBodyLocatorKind.Superseded);
    await Assert.That(read[1].BodyMarker).IsNull();
  }

  private DapperPostgresEventStore _eventStore() {
    var jsonOptions = Whizbang.Data.Dapper.Postgres.Tests.Generated.WhizbangJsonContext.CreateOptions();
    return new DapperPostgresEventStore(
      ConnectionFactory,
      jsonOptions,
      new EventEnvelopeJsonbAdapter(jsonOptions),
      new JsonbSizeValidator(NullLogger<JsonbSizeValidator>.Instance),
      new PolicyEngine(),
      null,
      NullLogger<DapperPostgresEventStore>.Instance);
  }
}
