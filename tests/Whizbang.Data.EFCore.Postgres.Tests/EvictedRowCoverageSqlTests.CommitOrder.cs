// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3444: streams whose commit sequences are not in version order. An event that arrives late takes the next commit
/// sequence and, once its stream is stored in its origin's order, a low version, so the last event by version does not
/// hold the highest commit sequence. The eviction record named the last event's, the gap query compares the highest, and
/// the evicted row was reported, rebuilt and evicted again for good.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1955_AnEvictionRecordCoversTheHighestCommitSequenceFolded.sql</code-under-test>
public partial class EvictedRowCoverageSqlTests {
  private const string OTHER_TYPE = "Contracts.EvictedCoverageUnfoldedEvent";

  [Test]
  public async Task AStreamWhoseFirstVersionHasTheHighestCommitSequence_IsNoGapOnceEvicted_UntilAnEventArrivesAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedInvertedAsync(conn);

    await _foldAndEvictAsync(conn, stream, last);
    var recorded = await _foldedThroughAsync(conn, stream);
    var afterEviction = await _gapsAsync(ctx);
    await _seedEventAsync(conn, stream, 4, minutesAgo: 120);
    var afterANewEvent = await _gapsAsync(ctx);

    await Assert.That(await _rowExistsAsync(conn, stream)).IsFalse().Because("the arrangement must actually evict the row");
    await Assert.That(recorded).IsEqualTo(sequences[0])
      .Because("the row had folded the first version, which holds the highest commit sequence (#3444)");
    await Assert.That(afterEviction).IsEmpty().Because("the evicted row had folded every event of the stream");
    await Assert.That(afterANewEvent).IsEquivalentTo([stream]).Because("an event stored after the eviction is owed");
  }

  [Test]
  public async Task AnEventThatArrivesAfterTheEviction_AtALowerVersion_IsAGapAsync() {
    // The stamper gives commit sequences in the order events are stored, so a late event's is above every folded one
    // whatever its version.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    await _seedEventAsync(conn, stream, 2, minutesAgo: 240);
    var last = await _seedEventAsync(conn, stream, 3, minutesAgo: 240);
    await _foldAndEvictAsync(conn, stream, last);
    var before = await _gapsAsync(ctx);

    await _seedEventAsync(conn, stream, 1, minutesAgo: 120);

    await Assert.That(before).IsEmpty();
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([stream]).Because("the evicted row never folded the late event");
  }

  [Test]
  public async Task AnEventThatReturnsAfterTheEviction_AtALowerCommitSequence_IsNoGapAsync() {
    // Only a restore stores an event at a commit sequence it held before: the event was here, and was archived. A restore
    // flags the replay it owes itself; the audit adds no second rebuild of a row retention took.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    var archived = await _nextSequenceAsync(conn);
    var last = await _seedEventAsync(conn, stream, 2, minutesAgo: 240);
    await _foldAndEvictAsync(conn, stream, last);

    await _seedEventAsync(conn, stream, 1, minutesAgo: 120, commitSequence: archived);

    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  [Test]
  public async Task AnEventTheRowHadNotFolded_StaysAGap_WhenAnEarlierVersionHasAHigherCommitSequenceAsync() {
    // Version 3 is past the cursor and below version 1 in commit order: a record at the highest folded position would hide it.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    long[] sequences = [await _nextSequenceAsync(conn), await _nextSequenceAsync(conn), await _nextSequenceAsync(conn)];
    await _seedEventAsync(conn, stream, 1, minutesAgo: 240, commitSequence: sequences[2]);
    var last = await _seedEventAsync(conn, stream, 2, minutesAgo: 240, commitSequence: sequences[0]);
    await _seedEventAsync(conn, stream, 3, minutesAgo: 240, commitSequence: sequences[1]);

    await _foldAndEvictAsync(conn, stream, last);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences[1] - 1)
      .Because("the record stops below the lowest event the row had not folded");
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([stream]);
  }

  [Test]
  public async Task AnEventStillQueuedAtTheEviction_IsNotRecordedAsFoldedAsync() {
    // The late first version is still queued when the row goes. If its work is then lost, nothing else would report it.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedInvertedAsync(conn);
    await _queueAsync(conn, stream, version: 1);

    await _foldAndEvictAsync(conn, stream, last);
    var recorded = await _foldedThroughAsync(conn, stream);
    var whileQueued = await _gapsAsync(ctx);
    await _executeAsync(conn, $"DELETE FROM wh_perspective_events WHERE stream_id = '{stream}'");

    await Assert.That(recorded).IsEqualTo(sequences[2]).Because("versions 2 and 3 were folded, version 1 was not");
    await Assert.That(whileQueued).IsEmpty().Because("the queued work will fold it");
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([stream]);
  }

  [Test]
  public async Task AnEventOfATypeThePerspectiveDoesNotFold_DoesNotMoveTheRecordAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var stream = TrackedGuid.New().Value;
    var folded = await _nextSequenceAsync(conn);
    await _seedEventAsync(conn, stream, 1, minutesAgo: 240, eventType: OTHER_TYPE);
    var last = await _seedEventAsync(conn, stream, 2, minutesAgo: 240, commitSequence: folded);
    await _seedEventAsync(conn, stream, 3, minutesAgo: 240, eventType: OTHER_TYPE);

    await _foldAndEvictAsync(conn, stream, last);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(folded)
      .Because("a type the perspective starts to fold later must still be owed to it");
  }

  [Test]
  public async Task AJournaledEviction_RecordsTheHighestCommitSequenceOfTheEventsThePerspectiveFoldsAsync() {
    // The other writer agrees: a stream with events only of other types gets no record.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, _, sequences) = await _seedInvertedAsync(conn);
    await _seedEventAsync(conn, stream, 4, minutesAgo: 240, eventType: OTHER_TYPE);
    var queued = TrackedGuid.New().Value;
    var folded = await _nextSequenceAsync(conn);
    await _seedEventAsync(conn, queued, 1, minutesAgo: 240);
    await _seedEventAsync(conn, queued, 2, minutesAgo: 240, commitSequence: folded);
    await _queueAsync(conn, queued, version: 1);
    var unfolded = TrackedGuid.New().Value;
    await _seedEventAsync(conn, unfolded, 1, minutesAgo: 240, eventType: OTHER_TYPE);
    foreach (var id in new[] { stream, queued, unfolded }) {
      await _journalAsync(conn, id, minutesAgo: 180);
    }

    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()).DrainRowEvictionJournalAsync(10);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences[0]);
    await Assert.That(await _foldedThroughAsync(conn, queued)).IsEqualTo(folded).Because("queued work has not been folded");
    await Assert.That(await _foldedThroughAsync(conn, unfolded)).IsNull();
  }

  // ----- Cost -----

  [Test]
  public async Task AnEviction_ReadsOnlyTheEvictedStreamsEvents_WhateverTheStoreHoldsAsync() {
    const int STREAMS = 20_000;
    const int EVENTS = 10;
    const int EVICTED = 200;
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    await _executeAsync(conn, $$"""
      INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at)
      SELECT gen_random_uuid(), s.id, s.id, 'TestAggregate', '{{EVENT_TYPE}}', '{}'::jsonb, v, nextval('wh_commit_seq'), 0, NOW() - INTERVAL '4 hours'
      FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, {{STREAMS}})) s CROSS JOIN generate_series(1, {{EVENTS}}) AS v;
      INSERT INTO wh_perspective_cursors (stream_id, perspective_name, last_event_id, status, processed_at)
      SELECT stream_id, '{{PERSPECTIVE}}', event_id, 0, NOW() FROM wh_event_store WHERE version = {{EVENTS}};
      ANALYZE wh_event_store;
      ANALYZE wh_perspective_cursors;
      ANALYZE wh_message_associations;
      """);
    var plans = new List<string>();
    conn.Notice += (_, e) => plans.Add(e.Notice.MessageText);
    await _executeAsync(conn, """
      LOAD 'auto_explain';
      SET auto_explain.log_min_duration = 0;
      SET auto_explain.log_analyze = on;
      SET auto_explain.log_buffers = on;
      SET auto_explain.log_nested_statements = on;
      SET client_min_messages = log;
      """);
    await using var tx = await conn.BeginTransactionAsync();
    var before = await _eventStoreRowsReadAsync(conn);
    plans.Clear();

    await _executeAsync(conn, $"""
      SELECT _wh_evict_perspective_row_companions('{TABLE}',
        ARRAY(SELECT stream_id FROM wh_perspective_cursors ORDER BY stream_id LIMIT {EVICTED}))
      """);
    var explained = string.Join("\n", plans.Where(p => p.Contains("INSERT INTO") && p.Contains("wh_perspective_evictions")));
    var read = await _eventStoreRowsReadAsync(conn) - before;
    var recorded = await _scalarAsync(conn, "SELECT count(*) FROM wh_perspective_evictions");
    await tx.RollbackAsync();
    Console.WriteLine($"{read} event rows read for {EVICTED} evictions over {STREAMS * EVENTS} events\n{explained}");

    await Assert.That(recorded).IsEqualTo(EVICTED);
    await Assert.That(explained).DoesNotContain("Seq Scan on wh_event_store").And.IsNotEmpty();
    // A row for each event of an evicted stream, once for its record, and a few more for its last event and its departure.
    await Assert.That(read).IsLessThanOrEqualTo(EVICTED * (EVENTS + 6))
      .Because("the read is bounded by the evicted streams' own events, not by the store");
  }

  // ---------------------------------------------------------------------------------------------

  /// <summary>
  /// Three events the perspective folds whose first version holds the highest commit sequence, as a stream stored in its
  /// origin's order after a late arrival does. <c>Sequences</c> is in version order.
  /// </summary>
  private static async Task<(Guid Stream, Guid Last, long[] Sequences)> _seedInvertedAsync(NpgsqlConnection conn) {
    var stream = TrackedGuid.New().Value;
    long[] drawn = [await _nextSequenceAsync(conn), await _nextSequenceAsync(conn), await _nextSequenceAsync(conn)];
    long[] sequences = [drawn[2], drawn[0], drawn[1]];
    await _seedEventAsync(conn, stream, 1, minutesAgo: 240, commitSequence: sequences[0]);
    await _seedEventAsync(conn, stream, 2, minutesAgo: 300, commitSequence: sequences[1]);
    var last = await _seedEventAsync(conn, stream, 3, minutesAgo: 300, commitSequence: sequences[2]);
    return (stream, last, sequences);
  }

  /// <summary>The row and cursor a fold through <paramref name="last"/> leaves, then the expiry sweep that evicts the row.</summary>
  private static async Task _foldAndEvictAsync(NpgsqlConnection conn, Guid stream, Guid last) {
    await _seedRowAsync(conn, stream, updatedDaysAgo: 90);
    await _seedCursorAsync(conn, stream, last);
    await _executeAsync(conn, "SELECT reap_enrolled_perspective_rows()");
  }

  private static Task<long> _nextSequenceAsync(NpgsqlConnection conn) => _scalarAsync(conn, "SELECT nextval('wh_commit_seq')");

  private static Task _queueAsync(NpgsqlConnection conn, Guid stream, int version) => _executeAsync(conn, $"""
    INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at)
    SELECT gen_random_uuid(), stream_id, '{PERSPECTIVE}', event_id, 0, 1, 0, NOW()
    FROM wh_event_store WHERE stream_id = '{stream}' AND version = {version}
    """);

  private static async Task<long?> _foldedThroughAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = new NpgsqlCommand(
      "SELECT folded_through FROM wh_perspective_evictions WHERE stream_id = @s AND perspective_name = @n", conn);
    cmd.Parameters.AddWithValue("s", stream);
    cmd.Parameters.AddWithValue("n", PERSPECTIVE);
    return (long?)await cmd.ExecuteScalarAsync();
  }

  private static Task<long> _eventStoreRowsReadAsync(NpgsqlConnection conn) => _scalarAsync(conn, """
    SELECT COALESCE(SUM(pg_stat_get_xact_tuples_returned(r.oid) + pg_stat_get_xact_tuples_fetched(r.oid)), 0)::bigint FROM pg_class r
    WHERE r.oid = 'wh_event_store'::regclass
    """);
}
