// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2800: <c>claim_orphaned_perspective_events</c> orders and blocks a stream's queued work by the stream version each
/// row carries, a row without one (queued by an older instance) first, and the id only between rows of one version.
/// Ids derived inside a nested cascade sort by a hash, so every case is arranged with ids sorting against the stream's
/// order: by id, each would be claimed out of order.
/// </summary>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/923_APerspectiveClaimFollowsItsStreamsVersions.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/ConcurrentIndexBuild.cs</code-under-test>
[Category("Shard4")]
public class PerspectiveClaimStreamOrderSqlTests : EFCoreTestBase {
  private const string PERSPECTIVE = "claim_order_probe";

  [Test]
  public async Task TheClaim_TakesAStreamsWorkInItsVersionOrder_WhateverTheIdsAsync() {
    await using var s = await _scenarioAsync();
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("version 1 is the stream's head; by id the claim would take version 3, whose id sorts first");
  }

  [Test]
  public async Task AnEventBehindALeasedEarlierVersion_IsNotClaimed_ThoughItsIdSortsFirstAsync() {
    await using var s = await _scenarioAsync();
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);
    await s.LeaseElsewhereAsync(rows[2]);

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEquivalentTo([rows[1]])
      .Because("version 3 waits for version 2, leased to another instance, whatever its id");
  }

  [Test]
  public async Task AStreamWhoseOnlyClaimableWorkIsBehindALease_IsNotSelectedAsync() {
    await using var s = await _scenarioAsync();
    var rows = await s.QueueAsync(s.Stream, 1, 2);
    await s.LeaseElsewhereAsync(rows[1]);

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEmpty()
      .Because("version 2 is behind version 1's live lease, so the window finds nothing claimable on the stream");
  }

  [Test]
  public async Task WorkQueuedWithoutAVersion_IsClaimedBeforeTheStreamsVersionedWorkAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    var older = await s.QueueUnversionedAsync(s.Stream, tail: 900);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([older])
      .Because("an older instance's row carries no version and comes first, as every row was claimed before; by id the "
        + "versioned row would be taken first");
  }

  [Test]
  public async Task WorkQueuedWithoutAVersion_IsClaimedAmongItselfByIdAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueUnversionedAsync(s.Stream, tail: 902);
    var earlier = await s.QueueUnversionedAsync(s.Stream, tail: 901);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([earlier]).Because("between rows of one version the id is the tie-break");
  }

  [Test]
  public async Task TheRowBound_TakesAPrefixOfEachStream_NeverALaterEventWithoutAnEarlierOneAsync() {
    await using var s = await _scenarioAsync();
    var other = (Guid)TrackedGuid.New();
    var first = await s.QueueAsync(s.Stream, 1, 2, 3);
    var second = await s.QueueAsync(other, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 4);

    await Assert.That(claimed).Count().IsEqualTo(4).Because("precondition: the bound cuts the second stream");
    foreach (var stream in new[] { first, second }) {
      var taken = stream.Where(r => claimed.Contains(r.Value)).Select(r => r.Key).Order().ToList();
      await Assert.That(taken).IsEquivalentTo(Enumerable.Range(1, taken.Count).Select(v => (long)v).ToList())
        .Because("a stream is captured from its head: the bound never takes a version without every version before it");
    }
  }

  [Test]
  public async Task AnAppliedEarlierRow_DoesNotBlock_EvenWithItsLeaseStillLiveAsync() {
    await using var s = await _scenarioAsync();
    // Ids in the stream's order here, so the row behind the applied one is not merely ahead of it by id.
    var applied = await s.QueueWithIdAsync(s.Stream, tail: 101, version: 1);
    var next = await s.QueueWithIdAsync(s.Stream, tail: 102, version: 2);
    await s.LeaseElsewhereAsync(applied);
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE event_work_id = @w", ("w", applied));

    var claimed = await s.ClaimAsync(maxRows: 10);

    await Assert.That(claimed).IsEquivalentTo([next])
      .Because("a processed row (debug mode keeps it) was applied; it holds nothing back");
  }

  [Test]
  public async Task OnceTheIndexesAreBuilt_TheWalkAndItsProbesReadTheStreamOrderIndexesAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, [.. Enumerable.Range(1, 300).Select(v => (long)v)]);
    // A queue of other streams beside it, so the planner prices the table as a queue and not as a page it may scan whole,
    // in the shape both indexes are for (#2887): each stream's events fan out to several perspectives, each with a history
    // on the stream, and a stream holds more work than one claim takes. A probe then reads one range of
    // idx_perspective_stream_probe, where idx_perspective_stream_order would read every perspective's rows of the stream
    // and the unique key every version of the perspective, and the walk stops at the bound in the stream's order instead
    // of reading the stream whole to sort it. With one perspective and one version per stream, all three indexes priced a
    // probe at one row and the planner took whichever had the shallower tree after the page splits of that run's random
    // ids; with streams no deeper than the bound, reading the whole stream and sorting it is the cheaper walk.
    await s.ExecAsync("""
      INSERT INTO wh_perspective_events
        (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority, stream_version)
      SELECT gen_random_uuid(), stream.id, 'claim_order_background_' || perspective, event.id, 0, 1, 0, NOW(), 150, event.version
      FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 200)) AS stream
      CROSS JOIN LATERAL (
        SELECT gen_random_uuid() AS id, version FROM generate_series(1, 10) AS version WHERE stream.id IS NOT NULL) AS event
      CROSS JOIN generate_series(1, 10) AS perspective
      """);
    await s.ExecAsync("VACUUM (ANALYZE) wh_perspective_events");

    // A tenth of a background stream's 100 rows.
    var plans = await s.ClaimPlansAsync(maxRows: 10);

    var claim = plans.Single(p => p.Contains("Update on wh_perspective_events", StringComparison.Ordinal));
    await Assert.That(claim).Contains("Index Scan using idx_perspective_stream_order on wh_perspective_events pe")
      .Because("the walk reads the stream in its version order from the index, never the whole stream sorted");
    await Assert.That(claim).Contains("on idx_perspective_stream_probe").Or.Contains("using idx_perspective_stream_probe")
      .Because("each ordering probe reads the perspective's rows before one as a range of the index");
    // #2958: the window's index is split by intake owner; this queue's work records none, so the window reads the
    // no-owner half, which covers the version as the single index did.
    await Assert.That(claim).Contains("Index Only Scan using idx_perspective_event_no_intake")
      .Because("the window reads each row's version from the index it walks");
    await Assert.That(claim).DoesNotContain("using idx_perspective_stream_pending").And.DoesNotContain("on idx_perspective_stream_pending")
      .Because("the plan, not the query text, which names the earlier index in its comments");
    await Assert.That(claim).DoesNotContain("using idx_perspective_event_order").And.DoesNotContain("on idx_perspective_event_order");
  }

  [Test]
  public async Task BeforeTheIndexesAreBuilt_TheClaimKeepsItsEarlierShape_ReadingWhatItLeasesAsync() {
    await using var s = await _scenarioAsync(indexesBuilt: false);
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);
    var plans = await s.ClaimPlansAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[3]])
      .Because("between the migration and the build of its indexes the claim runs its earlier query unchanged, which "
        + "takes the stream by id; the stream-order query without its indexes would read every stream it selects whole");
    var claim = plans.Single(p => p.Contains("Update on wh_perspective_events", StringComparison.Ordinal));
    await Assert.That(claim).Contains("Index Scan using idx_perspective_stream_pending")
      .Or.Contains("Bitmap Index Scan on idx_perspective_stream_pending")
      .Because("the earlier query walks the stream by the index it was written for");
  }

  [Test]
  public async Task ASecondClaimOnTheSameSession_DoesNotReadTheCatalogAgainAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1, 2, 3);
    _ = await s.ClaimAsync(maxRows: 1);

    var plans = await s.ClaimPlansAsync(maxRows: 1);

    await Assert.That(plans.Where(p => p.Contains("pg_index", StringComparison.Ordinal)).ToList()).IsEmpty()
      .Because("once a session has seen both indexes valid it keeps that fact: a valid index stays valid until a "
        + "migration changes it, and the claim is a hot path that must not read the catalog on every call");
    await Assert.That(plans.Any(p => p.Contains("Update on wh_perspective_events", StringComparison.Ordinal))).IsTrue()
      .Because("precondition: the second claim ran");
  }

  [Test]
  public async Task AnIndexDroppedAfterTheSessionSawItValid_TheClaimFallsBack_AndDoesNotFail_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    _ = await s.ClaimAsync(maxRows: 1);
    await s.ExecAsync("DROP INDEX idx_perspective_stream_probe");
    var other = (Guid)TrackedGuid.New();
    var rows = await s.QueueAsync(other, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[3]])
      .Because("without its probe index the claim keeps its earlier query (which takes the stream by id) instead of "
        + "running the stream-order one on an index that is not there");
  }

  [Test]
  public async Task AnIndexRebuiltUnderItsName_IsCheckedAgain_AndUsedOnceValid_LockInAsync() {
    await using var s = await _scenarioAsync();
    await s.QueueAsync(s.Stream, 1);
    _ = await s.ClaimAsync(maxRows: 1);
    await s.ExecAsync("DROP INDEX idx_perspective_stream_probe");
    await using (var build = new NpgsqlConnection(ConnectionString)) {
      await build.OpenAsync();
      await ConcurrentIndexBuild.EnsureAsync(build, "public",
        ConcurrentIndexBuild.FrameworkIndexes.Single(i => i.Name == "idx_perspective_stream_probe"), 120);
    }
    var other = (Guid)TrackedGuid.New();
    var rows = await s.QueueAsync(other, 1, 2, 3);

    var plans = await s.ClaimPlansAsync(maxRows: 1);
    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(plans.Any(p => p.Contains("pg_index", StringComparison.Ordinal))).IsTrue()
      .Because("the rebuilt index is another index under the same name, so the session checks it before trusting it");
    await Assert.That(claimed).IsEquivalentTo([rows[1]]).Because("once it is valid the claim takes the stream in version order");
  }

  [Test]
  public async Task AnIndexPresentButNotYetValid_KeepsTheEarlierQuery_AndIsNotRemembered_LockInAsync() {
    await using var s = await _scenarioAsync();
    // A concurrent build in progress (or interrupted) leaves the index in the catalog but not valid.
    await s.ExecAsync("""
      UPDATE pg_index SET indisvalid = FALSE WHERE indexrelid = 'idx_perspective_stream_probe'::regclass
      """);
    var rows = await s.QueueAsync(s.Stream, 1, 2, 3);

    var claimed = await s.ClaimAsync(maxRows: 1);

    await Assert.That(claimed).IsEquivalentTo([rows[3]]).Because("an index not yet valid serves no read: the earlier query runs");
    await Assert.That(await s.ScalarAsync<string?>("SELECT current_setting('whizbang.claim_stream_order_ready', TRUE)") ?? "")
      .IsEqualTo("").Because("a pair not yet valid is not remembered, so the session sees the build finish");

    await s.ExecAsync("""
      UPDATE pg_index SET indisvalid = TRUE WHERE indexrelid = 'idx_perspective_stream_probe'::regclass
      """);
    // The first stream is done, so the next claim can only take the second one.
    await s.ExecAsync("UPDATE wh_perspective_events SET processed_at = NOW() WHERE stream_id = @s", ("s", s.Stream));
    var other = (Guid)TrackedGuid.New();
    var later = await s.QueueAsync(other, 1, 2, 3);

    await Assert.That(await s.ClaimAsync(maxRows: 1)).IsEquivalentTo([later[1]])
      .Because("once valid, the next call on the same session takes the stream in version order");
  }

  private ServiceProvider _services() {
    var services = new ServiceCollection();
    services.AddScoped(_ => CreateDbContext());
    return services.BuildServiceProvider();
  }

  // ===== Helpers =====

  /// <summary>A scenario on the queue as a running service has it: the indexes built after the migrations are built.</summary>
  private async Task<Scenario> _scenarioAsync(bool indexesBuilt = true) {
    var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    if (indexesBuilt) {
      await using var scope = _services().CreateAsyncScope();
      await new FrameworkIndexBuildMaintenanceStep(typeof(WorkCoordinationDbContext)).RunAsync(scope.ServiceProvider, CancellationToken.None);
    }
    return new Scenario(conn);
  }

  private sealed class Scenario(NpgsqlConnection conn) : IAsyncDisposable {
    public ValueTask DisposeAsync() => conn.DisposeAsync();

    private readonly string _prefix = ((Guid)TrackedGuid.New()).ToString("D")[..19];
    private int _next = 500;
    public Guid Stream { get; } = (Guid)TrackedGuid.New();
    public Guid Instance { get; } = (Guid)TrackedGuid.New();

    /// <summary>A version 7 id of the scenario's millisecond, ordered by its last digits.</summary>
    private Guid _id(int tail) => Guid.Parse($"{_prefix}8000-{tail:D12}");

    /// <summary>
    /// Queues one work row per version on <paramref name="stream"/>, unleased, with ids that sort against the versions;
    /// returns each version's work id.
    /// </summary>
    public async Task<Dictionary<long, Guid>> QueueAsync(Guid stream, params long[] versions) {
      var rows = new Dictionary<long, Guid>();
      _next -= versions.Length + 1;
      foreach (var version in versions) {
        rows[version] = await _queueAsync(stream, _id(_next + versions.Length - (int)version + 1), version);
      }
      return rows;
    }

    /// <summary>Queues one row without a version, as an older instance queues it.</summary>
    public Task<Guid> QueueUnversionedAsync(Guid stream, int tail) => _queueAsync(stream, _id(tail), null);

    /// <summary>Queues one row at <paramref name="version"/> with the id the tail gives it.</summary>
    public Task<Guid> QueueWithIdAsync(Guid stream, int tail, long version) => _queueAsync(stream, _id(tail), version);

    private async Task<Guid> _queueAsync(Guid stream, Guid eventId, long? version) {
      var work = (Guid)TrackedGuid.New();
      await ExecAsync("""
        INSERT INTO wh_perspective_events
          (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at, priority, stream_version)
        VALUES (@w, @s, @p, @e, compute_partition(@s, 10000), 1, 0, NOW() - INTERVAL '1 minute', 150, @v)
        """, ("w", work), ("s", stream), ("p", PERSPECTIVE), ("e", eventId),
        ("v", version is { } v ? v : DBNull.Value));
      return work;
    }

    public Task LeaseElsewhereAsync(Guid work) => ExecAsync(
      "UPDATE wh_perspective_events SET instance_id = @i, lease_expiry = NOW() + INTERVAL '5 minutes' WHERE event_work_id = @w",
      ("i", (Guid)TrackedGuid.New()), ("w", work));

    public async Task<List<Guid>> ClaimAsync(int maxRows) {
      var claimed = new List<Guid>();
      await using var cmd = new NpgsqlCommand(
        "SELECT event_work_id FROM claim_orphaned_perspective_events(@i, NOW() + INTERVAL '5 minutes', NOW(), 10, 0, 1, @r, FALSE, NULL)", conn);
      cmd.Parameters.AddWithValue("i", Instance);
      cmd.Parameters.AddWithValue("r", maxRows);
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) {
        claimed.Add(r.GetGuid(0));
      }
      return claimed;
    }

    /// <summary>The plans of every statement one claim runs, as auto_explain logs them, with the claim rolled back.</summary>
    public async Task<List<string>> ClaimPlansAsync(int maxRows) {
      var plans = new List<string>();
      void Capture(object? _, NpgsqlNoticeEventArgs e) => plans.Add(e.Notice.MessageText);
      await using var transaction = await conn.BeginTransactionAsync();
      await ExecAsync("LOAD 'auto_explain'; SET LOCAL auto_explain.log_min_duration = 0; SET LOCAL auto_explain.log_nested_statements = on; "
        + "SET LOCAL auto_explain.log_analyze = on; SET LOCAL auto_explain.log_timing = off; SET LOCAL client_min_messages = log");
      conn.Notice += Capture;
      try {
        await ClaimAsync(maxRows);
      } finally {
        conn.Notice -= Capture;
        await transaction.RollbackAsync();
      }
      return plans;
    }

    public async Task<T?> ScalarAsync<T>(string sql) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      var value = await cmd.ExecuteScalarAsync();
      return value is DBNull or null ? default : (T)value;
    }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] args) {
      await using var cmd = new NpgsqlCommand(sql, conn);
      foreach (var (name, value) in args) {
        if (value is DBNull) {
          cmd.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Bigint) { Value = DBNull.Value });
        } else {
          cmd.Parameters.AddWithValue(name, value);
        }
      }
      await using var r = await cmd.ExecuteReaderAsync();
      while (await r.ReadAsync()) { /* drain */ }
    }
  }
}
