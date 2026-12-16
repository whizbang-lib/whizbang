// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Policies;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;

namespace Whizbang.Data.Dapper.Sqlite;

/// <summary>
/// SQLite-specific implementation of IEventStore using Dapper.
/// Stream ID is inferred from event's [AggregateId] property.
/// Uses retry logic with UNIQUE constraint for thread-safe sequence number generation.
/// </summary>
#pragma warning disable CS9113, S1144 // Primary constructor parameter is unread - retained for backward compatibility
public class DapperSqliteEventStore(
  IDbConnectionFactory connectionFactory,
  IDbExecutor executor,
  JsonSerializerOptions jsonOptions,
  IPolicyEngine policyEngine,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null) : DapperEventStoreBase(connectionFactory, executor, jsonOptions, guidOrdering) {
#pragma warning restore CS9113, S1144

  /// <summary>
  /// Appends an event to the specified stream (AOT-compatible).
  /// Stream ID is provided explicitly, avoiding reflection.
  /// Uses retry logic with the UNIQUE constraint to handle concurrent writes.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_WithNullEnvelope_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  public override async Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(envelope);
    GuidOrdering.ValidateAppend(streamId, envelope, "DapperSqliteEventStore.Append");

    const int maxRetries = 10;
    var lastException = default(Exception);

    for (int attempt = 0; attempt < maxRetries; attempt++) {
      try {
        using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
        connection.Open();

        // Next sequence number: a new stream (no sequence, -1) starts at 1, as on every other write path (#1913); an
        // existing stream continues from its highest sequence.
        var lastSequence = await GetLastSequenceAsync(streamId, cancellationToken);
        var nextSequence = Math.Max(lastSequence, 0) + 1;

        // Serialize envelope (AOT-compatible via WhizbangJsonContext in resolver chain)
        var envelopeType = typeof(MessageEnvelope<TMessage>);
        var typeInfo = JsonOptions.GetTypeInfo(envelopeType);
        var json = JsonSerializer.Serialize(envelope, typeInfo);

        // Try to insert with sequence number
        await using var statement = CreateStatement(connection, GetAppendSql())
          .Bind(STREAM_ID_PARAMETER, streamId).Bind("SequenceNumber", nextSequence).Bind("Envelope", json).Bind("CreatedAt", DateTimeOffset.UtcNow);
        await statement.ExecuteAsync(cancellationToken);

        // Success - exit retry loop
        return;
      } catch (Exception ex) when (_isUniqueConstraintViolation(ex)) {
        // UNIQUE constraint violation - another thread inserted the same sequence
        // Retry with next sequence number
        lastException = ex;
        await Task.Delay(10 * (attempt + 1), cancellationToken); // Exponential backoff
      }
    }

    // Max retries exceeded
    throw new InvalidOperationException(
      $"Failed to append event to stream '{streamId}' after {maxRetries} attempts due to concurrent writes.",
      lastException);
  }

  /// <inheritdoc />
  public override Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    // Create a minimal envelope - registry-based lookup would require constructor injection
    var envelope = new MessageEnvelope<TMessage> {
      Priority = Whizbang.Core.Priority.PriorityContext.CurrentParent,   // priority step 1: declared from the handling in progress, undeclared outside one
      MessageId = MessageId.New(),
      Payload = message,
      Hops = [
        new MessageHop {
          ServiceInstance = ServiceInstanceInfo.Unknown,
          Timestamp = DateTimeOffset.UtcNow,
          TraceParent = System.Diagnostics.Activity.Current?.Id
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    return AppendAsync(streamId, envelope, cancellationToken);
  }

  /// <summary>
  /// Reads events from a stream by stream ID (UUID).
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  public override async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    long fromSequence,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    List<EnvelopeRow> rows;
    await using (var statement = CreateStatement(connection, GetReadSql()).Bind(STREAM_ID_PARAMETER, streamId).Bind("FromSequence", fromSequence)) {
      rows = await statement.QueryAsync(_envelopeRow, cancellationToken);
    }

    foreach (var row in rows) {
      // Deserialize with concrete message type (AOT-compatible)
      var envelopeType = typeof(MessageEnvelope<TMessage>);
      var typeInfo = JsonOptions.GetTypeInfo(envelopeType);
      if (JsonSerializer.Deserialize(row.Envelope, typeInfo) is MessageEnvelope<TMessage> envelope) {
        yield return envelope;
      }
    }
  }

  /// <summary>
  /// Reads events from a stream starting after a specific event ID (UUIDv7-based).
  /// Uses UUIDv7 time ordering for natural event sequence without sequence numbers.
  /// </summary>
  public override async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    Guid? fromEventId,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    // NOTE: SQLite doesn't have built-in UUID comparison, so we filter in C# after deserialization
    var rows = await _readStreamAsync(connection, streamId, cancellationToken);

    var typeInfo = JsonOptions.GetTypeInfo(typeof(MessageEnvelope<TMessage>));
    var envelopes = rows.Select(row => JsonSerializer.Deserialize(row.Envelope, typeInfo)).OfType<MessageEnvelope<TMessage>>().ToList();
    // #2801: after the starting event's place in the stream (the order the rows were written), never after its id.
    foreach (var envelope in AfterInStream(envelopes, static e => e.MessageId.Value, fromEventId)) {
      yield return envelope;
    }
  }

  /// <summary>
  /// Reads events from a stream polymorphically, deserializing each event to its concrete type.
  /// NOTE: SQLite stores full envelope JSON, so we deserialize the JSON directly.
  /// This implementation is not AOT-compatible and is intended for testing only.
  /// </summary>
  public override async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
    Guid streamId,
    Guid? fromEventId,
    IReadOnlyList<Type> eventTypes,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    // NOTE: SQLite doesn't have built-in UUID comparison, so we filter in C# after deserialization
    var rows = await _readStreamAsync(connection, streamId, cancellationToken);

    // Deserialize all rows first to avoid yield in try-catch. #2801: the rows after the starting event's place in the
    // stream, never after its id.
    var results = new List<MessageEnvelope<IEvent>>();

    foreach (var row in AfterInStream([.. rows], _idOf, fromEventId)) {
      var envelope = _tryDeserializeRow(row.Envelope, eventTypes);
      if (envelope != null) {
        results.Add(envelope);
      }
    }

    foreach (var result in results) {
      yield return result;
    }
  }

  /// <summary>
  /// Attempts to deserialize a row's envelope JSON into a polymorphic MessageEnvelope&lt;IEvent&gt;.
  /// Returns null if the row should be skipped (filtered by fromEventId or no matching type).
  /// </summary>
  private MessageEnvelope<IEvent>? _tryDeserializeRow(string envelopeJson, IReadOnlyList<Type> eventTypes) {
    using var doc = JsonDocument.Parse(envelopeJson);
    var root = doc.RootElement;

    if (!_tryExtractMessageId(root, out var messageIdProp, out _)) {
      return null;
    }

    return _tryMatchEventType(root, eventTypes, messageIdProp);
  }

  /// <summary>A row's event id, or <see cref="Guid.Empty"/> when its envelope names none.</summary>
  private static Guid _idOf(EnvelopeRow row) {
    using var doc = JsonDocument.Parse(row.Envelope);
    return _tryExtractMessageId(doc.RootElement, out _, out var id) ? id : Guid.Empty;
  }

  /// <summary>
  /// The items after <paramref name="fromEventId"/>'s place among them, in the order given (the order the stream was
  /// written in), never after its id (#2801): an id is identity, and ids derived inside one cascade sort by a hash. An
  /// anchor they do not hold has no place among them, so for one the items after its id are kept, the order it always had.
  /// </summary>
  /// <typeparam name="T">A row or an envelope.</typeparam>
  /// <param name="items">The stream's items in stream order.</param>
  /// <param name="idOf">An item's event id.</param>
  /// <param name="fromEventId">The anchor; null reads them all.</param>
  /// <returns>The items after the anchor.</returns>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ByEventId_ReadsTheStreamInTheOrderItWasWritten_WhateverTheIdsAsync</tests>
  internal static IEnumerable<T> AfterInStream<T>(IReadOnlyList<T> items, Func<T, Guid> idOf, Guid? fromEventId) {
    if (fromEventId is not { } from) {
      return items;
    }
    var at = items.Select(idOf).ToList().IndexOf(from);
    return at >= 0 ? items.Skip(at + 1) : items.Where(item => idOf(item).CompareTo(from) > 0);
  }

  /// <summary>
  /// Extracts the MessageId property and its Guid value from the root JSON element.
  /// </summary>
  private static bool _tryExtractMessageId(JsonElement root, out JsonElement messageIdProp, out Guid messageIdGuid) {
    messageIdGuid = Guid.Empty;
    if (!root.TryGetProperty("MessageId", out messageIdProp)) {
      return false;
    }

    messageIdGuid = messageIdProp.GetProperty("Value").GetGuid();
    return true;
  }

  /// <summary>
  /// Iterates event types and returns the first successful deserialization as a polymorphic envelope.
  /// </summary>
  private MessageEnvelope<IEvent>? _tryMatchEventType(JsonElement root, IReadOnlyList<Type> eventTypes, JsonElement messageIdProp) {
    foreach (var eventType in eventTypes) {
      // TryGetTypeInfo, not GetTypeInfo. GetTypeInfo THROWS NotSupportedException for a type the
      // resolver chain does not know -- it never returns null -- so the null check this guard used
      // to perform could not fire, and a caller listing one unregistered candidate type crashed
      // the entire read instead of having that candidate skipped. Skipping is the whole contract
      // of a polymorphic union: the caller offers several shapes and the store picks the one that
      // fits, so one unknown shape must cost that shape, not the stream.
      if (!JsonOptions.TryGetTypeInfo(eventType, out var typeInfo)) {
        continue;
      }

      var envelope = _tryDeserializeAsEventType(root, typeInfo, messageIdProp);
      if (envelope != null) {
        return envelope;
      }
    }

    return null;
  }

  /// <summary>
  /// Tries to deserialize the payload as the given event type and reconstruct the envelope.
  /// Returns null if the payload doesn't match the event type.
  /// </summary>
  private MessageEnvelope<IEvent>? _tryDeserializeAsEventType(
    JsonElement root,
    System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo,
    JsonElement messageIdProp) {

    var eventPayload = _tryDeserializePayload(root, typeInfo);
    if (eventPayload == null) {
      return null;
    }

    var messageId = _tryDeserializeMessageId(messageIdProp);
    if (messageId == null) {
      return null;
    }

    return new MessageEnvelope<IEvent> {
      MessageId = messageId.Value,
      Payload = eventPayload,
      Hops = _deserializeHops(root),
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local }
    };
  }

  /// <summary>
  /// Deserializes the Payload property as the given event type. Returns null if not an IEvent.
  /// </summary>
  private static IEvent? _tryDeserializePayload(
    JsonElement root,
    System.Text.Json.Serialization.Metadata.JsonTypeInfo typeInfo) {

    if (!root.TryGetProperty("Payload", out var payloadProp)) {
      return null;
    }

    return JsonSerializer.Deserialize(payloadProp.GetRawText(), typeInfo) as IEvent;
  }

  /// <summary>
  /// Deserializes the MessageId from its JSON element. Returns null on failure.
  /// </summary>
  private MessageId? _tryDeserializeMessageId(JsonElement messageIdProp) {
    // See _tryMatchEventType: GetTypeInfo throws rather than returning null, so this guard was
    // unreachable and a resolver gap for MessageId surfaced as an exception out of the read.
    if (!JsonOptions.TryGetTypeInfo(typeof(MessageId), out var messageIdTypeInfo)) {
      return null;
    }

    return JsonSerializer.Deserialize(messageIdProp.GetRawText(), messageIdTypeInfo) as MessageId?;
  }

  /// <summary>
  /// Deserializes the Hops array from the root element, returning an empty list if absent.
  /// </summary>
  private List<MessageHop> _deserializeHops(JsonElement root) {
    if (!root.TryGetProperty("Hops", out var hopsProp)) {
      return [];
    }

    // Hops are diagnostic trace metadata, not authoritative event data, so a resolver gap here
    // must cost the trace and not the event. GetTypeInfo threw instead of returning null, which
    // meant one unregistered hop shape took down delivery of the event carrying it.
    if (!JsonOptions.TryGetTypeInfo(typeof(List<MessageHop>), out var hopsTypeInfo)) {
      return [];
    }

    return JsonSerializer.Deserialize(hopsProp.GetRawText(), hopsTypeInfo) as List<MessageHop> ?? [];
  }

  private static bool _isUniqueConstraintViolation(Exception ex) {
    // Check for SQLite UNIQUE constraint violation
    // Error code 19 = SQLITE_CONSTRAINT
    if (ex is Microsoft.Data.Sqlite.SqliteException sqliteEx) {
      return sqliteEx.SqliteErrorCode == 19;
    }
    return ex.Message.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase) ||
           ex.Message.Contains("constraint failed", StringComparison.OrdinalIgnoreCase) ||
           ex.Message.Contains("Error 19", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// Returns the SQLite-specific SQL for appending an event to the event store.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  protected override string GetAppendSql() => @"
    INSERT INTO whizbang_event_store (stream_id, sequence_number, envelope, created_at)
    VALUES (@StreamId, @SequenceNumber, @Envelope, @CreatedAt)";

  /// <summary>
  /// Returns the SQLite-specific SQL for reading events from a stream by sequence number.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  protected override string GetReadSql() => @"
    SELECT envelope AS Envelope
    FROM whizbang_event_store
    WHERE stream_id = @StreamId AND sequence_number >= @FromSequence
    ORDER BY sequence_number";

  /// <summary>
  /// Returns the SQLite-specific SQL for retrieving the last sequence number in a stream.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  protected override string GetLastSequenceSql() => @"
    SELECT COALESCE(MAX(sequence_number), -1)
    FROM whizbang_event_store
    WHERE stream_id = @StreamId";

  protected override string GetEventsBetweenSql() {
    throw new NotImplementedException();
  }

  /// <summary>Every row of a stream, in the order it was written.</summary>
  private async Task<List<EnvelopeRow>> _readStreamAsync(IDbConnection connection, Guid streamId, CancellationToken cancellationToken) {
    const string sql = @"SELECT envelope AS Envelope
          FROM whizbang_event_store
          WHERE stream_id = @StreamId
          ORDER BY created_at, rowid";
    await using var statement = CreateStatement(connection, sql).Bind(STREAM_ID_PARAMETER, streamId);
    return await statement.QueryAsync(_envelopeRow, cancellationToken);
  }

  /// <summary>Reads a row's envelope.</summary>
  private static EnvelopeRow _envelopeRow(DbStatementRow row) => new(row.GetString("Envelope", string.Empty)!);

  /// <summary>The SQL parameter the statements bind the stream to.</summary>
  private const string STREAM_ID_PARAMETER = "StreamId";

  /// <summary>
  /// A row's stored envelope.
  /// </summary>
  private sealed record EnvelopeRow(string Envelope);
}
