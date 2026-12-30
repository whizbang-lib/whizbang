// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;
using Whizbang.Core.Workers;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Operations;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3349: no statement of the coverage walk reads more than its bound of events, and the walk never takes the pooled
/// connections a service's messages need. A page was bounded by streams only, so a page holding one stream of 114,016
/// ephemeral events read all of them for 28 seconds, and two instances catching up two perspectives ran it together and
/// held both server connections the service had behind its pooler.
/// </summary>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/PerspectiveCoverageGapSql.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/PerspectiveCoverageWalk.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public partial class PerspectiveCoverageWalkBoundedWorkTests : EFCoreTestBase {
  private const string PERSPECTIVE = "BoundedWalkPerspective";
  private const string EVENT_TYPE = "Contracts.BoundedWalkEvent";
  private const string LARGE_STREAM = "00000000-0000-0000-0000-000000000001";
  private const string LAST_STREAM = "ffffffff-ffff-ffff-ffff-ffffffffffff";
  private const int LARGE = 120_000;
  private static readonly TimeSpan _settle = TimeSpan.FromMinutes(60);
  // A backstop for a signal that never comes, never a wait a passing test spends.
  private static readonly TimeSpan _backstop = TimeSpan.FromSeconds(60);

  [Test]
  [Timeout(600_000)]   // a backstop: the seed writes one hundred and twenty thousand events
  public async Task AStreamOfManyEphemeralEvents_IsReadInBoundedStatements_AndTheGapAfterItIsFoundAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LARGE_STREAM, LARGE, flags: 8);
    await _appendAsync(conn, LAST_STREAM, 3);
    await _executeAsync(conn, "ANALYZE wh_event_store;");
    await using var ctx = CreateDbContext();

    var (gaps, pages) = await _walkByPageAsync(conn, _coordinator(ctx), cancellationToken);
    Console.WriteLine($"walk over one stream of {LARGE} ephemeral events: {pages.Count} statement(s), at most {pages.Max()} events fetched by one");

    await Assert.That(gaps.ConvertAll(g => (g.StreamId, g.PerspectiveName, g.EventCount)))
      .IsEquivalentTo([(Guid.Parse(LAST_STREAM), PERSPECTIVE, 3)]).Because("the walk goes on past the large stream to the gap after it");
    await Assert.That(pages.Count).IsGreaterThanOrEqualTo(LARGE / 2_000)
      .Because("each statement reads at most two thousand events by default, so the large stream takes many of them");
    await Assert.That(pages.Max()).IsLessThanOrEqualTo(3L * 2_000)
      .Because("a statement's work is bounded by the events it may read, whatever the stream it stands in holds (#3349)");
  }

  [Test]
  public async Task AStreamLargerThanAPage_WithAGap_IsReportedOnce_WithAllItsEventsAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LARGE_STREAM, 9_001);
    await _executeAsync(conn, "ANALYZE wh_event_store;");
    await using var ctx = CreateDbContext();

    var (gaps, pages) = await _walkByPageAsync(conn, _coordinator(ctx), cancellationToken);

    await Assert.That(pages.Count).IsEqualTo(5).Because("nine thousand and one events are five pages of two thousand");
    await Assert.That(gaps.ConvertAll(g => (g.StreamId, g.PerspectiveName, g.EventCount)))
      .IsEquivalentTo([(Guid.Parse(LARGE_STREAM), PERSPECTIVE, 9_001)])
      .Because("a gap in a stream read over several statements is one gap, counting every event of the stream");
  }

  [Test]
  public async Task CatchUpsOfSeveralPerspectives_OnSeveralInstances_WaitForTheServicesOneWalk_HoldingNoConnectionAsync(CancellationToken cancellationToken) {
    string[] perspectives = ["WalkCapPerspectiveA", "WalkCapPerspectiveB", "WalkCapPerspectiveC"];
    await using var conn = await _openAsync(cancellationToken);
    foreach (var perspective in perspectives) {
      await _associateAsync(conn, perspective);
    }
    await _appendAsync(conn, LAST_STREAM, 3);
    // The walk already in flight: its slot, held as the statement of a walk holds it, for one transaction.
    await using var running = await conn.BeginTransactionAsync(cancellationToken);
    await _executeAsync(conn, $"SELECT pg_advisory_xact_lock({_walkSlot(1)})");
    await using var a = new Instance(ConnectionString);
    await using var b = new Instance(ConnectionString);
    await using var c = new Instance(ConnectionString);
    Instance[] instances = [a, b, c];

    var runs = instances.Select((instance, i) => _catchUpAsync(instance, perspectives[i], cancellationToken)).ToList();
    var refused = new List<TimeSpan>();
    for (var i = 0; i < instances.Length; i++) {
      var armed = instances[i].Clock.NextArmedAsync(_backstop);
      await Task.WhenAny(armed, runs[i]);
      await Assert.That(runs[i].IsCompleted).IsFalse()
        .Because("a walk of this service is running, and the service runs one at a time: this catch-up waits its turn (#3349)");
      refused.Add(await armed);
      // Both connections of the instance's pool can be taken: the wait holds neither.
      await using var first = await instances[i].DataSource.OpenConnectionAsync(cancellationToken);
      await using var second = await instances[i].DataSource.OpenConnectionAsync(cancellationToken);
    }
    var rebuiltWhileWaiting = instances.Sum(i => i.Rebuilds.Requests.Count);
    await running.CommitAsync(cancellationToken);
    for (var i = 0; i < instances.Length; i++) {
      await instances[i].Clock.AdvanceUntilAsync(runs[i], refused[i], _backstop);
    }

    await Assert.That(rebuiltWhileWaiting).IsEqualTo(0);
    await Assert.That(instances.SelectMany(i => i.Rebuilds.Requests)
        .Select(r => (r.PerspectiveNames!.Single(), r.IncludeStreamIds!.Single())).ToList())
      .IsEquivalentTo(perspectives.Select(p => (p, Guid.Parse(LAST_STREAM))).ToList())
      .Because("each catch-up walks once the walk before it ends, and finds its perspective's gap");
  }

  [Test]
  public async Task WithAPoolOfTwoConnections_AMessageIsStored_WhileACatchUpWalkIsRunningAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LAST_STREAM, 3);
    // Holds the walk's statement in flight: it reads the evictions, which no inbox store does.
    await using var blocking = await conn.BeginTransactionAsync(cancellationToken);
    await _executeAsync(conn, "LOCK TABLE wh_perspective_evictions IN ACCESS EXCLUSIVE MODE");
    await using var instance = new Instance(ConnectionString);
    var messageId = Guid.CreateVersion7();

    var run = _catchUpAsync(instance, PERSPECTIVE, cancellationToken);
    await instance.WalkStarted.WaitAsync(_backstop, cancellationToken);
    // A store that fails is asserted only after the walk is let go: a test that threw here would wait on it to clean up.
    string? failure = null;
    try {
      await using var scope = instance.Services.CreateAsyncScope();
      await scope.ServiceProvider.GetRequiredService<IWorkCoordinator>()
        .StoreInboxMessagesAsync([_inbox(messageId)], partitionCount: 100, cancellationToken);
    } catch (NpgsqlException ex) {
      failure = ex.Message;
    }
    var walking = !run.IsCompleted;
    await blocking.CommitAsync(cancellationToken);
    _ = await run.WaitAsync(_backstop, cancellationToken);

    await Assert.That(walking).IsTrue().Because("the walk's statement was in flight while the message was stored");
    await Assert.That(failure).IsNull().Because("the walk leaves the service a connection to store with (#3349)");
    await using var count = new NpgsqlCommand("SELECT count(*) FROM wh_inbox WHERE message_id = @id", conn);
    count.Parameters.AddWithValue("id", messageId);
    await Assert.That((long)(await count.ExecuteScalarAsync(cancellationToken))!).IsEqualTo(1L)
      .Because("the walk takes one connection, never the service's last one (#3349)");
  }

  [Test]
  public async Task OnePage_ReadsNoMoreEventsThanItsBound_WhateverItsStreamsHoldAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LARGE_STREAM, 5_000, flags: 8);
    await _appendAsync(conn, LAST_STREAM, 5_000);
    await _executeAsync(conn, "ANALYZE wh_event_store");
    await using var ctx = CreateDbContext();
    await using var tx = await ctx.Database.BeginTransactionAsync(cancellationToken);
    var limits = new CoverageWalkLimits { EventsPerQuery = 300, StreamsPerQuery = 50 };

    var before = await _rowsReadAsync(ctx);
    var page = await _coordinator(ctx).ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, null, limits), cancellationToken);
    var read = await _rowsReadAsync(ctx) - before;
    await tx.RollbackAsync(cancellationToken);

    Console.WriteLine($"one page of {limits.EventsPerQuery} events read {read} rows and index entries");
    await Assert.That(page.Next!.AfterVersion).IsEqualTo(300).Because("the page ended after the last event it may read, inside the stream");
    await Assert.That(read).IsLessThanOrEqualTo((2 * limits.EventsPerQuery) + (2 * limits.StreamsPerQuery))
      .Because("each event read is at most an index entry and a row, and finding the page's streams one step each (#3349)");
  }

  [Test]
  [Arguments(9, 0)]
  [Arguments(9, 8)]   // ephemeral: read, and owed to nobody
  public async Task AStoreOfSmallStreams_IsReadAFullEventBoundAtATime_AndNoFurtherAsync(int perStream, int flags, CancellationToken cancellationToken) {
    // #3382: at 50 streams a statement, streams of nine events left it at 450 of the 2000 events it may read.
    const int STREAMS = 1_000;
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _executeAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence, flags)
      SELECT gen_random_uuid(), s.id, s.id, 'Bulk', '{EVENT_TYPE}', v, NOW() - INTERVAL '3 days', nextval('wh_commit_seq'), {flags}
      FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, {STREAMS})) s CROSS JOIN generate_series(1, {perStream}) AS v;
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT stream_id, '{PERSPECTIVE}', event_id, 0, NOW() FROM wh_event_store WHERE version = {perStream};
      ANALYZE wh_event_store;
      ANALYZE wh_perspective_cursors;
      """);
    await using var ctx = CreateDbContext();
    await using var tx = await ctx.Database.BeginTransactionAsync(cancellationToken);
    var limits = new CoverageWalkLimits();
    var gaps = new List<PerspectiveCoverageGap>();
    var pages = new List<long>();
    CoverageWalkPosition? from = null;

    do {
      var before = await _rowsReadAsync(ctx);
      var page = await _coordinator(ctx).ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, from, limits), cancellationToken);
      pages.Add(await _rowsReadAsync(ctx) - before);
      gaps.AddRange(page.Gaps);
      from = page.Next;
    } while (from is not null);
    await tx.RollbackAsync(cancellationToken);
    Console.WriteLine($"walk over {STREAMS} streams of {perStream} events: {pages.Count} statement(s), at most {pages.Max()} rows and index entries read by one");

    await Assert.That(gaps).IsEmpty();
    await Assert.That(pages.Count).IsEqualTo(5).Because("nine thousand events are five statements of two thousand, not twenty of fifty streams");
    await Assert.That(pages.Max()).IsBetween(limits.EventsPerQuery, (2L * limits.EventsPerQuery) + (2L * limits.StreamsPerQuery))
      .Because("a statement still reads no more than its bound: an index entry and a row an event, and a step or two a stream (#3349)");
  }

  [Test]
  public async Task AStreamReadOverManyPages_IsJudgedOverAllItsEventsAsync(CancellationToken cancellationToken) {
    // One stream of three types over pages of seven events: a type two perspectives fold, one only one of them does, and
    // one none does, with ephemeral, unstamped and unsettled events and one with a pending work item in between. A second,
    // evicted through all but its last event, is a gap only because of that event, on its last page.
    const string OTHER = "BoundedWalkOtherPerspective";
    const string OTHER_TYPE = "Contracts.BoundedWalkOtherEvent";
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _associateAsync(conn, OTHER);
    await _associateAsync(conn, OTHER, OTHER_TYPE);
    await _appendAsync(conn, LARGE_STREAM, 20);
    await _appendAsync(conn, LARGE_STREAM, 10, flags: 8, fromVersion: 21);
    await _appendAsync(conn, LARGE_STREAM, 10, eventType: OTHER_TYPE, fromVersion: 31);
    await _appendAsync(conn, LARGE_STREAM, 10, eventType: "Contracts.BoundedWalkUnfolded", fromVersion: 41);
    await _executeAsync(conn, $"""
      UPDATE wh_event_store SET commit_sequence = NULL WHERE stream_id = '{LARGE_STREAM}' AND version = 5;
      UPDATE wh_event_store SET created_at = NOW() WHERE stream_id = '{LARGE_STREAM}' AND version = 12;
      INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
      SELECT gen_random_uuid(), stream_id, 'elsewhere', event_id, 0, 0, 0, NOW() FROM wh_event_store
      WHERE stream_id = '{LARGE_STREAM}' AND version = 13;
      """);
    foreach (var stream in new[] { "00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003" }) {
      await _appendAsync(conn, stream, 15, eventType: OTHER_TYPE);
      await _executeAsync(conn, $"""
        INSERT INTO wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at)
        SELECT stream_id, '{OTHER}', MAX(commit_sequence) FILTER (WHERE version <= {(stream.EndsWith('2') ? 14 : 15)}), NOW()
        FROM wh_event_store WHERE stream_id = '{stream}' GROUP BY stream_id;
        """);
    }
    await using var ctx = CreateDbContext();

    var paged = await _walkAsync(ctx, new CoverageWalkLimits { EventsPerQuery = 7 }, cancellationToken);
    var whole = await _walkAsync(ctx, new CoverageWalkLimits(), cancellationToken);

    await Assert.That(paged).IsEquivalentTo([
        $"{LARGE_STREAM}:{OTHER}:27", $"{LARGE_STREAM}:{PERSPECTIVE}:17",
        $"00000000-0000-0000-0000-000000000002:{OTHER}:15"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("each gap counts every owed event of its stream, and the eviction is tested against the last of them");
    await Assert.That(whole).IsEquivalentTo(paged, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("where a page ends changes nothing about what the walk finds");
  }

  [Test]
  public async Task AWalkResumedInsideAStreamsPerspectives_NamesOnlyTheOnesAfterIt_AcrossItsPagesAsync(CancellationToken cancellationToken) {
    // The report cap filled on the stream's first perspective; the next call reads the stream again, over several pages.
    await using var conn = await _openAsync(cancellationToken);
    foreach (var perspective in new[] { "WalkResumeA", "WalkResumeB", "WalkResumeC" }) {
      await _associateAsync(conn, perspective);
    }
    await _appendAsync(conn, LARGE_STREAM, 25);
    await _appendAsync(conn, LAST_STREAM, 2);
    await using var ctx = CreateDbContext();
    var after = new PerspectiveCoverageGap { StreamId = Guid.Parse(LARGE_STREAM), PerspectiveName = "WalkResumeA", EventCount = 25 };

    var found = await _walkAsync(ctx, new CoverageWalkLimits { EventsPerQuery = 10 }, cancellationToken, after);

    await Assert.That(found).IsEquivalentTo([
        $"{LARGE_STREAM}:WalkResumeB:25", $"{LARGE_STREAM}:WalkResumeC:25",
        $"{LAST_STREAM}:WalkResumeA:2", $"{LAST_STREAM}:WalkResumeB:2", $"{LAST_STREAM}:WalkResumeC:2"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task AStreamThatIsGone_OrCovered_BeforeItsLastPage_IsNoGapAsync(CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LARGE_STREAM, 10);
    await _appendAsync(conn, LAST_STREAM, 10);
    await using var ctx = CreateDbContext();
    var coordinator = _coordinator(ctx);
    var limits = new CoverageWalkLimits { EventsPerQuery = 6 };

    var first = await coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, null, limits), cancellationToken);
    await _executeAsync(conn, $"DELETE FROM wh_event_store WHERE stream_id = '{LARGE_STREAM}'");
    var second = await coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, first.Next, limits), cancellationToken);
    await _executeAsync(conn, $"""
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT stream_id, '{PERSPECTIVE}', event_id, 0, NOW() FROM wh_event_store WHERE stream_id = '{LAST_STREAM}' AND version = 10
      """);
    var third = await coordinator.ReadCoverageWalkPageAsync(new CoverageWalkQuery(_settle, 100, null, second.Next, limits), cancellationToken);

    await Assert.That(first.Next!.Held.Select(h => (h.EventType, h.EventCount)).ToList()).IsEquivalentTo([(EVENT_TYPE, 6L)]);
    await Assert.That((second.Gaps.Count, second.Next!.StreamId)).IsEqualTo((0, Guid.Parse(LAST_STREAM)))
      .Because("a stream whose events are gone owes nothing, whatever an earlier page found in it");
    await Assert.That((third.Gaps.Count, third.Next)).IsEqualTo((0, (CoverageWalkPosition?)null))
      .Because("a stream folded while the walk was inside it is judged as it is at its last page");
  }

  [Test]
  [Arguments(1)]
  [Arguments(2)]
  public async Task APage_RunsOnlyWhileASlotIsFree_AndHoldsItForItsOwnTransactionAsync(int slots, CancellationToken cancellationToken) {
    await using var conn = await _openAsync(cancellationToken);
    await _associateAsync(conn, PERSPECTIVE);
    await _appendAsync(conn, LAST_STREAM, 1);
    var query = new CoverageWalkQuery(_settle, 100, null, null, new CoverageWalkLimits { MaxConcurrent = slots });
    var running = new List<(WorkCoordinationDbContext Ctx, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction Tx)>();
    await using var ctx = CreateDbContext();

    // Each running page is one whose transaction is still open, which is how a page in flight looks to every other.
    for (var i = 0; i < slots; i++) {
      var held = CreateDbContext();
      running.Add((held, await held.Database.BeginTransactionAsync(cancellationToken)));
      await Assert.That((await _coordinator(held).ReadCoverageWalkPageAsync(query, cancellationToken)).Refused).IsFalse();
    }
    var over = await _coordinator(ctx).ReadCoverageWalkPageAsync(query, cancellationToken);
    await running[0].Tx.RollbackAsync(cancellationToken);
    var once = await _coordinator(ctx).ReadCoverageWalkPageAsync(query, cancellationToken);
    var again = await _coordinator(ctx).ReadCoverageWalkPageAsync(query, cancellationToken);
    foreach (var (held, tx) in running) {
      await tx.DisposeAsync();
      await held.DisposeAsync();
    }

    await Assert.That((over.Refused, over.Gaps.Count, over.Next)).IsEqualTo((true, 0, (CoverageWalkPosition?)null))
      .Because("the service runs as many walks as it may, so this one reads nothing (#3349)");
    await Assert.That((once.Refused, once.Gaps.Count)).IsEqualTo((false, 1));
    await Assert.That(again.Refused).IsFalse().Because("a page's slot is free again as soon as its statement ends");
  }

  [Test]
  public async Task ANullQuery_IsRefusedAsync() {
    await using var ctx = CreateDbContext();

    await Assert.That(async () => await _coordinator(ctx).ReadCoverageWalkPageAsync(null!)).Throws<ArgumentNullException>();
  }

  // ---------------------------------------------------------------------------------------------

  // Every gap of one walk, as "stream:perspective:events", in the walk's order.
  private static async Task<List<string>> _walkAsync(
      WorkCoordinationDbContext ctx, CoverageWalkLimits limits, CancellationToken cancellationToken, PerspectiveCoverageGap? after = null) {
    await using var walk = new PerspectiveCoverageWalk(_coordinator(ctx), limits, "test-walk", admission: null);
    var found = await walk.RunAsync(_settle, 100, after, cancellationToken: cancellationToken);
    return [.. found.Gaps.Select(g => $"{g.StreamId}:{g.PerspectiveName}:{g.EventCount}")];
  }

  // The event store's rows and index entries this transaction's scans returned, which do not depend on the machine.
  private static async Task<long> _rowsReadAsync(WorkCoordinationDbContext ctx) {
    await using var cmd = ((NpgsqlConnection)ctx.Database.GetDbConnection()).CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(SUM(pg_stat_get_xact_tuples_returned(r.oid)), 0)::bigint FROM pg_class r
      WHERE r.oid = 'wh_event_store'::regclass
         OR r.oid IN (SELECT i.indexrelid FROM pg_index i WHERE i.indrelid = 'wh_event_store'::regclass)
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  // The bulk catch-up as the rebuild queue runs it: a coverage catch-up asks nothing of the rebuilder itself.
  private static Task<RebuildResult> _catchUpAsync(Instance instance, string perspective, CancellationToken cancellationToken) =>
    RebuildOperation.RunAsync(instance.Services, null!,
      new OperationRequest(Guid.CreateVersion7(), perspective, RebuildMode.CoverageCatchUp, null, new RebuildOrigin()), cancellationToken);

  // The key a walk's statement takes for its slot, computed as the driver computes it.
  private static long _walkSlot(int slot) => FnvHash64.Compute("whizbang-coverage-walk|public") + slot;

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, JsonContextRegistry.CreateCombinedOptions());

  private async Task<NpgsqlConnection> _openAsync(CancellationToken cancellationToken) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    return conn;
  }

  private static Task _associateAsync(NpgsqlConnection conn, string perspective, string eventType = EVENT_TYPE) =>
    _executeAsync(conn, $"""
      INSERT INTO wh_message_associations (message_type, normalized_message_type, association_type, target_name, service_name)
      VALUES ('{eventType}', '{eventType}', 'perspective', '{perspective}', 'svc-bounded-walk')
      ON CONFLICT DO NOTHING
      """);

  private static Task _appendAsync(NpgsqlConnection conn, string stream, int events, int flags = 0, string eventType = EVENT_TYPE,
      int fromVersion = 1) =>
    _executeAsync(conn, $"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, commit_sequence, flags)
      SELECT gen_random_uuid(), '{stream}', '{stream}', 'Bulk', '{eventType}', v, NOW() - INTERVAL '3 days', nextval('wh_commit_seq'), {flags}
      FROM generate_series({fromVersion}, {fromVersion + events - 1}) AS v
      """);

  /// <summary>
  /// Walks the store a statement at a time, as <c>PerspectiveCoverageWalk</c> does, on <paramref name="conn"/>: the gaps, and
  /// for each statement the rows of the event store it fetched. The counters are this session's own, read inside one
  /// transaction, so nothing another test does on the server is in them.
  /// </summary>
  private static async Task<(List<PerspectiveCoverageGap> Gaps, List<long> FetchedByPage)> _walkByPageAsync(
      NpgsqlConnection conn, IWorkCoordinator coordinator, CancellationToken cancellationToken) {
    var gaps = new List<PerspectiveCoverageGap>();
    var fetched = new List<long>();
    await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
    using var pinned = PinnedConnectionContext.Push(conn);
    CoverageWalkPosition? from = null;
    do {
      var before = await _fetchedAsync(conn);
      var page = await coordinator.ReadCoverageWalkPageAsync(
        new CoverageWalkQuery(_settle, 100 - gaps.Count, After: null, from, new CoverageWalkLimits()), cancellationToken);
      fetched.Add(await _fetchedAsync(conn) - before);
      await Assert.That(page.Refused).IsFalse().Because("premise: no other walk of this service runs");
      gaps.AddRange(page.Gaps);
      from = page.Next;
    } while (from is not null);
    return (gaps, fetched);
  }

  // The rows of the event store this session fetched in its open transaction, by a scan of the table or through an index.
  private static async Task<long> _fetchedAsync(NpgsqlConnection conn) {
    await using var cmd = new NpgsqlCommand(
      "SELECT pg_stat_get_xact_tuples_returned('wh_event_store'::regclass) + pg_stat_get_xact_tuples_fetched('wh_event_store'::regclass)", conn);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 600 };
    await cmd.ExecuteNonQueryAsync();
  }

  private static InboxMessage _inbox(Guid messageId) => new() {
    MessageId = messageId,
    HandlerName = "BoundedWalkHandler",
    Envelope = CreateTestEnvelope(messageId),
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[System.Text.Json.JsonElement]], Whizbang.Core",
    MessageType = "Contracts.BoundedWalkMessage, Contracts",
    StreamId = Guid.CreateVersion7(),
    IsEvent = false,
    Metadata = new EnvelopeMetadata { MessageId = Whizbang.Core.ValueObjects.MessageId.From(messageId), Hops = [] },
  };

  /// <summary>
  /// One instance of the service: its own pool of two connections, which the walk's coordinator, the heavy work admission
  /// and the message path all draw from, as they do in a host.
  /// </summary>
  private sealed class Instance : IAsyncDisposable {
    private readonly WalkSignal _signal = new();

    public Instance(string connectionString, StreamIntegrityOptions? options = null) {
      var builder = new NpgsqlDataSourceBuilder(new NpgsqlConnectionStringBuilder(connectionString) {
        MaxPoolSize = 2,
        Timeout = 5,   // how long a store that finds the pool taken waits before it fails: only a failing test spends it
        ApplicationName = "bounded-walk-" + Guid.NewGuid().ToString("N")[..12],
      }.ConnectionString);
      builder.ConfigureJsonOptions(JsonContextRegistry.CreateCombinedOptions());
      builder.UseVector();
      builder.UseLoggerFactory(LoggerFactory.Create(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(_signal)));
      DataSource = builder.Build();
      var contexts = new DbContextOptionsBuilder<WorkCoordinationDbContext>()
        .UseNpgsql(DataSource, npgsql => npgsql.UseWhizbangFunctions())
        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
        .Options;
      var services = new ServiceCollection();
      services.AddScoped(_ => new WorkCoordinationDbContext(contexts));
      services.AddScoped<IWorkCoordinator>(sp => _coordinator(sp.GetRequiredService<WorkCoordinationDbContext>()));
      services.AddSingleton<IPerspectiveRebuildRequestHandler>(Rebuilds);
      services.AddSingleton<TimeProvider>(Clock);
      services.AddSingleton(Options.Create(options ?? new StreamIntegrityOptions()));
      services.AddSingleton<IHeavyWorkAdmission>(new PostgresHeavyWorkAdmission(
        DataSource.OpenConnectionAsync, Options.Create(new HeavyWorkOptions { MaxConcurrent = 100, MaxBackendShare = 1 }), timeProvider: Clock) {
        Prefix = "bounded-walk-heavy-" + Guid.NewGuid().ToString("N")[..12] + "-",
      });
      Root = services.BuildServiceProvider();
      _scope = Root.CreateAsyncScope();
    }

    private readonly AsyncServiceScope _scope;
    private ServiceProvider Root { get; }
    public NpgsqlDataSource DataSource { get; }
    public CaptureRebuilds Rebuilds { get; } = new();
    public ArmedClock Clock { get; } = new();
    public Task WalkStarted => _signal.Started;
    public IServiceProvider Services => _scope.ServiceProvider;

    public async ValueTask DisposeAsync() {
      await _scope.DisposeAsync();
      await Root.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private sealed class CaptureRebuilds : IPerspectiveRebuildRequestHandler {
    public ConcurrentQueue<RebuildPerspectiveCommand> Requests { get; } = [];
    public ValueTask HandleAsync(RebuildPerspectiveCommand message, CancellationToken cancellationToken = default) {
      Requests.Enqueue(message);
      return ValueTask.CompletedTask;
    }
  }

  /// <summary>Completes when the data source sends a statement of the coverage walk: Npgsql logs a command as it starts.</summary>
  private sealed class WalkSignal : ILoggerProvider, ILogger {
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Started => _started.Task;
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (formatter(state, exception).Contains("WITH RECURSIVE walk(", StringComparison.Ordinal)) {
        _started.TrySetResult();
      }
    }
    public void Dispose() => _started.TrySetCanceled();
  }

  /// <summary>A fake clock that reports each timer armed on it, so a test advances past a wait instead of sleeping.</summary>
  private sealed class ArmedClock() : FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)) {
    private readonly Channel<TimeSpan> _armed = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
      var timer = base.CreateTimer(callback, state, dueTime, period);
      _armed.Writer.TryWrite(dueTime);
      return timer;
    }

    public async Task<TimeSpan> NextArmedAsync(TimeSpan timeout) {
      using var cts = new CancellationTokenSource(timeout);
      return await _armed.Reader.ReadAsync(cts.Token);
    }

    /// <summary>Lets every wait <paramref name="run"/> arms pass, starting with one already armed, until it completes.</summary>
    public async Task AdvanceUntilAsync(Task run, TimeSpan armed, TimeSpan timeout) {
      using var cts = new CancellationTokenSource(timeout);
      Advance(armed);
      while (!run.IsCompleted) {
        var next = _armed.Reader.WaitToReadAsync(cts.Token).AsTask();
        if (await Task.WhenAny(next, run) == run) {
          break;
        }
        await next;
        while (_armed.Reader.TryRead(out var due)) {
          Advance(due);
        }
      }
      await run;
    }
  }
}
