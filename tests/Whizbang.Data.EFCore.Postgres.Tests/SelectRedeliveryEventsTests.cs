// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Stream-integrity R1a: <c>SelectRedeliveryEventsAsync</c> selects persisted events for
/// re-delivery in original stored form, ordered (stream, version), with the two built-in
/// exclusions — at-most-once schedule occurrences (delivery guarantee forbids re-delivery) and
/// reaped ephemeral events (absent body = structurally unrepairable, accepted loss).
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/Redelivery.cs</code-under-test>
[Category("Integration")]
[NotInParallel("RedeliverySelection")]
[Category("Shard4")]
public class SelectRedeliveryEventsTests : EFCoreTestBase {

  private const string TENANT_A = "tenant-a";
  private const string TENANT_B = "tenant-b";

  /// <summary>The event-store flag an at-most-once occurrence carries (<c>EventFlags.AtMostOnce</c>).</summary>
  private const int AT_MOST_ONCE_FLAG = 32;

  // Typed as the interface: the default-interface implementation (and later the EFCore override)
  // are both reached the way production callers reach them.
  private static IWorkCoordinator _coordinator(WorkCoordinationDbContext ctx) =>
    new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  [Test]
  public async Task Select_OrdersFiltersAndExcludes_ByContractAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);

    var stream1 = TrackedGuid.New().Value;
    var stream2 = TrackedGuid.New().Value;
    var streamOtherTenant = TrackedGuid.New().Value;

    // Stream 1, tenant A — versions inserted OUT OF ORDER to prove result ordering.
    var e1V2 = await _seedAsync(conn, stream1, version: 2, TENANT_A, "Contracts.ThingUpdated");
    var e1V1 = await _seedAsync(conn, stream1, version: 1, TENANT_A, "Contracts.ThingCreated");
    // At-most-once occurrence on stream 1 → excluded by the selection itself.
    var atMostOnce = await _seedAsync(conn, stream1, version: 3, TENANT_A, "Contracts.OccurrenceFired",
      flags: AT_MOST_ONCE_FLAG);
    // At-least-once occurrence → included (discriminates the guarantee filter from "any occurrence").
    var atLeastOnce = await _seedAsync(conn, stream1, version: 4, TENANT_A, "Contracts.OccurrenceFired");

    // Stream 2, tenant A — ephemeral pair: body present (in grace) vs body reaped.
    var ephemeralInGrace = await _seedAsync(conn, stream2, version: 1, TENANT_A, "Contracts.PresencePing", flags: 8);
    var ephemeralReaped = await _seedAsync(conn, stream2, version: 2, TENANT_A, "Contracts.PresencePing",
      flags: 8, reapBody: true);

    // Tenant B — excluded by the tenant filter.
    await _seedAsync(conn, streamOtherTenant, version: 1, TENANT_B, "Contracts.ThingCreated");

    var selected = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A });

    var ids = selected.Select(e => e.EventId).ToList();
    await Assert.That(ids).Contains(e1V1);
    await Assert.That(ids).Contains(e1V2);
    await Assert.That(ids).Contains(atLeastOnce);
    await Assert.That(ids).Contains(ephemeralInGrace)
      .Because("an ephemeral event still holding its body (inside grace) is repairable.");
    await Assert.That(ids.Contains(atMostOnce)).IsFalse()
      .Because("an at-most-once occurrence must never be selected for re-delivery — that is the " +
               "exact guarantee it was declared for.");
    await Assert.That(ids.Contains(ephemeralReaped)).IsFalse()
      .Because("a reaped ephemeral body is structurally unrepairable — accepted ephemeral loss.");
    await Assert.That(selected.Count).IsEqualTo(4)
      .Because("tenant B's event is outside the requested tenant scope.");

    // Ordering: (stream, version) — stream 1 versions ascend despite out-of-order insertion.
    var stream1Rows = selected.Where(e => e.StreamId == stream1).ToList();
    await Assert.That(stream1Rows.ConvertAll(e => e.Version)).IsEquivalentTo([1L, 2L, 4L])
      .Because("per-stream results replay in append order regardless of physical insert order.");
    await Assert.That(stream1Rows[0].EventId).IsEqualTo(e1V1);

    // Original stored form comes back.
    await Assert.That(stream1Rows[0].EventType).IsEqualTo("Contracts.ThingCreated");
    await Assert.That(stream1Rows[0].EventData).Contains("\"seeded\"");
    await Assert.That(stream1Rows[0].Scope).Contains(TENANT_A);
  }

  [Test]
  public async Task Select_HonorsStreamTypeSequenceFiltersAndCapAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);

    var streamA = TrackedGuid.New().Value;
    var streamB = TrackedGuid.New().Value;
    await _seedAsync(conn, streamA, version: 1, TENANT_A, "Contracts.TypeOne");
    await _seedAsync(conn, streamA, version: 2, TENANT_A, "Contracts.TypeTwo");
    await _seedAsync(conn, streamB, version: 1, TENANT_A, "Contracts.TypeOne");

    var byStream = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [streamA] });
    await Assert.That(byStream.All(e => e.StreamId == streamA)).IsTrue();
    await Assert.That(byStream.Count).IsEqualTo(2);

    var byType = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, EventTypes = ["Contracts.TypeOne"], StreamIds = [streamA, streamB] });
    await Assert.That(byType.All(e => e.EventType == "Contracts.TypeOne")).IsTrue();
    await Assert.That(byType.Count).IsEqualTo(2);

    var capped = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [streamA, streamB], MaxEvents = 1 });
    await Assert.That(capped.Count).IsEqualTo(1)
      .Because("MaxEvents is the storm-cap building block — a hard LIMIT, never advisory.");

    var all = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [streamA, streamB] });
    var maxSeq = all.Max(e => e.CommitSequence!.Value);
    var below = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [streamA, streamB], ToCommitSequence = maxSeq - 1 });
    await Assert.That(below.Count).IsEqualTo(all.Count - 1)
      .Because("ToCommitSequence is the inclusive comparison watermark.");
    var above = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [streamA, streamB], FromCommitSequence = maxSeq - 1 });
    await Assert.That(above.Count).IsEqualTo(1)
      .Because("FromCommitSequence is the exclusive floor.");
  }

  [Test]
  public async Task Select_EventIds_SelectsOnlyThoseEvents_WithinTheOtherFiltersAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    var stream = TrackedGuid.New().Value;
    var other = TrackedGuid.New().Value;
    await _seedAsync(conn, stream, version: 1, TENANT_A, "Contracts.TypeOne");
    await _seedAsync(conn, stream, version: 2, TENANT_A, "Contracts.TypeOne");
    await _seedAsync(conn, other, version: 1, TENANT_A, "Contracts.TypeOne");
    var all = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [stream, other] });
    var wanted = all.First(e => e.StreamId == stream && e.Version == 2).EventId;
    var elsewhere = all.Single(e => e.StreamId == other).EventId;

    var named = await coordinator.SelectRedeliveryEventsAsync(
      new RedeliveryRequest { TenantScope = TENANT_A, StreamIds = [stream], EventIds = [wanted, elsewhere] });

    await Assert.That(named.Select(e => e.EventId).ToList()).IsEquivalentTo([wanted])
      .Because("a named event is shipped only from the streams the request names (#2103)");
  }

  [Test]
  public async Task Select_KeysetContinuation_PagesWithoutOverlapOrLossAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);

    var streamA = TrackedGuid.New().Value;
    var streamB = TrackedGuid.New().Value;
    var streams = new List<Guid> { streamA, streamB };
    await _seedAsync(conn, streamA, version: 1, TENANT_A, "Contracts.PageProbe");
    await _seedAsync(conn, streamA, version: 2, TENANT_A, "Contracts.PageProbe");
    await _seedAsync(conn, streamA, version: 3, TENANT_A, "Contracts.PageProbe");
    await _seedAsync(conn, streamB, version: 1, TENANT_A, "Contracts.PageProbe");
    await _seedAsync(conn, streamB, version: 2, TENANT_A, "Contracts.PageProbe");

    // Page through with MaxEvents=2, continuing strictly after each page's last (stream, version).
    var seen = new List<(Guid Stream, long Version)>();
    Guid? afterStream = null;
    long? afterVersion = null;
    for (var page = 0; page < 4; page++) {
      var rows = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest {
        TenantScope = TENANT_A,
        StreamIds = streams,
        MaxEvents = 2,
        AfterStreamId = afterStream,
        AfterVersion = afterVersion
      });
      if (rows.Count == 0) {
        break;
      }
      seen.AddRange(rows.Select(r => (r.StreamId, r.Version)));
      afterStream = rows[^1].StreamId;
      afterVersion = rows[^1].Version;
    }

    await Assert.That(seen.Count).IsEqualTo(5)
      .Because("keyset pages must cover the full selection with no loss and no overlap — the " +
               "origin's memory bound depends on paging being exact.");
    await Assert.That(seen.Distinct().Count()).IsEqualTo(5);
    // Per-stream version order must survive page boundaries (bundle ordering key). Stream-to-
    // stream order is the database's uuid collation — deliberately not asserted from C#.
    foreach (var stream in streams) {
      var versions = seen.Where(s => s.Stream == stream).Select(s => s.Version).ToList();
      await Assert.That(versions).IsEquivalentTo(versions.Order().ToList())
        .Because("a stream's versions arrive ascending across pages — repair bundles replay in order.");
    }
  }


  // ── #2032: the selection ships only what the answering service authored ──

  /// <summary>Seeds one event with an origin and a stored first hop naming <paramref name="firstHopService"/>.</summary>
  private static async Task<Guid> _seedAuthoredAsync(
      NpgsqlConnection conn, Guid streamId, int version, Guid? origin, string? firstHopService) {
    var eventId = TrackedGuid.New().Value;
    await using (var store = conn.CreateCommand()) {
      store.CommandText = """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, origin_service_id)
        VALUES (@event, @stream, @stream, 'TestAggregate', 'Contracts.ThingCreated', '{"t":"tenant-a"}'::jsonb, @version, nextval('wh_commit_seq'), @origin)
        """;
      store.Parameters.AddWithValue("event", eventId);
      store.Parameters.AddWithValue("stream", streamId);
      store.Parameters.AddWithValue(nameof(version), version);
      store.Parameters.AddWithValue(nameof(origin), (object?)origin ?? DBNull.Value);
      await store.ExecuteNonQueryAsync();
    }
    var hops = firstHopService is null
      ? "[]"
      : $$"""[{"ty":0,"si":{"sn":"{{firstHopService}}","ii":"{{TrackedGuid.New().Value}}","hn":"host","pi":1},"ts":"2026-06-01T12:00:00+00:00"}]""";
    await using var body = conn.CreateCommand();
    body.CommandText = """
      INSERT INTO wh_event_body (event_id, event_data, metadata)
      VALUES (@event, '{}'::jsonb, jsonb_build_object('Hops', @hops::jsonb))
      """;
    body.Parameters.AddWithValue("event", eventId);
    body.Parameters.AddWithValue(nameof(hops), hops);
    await body.ExecuteNonQueryAsync();
    return eventId;
  }

  [Test]
  public async Task Select_AuthoredBy_ShipsOnlyEventsTheAnsweringServiceWroteAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    var stream = TrackedGuid.New().Value;

    var ownNamed = await _seedAuthoredAsync(conn, stream, 1, origin: null, firstHopService: "orders-svc");
    var ownUnnamed = await _seedAuthoredAsync(conn, stream, 2, origin: null, firstHopService: null);
    var ownOtherCase = await _seedAuthoredAsync(conn, stream, 3, origin: null, firstHopService: "ORDERS-SVC");
    var ownUnknown = await _seedAuthoredAsync(conn, stream, 4, origin: null, firstHopService: "Unknown");
    var received = await _seedAuthoredAsync(conn, stream, 5, origin: TrackedGuid.New().Value, firstHopService: "billing-svc");
    var preOriginForeign = await _seedAuthoredAsync(conn, stream, 6, origin: null, firstHopService: "billing-svc");

    var rows = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { StreamIds = [stream], AuthoredBy = "orders-svc" });

    await Assert.That(rows.Select(r => r.EventId)).IsEquivalentTo([ownNamed, ownUnnamed, ownOtherCase, ownUnknown])
      .Because("an event another service authored, whether it carries that origin or only a first hop naming it, is "
             + "refused by every receiver (#1844), so shipping it is pure cost");
    await Assert.That(rows.Any(r => r.EventId == received || r.EventId == preOriginForeign)).IsFalse();
  }

  [Test]
  public async Task Select_WithoutAuthoredBy_KeepsTheEarlierSelectionAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    var stream = TrackedGuid.New().Value;
    var own = await _seedAuthoredAsync(conn, stream, 1, origin: null, firstHopService: "orders-svc");
    var received = await _seedAuthoredAsync(conn, stream, 2, origin: TrackedGuid.New().Value, firstHopService: "billing-svc");

    var rows = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { StreamIds = [stream] });

    await Assert.That(rows.Select(r => r.EventId)).IsEquivalentTo([own, received]);
  }

  /// <summary>
  /// #2092: a backfill window walks one type by the owner's commit sequence from the requester's position. Rows not yet
  /// stamped are left for a later window (they stamp above the position), and the limit takes the lowest sequences.
  /// </summary>
  [Test]
  public async Task Select_ByCommitSequence_WalksStampedRowsInCommitOrderAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    const string TYPE = "Contracts.WindowedThing";
    // Stream ids chosen so (stream, version) order is the reverse of commit order.
    var late = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    var early = Guid.Parse("ffffffff-0000-0000-0000-0000000000a2");
    var floor = await _seedAsync(conn, early, version: 1, TENANT_A, TYPE);
    var second = await _seedAsync(conn, early, version: 2, TENANT_A, TYPE);
    var third = await _seedAsync(conn, late, version: 1, TENANT_A, TYPE);
    await using (var unstamped = conn.CreateCommand()) {
      unstamped.CommandText = """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence)
        VALUES (@event, @stream, @stream, 'TestAggregate', @type, '{"t":"tenant-a"}'::jsonb, 2, NULL)
        """;
      unstamped.Parameters.AddWithValue("event", TrackedGuid.New().Value);
      unstamped.Parameters.AddWithValue("stream", late);
      unstamped.Parameters.AddWithValue("type", TYPE);
      await unstamped.ExecuteNonQueryAsync();
    }
    var all = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { EventTypes = [TYPE], OrderByCommitSequence = true });
    var floorSequence = all.Single(e => e.EventId == floor).CommitSequence;

    var window = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest {
      EventTypes = [TYPE],
      OrderByCommitSequence = true,
      FromCommitSequence = floorSequence,
    });
    var limited = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest {
      EventTypes = [TYPE],
      OrderByCommitSequence = true,
      FromCommitSequence = floorSequence,
      MaxEvents = 1,
    });

    await Assert.That(all.Select(e => e.EventId)).IsEquivalentTo([floor, second, third], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("commit order, not stream order, and the unstamped row waits for its sequence");
    await Assert.That(window.Select(e => e.EventId)).IsEquivalentTo([second, third], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the window continues strictly after the position");
    await Assert.That(limited.Select(e => e.EventId)).IsEquivalentTo([second]).Because("the bound keeps the lowest sequences");
  }

  /// <summary>
  /// A redelivery by event id ships an event the stamper has not reached yet, and one written without a scope; both
  /// arrive with the value missing rather than failing the read.
  /// </summary>
  [Test]
  public async Task Select_EventIds_AnUnstampedEventWithNoScope_ArrivesWithNeitherAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    var stream = TrackedGuid.New().Value;
    var eventId = TrackedGuid.New().Value;
    await using (var insert = conn.CreateCommand()) {
      insert.CommandText = """
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence)
        VALUES (@event, @stream, @stream, 'TestAggregate', 'Contracts.Unscoped', NULL, 1, NULL);
        INSERT INTO wh_event_body (event_id, event_data, metadata)
        VALUES (@event, '{"seeded":true}'::jsonb, '{}'::jsonb)
        """;
      insert.Parameters.AddWithValue("event", eventId);
      insert.Parameters.AddWithValue("stream", stream);
      await insert.ExecuteNonQueryAsync();
    }

    var rows = await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { EventIds = [eventId] });

    await Assert.That(rows.Count).IsEqualTo(1);
    await Assert.That(rows[0].CommitSequence.HasValue).IsFalse();
    await Assert.That(rows[0].Scope).IsNull();
  }

  [Test]
  public async Task Select_ByCommitSequence_WithoutEventTypes_IsRefusedAsync() {
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);

    await Assert.That(async () => await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { OrderByCommitSequence = true }))
      .Throws<ArgumentException>().Because("a commit-sequence window reads one type's history through its index; every type at once has no such read");
  }

  [Test]
  public async Task HeadCommitSequence_IsTheHighestStampedSequenceOfTheTypesAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    await _seedAsync(conn, TrackedGuid.New().Value, version: 1, TENANT_A, "Contracts.HeadA");
    var last = await _seedAsync(conn, TrackedGuid.New().Value, version: 1, TENANT_A, "Contracts.HeadA");
    await _seedAsync(conn, TrackedGuid.New().Value, version: 1, TENANT_A, "Contracts.HeadB");
    var expected = (await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { EventTypes = ["Contracts.HeadA"], OrderByCommitSequence = true }))
      .Single(e => e.EventId == last).CommitSequence;

    await Assert.That(await coordinator.GetRedeliveryHeadCommitSequenceAsync(["Contracts.HeadA"])).IsEqualTo(expected);
    await Assert.That(await coordinator.GetRedeliveryHeadCommitSequenceAsync(["Contracts.HeadNone"])).IsNull();
  }

  [Test]
  public async Task HeadCommitSequence_CountsTheHistoryArchivedToTheTableAsync() {
    await using var ctx = CreateDbContext();
    var conn = await _openAsync(ctx);
    var coordinator = _coordinator(ctx);
    var (live, archived) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    _ = await _seedAsync(conn, live, version: 1, TENANT_A, "Contracts.HeadArchived");
    var last = await _seedAsync(conn, archived, version: 1, TENANT_A, "Contracts.HeadArchived");
    var expected = (await coordinator.SelectRedeliveryEventsAsync(new RedeliveryRequest { EventTypes = ["Contracts.HeadArchived"], OrderByCommitSequence = true }))
      .Single(e => e.EventId == last).CommitSequence;
    await using (var archive = conn.CreateCommand()) {
      archive.CommandText = "SELECT * FROM wh_archive_stream(@s, NULL, 'test://head')";
      _ = archive.Parameters.AddWithValue("s", archived);
      _ = await archive.ExecuteNonQueryAsync();
    }

    await Assert.That(await coordinator.GetRedeliveryHeadCommitSequenceAsync(["Contracts.HeadArchived"])).IsEqualTo(expected)
      .Because("the type's newest event is in the archive table, and the head counts it (#2977)");
  }

  // ── seeding ──────────────────────────────────────────────────────────────

  /// <summary>Seeds one event: store pointer + (unless <paramref name="reapBody"/>) its body row.</summary>
  private static async Task<Guid> _seedAsync(
      NpgsqlConnection conn, Guid streamId, int version, string tenant, string eventType,
      int flags = 0, bool reapBody = false) {
    var eventId = TrackedGuid.New().Value;
    await using (var store = conn.CreateCommand()) {
      store.CommandText = @"
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags)
        VALUES (@event, @stream, @stream, 'TestAggregate', @type, @scope::jsonb, @version, nextval('wh_commit_seq'), @flags)";
      store.Parameters.AddWithValue("event", eventId);
      store.Parameters.AddWithValue("stream", streamId);
      store.Parameters.AddWithValue("type", eventType);
      store.Parameters.AddWithValue("scope", $"{{\"t\":\"{tenant}\"}}");
      store.Parameters.AddWithValue(nameof(version), version);
      store.Parameters.AddWithValue(nameof(flags), flags);
      await store.ExecuteNonQueryAsync();
    }
    if (!reapBody) {
      await using var body = conn.CreateCommand();
      body.CommandText = """

        INSERT INTO wh_event_body (event_id, event_data, metadata)
        VALUES (@event, '{"seeded":true}'::jsonb, @meta::jsonb)
""";
      body.Parameters.AddWithValue("event", eventId);
      body.Parameters.AddWithValue("meta", "{}");
      await body.ExecuteNonQueryAsync();
    }
    return eventId;
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext ctx) {
    var connection = (NpgsqlConnection)ctx.Database.GetDbConnection();
    if (connection.State != ConnectionState.Open) {
      await connection.OpenAsync();
    }
    return connection;
  }
}
