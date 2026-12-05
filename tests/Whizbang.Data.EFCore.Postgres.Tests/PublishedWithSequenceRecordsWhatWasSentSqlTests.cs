// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2825: <c>wh_event_store.published_with_sequence</c> records what the outbox drain actually sent. The stamper sets it
/// when the event's outbox row is still waiting, but the drain reads the commit sequence when it fetches the row, so a
/// stamp that lands between that fetch and the completion marks an event "published with its sequence" although the
/// message left without one. The completion names the events it sent without a position, and the same statement that
/// completes the rows corrects the flag on those the stamp marked; it writes no other event row.
/// </summary>
/// <remarks>Every row is written by the test and stamped by the real function; nothing depends on a clock.</remarks>
/// <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
[Category("Shard2")]
public class PublishedWithSequenceRecordsWhatWasSentSqlTests : EFCoreTestBase {
  private const string TOPIC = "orders";

  /// <summary>
  /// The race: the drain fetched both rows before the stamp (so it sent the first without a position), the stamp then ran
  /// while both outbox rows still waited (marking both), and the drain had fetched the second after it (sending its
  /// position). The completion corrects the first and leaves the second.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task Complete_AnEventTheStampMarkedAfterTheDrainFetchedIt_IsRecordedAsSentWithoutItsPositionAsync(bool debugMode) {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var raced = await _eventAsync(conn, stream, "OrderCreated");
    var positioned = await _eventAsync(conn, stream, "OrderPriced");
    await _stampAsync(conn);
    await Assert.That(await _publishedAsync(conn, raced)).IsTrue()
      .Because("the precondition of the race: the stamp saw the outbox row waiting");

    var completed = await _completeAsync(conn, [raced, positioned], debugMode, sentWithoutPosition: [raced]);

    await Assert.That(completed).IsEqualTo(2);
    await Assert.That(await _publishedAsync(conn, raced)).IsFalse()
      .Because("the drain sent it without its position, so no consumer holds one");
    await Assert.That(await _publishedAsync(conn, positioned)).IsTrue()
      .Because("the drain sent this one with its position");
  }

  /// <summary>
  /// The common case writes nothing: an event sent without its position and stamped after the completion is never marked
  /// (the stamp finds no waiting row), and one not stamped yet has nothing to correct, so neither row is written.
  /// </summary>
  [Test]
  public async Task Complete_AnEventSentWithoutItsPosition_ThatNoStampMarked_IsNotWrittenAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var unstamped = await _eventAsync(conn, stream, "OrderCreated");
    var before = await _xminAsync(conn, unstamped);

    _ = await _completeAsync(conn, [unstamped], debugMode: false, sentWithoutPosition: [unstamped]);
    var afterCompletion = await _xminAsync(conn, unstamped);
    await _stampAsync(conn);
    var stampedAfter = await _publishedAsync(conn, unstamped);
    var afterStamp = await _xminAsync(conn, unstamped);
    _ = await _completeAsync(conn, [unstamped], debugMode: false, sentWithoutPosition: [unstamped]);

    await Assert.That(afterCompletion).IsEqualTo(before).Because("an unstamped event has no flag to correct: no write");
    await Assert.That(stampedAfter).IsFalse().Because("the stamp found the outbox row gone");
    await Assert.That(await _xminAsync(conn, unstamped)).IsEqualTo(afterStamp)
      .Because("a flag already false is not written again");
  }

  /// <summary>
  /// What was sent is recorded even when the completion marks no row: an id fenced away from this instance, or completed
  /// by an earlier flush, still left without its position.
  /// </summary>
  [Test]
  public async Task Complete_ThatMarksNoRow_StillRecordsWhatWasSentWithoutItsPositionAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var raced = await _eventAsync(conn, (Guid)TrackedGuid.New(), "OrderCreated");
    var fenced = await _eventAsync(conn, (Guid)TrackedGuid.New(), "OrderCreated");
    await _stampAsync(conn);
    await _executeAsync(conn, "DELETE FROM wh_outbox WHERE message_id = @id", raced);

    var completed = await _completeAsync(conn, [raced], debugMode: false, sentWithoutPosition: [raced]);
    var noneLeft = await _completeAsync(conn, [], debugMode: false, sentWithoutPosition: [fenced]);

    await Assert.That(completed).IsEqualTo(0);
    await Assert.That(await _publishedAsync(conn, raced)).IsFalse();
    await Assert.That(noneLeft).IsEqualTo(0);
    await Assert.That(await _publishedAsync(conn, fenced)).IsFalse()
      .Because("every id was fenced away, so no row is left to mark, and the message still left without its position");
  }

  /// <summary>The functions an instance of the previous release calls are unchanged: they complete, and correct nothing.</summary>
  [Test]
  public async Task ThePreviousReleasesForms_StillCompleteTheRows_AndLeaveTheFlagAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var first = await _eventAsync(conn, stream, "OrderCreated");
    var second = await _eventAsync(conn, stream, "OrderPriced");
    await _stampAsync(conn);

    var fenced = await _scalarAsync(conn, "SELECT wh_complete_outbox_published_fenced(@ids, FALSE, NULL::BIGINT[])", [first]);
    var bare = await _scalarAsync(conn, "SELECT complete_outbox_published(@ids, FALSE)", [second]);

    await Assert.That(fenced).IsEqualTo(1);
    await Assert.That(bare).IsEqualTo(1);
    await Assert.That(await _publishedAsync(conn, first)).IsTrue();
    await Assert.That(await _publishedAsync(conn, second)).IsTrue();
  }

  /// <summary>The coordinator hands the events sent without their position to the completion.</summary>
  [Test]
  public async Task Coordinator_CompletesTheRows_AndRecordsTheEventsSentWithoutTheirPositionAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var raced = await _eventAsync(conn, stream, "OrderCreated");
    var positioned = await _eventAsync(conn, stream, "OrderPriced");
    await _stampAsync(conn);
    IWorkCoordinator coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions());

    var completed = await coordinator.CompleteOutboxPublishedAsync([raced, positioned], epochs: null, sentWithoutPosition: [raced],
      debugMode: false);

    await Assert.That(completed).IsEqualTo(2);
    await Assert.That(await _publishedAsync(conn, raced)).IsFalse();
    await Assert.That(await _publishedAsync(conn, positioned)).IsTrue();
    await Assert.That(await coordinator.CompleteOutboxPublishedAsync([], epochs: null, sentWithoutPosition: [raced], debugMode: false))
      .IsEqualTo(0);
  }

  // ============================================================================
  // helpers
  // ============================================================================

  /// <summary>An event written here and its outbox row, waiting to be published.</summary>
  private static async Task<Guid> _eventAsync(NpgsqlConnection conn, Guid stream, string type) {
    var id = (Guid)TrackedGuid.New();
    await using (var es = conn.CreateCommand()) {
      es.CommandText = """
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at)
        VALUES
          (@id, @stream, @stream, 'TestAggregate',
           (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
           @type, NULL, NOW())
        """;
      es.Parameters.AddWithValue(nameof(id), id);
      es.Parameters.AddWithValue(nameof(stream), stream);
      es.Parameters.AddWithValue(nameof(type), type);
      await es.ExecuteNonQueryAsync();
    }
    await using var ob = conn.CreateCommand();
    ob.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
         created_at, stream_id, partition_number, is_event)
      VALUES (@id, @destination, @type, 'TestEnvelope', '{"payload":1}', '{"hop":1}', 1, 0, NOW(), @stream, 0, true)
      """;
    ob.Parameters.AddWithValue(nameof(id), id);
    ob.Parameters.AddWithValue(nameof(stream), stream);
    ob.Parameters.AddWithValue(nameof(type), type);
    ob.Parameters.AddWithValue("destination", TOPIC);
    await ob.ExecuteNonQueryAsync();
    return id;
  }

  private static async Task _stampAsync(NpgsqlConnection conn) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT stamp_pending_commit_sequences(100)";
    if (Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0) {
      throw new InvalidOperationException("the stamp stamped nothing; the probe proves nothing");
    }
  }

  private static async Task<int> _completeAsync(NpgsqlConnection conn, Guid[] ids, bool debugMode, Guid[] sentWithoutPosition) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT wh_complete_outbox_published_as_sent(@ids, @debug, NULL::BIGINT[], @unpositioned)";
    cmd.Parameters.Add(new NpgsqlParameter(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
    cmd.Parameters.AddWithValue("debug", debugMode);
    cmd.Parameters.Add(new NpgsqlParameter("unpositioned", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sentWithoutPosition });
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<int> _scalarAsync(NpgsqlConnection conn, string sql, Guid[] ids) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.Add(new NpgsqlParameter(nameof(ids), NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
    return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
  }

  private static async Task<bool?> _publishedAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT published_with_sequence FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    var value = await cmd.ExecuteScalarAsync();
    return value is null or DBNull ? null : (bool)value;
  }

  private static async Task<string> _xminAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT xmin::text FROM wh_event_store WHERE event_id = @id";
    cmd.Parameters.AddWithValue("id", eventId);
    return (string)(await cmd.ExecuteScalarAsync() ?? throw new InvalidOperationException("the event was not stored"));
  }

  private static async Task _executeAsync(NpgsqlConnection conn, string sql, Guid id) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<NpgsqlConnection> _openAsync(WorkCoordinationDbContext dbContext) {
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    if (conn.State != System.Data.ConnectionState.Open) {
      await conn.OpenAsync();
    }
    return conn;
  }
}
