// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Custom;

/// <summary>
/// Base class for Dapper-based IEventStore implementations.
/// Provides common implementation logic while allowing derived classes to provide database-specific SQL.
/// </summary>
/// <tests>tests/Whizbang.Data.Tests/DapperEventStoreTests.cs</tests>
public abstract class DapperEventStoreBase : IEventStore {
  protected IDbConnectionFactory ConnectionFactory { get; }
  protected JsonSerializerOptions JsonOptions { get; }

  /// <summary>The time-ordering check every append runs before anything is stored (#2528).</summary>
  protected Whizbang.Core.Validation.GuidOrderingValidator GuidOrdering { get; }

  /// <summary>Resolves the keys of a protected payload before it is written or read (#2850); none refuses such a payload.</summary>
  protected Whizbang.Core.DataProtection.ProtectedPayloadLeases ProtectedPayloads { get; }

  protected DapperEventStoreBase(
    IDbConnectionFactory connectionFactory,
    JsonSerializerOptions jsonOptions
  ) : this(connectionFactory, jsonOptions, guidOrdering: null) { }

  /// <summary>
  /// Initializes the store with the time-ordering check its appends run (#2528).
  /// </summary>
  /// <param name="connectionFactory">The connection factory.</param>
  /// <param name="jsonOptions">The JSON options.</param>
  /// <param name="guidOrdering">The time-ordering check, or null for the default validator.</param>
  protected DapperEventStoreBase(
    IDbConnectionFactory connectionFactory,
    JsonSerializerOptions jsonOptions,
    Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering
  ) : this(connectionFactory, jsonOptions, guidOrdering, protectedPayloads: null) { }

  /// <summary>Creates the store with its time-ordering check and the key leases of protected payloads (#2850).</summary>
  /// <param name="connectionFactory">The connection factory.</param>
  /// <param name="jsonOptions">The JSON options.</param>
  /// <param name="guidOrdering">The time-ordering check, or null for the default validator.</param>
  /// <param name="protectedPayloads">The key leases, or null to refuse protected payloads.</param>
  protected DapperEventStoreBase(
    IDbConnectionFactory connectionFactory,
    JsonSerializerOptions jsonOptions,
    Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering,
    Whizbang.Core.DataProtection.ProtectedPayloadLeases? protectedPayloads
  ) {
    GuidOrdering = guidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default;
    ProtectedPayloads = protectedPayloads ?? Whizbang.Core.DataProtection.ProtectedPayloadLeases.None;
    ArgumentNullException.ThrowIfNull(connectionFactory);
    ArgumentNullException.ThrowIfNull(jsonOptions);

    ConnectionFactory = connectionFactory;
    JsonOptions = jsonOptions;
  }

  /// <summary>
  /// Ensures the connection is open. Handles both pre-opened and closed connections.
  /// </summary>
  protected static void EnsureConnectionOpen(IDbConnection connection) {
    if (connection.State != ConnectionState.Open) {
      connection.Open();
    }
  }

  /// <summary>
  /// Gets the SQL command to append a new event to a stream.
  /// Parameters: @EventId (Guid), @StreamId (Guid), @SequenceNumber (long),
  ///             @EventType (string), @EventData (string), @Metadata (string),
  ///             @Scope (string), @CreatedAt (DateTimeOffset)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_WithNullEnvelope_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  protected abstract string GetAppendSql();

  /// <summary>
  /// Gets the SQL query to read events from a stream.
  /// Should return: EventData, Metadata, Scope (all as JSONB/string)
  /// Parameters: @StreamId (Guid), @FromSequence (long)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  protected abstract string GetReadSql();

  /// <summary>
  /// Gets the SQL query to get the last version number for a stream.
  /// Should return MAX(version) or -1 if stream doesn't exist.
  /// Parameters: @StreamId (Guid)
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  protected abstract string GetLastSequenceSql();

  /// <summary>
  /// AOT-compatible append with explicit stream ID.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_WithNullEnvelope_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  public abstract Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default);

  /// <summary>
  /// Appends an event to the specified stream using a raw message.
  /// Derived classes must implement this to handle envelope lookup from IEnvelopeRegistry
  /// or create a minimal envelope if not found.
  /// </summary>
  public abstract Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull;

  /// <summary>
  /// Reads events from a stream starting from a specific sequence number.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  public abstract IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    long fromSequence,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Reads events from a stream starting after a specific event ID (UUIDv7-based).
  /// </summary>
  public abstract IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    Guid? fromEventId,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Reads events from a stream polymorphically, deserializing each event to its concrete type.
  /// </summary>
  public abstract IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
    Guid streamId,
    Guid? fromEventId,
    IReadOnlyList<Type> eventTypes,
    CancellationToken cancellationToken = default);

  /// <summary>
  /// Perspective row retention, the resurrection-on-wake history probe. Declared here (virtual,
  /// interface default) so a derived store's override takes part in the interface mapping: a
  /// method added on the derived class alone would never be reached through
  /// <see cref="IEventStore"/>, and the interface default (false) would silently disable
  /// resurrection.
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  public virtual Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>The perspective-aware form of the probe (issue #696); see the untyped overload.</summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  public virtual Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// A stream's start once its first event is gone (#2152). Declared here (virtual, interface default) for the reason
  /// the history probes are: a derived store's override takes part in the interface mapping.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
  public virtual Task<DateTime?> GetStreamStartedAtAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<DateTime?>(null);

  /// <summary>
  /// Database-specific SQL for querying events between two checkpoint IDs (exclusive start, inclusive end).
  /// </summary>
  protected abstract string GetEventsBetweenSql();

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoredMetadataRowValuesTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public async Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var rows = await QueryEventsBetweenAsync(connection, GetEventsBetweenSql(), streamId, afterEventId, upToEventId, cancellationToken);
    var envelopes = new List<MessageEnvelope<TMessage>>();

    var eventTypeInfo = JsonOptions.GetTypeInfo(typeof(TMessage));

    foreach (var row in rows) {
      object? read;
      // #2850: a protected payload is read under its keys.
      using (ProtectedPayloads.EnterForRead(typeof(TMessage), row.EventData)) {
        read = JsonSerializer.Deserialize(row.EventData, eventTypeInfo);
      }
      var eventData = read ?? throw new InvalidOperationException($"Failed to deserialize event of type {row.EventType}");

      envelopes.Add(_buildEnvelope<TMessage>((TMessage)eventData, row));
    }

    return envelopes;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoredMetadataRowValuesTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public async Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(eventTypes);

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var rows = await QueryEventsBetweenAsync(connection, GetEventsBetweenSql(), streamId, afterEventId, upToEventId, cancellationToken);
    var envelopes = new List<MessageEnvelope<IEvent>>();

    // Build type lookup dictionary for fast O(1) lookups (AOT-compatible)
    var typeLookup = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);

    foreach (var row in rows) {
      var envelope = _tryDeserializePolymorphicRow(row, typeLookup);
      if (envelope != null) {
        envelopes.Add(envelope);
      }
    }

    return envelopes;
  }

  /// <summary>
  /// Gets the last sequence number for a stream. Returns -1 if stream doesn't exist.
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  public async Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var lastSequence = await QueryLastSequenceAsync(connection, GetLastSequenceSql(), streamId, cancellationToken);

    return lastSequence ?? -1;
  }

  /// <summary>
  /// The statement every store statement runs as (#3150): a plain ADO.NET command on <paramref name="connection"/>. A
  /// driver overrides it to run its statements as its own command.
  /// </summary>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="transaction">The transaction it runs in, if any.</param>
  /// <returns>The statement, with nothing bound.</returns>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreBaseTests.cs</tests>
  protected virtual DbStatement CreateStatement(IDbConnection connection, string sql, IDbTransaction? transaction = null) =>
    DbStatement.On(connection, sql, transaction);

  /// <summary>
  /// Runs <see cref="GetEventsBetweenSql"/>, binding <c>@StreamId</c>, <c>@AfterEventId</c> and <c>@UpToEventId</c>.
  /// </summary>
  /// <remarks>
  /// Runs as a <see cref="CreateStatement"/> statement, a plain ADO.NET command, so it runs under native AOT (#3150). Each column is read by name, ignoring case, as Dapper
  /// read it; a column the statement does not select leaves its member at its default.
  /// </remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="afterEventId">The exclusive lower bound, or null to read from the stream's start.</param>
  /// <param name="upToEventId">The inclusive upper bound.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The rows, in the statement's order.</returns>
  protected virtual async Task<IReadOnlyList<EventRow>> QueryEventsBetweenAsync(
      IDbConnection connection, string sql, Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql)
      .Bind("StreamId", streamId).Bind("AfterEventId", afterEventId).Bind("UpToEventId", upToEventId);
    return await statement.QueryAsync(ReadEventRow, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Runs <see cref="GetLastSequenceSql"/>, binding <c>@StreamId</c>.</summary>
  /// <remarks>Runs as a <see cref="CreateStatement"/> statement; see <see cref="QueryEventsBetweenAsync"/> (#3150).</remarks>
  /// <param name="connection">The open connection.</param>
  /// <param name="sql">The statement.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The stream's last sequence, or null when it has none.</returns>
  protected virtual async Task<long?> QueryLastSequenceAsync(IDbConnection connection, string sql, Guid streamId, CancellationToken cancellationToken) {
    await using var statement = CreateStatement(connection, sql).Bind("StreamId", streamId);
    return await statement.ScalarInt64Async(cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Reads an event row as the store's reads select it, by column name as Dapper did: a column the read does not select
  /// leaves its member at its default.
  /// </summary>
  /// <param name="row">The current row.</param>
  /// <returns>The row.</returns>
  /// <tests>tests/Whizbang.Data.Tests/DapperEventStoreBaseTests.cs:ReadEventRow_RequiresARowAsync</tests>
  protected static EventRow ReadEventRow(DbStatementRow row) {
    ArgumentNullException.ThrowIfNull(row);
    return new() {
      EventId = row.GetGuid("EventId"),
      EventType = row.GetString("EventType", string.Empty)!,
      EventData = row.GetString("EventData", string.Empty)!,
      Metadata = row.GetString("Metadata", string.Empty)!,
      Scope = row.GetString("Scope"),
      Version = row.GetInt64("Version"),
      IsFirstInStream = row.GetBoolean("IsFirstInStream"),
      OriginServiceId = row.GetGuid("OriginServiceId"),
      OriginCommitSequence = row.GetInt64("OriginCommitSequence"),
      OriginStreamVersion = row.GetInt64("OriginStreamVersion"),
      CommitSequence = row.GetInt64("CommitSequence"),
    };
  }

  /// <summary>
  /// Attempts to deserialize a single row into a polymorphic MessageEnvelope.
  /// Returns null if the event type is not in the type lookup (not relevant to this perspective).
  /// </summary>
  private MessageEnvelope<IEvent>? _tryDeserializePolymorphicRow(
      EventRow row,
      Dictionary<string, Type> typeMap) {
    // Skip events that aren't in the perspective's list (canonical resolver).
    if (!EventTypeMatchingHelper.TryResolveType(typeMap, row.EventType, out var concreteType)) {
      return null;
    }

    var eventTypeInfo = JsonOptions.GetTypeInfo(concreteType);
    object? read;
    // #2850: a protected payload is read under its keys.
    using (ProtectedPayloads.EnterForRead(concreteType, row.EventData)) {
      read = JsonSerializer.Deserialize(row.EventData, eventTypeInfo);
    }
    var eventData = read ?? throw new InvalidOperationException($"Failed to deserialize event of type {row.EventType}");

    return _buildEnvelope<IEvent>((IEvent)eventData, row);
  }

  /// <summary>
  /// Builds a MessageEnvelope from deserialized event data and the raw row metadata/scope.
  /// </summary>
  private MessageEnvelope<TMessage> _buildEnvelope<TMessage>(TMessage payload, EventRow row) {
    var (messageId, hops, dispatchContext) = _deserializeMetadataAndHops(row.Metadata, row.EventType, row.EventId);
    StoredScope.RestoreInto(hops, StoredScope.Read(row.Scope, JsonOptions));

    return new MessageEnvelope<TMessage> {
      MessageId = MessageId.From(messageId),
      Payload = payload,
      Hops = hops,
      DispatchContext = dispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      // #1738: the stream version, when the read selects it, which is how the archive seam sees a gap at a stream's start.
      LocalStreamVersion = row.Version,
      // #2509: the event's origin, when the read selects it, as the EF Core store carries it: a replay deals a received
      // stream into its origin's order by it.
      SourceServiceId = row.OriginServiceId ?? Guid.Empty,
      SourceCommitSequence = row.OriginCommitSequence ?? 0,
      // #2800: the version the origin appended it at, which places an event received before its stamp.
      SourceStreamVersion = row.OriginStreamVersion,
      // #3193: its commit sequence here, when the read selects it: a replay decides "committed after" by it alone (#3154).
      LocalCommitSequence = row.CommitSequence,
      // #2435: the row is a marker, read as the newest copy of its key.
      BodyMarker = row.Marker,
    };
  }

  private (Guid messageId, List<MessageHop> hops, MessageDispatchContext? dispatchContext) _deserializeMetadataAndHops(string metadataJson, string eventType, Guid? eventId) {
    var metadataDictTypeInfo = JsonOptions.GetTypeInfo(typeof(Dictionary<string, JsonElement>));
    var metadataDict = JsonSerializer.Deserialize(metadataJson, metadataDictTypeInfo) as Dictionary<string, JsonElement>
                       ?? throw new InvalidOperationException($"Failed to deserialize metadata for event type {eventType}");

    // #2323: a row whose message id is its event id leaves it out.
    var messageId = JsonbPersistenceModel.MessageIdOf(metadataDict, eventId);

    List<MessageHop> hops;
    if (metadataDict.TryGetValue("hops", out var hopsElem)) {
      var hopsTypeInfo = JsonOptions.GetTypeInfo(typeof(List<MessageHop>));
      hops = JsonSerializer.Deserialize(hopsElem.GetRawText(), hopsTypeInfo) as List<MessageHop> ?? [];
    } else {
      hops = [];
    }

    MessageDispatchContext? dispatchContext = null;
    if (metadataDict.TryGetValue("dc", out var dcElem)) {
      var dcTypeInfo = JsonOptions.GetTypeInfo(typeof(MessageDispatchContext));
      dispatchContext = JsonSerializer.Deserialize(dcElem.GetRawText(), dcTypeInfo) as MessageDispatchContext;
    }

    return (messageId, hops, dispatchContext);
  }

  /// <summary>
  /// Internal row structure for Dapper mapping (3-column JSONB pattern).
  /// </summary>
  protected class EventRow {
    /// <summary>
    /// The row's event id (<c>wh_event_store.event_id</c>), when the read selects it: the message id of a row whose
    /// metadata left it out (#2323).
    /// </summary>
    public Guid? EventId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string EventData { get; set; } = string.Empty;
    public string Metadata { get; set; } = string.Empty;
    public string? Scope { get; set; }
    /// <summary>
    /// The marker context (#2435), set by a store that resolves body locators when <see cref="EventData"/> and
    /// <see cref="EventType"/> are another event's, read at this row's position; null for a row read with its own body.
    /// </summary>
    public EventBodyMarker? Marker { get; set; }
    /// <summary>The row's position in its stream (<c>wh_event_store.version</c>), when the read selects it.</summary>
    public long? Version { get; set; }
    /// <summary>
    /// Whether the row is the first in its stream, when the read selects it (#1878): version 0, or version 1 when the
    /// stream holds no version 0.
    /// </summary>
    public bool IsFirstInStream { get; set; }
    /// <summary>
    /// The service the event was received from (<c>wh_event_store.origin_service_id</c>), when the read selects it; null
    /// for a local event (#2509).
    /// </summary>
    public Guid? OriginServiceId { get; set; }
    /// <summary>
    /// The event's position at the service it was received from (<c>wh_event_store.origin_commit_sequence</c>), when the
    /// read selects it; null for a local event (#2509).
    /// </summary>
    public long? OriginCommitSequence { get; set; }
    /// <summary>
    /// The version the origin appended the event at (<c>wh_event_store.origin_stream_version</c>), when the read selects
    /// it; null for a local event or one from an origin that sent none (#2800).
    /// </summary>
    public long? OriginStreamVersion { get; set; }
    /// <summary>
    /// The event's commit sequence here (<c>wh_event_store.commit_sequence</c>), when the read selects it; null while the
    /// event is not stamped yet (#3193).
    /// </summary>
    public long? CommitSequence { get; set; }
  }

  /// <inheritdoc />
  public virtual List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
    return [];
  }
}
