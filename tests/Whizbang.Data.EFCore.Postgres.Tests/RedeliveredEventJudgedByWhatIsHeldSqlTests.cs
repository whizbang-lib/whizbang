// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3044 (carrying #3007): a repair child the consumer holds is never stored again, whatever deduplication remembers, against
/// the real <c>store_inbox_messages</c>. Deduplication rows are purged after the retention window, so a window's
/// redelivery of older history arrives as a first observation: one the event store holds is dropped as a duplicate, and
/// one a cut moved into the archive is refused as truncated, as a remembered one of a cut stream already was. A stream
/// archived whole keeps its own path.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1261_ARedeliveredEventTheConsumerHoldsIsNeverStoredAgain.sql</code-under-test>
/// <docs>resilience/stream-integrity#remembered-but-missing</docs>
[Category("Integration")]
[Category("Shard5")]
public class RedeliveredEventJudgedByWhatIsHeldSqlTests : EFCoreTestBase {
  private const string MESSAGE_TYPE = "Upstream.Contracts.OrderPlaced, Upstream.Contracts";
  private const string REFUSED_TRUNCATED = "repair refused: stream prefix truncated";

  [Test]
  public async Task ARepairedEvent_TheStoreHolds_WhoseDeduplicationRowWasPurged_IsADuplicateAsync() {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var stored = await _storeEventAsync(conn, stream, version: 1, origin);

    await _storeAsync(_message(stored, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _scalarAsync<bool>(conn, "SELECT EXISTS (SELECT 1 FROM wh_inbox WHERE message_id = $1)", stored))
      .IsFalse().Because("the event store holds the event, so its redelivery is a duplicate though deduplication forgot it");
    await Assert.That(await _scalarAsync<int>(conn, "SELECT observation_count FROM wh_message_deduplication WHERE message_id = $1", stored))
      .IsEqualTo(1).Because("the arrival is still counted, and deduplication remembers the id again");
  }

  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task ARepairedEvent_ACutMovedIntoTheArchive_IsRefusedAsTruncated_WhateverDeduplicationRemembersAsync(bool remembered) {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var cut = await _archiveEventAsync(conn, stream, version: 1, origin);
    _ = await _storeEventAsync(conn, stream, version: 2, origin);
    if (remembered) {
      await _execAsync(conn, "INSERT INTO wh_message_deduplication (message_id, first_seen_at, observation_count) VALUES ($1, NOW(), 1)", cut);
    }

    await _storeAsync(_message(cut, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _scalarAsync<string>(conn, "SELECT error FROM wh_inbox_state WHERE message_id = $1 AND processed_at IS NOT NULL", cut))
      .IsEqualTo(REFUSED_TRUNCATED).Because("an archived event is held: its redelivery is refused, settled, never stored live beside its copy");
  }

  [Test]
  public async Task ARepairedEvent_OfAStreamArchivedWhole_KeepsItsOwnPathAsync() {
    var origin = TrackedGuid.New().Value;
    var stream = TrackedGuid.New().Value;
    await using var conn = await _openAsync();
    var archived = await _archiveEventAsync(conn, stream, version: 1, origin);
    await _execAsync(conn, """
      INSERT INTO wh_stream_lifecycle (stream_id, stream_type, first_appended_at, last_appended_bucket, last_version, state)
      VALUES ($1, 'Upstream', NOW(), NOW(), 1, 'Archived')
      """, stream);

    await _storeAsync(_message(archived, stream, origin) with { RestoreIfMissing = true });

    await Assert.That(await _scalarAsync<string?>(conn, "SELECT error FROM wh_inbox_state WHERE message_id = $1", archived))
      .IsNotEqualTo(REFUSED_TRUNCATED).Because("a stream archived whole is judged by its archive policy (855, 1190), never as a cut");
  }

  // ===== Helpers =====

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<NpgsqlConnection> _openAsync() {
    var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    return connection;
  }

  private async Task _storeAsync(params InboxMessage[] messages) {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions())
      .StoreInboxMessagesAsync(messages, partitionCount: 100);
  }

  private static InboxMessage _message(Guid messageId, Guid streamId, Guid origin) => new() {
    MessageId = messageId,
    HandlerName = "OrderPlacedHandler",
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.From(messageId),
      Payload = JsonElement.Parse("""{"reference":"R-1"}"""),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = Whizbang.Core.Dispatch.DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    EnvelopeType = EnvelopeTypeNameHelper.Format(MESSAGE_TYPE),
    StreamId = streamId,
    IsEvent = true,
    Flags = EventFlags.None,
    Metadata = new EnvelopeMetadata { MessageId = MessageId.From(messageId), Hops = [] },
    MessageType = MESSAGE_TYPE,
    SourceServiceId = origin,
    SourceCommitSequence = 7,
    Priority = 250,
  };

  private static async Task<Guid> _storeEventAsync(NpgsqlConnection conn, Guid stream, int version, Guid origin) {
    var eventId = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         origin_service_id, origin_commit_sequence)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, nextval('wh_commit_seq'), 0, NOW(), $5, $4)
      """, eventId, stream, MESSAGE_TYPE, version, origin);
    return eventId;
  }

  /// <summary>An event a cut moved into this side's archive, as wh_truncate_stream_prefix archives it.</summary>
  private static async Task<Guid> _archiveEventAsync(NpgsqlConnection conn, Guid stream, int version, Guid origin) {
    var eventId = TrackedGuid.New().Value;
    await _execAsync(conn, """
      INSERT INTO wh_event_archive (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, created_at, origin_service_id)
      VALUES ($1, $2, $2, 'Upstream', normalize_event_type($3), $4, NOW(), $5)
      """, eventId, stream, MESSAGE_TYPE, version, origin);
    return eventId;
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<T> _scalarAsync<T>(NpgsqlConnection conn, string sql, params object[] args) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    foreach (var arg in args) {
      cmd.Parameters.Add(new NpgsqlParameter { Value = arg });
    }
    var value = await cmd.ExecuteScalarAsync();
    return value is DBNull ? default! : (T)value!;
  }
}
