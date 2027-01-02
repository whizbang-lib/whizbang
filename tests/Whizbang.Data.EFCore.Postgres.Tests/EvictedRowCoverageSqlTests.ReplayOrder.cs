// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3524: received streams a replay folds out of version order. A rebuild leaves the cursor on the last event it folded,
/// which need not be the highest version, and every folded event above it was taken for one the row had not folded: the
/// record was set below them, and the evicted row was reported, rebuilt and evicted again for good.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1985_AnEvictionJudgesWhatWasFoldedInReplayOrder.sql</code-under-test>
public partial class EvictedRowCoverageSqlTests {
  private static readonly Guid _origin = TrackedGuid.New().Value;

  [Test]
  [Arguments(1)]
  [Arguments(2)]
  public async Task AReceivedStreamWithNoOriginVersions_RebuiltOutOfVersionOrder_IsNoGapOnceEvictedAsync(int rule) {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    await _streamOrderRuleAsync(conn, rule);
    var (stream, last, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);

    await _rebuildAndEvictAsync(conn, stream, last);

    await Assert.That(await _rowExistsAsync(conn, stream)).IsFalse().Because("the arrangement must actually evict the row");
    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max())
      .Because("the rebuild folded every event, the cursor's being the last of them in replay order (#3524)");
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
    await Assert.That(await _ruleOfRecordAsync(conn, stream)).IsEqualTo(2L);
  }

  [Test]
  public async Task AnEventThatArrivesAfterTheEviction_OfAStreamReplayedOutOfVersionOrder_IsAGapAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, _) = await _seedReplayedOutOfVersionOrderAsync(conn);
    await _rebuildAndEvictAsync(conn, stream, last);
    var before = await _gapsAsync(ctx);

    await _seedReceivedAsync(conn, stream, 5, originSequence: 15, minutesAgo: 120);

    await Assert.That(before).IsEmpty();
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([stream]);
  }

  [Test]
  [Arguments(50)]   // after the cursor's event in replay order
  [Arguments(15)]   // before it: only the time it was stored tells that the replay had not read it
  public async Task AnEventStoredAfterTheReplayAndBeforeTheEviction_StaysAGapAsync(long originSequence) {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, _) = await _seedReplayedOutOfVersionOrderAsync(conn);
    var late = await _nextSequenceAsync(conn);
    await _seedReceivedAsync(conn, stream, 5, originSequence, minutesAgo: 120, commitSequence: late);

    await _rebuildAndEvictAsync(conn, stream, last, rebuiltMinutesAgo: 180);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(late - 1)
      .Because("the record stops below the event the replay never read");
    await Assert.That(await _gapsAsync(ctx)).IsEquivalentTo([stream]);
  }

  [Test]
  public async Task AnEventAReplayReadThrough_IsFolded_WhateverTheCursorsTimeSaysAsync() {
    // A batched completion moves the replay's frontier and leaves processed_at where it was.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);

    await _rebuildAndEvictAsync(conn, stream, last, rebuiltMinutesAgo: 600, replayedThrough: sequences.Max());

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max());
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  [Test]
  public async Task ALiveCursorAtTheHighestVersion_CoversTheEventsTheReplayOrderPutsAfterItAsync() {
    // Folded as the events arrived, the cursor stands on the highest version: events a replay would fold later are folded.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, _, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);
    var highest = await _eventAtAsync(conn, stream, version: 4);

    await _rebuildAndEvictAsync(conn, stream, highest);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max());
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  [Test]
  public async Task AStreamMixingEventsWithAndWithoutAnOriginVersion_IsJudgedInTheOrderTheReplayUsesAsync() {
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    await _streamOrderRuleAsync(conn, 2);
    var stream = TrackedGuid.New().Value;
    // Rule 2: the versioned events in version order (A, D), each other one before the first of them it precedes by commit
    // sequence. Replay order: A, C, D, B. Stored at versions 1, 2, 3, 4 as A, B, C, D, with a local event between.
    var a = await _seedReceivedAsync(conn, stream, 1, originSequence: 10, minutesAgo: 240, originVersion: 1);
    var b = await _seedReceivedAsync(conn, stream, 2, originSequence: 40, minutesAgo: 240);
    var c = await _seedReceivedAsync(conn, stream, 3, originSequence: 20, minutesAgo: 240);
    await _seedEventAsync(conn, stream, 4, minutesAgo: 240);
    var d = await _seedReceivedAsync(conn, stream, 5, originSequence: 30, minutesAgo: 240, originVersion: 2);
    var order = await _replayOrderAsync(conn, stream);

    await _rebuildAndEvictAsync(conn, stream, b);

    await Assert.That(order).IsEquivalentTo([a, c, d, b], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("precondition: the replay folds the stream in this order");
    await Assert.That(await _foldedThroughAsync(conn, stream))
      .IsEqualTo(await _scalarAsync(conn, $"SELECT max(commit_sequence) FROM wh_event_store WHERE stream_id = '{stream}'"));
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  [Test]
  public async Task AReceivedEventStillQueued_IsNotRecordedAsFolded_ThoughItsPlaceIsBeforeTheCursorAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);
    await _queueAsync(conn, stream, version: 4);

    await _rebuildAndEvictAsync(conn, stream, last);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences[3] - 1);
  }

  [Test]
  public async Task AnEventOfAnotherType_TakesNoPartInTheOrderAsync() {
    // The replay reads only the types the perspective folds, and orders what it read.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);
    await _seedReceivedAsync(conn, stream, 5, originSequence: 1, minutesAgo: 240, eventType: OTHER_TYPE);

    await _rebuildAndEvictAsync(conn, stream, last);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max());
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  [Test]
  public async Task AJournaledEviction_OfAStreamReplayedOutOfVersionOrder_CoversItAsync() {
    // The journal's writer has no cursor and reads no order: what was stored before the eviction and is not queued was folded.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, _, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);
    await _journalAsync(conn, stream, minutesAgo: 180);

    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions()).DrainRowEvictionJournalAsync(10);

    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max());
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
  }

  // ----- Records written too low before -----

  [Test]
  public async Task ALowRecordOfTheVersionRule_IsNotRaised_AndHealsWithOneRebuildAsync() {
    // The record does not say where the cursor stood, so it reads like one that stopped below an event lost from the queue.
    // Raising it could hide that event. Reported, rebuilt and evicted once more, it is right.
    await using var ctx = CreateDbContext();
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (stream, last, sequences) = await _seedReplayedOutOfVersionOrderAsync(conn);
    await _executeAsync(conn, $"""
      INSERT INTO wh_perspective_evictions (stream_id, perspective_name, folded_through, evicted_at, position_rule)
      VALUES ('{stream}', '{PERSPECTIVE}', {sequences[2] - 1}, NOW() - INTERVAL '100 minutes', 1)
      """);

    var reported = await _gapsAsync(ctx);
    var unraised = await _foldedThroughAsync(conn, stream);
    await _rebuildAndEvictAsync(conn, stream, last);

    await Assert.That(reported).IsEquivalentTo([stream]);
    await Assert.That(unraised).IsEqualTo(sequences[2] - 1);
    await Assert.That(await _gapsAsync(ctx)).IsEmpty();
    await Assert.That(await _foldedThroughAsync(conn, stream)).IsEqualTo(sequences.Max());
  }

  // ----- The one order, and its cost -----

  [Test]
  public async Task ThePlacesAnEvictionReads_AreThoseOfTheOneOrder_AndAreReadOnlyWhereTheyCanMatterAsync() {
    await using var conn = await _openAsync();
    await _arrangeAsync(conn);
    var (received, _, _) = await _seedReplayedOutOfVersionOrderAsync(conn);
    var local = TrackedGuid.New().Value;
    await _seedEventAsync(conn, local, 1, minutesAgo: 240);
    await _seedEventAsync(conn, local, 2, minutesAgo: 240);

    var differing = await _scalarAsync(conn, $"""
      SELECT count(*)
      FROM wh_received_stream_order('{received}', _wh_stream_order_version_first(), ARRAY['{EVENT_TYPE}']) o
      FULL JOIN _wh_replay_places_past('{received}', 2, ARRAY['{EVENT_TYPE}']) p ON p.event_id = o.event_id
      WHERE p.place IS DISTINCT FROM o.ordered_version
      """);
    Task<long> placesAsync(Guid stream, int version, string types) =>
      _scalarAsync(conn, $"SELECT count(*) FROM _wh_replay_places_past('{stream}', {version}, {types})");

    await Assert.That(differing).IsEqualTo(0L);
    await Assert.That(await placesAsync(received, 2, $"ARRAY['{EVENT_TYPE}']")).IsEqualTo(4L);
    await Assert.That(await placesAsync(received, 4, $"ARRAY['{EVENT_TYPE}']")).IsEqualTo(0L).Because("no event is past the cursor by version");
    await Assert.That(await placesAsync(received, 2, $"ARRAY['{OTHER_TYPE}']")).IsEqualTo(0L);
    await Assert.That(await placesAsync(received, 2, "NULL")).IsEqualTo(0L).Because("a perspective that folds nothing is owed nothing");
    await Assert.That(await placesAsync(local, 1, $"ARRAY['{EVENT_TYPE}']")).IsEqualTo(0L).Because("a local stream is folded in version order");
  }

  // ---------------------------------------------------------------------------------------------

  /// <summary>
  /// Four received events with no origin stream version. Replay order is versions 1, 4, 3, 2 (by the origin's commit
  /// sequence), so a rebuild leaves the cursor on version 2. <c>Sequences</c> is in version order, and out of it.
  /// </summary>
  private static async Task<(Guid Stream, Guid Last, long[] Sequences)> _seedReplayedOutOfVersionOrderAsync(NpgsqlConnection conn) {
    var stream = TrackedGuid.New().Value;
    long[] drawn = [await _nextSequenceAsync(conn), await _nextSequenceAsync(conn), await _nextSequenceAsync(conn), await _nextSequenceAsync(conn)];
    long[] sequences = [drawn[1], drawn[0], drawn[3], drawn[2]];
    await _seedReceivedAsync(conn, stream, 1, originSequence: 10, minutesAgo: 240, commitSequence: sequences[0]);
    var last = await _seedReceivedAsync(conn, stream, 2, originSequence: 40, minutesAgo: 240, commitSequence: sequences[1]);
    await _seedReceivedAsync(conn, stream, 3, originSequence: 30, minutesAgo: 240, commitSequence: sequences[2]);
    await _seedReceivedAsync(conn, stream, 4, originSequence: 20, minutesAgo: 240, commitSequence: sequences[3]);
    return (stream, last, sequences);
  }

  private static async Task<Guid> _seedReceivedAsync(
      NpgsqlConnection conn, Guid stream, int version, long originSequence, int minutesAgo, long? originVersion = null,
      long? commitSequence = null, string eventType = EVENT_TYPE) {
    var id = await _seedEventAsync(conn, stream, version, minutesAgo, eventType, commitSequence);
    await _executeAsync(conn, $"""
      UPDATE wh_event_store SET origin_service_id = '{_origin}', origin_commit_sequence = {originSequence},
        origin_stream_version = {originVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}
      WHERE event_id = '{id}'
      """);
    return id;
  }

  /// <summary>The row and cursor a rebuild through <paramref name="last"/> leaves, then the expiry sweep that evicts the row.</summary>
  private static async Task _rebuildAndEvictAsync(
      NpgsqlConnection conn, Guid stream, Guid last, int rebuiltMinutesAgo = 0, long? replayedThrough = null) {
    await _seedRowAsync(conn, stream, updatedDaysAgo: 90);
    await _seedCursorAsync(conn, stream, last);
    await _executeAsync(conn, $"""
      UPDATE wh_perspective_cursors SET processed_at = NOW() - INTERVAL '{rebuiltMinutesAgo} minutes',
        replayed_through_commit_sequence = {replayedThrough?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}
      WHERE stream_id = '{stream}'
      """);
    await _executeAsync(conn, "SELECT reap_enrolled_perspective_rows()");
  }

  private static Task _streamOrderRuleAsync(NpgsqlConnection conn, int rule) => _executeAsync(conn, rule == 2
    ? """
      INSERT INTO wh_settings (setting_key, setting_value, value_type) VALUES ('stream_order_rule', '2', 'integer')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = '2'
      """
    : "DELETE FROM wh_settings WHERE setting_key = 'stream_order_rule'");

  private static Task<long> _ruleOfRecordAsync(NpgsqlConnection conn, Guid stream) =>
    _scalarAsync(conn, $"SELECT position_rule FROM wh_perspective_evictions WHERE stream_id = '{stream}'");

  private static async Task<Guid> _eventAtAsync(NpgsqlConnection conn, Guid stream, int version) {
    await using var cmd = new NpgsqlCommand($"SELECT event_id FROM wh_event_store WHERE stream_id = '{stream}' AND version = {version}", conn);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The stream's received events in the order a replay folds them.</summary>
  private static async Task<Guid[]> _replayOrderAsync(NpgsqlConnection conn, Guid stream) {
    await using var cmd = new NpgsqlCommand($"""
      SELECT array_agg(event_id ORDER BY ordered_version)
      FROM wh_received_stream_order('{stream}', _wh_stream_order_version_first(), ARRAY['{EVENT_TYPE}'])
      """, conn);
    return (Guid[])(await cmd.ExecuteScalarAsync())!;
  }
}
