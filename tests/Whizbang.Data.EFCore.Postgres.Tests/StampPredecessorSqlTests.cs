// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The commit-order stamper records, with each event's stamp, the stream's previous published event (#1627): the commit
/// sequence and type of the event of its stream that went out before it carrying its own sequence. The drain puts both
/// on the wire beside an order-critical event's position, so a receiver can wait for an earlier event it consumes that
/// the transport has not delivered yet.
/// </summary>
/// <remarks>Every row is written by the test and stamped by the real function; nothing depends on a clock.</remarks>
/// <docs>fundamentals/messaging/sequence-integrity#ordered-delivery</docs>
[Category("Shard2")]
public class StampPredecessorSqlTests : EFCoreTestBase {
  private const string TOPIC = "orders";

  // A row's published or processed mark only has to be present; the stamp reads whether it is set, never its time.
  private static readonly DateTimeOffset _marked = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  private readonly record struct Recorded(long? Sequence, long? PredecessorSequence, string? PredecessorType, bool? Published);

  [Test]
  public async Task Stamp_EachEventRecordsTheStreamsPreviousPublishedEvent_InOneBatchAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var created = await _eventAsync(conn, stream, "OrderCreated");
    var shipped = await _eventAsync(conn, stream, "OrderShipped");
    var closed = await _eventAsync(conn, stream, "OrderClosed");

    await _stampAsync(conn);

    var first = await _recordedAsync(conn, created);
    var second = await _recordedAsync(conn, shipped);
    var third = await _recordedAsync(conn, closed);
    await Assert.That(first.PredecessorSequence).IsNull().Because("the stream's first event follows nothing");
    await Assert.That(first.PredecessorType).IsNull();
    await Assert.That(first.Published).IsTrue();
    await Assert.That(second.PredecessorSequence).IsEqualTo(first.Sequence);
    await Assert.That(second.PredecessorType).IsEqualTo("OrderCreated");
    await Assert.That(third.PredecessorSequence).IsEqualTo(second.Sequence);
    await Assert.That(third.PredecessorType).IsEqualTo("OrderShipped");
  }

  [Test]
  public async Task Stamp_AcrossBatches_TheFirstEventFollowsTheLastOneStampedBeforeAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var neighbor = (Guid)TrackedGuid.New();
    var created = await _eventAsync(conn, stream, "OrderCreated");
    await _stampAsync(conn);
    var other = await _eventAsync(conn, neighbor, "OtherCreated");
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    var first = await _recordedAsync(conn, created);
    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorSequence).IsEqualTo(first.Sequence)
      .Because("the event stamped in an earlier call is still the stream's previous published event");
    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorType).IsEqualTo("OrderCreated");
    await Assert.That((await _recordedAsync(conn, other)).PredecessorSequence).IsNull()
      .Because("another stream's event is never a predecessor");
  }

  [Test]
  public async Task Stamp_AnEventThatIsNotPublished_IsPassedOver_InTheBatchAndAcrossBatchesAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var created = await _eventAsync(conn, stream, "OrderCreated");
    var storedOnly = await _eventAsync(conn, stream, "OrderNoted", outbox: Outbox.None);
    var noDestination = await _eventAsync(conn, stream, "OrderAudited", outbox: Outbox.NoDestination);
    await _stampAsync(conn);
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    var first = await _recordedAsync(conn, created);
    await Assert.That((await _recordedAsync(conn, storedOnly)).Published).IsFalse();
    await Assert.That((await _recordedAsync(conn, noDestination)).Published).IsFalse();
    await Assert.That((await _recordedAsync(conn, noDestination)).PredecessorSequence).IsEqualTo(first.Sequence)
      .Because("an event that never reaches a receiver is passed over: a receiver would wait for it in vain");
    var after = await _recordedAsync(conn, shipped);
    await Assert.That(after.PredecessorSequence).IsEqualTo(first.Sequence)
      .Because("the next call continues from the unpublished row's own record of the event before it");
    await Assert.That(after.PredecessorType).IsEqualTo("OrderCreated");
  }

  [Test]
  public async Task Stamp_AnEventPublishedBeforeItsStamp_IsNotAPredecessorAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var raced = await _eventAsync(conn, stream, "OrderCreated", outbox: Outbox.AlreadyPublished);
    var completed = await _eventAsync(conn, stream, "OrderPriced", outbox: Outbox.AlreadyProcessed);
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    await Assert.That((await _recordedAsync(conn, raced)).Published).IsFalse();
    await Assert.That((await _recordedAsync(conn, completed)).Published).IsFalse();
    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorSequence).IsNull()
      .Because("an event that raced its stamp went out with no position, so no receiver could ever match it");
  }

  [Test]
  public async Task Stamp_AReceivedEvent_IsNotAPredecessorOfThisServicesOwnAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var forwarded = await _eventAsync(conn, stream, "OrderImported", origin: (Guid)TrackedGuid.New());
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    await Assert.That((await _recordedAsync(conn, forwarded)).Published).IsFalse()
      .Because("a received event goes out with its origin's position, never this service's");
    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorSequence).IsNull();
  }

  [Test]
  public async Task Stamp_AfterAnEventStampedBeforeThePredecessorWasRecorded_RecordsNoneAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var old = await _eventAsync(conn, stream, "OrderCreated");
    await _stampAsync(conn);
    await _executeAsync(conn, "UPDATE wh_event_store SET published_with_sequence = NULL WHERE event_id = @id", old);
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorSequence).IsNull()
      .Because("a row stamped before the record existed says nothing, and a missing predecessor is the normal flow");
    await Assert.That((await _recordedAsync(conn, shipped)).Published).IsTrue();
  }

  [Test]
  public async Task Stamp_APublishedEventOfTheNormalFlow_RecordsNoPredecessor_ButStillCarriesTheChainAsync() {
    await using var dbContext = CreateDbContext();
    var conn = await _openAsync(dbContext);
    var stream = (Guid)TrackedGuid.New();
    var created = await _eventAsync(conn, stream, "OrderCreated");
    var priced = await _eventAsync(conn, stream, "OrderPriced", untilStamped: false);
    await _stampAsync(conn);
    var shipped = await _eventAsync(conn, stream, "OrderShipped");

    await _stampAsync(conn);

    var normal = await _recordedAsync(conn, priced);
    await Assert.That(normal.PredecessorSequence).IsNull()
      .Because("only an order-critical event's predecessor goes on the wire, so a published event of the normal flow stores none");
    await Assert.That(normal.PredecessorType).IsNull();
    await Assert.That(normal.Published).IsTrue();
    await Assert.That((await _recordedAsync(conn, shipped)).PredecessorSequence).IsEqualTo(normal.Sequence)
      .Because("the next stamp continues from the row's own position, which its published flag says went out");
    await Assert.That((await _recordedAsync(conn, created)).Published).IsTrue();
  }

  // ============================================================================
  // helpers
  // ============================================================================

  private enum Outbox { Pending, None, NoDestination, AlreadyPublished, AlreadyProcessed }

  /// <summary>An event and, unless <paramref name="outbox"/> says otherwise, its outbox row; held until stamped (an
  /// order-critical event, whose predecessor is recorded) unless <paramref name="untilStamped"/> is false.</summary>
  private static async Task<Guid> _eventAsync(
      NpgsqlConnection conn, Guid stream, string type, Outbox outbox = Outbox.Pending, Guid? origin = null,
      bool untilStamped = true) {
    var id = (Guid)TrackedGuid.New();
    await using (var es = conn.CreateCommand()) {
      es.CommandText = """
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, scope, created_at, origin_service_id)
        VALUES
          (@id, @stream, @stream, 'TestAggregate',
           (SELECT COALESCE(MAX(version), 0) + 1 FROM wh_event_store WHERE stream_id = @stream),
           @type, NULL, NOW(), @origin)
        """;
      es.Parameters.AddWithValue(nameof(id), id);
      es.Parameters.AddWithValue(nameof(stream), stream);
      es.Parameters.AddWithValue(nameof(type), type);
      es.Parameters.Add(new NpgsqlParameter(nameof(origin), NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)origin ?? DBNull.Value });
      await es.ExecuteNonQueryAsync();
    }
    if (outbox == Outbox.None) {
      return id;
    }
    await using var ob = conn.CreateCommand();
    ob.CommandText = """
      INSERT INTO wh_outbox
        (message_id, destination, message_type, envelope_type, event_data, metadata, status, attempts,
         created_at, stream_id, partition_number, is_event, published_at, processed_at, sequence_hold_until)
      VALUES (@id, @destination, @type, 'TestEnvelope', '{"payload":1}', '{"hop":1}', 1, 0,
              NOW(), @stream, 0, true, @published, @processed,
              CASE WHEN @until_stamped THEN 'infinity'::timestamptz END)
      """;
    ob.Parameters.AddWithValue(nameof(id), id);
    ob.Parameters.AddWithValue(nameof(stream), stream);
    ob.Parameters.AddWithValue(nameof(type), type);
    ob.Parameters.AddWithValue("until_stamped", untilStamped);
    ob.Parameters.Add(new NpgsqlParameter("destination", NpgsqlTypes.NpgsqlDbType.Text) {
      Value = outbox == Outbox.NoDestination ? DBNull.Value : TOPIC
    });
    ob.Parameters.Add(new NpgsqlParameter("published", NpgsqlTypes.NpgsqlDbType.TimestampTz) {
      Value = outbox == Outbox.AlreadyPublished ? _marked : DBNull.Value
    });
    ob.Parameters.Add(new NpgsqlParameter("processed", NpgsqlTypes.NpgsqlDbType.TimestampTz) {
      Value = outbox == Outbox.AlreadyProcessed ? _marked : DBNull.Value
    });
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

  private static async Task<Recorded> _recordedAsync(NpgsqlConnection conn, Guid eventId) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT commit_sequence, predecessor_commit_sequence, predecessor_event_type, published_with_sequence
      FROM wh_event_store WHERE event_id = @id
      """;
    cmd.Parameters.AddWithValue("id", eventId);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      throw new InvalidOperationException("the event was not stored; the probe proves nothing");
    }
    var recorded = new Recorded(
      reader.IsDBNull(0) ? null : reader.GetInt64(0),
      reader.IsDBNull(1) ? null : reader.GetInt64(1),
      reader.IsDBNull(2) ? null : reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetBoolean(3));
    if (recorded.Sequence is null) {
      throw new InvalidOperationException("the event was not stamped; the probe proves nothing");
    }
    return recorded;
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
