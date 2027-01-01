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
  JsonSerializerOptions jsonOptions,
  IPolicyEngine policyEngine,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null) : DapperEventStoreBase(connectionFactory, jsonOptions, guidOrdering) {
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
        string json;
        using (Whizbang.Core.Serialization.FormerNameWriting.ForPayload()) {
          json = JsonSerializer.Serialize(envelope, typeInfo);
        }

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
  /// Refused: this store keeps an event's envelope and no type name, so it can't tell which of several types an event is, and
  /// guessing by shape reads one type's events as another's.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="fromEventId">The event to read after, or null.</param>
  /// <param name="eventTypes">The types asked for.</param>
  /// <param name="cancellationToken">Not used.</param>
  /// <exception cref="NotSupportedException">Always.</exception>
  /// <tests>tests/Whizbang.Data.Tests/DapperSqliteEventStorePolymorphicTests.cs:AReadOfSeveralTypes_IsRefused_WithWhatToDoInsteadAsync</tests>
  public override IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
      Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    throw _refused();

  /// <inheritdoc cref="ReadPolymorphicAsync"/>
  public override List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) =>
    throw _refused();

  // Both reads between two events come through here.
  /// <inheritdoc/>
  protected override string GetEventsBetweenSql() => throw _refused();

  private static NotSupportedException _refused() => new(
    "The SQLite event store keeps no type name with an event, so it can't read a stream by several event types or between two events. "
    + "Read one type with ReadAsync<T>, or use a PostgreSQL event store (Whizbang.Data.EFCore.Postgres or Whizbang.Data.Dapper.Postgres).");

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
    INSERT INTO wh_event_store (stream_id, sequence_number, envelope, created_at)
    VALUES (@StreamId, @SequenceNumber, @Envelope, @CreatedAt)";

  /// <summary>
  /// Returns the SQLite-specific SQL for reading events from a stream by sequence number.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  protected override string GetReadSql() => @"
    SELECT envelope AS Envelope
    FROM wh_event_store
    WHERE stream_id = @StreamId AND sequence_number >= @FromSequence
    ORDER BY sequence_number";

  /// <summary>
  /// Returns the SQLite-specific SQL for retrieving the last sequence number in a stream.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  protected override string GetLastSequenceSql() => @"
    SELECT COALESCE(MAX(sequence_number), -1)
    FROM wh_event_store
    WHERE stream_id = @StreamId";

  /// <summary>Every row of a stream, in the order it was written.</summary>
  private async Task<List<EnvelopeRow>> _readStreamAsync(IDbConnection connection, Guid streamId, CancellationToken cancellationToken) {
    const string sql = @"SELECT envelope AS Envelope
          FROM wh_event_store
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
