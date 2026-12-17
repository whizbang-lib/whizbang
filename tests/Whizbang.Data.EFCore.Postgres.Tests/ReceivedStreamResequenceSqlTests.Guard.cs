// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3133: the re-sequence's convergence guard, against a real database. Each stream a declaring run re-sequences records,
/// on its stream ledger row, when it was last re-sequenced, how many events moved, the received events it held then, and
/// how many times in a row it has been re-sequenced with no new received events since the time before. A run bounded by
/// <see cref="ReceivedStreamResequenceRequest.MaxRepeatsWithoutNewEvents"/> holds a stream that comes back past the bound:
/// it is reported, left in its stored order and not rewound again, until a new received event reaches it.
/// </summary>
/// <remarks>
/// Each test stores its stream back out of order between passes without a new received event, the shape of a stream that
/// never settles whatever the cause; the guard reads only the received events a stream holds, so it holds whatever the
/// order rule is.
/// </remarks>
/// <docs>operations/infrastructure/resequencing-received-streams#on-a-schedule</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1395_AReSequencedStreamThatComesBackWithoutNewEventsIsHeld.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresReceivedStreamResequencer.cs</code-under-test>
public partial class ReceivedStreamResequenceSqlTests {
  /// <summary>What a stream's ledger row records of its re-sequences.</summary>
  private sealed record GuardRow(bool Resequenced, int? Moved, long? ReceivedEvents, int? Repeats, bool Held);

  [Test]
  public async Task Guard_AStreamReSequencedAgainWithNoNewReceivedEvents_IsRecordedAsARepeat_AndAnUnboundedRunNeverHoldsItAsync() {
    await using var conn = await _openAsync();
    var (stream, stored) = await _guardedStreamAsync(conn);

    var first = await _resequencer().ResequenceAsync(_request());
    var afterFirst = await _guardRowAsync(conn, stream);
    await _storeInOrderAsync(conn, stream, stored);
    var second = await _resequencer().ResequenceAsync(_request());
    var afterSecond = await _guardRowAsync(conn, stream);
    await _storeInOrderAsync(conn, stream, stored);
    var third = await _resequencer().ResequenceAsync(_request());

    await Assert.That(first.Resequenced.Single().Repeats).IsEqualTo(0).Because("the stream was never re-sequenced before");
    await Assert.That(afterFirst).IsEqualTo(new GuardRow(true, 3, 3, 0, false));
    await Assert.That(second.Resequenced.Single().Repeats).IsEqualTo(1)
      .Because("it came back with no new received event since its previous re-sequence");
    await Assert.That(afterSecond).IsEqualTo(new GuardRow(true, 3, 3, 1, false));
    await Assert.That(third.Resequenced.Single().Repeats).IsEqualTo(2)
      .Because("a run that names no bound records the repeats and holds nothing: an operator's run is never held");
    await Assert.That(await _guardRowAsync(conn, stream)).IsEqualTo(new GuardRow(true, 3, 3, 2, false));
  }

  [Test]
  public async Task Guard_PastTheBound_AStreamIsHeld_NotRewoundAgain_AndReportedEveryPassAsync() {
    await using var conn = await _openAsync();
    var (stream, stored) = await _guardedStreamAsync(conn);
    var bounded = _request() with { MaxRepeatsWithoutNewEvents = 1 };

    _ = await _resequencer().ResequenceAsync(bounded);
    await _storeInOrderAsync(conn, stream, stored);
    var repeat = await _resequencer().ResequenceAsync(bounded);
    await _storeInOrderAsync(conn, stream, stored);
    await _executeAsync(conn, "UPDATE wh_perspective_cursors SET status = 2 WHERE stream_id = $1", stream);
    var held = await _resequencer().ResequenceAsync(bounded);
    var stillHeld = await _resequencer().ResequenceAsync(bounded);

    await Assert.That(repeat.Resequenced.Single().Repeats).IsEqualTo(1).Because("one repeat is within the bound");
    await Assert.That(held.Resequenced).IsEmpty();
    await Assert.That(held.Skipped).IsEquivalentTo([new StreamLeftAlone(stream, ResequenceSkipReason.Held) { NewlyHeld = true }]);
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo(stored, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a held stream is left in its stored order");
    await Assert.That(await _cursorStatusAsync(conn, stream, P1) & REWIND_REQUIRED).IsEqualTo(0)
      .Because("a held stream's perspectives are not rewound again");
    await Assert.That(await _guardRowAsync(conn, stream)).IsEqualTo(new GuardRow(true, 3, 3, 1, true))
      .Because("a hold is not a re-sequence: the record of the last one stands, and the hold is marked");
    await Assert.That(stillHeld.Skipped).IsEquivalentTo([new StreamLeftAlone(stream, ResequenceSkipReason.Held) { NewlyHeld = false }])
      .Because("the window still marks it, so every pass reports it, and only the first says it is newly held");
  }

  [Test]
  public async Task Guard_ANewReceivedEventBetweenPasses_ResetsTheCount_AndReleasesAHeldStreamAsync() {
    await using var conn = await _openAsync();
    var (stream, stored) = await _guardedStreamAsync(conn);
    var bounded = _request() with { MaxRepeatsWithoutNewEvents = 0 };

    _ = await _resequencer().ResequenceAsync(bounded);
    await _storeInOrderAsync(conn, stream, stored);
    var held = await _resequencer().ResequenceAsync(bounded);
    // A late event of the same origin arrives: stored last, its position before every other event's.
    await _seedAsync(conn, stream, new Seed(_newId(), 4, _originA, 5));
    var released = await _resequencer().ResequenceAsync(bounded);

    await Assert.That(held.Skipped.Single().Reason).IsEqualTo(ResequenceSkipReason.Held).Because("a bound of zero holds the first repeat");
    await Assert.That(released.Resequenced.Single().Repeats).IsEqualTo(0)
      .Because("a new received event since the previous re-sequence starts the count again");
    await Assert.That(await _guardRowAsync(conn, stream)).IsEqualTo(new GuardRow(true, 4, 4, 0, false))
      .Because("the hold is released and the record is of this re-sequence");
  }

  [Test]
  public async Task Guard_ALocalEventBetweenPasses_IsNoNewReceivedEvent_AndTheCountGoesOnAsync() {
    await using var conn = await _openAsync();
    var (stream, stored) = await _guardedStreamAsync(conn);

    _ = await _resequencer().ResequenceAsync(_request());
    // What a replay's cascade appends: a local event, which a re-sequence never moves.
    await _seedAsync(conn, stream, new Seed(_newId(), 4));
    await _storeInOrderAsync(conn, stream, stored);
    var again = await _resequencer().ResequenceAsync(_request());

    await Assert.That(again.Resequenced.Single().Repeats).IsEqualTo(1)
      .Because("only a received event can change a received stream's origin order; a local append is no new evidence");
  }

  [Test]
  public async Task Guard_ADryRun_ReportsTheRepeatAndTheHoldItWouldMake_AndRecordsNothingAsync() {
    await using var conn = await _openAsync();
    var (stream, stored) = await _guardedStreamAsync(conn);

    _ = await _resequencer().ResequenceAsync(_request());
    await _storeInOrderAsync(conn, stream, stored);
    var wouldHold = await _resequencer().ResequenceAsync(_request() with { DryRun = true, MaxRepeatsWithoutNewEvents = 0 });
    var wouldRepeat = await _resequencer().ResequenceAsync(_request() with { DryRun = true, MaxRepeatsWithoutNewEvents = 5 });

    await Assert.That(wouldHold.Resequenced).IsEmpty();
    await Assert.That(wouldHold.Skipped).IsEquivalentTo([new StreamLeftAlone(stream, ResequenceSkipReason.Held) { NewlyHeld = true }]);
    await Assert.That(wouldRepeat.Resequenced.Single().Repeats).IsEqualTo(1);
    await Assert.That(await _guardRowAsync(conn, stream)).IsEqualTo(new GuardRow(true, 3, 3, 0, false))
      .Because("a dry run writes nothing, its guard included");
    await Assert.That(await _orderAsync(conn, stream)).IsEquivalentTo(stored, TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  public async Task Guard_AStreamWithoutALedgerRow_IsReSequencedUnguarded_AndRecordsNothingAsync() {
    await using var conn = await _openAsync();
    var stream = _newId();
    var (a, b, c) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(c, 2, _originA, 30), new Seed(a, 3, _originA, 10));
    var bounded = _request() with { MaxRepeatsWithoutNewEvents = 0 };

    _ = await _resequencer().ResequenceAsync(bounded);
    await _storeInOrderAsync(conn, stream, [b, c, a]);
    var again = await _resequencer().ResequenceAsync(bounded);

    await Assert.That(again.Resequenced.Single().Repeats).IsEqualTo(0)
      .Because("the guard keeps its record on the stream's ledger row; a stream the ledger has not reached yet has none");
    await Assert.That(await _scalarAsync<long>(conn, "SELECT count(*) FROM wh_stream_lifecycle WHERE stream_id = $1", stream)).IsEqualTo(0L)
      .Because("the guard never writes a ledger row of its own");
  }

  // ---------------------------------------------------------------------------------------------
  // Helpers
  // ---------------------------------------------------------------------------------------------

  /// <summary>
  /// A received stream with a ledger row and a perspective cursor, stored against its origin's order (positions 20, 30,
  /// 10). Returns the stream and its stored order, which a test stores again to bring the stream back.
  /// </summary>
  private static async Task<(Guid Stream, Guid[] Stored)> _guardedStreamAsync(NpgsqlConnection conn) {
    var stream = _newId();
    var (a, b, c) = _threeIds();
    await _seedAsync(conn, stream, new Seed(b, 1, _originA, 20), new Seed(c, 2, _originA, 30), new Seed(a, 3, _originA, 10));
    await _executeAsync(conn,
      "INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version) "
      + "VALUES ($1, 'Test', NOW(), date_trunc('hour', NOW()), 3)", stream);
    await _cursorAsync(conn, stream, P1, a);
    return (stream, [b, c, a]);
  }

  /// <summary>Stores the events given in that order at versions 1 up, as a path outside the re-sequence might.</summary>
  private static async Task _storeInOrderAsync(NpgsqlConnection conn, Guid stream, Guid[] order) {
    await using (var offset = new NpgsqlCommand("UPDATE wh_event_store SET version = version + 1000 WHERE stream_id = $1 AND event_id = ANY($2)", conn)) {
      offset.Parameters.AddWithValue(stream);
      offset.Parameters.AddWithValue(order);
      await offset.ExecuteNonQueryAsync();
    }
    for (var i = 0; i < order.Length; i++) {
      await _executeAsync(conn, "UPDATE wh_event_store SET version = $2 WHERE event_id = $1", order[i], i + 1);
    }
  }

  private static async Task<GuardRow> _guardRowAsync(NpgsqlConnection conn, Guid stream) {
    await using var command = new NpgsqlCommand(
      "SELECT resequenced_at IS NOT NULL, resequence_moved, resequence_received_events, resequence_repeats, resequence_held_at IS NOT NULL "
      + "FROM wh_stream_lifecycle WHERE stream_id = $1", conn);
    command.Parameters.AddWithValue(stream);
    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();
    return new GuardRow(reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
      reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.GetBoolean(4));
  }
}
