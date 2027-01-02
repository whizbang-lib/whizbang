// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Data;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Policies;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Custom;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.Dapper.Postgres;

/// <summary>
/// PostgreSQL-specific implementation of IEventStore using Dapper with 3-column JSONB pattern.
/// Stream ID is inferred from event's [AggregateId] property.
/// Uses JsonbSizeValidator for C#-based size validation.
/// </summary>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStoreTests.cs</tests>
#pragma warning disable CS9113 // Primary constructor parameters are unread - retained for backward compatibility
public partial class DapperPostgresEventStore(
  IDbConnectionFactory connectionFactory,
  JsonSerializerOptions jsonOptions,
  IJsonbPersistenceAdapter<IMessageEnvelope> adapter,
  JsonbSizeValidator sizeValidator,
  IPolicyEngine policyEngine,
  IPerspectiveInvoker? perspectiveInvoker,
  ILogger<DapperPostgresEventStore> logger,
  Whizbang.Core.IEphemeralModeResolver? ephemeralModeResolver = null,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null,
  Whizbang.Core.DataProtection.ProtectedPayloadLeases? protectedPayloads = null,
  Whizbang.Core.Lifecycle.SupersedeLayouts? supersedeLayouts = null
  // IEventStore is re-implemented here (#2659): the base implements it, so without this an interface call of
  // GetStreamHeadAsync would reach its default and never this store's read of wh_stream_head.
#pragma warning disable RCS1182 // Remove redundant base interface: the re-implementation is what maps GetStreamHeadAsync
  ) : DapperEventStoreBase(connectionFactory, jsonOptions, guidOrdering, protectedPayloads), IEventStore, Whizbang.Data.Postgres.IDirectAppendRowBuilder {
#pragma warning restore RCS1182, CS9113
  /// <summary>The SQL parameter name every statement binds the stream id to.</summary>
  private const string STREAM_ID_PARAMETER = "StreamId";

  private readonly IJsonbPersistenceAdapter<IMessageEnvelope> _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
  private readonly JsonbSizeValidator _sizeValidator = sizeValidator ?? throw new ArgumentNullException(nameof(sizeValidator));
  private readonly IPolicyEngine _policyEngine = policyEngine ?? throw new ArgumentNullException(nameof(policyEngine));
  // #1546: resolves [Ephemeral] declared on a type, so an appended event's kind is the one the dispatch path stamps.
  private readonly Whizbang.Core.IEphemeralModeResolver? _ephemeralModeResolver = ephemeralModeResolver;
  // #2435: what a read does with a marker of each superseding type; none delivers every marker.
  private readonly Whizbang.Core.Lifecycle.SupersedeLayouts? _supersedeLayouts = supersedeLayouts;

  /// <summary>
  /// The rows of a read with every body resolved (#2435): the one path under every read of this store. A row whose body
  /// row holds no content (its body is not stored inline) is resolved through its locator, all such rows of the read in
  /// one statement (<see cref="Whizbang.Data.Postgres.EventBodyLocatorSql"/>): a marker is read as the newest copy of its
  /// key, under that copy's type, with its marker context; a marker its type skips, or one no copy of whose key is stored
  /// whole, is left out, and so is an event with no body row at all (a body a reap deleted), as the EF Core store passes
  /// over it. A read with no such row runs no statement and returns its rows as they are.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#the-read-path</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperSupersededMarkerReadTests.cs</tests>
  private async Task<IReadOnlyList<EventRow>> _resolvedAsync(
      IDbConnection connection, IReadOnlyList<EventRow> rows, CancellationToken cancellationToken) {
    Guid[] located = [.. rows.Where(_isLocated).Select(r => r.EventId.GetValueOrDefault())];
    if (located.Length == 0) {
      return rows;
    }
    Dictionary<Guid, Whizbang.Data.Postgres.LocatedEventBody> bodies;
    await using (var command = ((System.Data.Common.DbConnection)connection).CreateWhizbangCommand()) {
      // No schema prefix: this store's statements name their tables bare, on the connection's search path.
      bodies = await Whizbang.Data.Postgres.EventBodyLocatorSql.ResolveAsync(
        command, string.Empty, located, _supersedeLayouts, logger, cancellationToken).ConfigureAwait(false);
    }
    var resolved = new List<EventRow>(rows.Count);
    foreach (var row in rows) {
      if (!_isLocated(row)) {
        resolved.Add(row);
        continue;
      }
      var body = bodies[row.EventId.GetValueOrDefault()].Body;
      if (body.Resolution == EventBodyResolution.Marker) {
        row.EventType = body.EventType;
        row.EventData = body.Data!;
        row.Marker = body.Marker;
        resolved.Add(row);
      }
    }
    return resolved;
  }

  // No content came back with the row: its body is not stored inline, so the resolver says what the read returns (#2435).
  private static bool _isLocated(EventRow row) => row.EventData.Length == 0;

  /// <inheritdoc />
  /// <remarks>#2435: with every body resolved, as every read of this store.</remarks>
  protected override async Task<IReadOnlyList<EventRow>> QueryEventsBetweenAsync(
      IDbConnection connection, string sql, Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken) =>
    await _resolvedAsync(connection,
      await base.QueryEventsBetweenAsync(connection, sql, streamId, afterEventId, upToEventId, cancellationToken).ConfigureAwait(false),
      cancellationToken).ConfigureAwait(false);

  /// <summary>
  /// Appends an event to the specified stream (AOT-compatible).
  /// Stream ID is provided explicitly, avoiding reflection.
  /// Splits envelope into 3 JSONB columns and validates size. The database assigns the version under the
  /// stream's advisory lock (<c>wh_append_event</c>, migration 224), so concurrent appends to one stream
  /// serialize instead of colliding, and nothing is retried (#1555).
  /// </summary>
  /// <docs>fundamentals/events/event-store#appending-and-concurrency</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_ParallelAppendsToOneStream_AllSucceedWithVersionsZeroToNMinusOneAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_DuplicateEventId_FailsClearly_WithoutRetryingAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_WithNonUniqueViolationException_ShouldPropagateExceptionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperMixedStreamGuardTests.cs:AppendAsync_SourcedEventOnAnEphemeralStream_ThrowsAndStoresNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamSealingTests.cs:AppendAsync_TerminalEvent_SealsTheStream_AndTheNextAppendThrowsStreamSealedExceptionAsync</tests>
  /// <exception cref="MixedStreamEventException">The event would make its stream hold both ephemeral and Sourced
  /// events (WHIZ133); nothing is stored.</exception>
  /// <exception cref="StreamSealedException">The stream is sealed (#1733); nothing is stored.</exception>
  public override async Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(envelope);
    GuidOrdering.ValidateAppend(streamId, envelope, "DapperPostgresEventStore.Append");

    var jsonb = await _prepareJsonbAsync(envelope);

    await _insertEventAsync(streamId, envelope, jsonb, cancellationToken);
  }

  /// <inheritdoc />
  public override Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(message);

    var envelope = _createMinimalEnvelope(message);
    return AppendAsync(streamId, envelope, cancellationToken);
  }

  /// <summary>
  /// Reads events from a stream by stream ID (UUID) with strong typing.
  /// Reconstructs envelope from 3 JSONB columns.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_ParallelAppendsToOneStream_AllSucceedWithVersionsZeroToNMinusOneAsync</tests>
  public override async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    long fromSequence,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    List<EventRow> rows;
    await using (var statement = PostgresStatement.On(connection, GetReadSql()).Bind(STREAM_ID_PARAMETER, streamId).Bind("FromSequence", fromSequence)) {
      rows = await statement.QueryAsync(ReadEventRow, cancellationToken);
    }

    foreach (var row in await _resolvedAsync(connection, rows, cancellationToken)) {
      yield return _deserializeRow<TMessage>(row);
    }
  }

  /// <summary>
  /// Reads events from a stream starting after a specific event ID (UUIDv7-based).
  /// Uses UUIDv7 time ordering for natural event sequence without sequence numbers.
  /// Reconstructs envelope from 3 JSONB columns.
  /// </summary>
  public override async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
    Guid streamId,
    Guid? fromEventId,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var sql = _getReadByEventIdSql(fromEventId);

    List<EventRow> rows;
    await using (var statement = PostgresStatement.On(connection, sql).Bind(STREAM_ID_PARAMETER, streamId).Bind("FromEventId", fromEventId)) {
      rows = await statement.QueryAsync(ReadEventRow, cancellationToken);
    }

    foreach (var row in await _resolvedAsync(connection, rows, cancellationToken)) {
      yield return _deserializeRow<TMessage>(row);
    }
  }

  /// <summary>
  /// Reads events from a stream polymorphically, deserializing each event to its concrete type.
  /// Uses the event_type column to determine which concrete type to deserialize to.
  /// </summary>
  /// <remarks>
  /// The stream is read in its own order: <c>version</c> ascending, <c>event_id</c> breaking ties, as the EF Core
  /// store reads it, and each envelope carries its version (<see cref="MessageEnvelope{T}.LocalStreamVersion"/>) and
  /// its origin (<see cref="MessageEnvelope{T}.SourceServiceId"/>, <see cref="MessageEnvelope{T}.SourceCommitSequence"/>),
  /// which the replay deals a received stream into its origin's order by (#2509).
  /// An event id is minted before commit, so two producers can append in the opposite order to their ids (#1003);
  /// a commit sequence stamped after the fact can run backward against the versions (#1352). Either order would
  /// replay the stream backward.
  /// </remarks>
  /// <docs>fundamentals/events/event-store#read-order</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.EdgeCaseTests.cs:ReadPolymorphicAsync_IdsAndCommitsRunBackwardToVersions_ReadsInStreamOrderAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoredMetadataRowValuesTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventOriginReadTests.cs:Replay_OfAReceivedStreamReadOnDapper_FoldsInItsOriginsOrderAsync</tests>
  public override async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
    Guid streamId,
    Guid? fromEventId,
    IReadOnlyList<Type> eventTypes,
    [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
    var sql = _getReadInStreamOrderSql(fromEventId);

    List<EventRow> rows;
    await using (var statement = PostgresStatement.On(connection, sql).Bind(STREAM_ID_PARAMETER, streamId).Bind("FromEventId", fromEventId)) {
      rows = await statement.QueryAsync(ReadEventRow, cancellationToken);
    }

    foreach (var row in await _resolvedAsync(connection, rows, cancellationToken)) {
      yield return _deserializePolymorphicRow(row, typeMap, streamId);
    }
  }

  /// <summary>
  /// Determines whether an exception represents a PostgreSQL unique constraint violation (23505 error or message pattern match).
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.UnitTests.cs:IsUniqueConstraintViolation_WithNonPostgresException_UniqueConstraintMessage_ShouldReturnTrueAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.UnitTests.cs:IsUniqueConstraintViolation_WithNonPostgresException_DuplicateKeyMessage_ShouldReturnTrueAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.UnitTests.cs:IsUniqueConstraintViolation_WithNonPostgresException_CaseInsensitive_ShouldReturnTrueAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.UnitTests.cs:IsUniqueConstraintViolation_WithNonPostgresException_DifferentMessage_ShouldReturnFalseAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.UnitTests.cs:IsUniqueConstraintViolation_WithArgumentException_DifferentMessage_ShouldReturnFalseAsync</tests>
  internal static bool IsUniqueConstraintViolation(Exception ex) {
    if (ex is Npgsql.PostgresException pgEx) {
      return pgEx.SqlState == "23505"; // unique_violation
    }
    return ex.Message.Contains("unique constraint", StringComparison.OrdinalIgnoreCase) ||
           ex.Message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase);
  }

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for appending an event: one call to <c>wh_append_event</c>
  /// (migration 224), which takes the stream's advisory lock, inserts the pointer row at the next version
  /// and the body into <c>wh_event_body</c>, and returns the version it assigned.
  /// </summary>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_ParallelAppendsToOneStream_AllSucceedWithVersionsZeroToNMinusOneAsync</tests>
  /// <remarks>The aggregate id is the stream id, so the statement passes <c>@StreamId</c> for both.</remarks>
  protected override string GetAppendSql() => @"
    SELECT wh_append_event(
      @EventId, @StreamId, @StreamId, @AggregateType, @EventType,
      @EventData::jsonb, @Metadata::jsonb, @Scope::jsonb, @CreatedAt, @Flags)";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for reading events from a stream by sequence number.
  /// </summary>
  /// <tests>No tests found</tests>
  protected override string GetReadSql() => @"
    SELECT
      es.event_id AS EventId,
      es.event_type AS EventType,
      eb.event_data::text AS EventData,
      eb.metadata::text AS Metadata,
      es.scope::text AS Scope,
      es.version AS Version, es.origin_service_id AS OriginServiceId, es.origin_commit_sequence AS OriginCommitSequence, es.origin_stream_version AS OriginStreamVersion, es.commit_sequence AS CommitSequence
    FROM wh_event_store es
    LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = @StreamId AND es.version >= @FromSequence
    ORDER BY es.version";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for querying events between two checkpoints: after the lower one's position in the
  /// stream, through the upper one's, in stream order (#2381). Guid.Empty means "no upper bound" - read all events for the
  /// stream.
  /// </summary>
  /// <remarks>
  /// A checkpoint the stream does not hold has no position in it (its version lookup is NULL), and is compared by id, the
  /// order the read always had for one, as the stream-order read does (#2379).
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.EdgeCaseTests.cs:GetEventsBetweenPolymorphicAsync_AfterTheEventWithTheHighestId_ReadsByVersionThroughTheUpperAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.EdgeCaseTests.cs:GetEventsBetweenPolymorphicAsync_BetweenEventsTheStreamDoesNotHold_SelectsByTheirIdsAsync</tests>
  protected override string GetEventsBetweenSql() => @"
    SELECT es.event_id AS EventId, es.event_type AS EventType, eb.event_data::text AS EventData, eb.metadata::text AS Metadata, es.scope::text AS Scope,
           es.version AS Version, es.origin_service_id AS OriginServiceId, es.origin_commit_sequence AS OriginCommitSequence, es.origin_stream_version AS OriginStreamVersion, es.commit_sequence AS CommitSequence
    FROM wh_event_store es
    LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
    WHERE es.stream_id = @StreamId
      AND (@UpToEventId = '00000000-0000-0000-0000-000000000000' OR COALESCE(
        es.version <= (SELECT a.version FROM wh_event_store a WHERE a.stream_id = @StreamId AND a.event_id = @UpToEventId),
        es.event_id <= @UpToEventId))
      AND (@AfterEventId IS NULL OR COALESCE(
        es.version > (SELECT a.version FROM wh_event_store a WHERE a.stream_id = @StreamId AND a.event_id = @AfterEventId),
        es.event_id > @AfterEventId))
    ORDER BY es.version, es.event_id";

  /// <summary>
  /// Returns the PostgreSQL-specific SQL for retrieving the last sequence number in a stream.
  /// </summary>
  /// <remarks>#1933: a stream archived whole answers the last version its tombstone records, in the same statement.</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamHistoryProbeTests.cs</tests>
  protected override string GetLastSequenceSql() => Whizbang.Data.Postgres.ArchivedStreamHistorySql.LastSequence(string.Empty);

  /// <inheritdoc/>
  /// <remarks>Reads <c>wh_stream_head</c>, the head the append's check reads (#2659).</remarks>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamVersionCheckTests.cs:StoreOutboxMessagesAsync_AStreamOnlyItsLedgerRowRecords_ReadThenAppended_IsStoredAsync</tests>
  public async Task<long> GetStreamHeadAsync(Guid streamId, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);
    await using var statement = PostgresStatement.On(connection, Whizbang.Data.Postgres.StreamHeadSql.Head(string.Empty)).Bind(STREAM_ID_PARAMETER, streamId);
    // No head reads as 0, as Dapper read it.
    return Convert.ToInt64(await statement.ScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// #3193: the commit sequence stamped on <paramref name="eventId"/>, wherever the event lives (the hot store, else the
  /// table archive, else an object archive's position index), through the statement the EF Core driver runs
  /// (<c>ArchivedStreamHistorySql.CommitSequenceOf</c>). Null while the event is not stamped, or for an event the store
  /// never held. A replay starts from a snapshot's event here and decides "committed after" by commit sequences alone
  /// (#3154); the driver answered none before, so every start read as unstamped.
  /// </summary>
  /// <param name="eventId">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The event's commit sequence, or null.</returns>
  /// <docs>fundamentals/events/archive-store#version-questions</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventCommitSequenceLookupTests.cs:AHotEvent_AnswersItsStamp_OrNoneWhileUnstampedAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventCommitSequenceLookupTests.cs:AnEventInTheTableArchive_AnswersTheStampItWasArchivedWithAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventCommitSequenceLookupTests.cs:AnEventInAnObjectArchive_AnswersTheStampItsPositionIndexKeepsAsync</tests>
  public async Task<long?> GetCommitSequenceAsync(Guid eventId, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);
    await using var statement = PostgresStatement.On(connection, Whizbang.Data.Postgres.ArchivedStreamHistorySql.CommitSequenceOf(string.Empty))
      .Bind("EventId", eventId);
    return await statement.ScalarInt64Async(cancellationToken);
  }

  /// <summary>
  /// Perspective row retention, the resurrection-on-wake history probe: does this stream hold any
  /// event ordered before the given id? An indexed EXISTS over the stream's pointer rows; uuid
  /// ordering is the store's own ordering (UUIDv7 ids), the same comparison the EF Core driver uses.
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventStoreHistoryProbeTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamHistoryProbeTests.cs</tests>
  public override async Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);
    await using var statement = PostgresStatement.On(connection, Whizbang.Data.Postgres.ArchivedStreamHistorySql.HasEventsBefore(string.Empty))
      .Bind(STREAM_ID_PARAMETER, streamId).Bind("BeforeEventId", beforeEventId);
    var exists = await statement.ScalarAsync(cancellationToken) as bool?;
    return exists == true;
  }

  /// <summary>
  /// The perspective-aware history probe (issue #696): the stream's distinct pre-batch
  /// <c>event_type</c> values are read and matched in process through
  /// <see cref="EventTypeMatchingHelper"/>, the one strategy every read path shares, so a name a
  /// producer wrote in the decorated assembly-qualified form still matches. Mirrors the EF Core
  /// driver.
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventStoreHistoryProbeTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchivedStreamHistoryProbeTests.cs</tests>
  public override async Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(eventTypes);
    if (eventTypes.Count == 0) {
      return false;
    }
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);
    await using var statement = PostgresStatement.On(connection, Whizbang.Data.Postgres.ArchivedStreamHistorySql.EventTypesBefore(string.Empty))
      .Bind(STREAM_ID_PARAMETER, streamId).Bind("BeforeEventId", beforeEventId);
    var storedTypes = await statement.QueryAsync(static row => row.GetFirst(), cancellationToken);
    return Whizbang.Data.Postgres.ArchivedStreamHistorySql.AnyHandledOrArchived(storedTypes, eventTypes);
  }

  /// <summary>
  /// The stream's start once its first event is gone (#2152): the business time the superseding reaper or a prefix
  /// truncate recorded on the stream's ledger row. Null while the stream holds its first event. Mirrors the EF Core driver.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStreamStartedAtTests.cs</tests>
  public override async Task<DateTime?> GetStreamStartedAtAsync(Guid streamId, CancellationToken cancellationToken = default) {
    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);
    await using var statement = PostgresStatement.On(connection, Whizbang.Data.Postgres.StreamStartSql.StartedAt(string.Empty)).Bind(STREAM_ID_PARAMETER, streamId);
    var startedAt = await statement.ScalarAsync(cancellationToken) as DateTime?;
    return startedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
  }

  /// <summary>
  /// The values this store's direct append stores for <paramref name="payload"/> (#1741), so the book closer stores the
  /// closing summary and the opening balance exactly as an append would: the same envelope, persistence policies, size
  /// validation and kind bits.
  /// </summary>
  /// <typeparam name="TMessage">The type the event is stored as.</typeparam>
  /// <param name="payload">The event.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The row.</returns>
  /// <docs>fundamentals/events/closing-the-books</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperCloseBooksTests.cs</tests>
  public async ValueTask<Whizbang.Data.Postgres.DirectAppendRow> BuildAsync<TMessage>(TMessage payload, CancellationToken cancellationToken = default)
      where TMessage : notnull {
    var envelope = _createMinimalEnvelope(payload);
    var jsonb = await _prepareJsonbAsync(envelope);
    return new Whizbang.Data.Postgres.DirectAppendRow(
      envelope.MessageId.Value,
      TypeNameFormatter.FormatClrTypeName(typeof(TMessage)),
      TypeNameFormatter.Format(typeof(TMessage)),
      jsonb.DataJson,
      jsonb.MetadataJson,
      jsonb.ScopeJson,
      Whizbang.Data.Postgres.DirectAppendKind.Of(payload, _ephemeralModeResolver));
  }

  // --- Private helper methods ---

  /// <summary>
  /// Prepares the JSONB persistence model by applying policies and size validation.
  /// </summary>
  private async Task<JsonbPersistenceModel> _prepareJsonbAsync<TMessage>(MessageEnvelope<TMessage> envelope) {
    var payload = envelope.Payload!;
    // Persistence policies here are matched on the message and envelope alone; no scoped services
    // take part in the decision, so none are offered.
    var policyCtx = new PolicyContext(payload, envelope, services: null);
    var policy = await _policyEngine.MatchAsync(policyCtx);

    var jsonb = _adapter.ToJsonb(envelope, policy);
    return _sizeValidator.Validate(jsonb, TypeNameFormatter.SimpleName(typeof(TMessage)), policy);
  }

  /// <summary>
  /// Inserts a single event into the event store.
  /// </summary>
  private async Task _insertEventAsync<TMessage>(
    Guid streamId,
    MessageEnvelope<TMessage> envelope,
    JsonbPersistenceModel jsonb,
    CancellationToken cancellationToken) {

    using var connection = await ConnectionFactory.CreateConnectionAsync(cancellationToken);
    EnsureConnectionOpen(connection);

    await using var statement = _bindAppend(
      PostgresStatement.On(connection, GetAppendSql()), streamId, envelope, jsonb,
      Whizbang.Data.Postgres.DirectAppendKind.Of(envelope.Payload, _ephemeralModeResolver));

    try {
      // #1546: the caller awaits the append, so a WHIZ133 refusal reaches it as MixedStreamEventException, (#1733) an
      // append to a sealed stream as StreamSealedException, and (#1738) one to a stream archived whole as
      // StreamArchivedException.
      await Whizbang.Data.Postgres.StreamArchivedRefusal.RunAsync(() => Whizbang.Data.Postgres.StreamSealedRefusal.RunAsync(() =>
        Whizbang.Data.Postgres.MixedStreamRefusal.RunAsync(() => statement.ScalarAsync(cancellationToken))));
    } catch (Exception ex) when (IsUniqueConstraintViolation(ex)) {
      // The version is assigned under the stream's lock and can no longer collide, so a unique violation is
      // the event id: this event is already stored. Retrying would only fail the same way.
      throw new InvalidOperationException(
        $"Event {envelope.MessageId.Value} was not appended to stream '{streamId}': an event with this id is already stored. " +
        "Versions are assigned by the database under the stream's lock, so this is not a concurrent append.",
        ex);
    }
  }

  /// <summary>
  /// Binds the append statement's values.
  /// </summary>
  private static DbStatement _bindAppend<TMessage>(
    DbStatement statement,
    Guid streamId,
    MessageEnvelope<TMessage> envelope,
    JsonbPersistenceModel jsonb,
    int flags) =>
    statement
      .Bind("EventId", envelope.MessageId.Value)
      .Bind(STREAM_ID_PARAMETER, streamId)
      // CLR full type name (no assembly, '+'-nested) via the shared formatter — identical to the
      // EF Core store and matchable by IEventTypeRenameTool's clr_type_name UPDATE. Previously this
      // wrote the bare simple name (typeof(TMessage).Name), diverging from EF Core and the rename tool.
      .Bind("AggregateType", TypeNameFormatter.FormatClrTypeName(typeof(TMessage)))
      .Bind("EventType", TypeNameFormatter.Format(typeof(TMessage)))
      .Bind("EventData", jsonb.DataJson)
      .Bind("Metadata", jsonb.MetadataJson)
      .Bind("Scope", jsonb.ScopeJson)
      .Bind("CreatedAt", DateTimeOffset.UtcNow)
      // #1546: the event's kind, stored on the row and checked against its stream's (WHIZ133).
      .Bind("Flags", flags);

  /// <summary>
  /// Creates a minimal envelope for a raw message.
  /// </summary>
  private static MessageEnvelope<TMessage> _createMinimalEnvelope<TMessage>(TMessage message) {
    return new MessageEnvelope<TMessage> {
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
  }

  /// <summary>
  /// Returns the appropriate SQL for reading events by event ID, with or without a starting event ID filter: in stream
  /// order (version), after the starting event's version when the stream holds it and after its id otherwise (#2801).
  /// </summary>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ByEventId_ReadsTheStreamInTheOrderItWasWritten_WhateverTheIdsAsync</tests>
  private static string _getReadByEventIdSql(Guid? fromEventId) {
    if (fromEventId == null) {
      return @"SELECT es.event_id AS EventId,
                 es.event_type AS EventType,
                 eb.event_data::text AS EventData,
                 eb.metadata::text AS Metadata,
                 es.scope::text AS Scope,
                 es.version AS Version, es.origin_service_id AS OriginServiceId, es.origin_commit_sequence AS OriginCommitSequence, es.origin_stream_version AS OriginStreamVersion, es.commit_sequence AS CommitSequence
          FROM wh_event_store es
          LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
          WHERE es.stream_id = @StreamId
          ORDER BY es.version, es.event_id";
    }

    return @"SELECT es.event_id AS EventId,
                 es.event_type AS EventType,
                 eb.event_data::text AS EventData,
                 eb.metadata::text AS Metadata,
                 es.scope::text AS Scope,
                 es.version AS Version, es.origin_service_id AS OriginServiceId, es.origin_commit_sequence AS OriginCommitSequence, es.origin_stream_version AS OriginStreamVersion, es.commit_sequence AS CommitSequence
          FROM wh_event_store es
          LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id
          WHERE es.stream_id = @StreamId
            AND COALESCE(
              es.version > (SELECT a.version FROM wh_event_store a WHERE a.stream_id = @StreamId AND a.event_id = @FromEventId),
              es.event_id > @FromEventId)
          ORDER BY es.version, es.event_id";
  }

  /// <summary>
  /// The SQL that reads a stream in its own order (<c>version</c>, then <c>event_id</c>), after a starting event ID
  /// when one is given: the order a replay applies the stream in. Commit order matched it only for rows stamped as
  /// they were written; rows stamped after the fact run backward against their versions (#1352).
  /// </summary>
  /// <remarks>
  /// "After" the starting event is after its position in the stream, its version (#2379). After its id selected nothing
  /// when the event carries the stream's highest id, and a rewind from a snapshot there replayed nothing, forever. A
  /// starting event the stream does not hold has no position in it (the version comparison is NULL), and the read keeps
  /// the order it always had for one: after its id.
  /// </remarks>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.EdgeCaseTests.cs:ReadPolymorphicAsync_AfterTheEventWithTheHighestId_ReadsTheEventsAfterItsVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.EdgeCaseTests.cs:ReadPolymorphicAsync_AfterAnEventTheStreamDoesNotHold_ReadsAfterItsIdAsync</tests>
  private static string _getReadInStreamOrderSql(Guid? fromEventId) =>
    fromEventId is null
      ? READ_IN_STREAM_ORDER_COLUMNS + @"
          WHERE es.stream_id = @StreamId
          ORDER BY es.version, es.event_id"
      : READ_IN_STREAM_ORDER_COLUMNS + @"
          WHERE es.stream_id = @StreamId
            AND COALESCE(
              es.version > (SELECT a.version FROM wh_event_store a WHERE a.stream_id = @StreamId AND a.event_id = @FromEventId),
              es.event_id > @FromEventId)
          ORDER BY es.version, es.event_id";

  /// <summary>
  /// The replay read's columns and source. <c>IsFirstInStream</c> is decided from the event's position (#1878): version 0,
  /// or version 1 when the stream holds no version 0, so it holds whatever the read starts after. The version-0 probe
  /// runs for version-1 rows only (CASE evaluates its arms in order), one unique-index probe per stream.
  /// </summary>
  private const string READ_IN_STREAM_ORDER_COLUMNS = @"SELECT es.event_id AS EventId,
                 es.event_type AS EventType,
                 eb.event_data::text AS EventData,
                 eb.metadata::text AS Metadata,
                 es.scope::text AS Scope,
                 es.version AS Version, es.origin_service_id AS OriginServiceId, es.origin_commit_sequence AS OriginCommitSequence, es.origin_stream_version AS OriginStreamVersion, es.commit_sequence AS CommitSequence,
                 CASE
                   WHEN es.version = 0 THEN TRUE
                   WHEN es.version = 1 THEN NOT EXISTS (
                     SELECT 1 FROM wh_event_store e0 WHERE e0.stream_id = es.stream_id AND e0.version = 0)
                   ELSE FALSE
                 END AS IsFirstInStream
          FROM wh_event_store es
          LEFT JOIN wh_event_body eb ON eb.event_id = es.event_id";

  /// <summary>
  /// Deserializes an EventRow into a typed MessageEnvelope using the JSONB adapter.
  /// </summary>
  private MessageEnvelope<TMessage> _deserializeRow<TMessage>(EventRow row) {
    var jsonb = new JsonbPersistenceModel {
      DataJson = row.EventData,
      MetadataJson = row.Metadata,
      ScopeJson = row.Scope,
      EventId = row.EventId,
      OriginServiceId = row.OriginServiceId,
      OriginCommitSequence = row.OriginCommitSequence,
      OriginStreamVersion = row.OriginStreamVersion,
    };

    var envelope = _adapter.FromJsonb<TMessage>(jsonb);
    // #1738: every read carries the stream version, which is how the archive seam sees a gap at the start of a stream
    // without asking the archive.
    envelope.LocalStreamVersion = row.Version;
    // #3193: the event's commit sequence, null while unstamped: a replay decides "committed after" by it alone (#3154).
    envelope.LocalCommitSequence = row.CommitSequence;
    // #2435: the row is a marker, read as the newest copy of its key.
    envelope.BodyMarker = row.Marker;
    return envelope;
  }

  /// <summary>
  /// Decodes stored rows the way this store's polymorphic read does (#1738): the archive seam decodes archived rows with
  /// it, so an archived event comes back exactly as the hot read returns it. A row of a type the reader does not fold is
  /// skipped, as the drain skips it; a row that cannot be read is logged and skipped, so one bad row never fails the batch.
  /// </summary>
  /// <param name="streamEvents">The stored rows.</param>
  /// <param name="eventTypes">The event types the reader folds.</param>
  /// <returns>The decoded events, in the order given, each carrying its row's commit sequence.</returns>
  /// <docs>fundamentals/events/archive-store#read-through</docs>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveReadThroughTests.cs:DeserializeStreamEvents_DecodesAStoredRow_AndSkipsATypeTheReaderDoesNotFoldAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveReadThroughTests.cs:DeserializeStreamEvents_ARowThatCannotBeRead_IsSkipped_AndTheRestAreKeptAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperArchiveReadThroughTests.cs:DeserializeStreamEvents_ARowWhoseMessageIdIsNotAGuid_IsSkipped_AndTheRestAreKeptAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperStoredMetadataRowValuesTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public override List<MessageEnvelope<IEvent>> DeserializeStreamEvents(IReadOnlyList<StreamEventData> streamEvents, IReadOnlyList<Type> eventTypes) {
    ArgumentNullException.ThrowIfNull(streamEvents);
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
    var results = new List<MessageEnvelope<IEvent>>(streamEvents.Count);
    foreach (var raw in streamEvents) {
      if (!EventTypeMatchingHelper.TryResolveType(typeMap, raw.EventType, out var concreteType)) {
        continue;
      }
      try {
        // #2323: a row whose metadata left out its message id has it from its event id; a row with no metadata at all
        // still names none, and is skipped as unreadable, as before.
        var jsonb = new JsonbPersistenceModel {
          DataJson = raw.EventData,
          MetadataJson = raw.Metadata ?? "{}",
          ScopeJson = raw.Scope,
          EventId = raw.Metadata is null ? null : raw.EventId,
        };
        var eventData = _deserializeEventData(jsonb, concreteType);
        var (messageId, hops) = _deserializeMetadataAndHops(jsonb);
        StoredScope.RestoreInto(hops, StoredScope.Read(jsonb.ScopeJson, JsonOptions));
        var envelope = _buildPolymorphicEnvelope(eventData, messageId, hops, jsonb);
        envelope.LocalCommitSequence = raw.CommitSequence;
        // 576 (#2551): the event's stream position, which the drain applies the stream in, never its id.
        envelope.LocalStreamVersion = raw.Version;
        // #2435: the row is a marker, read as the newest copy of its key; the drain resolved it.
        envelope.BodyMarker = raw.BodyMarker;
        results.Add(envelope);
      } catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) {
        LogStoredRowUnreadable(logger, ex, raw.EventId, raw.EventType);
      }
    }
    return results;
  }

  [LoggerMessage(Level = LogLevel.Warning, Message = "Stored event {EventId} of type {EventType} could not be read and was skipped")]
  static partial void LogStoredRowUnreadable(ILogger logger, Exception exception, Guid eventId, string eventType);

  /// <summary>
  /// Deserializes an EventRow into a polymorphic MessageEnvelope using type resolution from the type map.
  /// </summary>
  private MessageEnvelope<IEvent> _deserializePolymorphicRow(
    EventRow row,
    Dictionary<string, Type> typeMap,
    Guid streamId) {

    var concreteType = _resolveEventType(row.EventType, typeMap, streamId);
    var jsonb = _rowToJsonbModel(row);
    var eventData = _deserializeEventData(jsonb, concreteType);

    var (messageId, hops) = _deserializeMetadataAndHops(jsonb);
    StoredScope.RestoreInto(hops, StoredScope.Read(jsonb.ScopeJson, JsonOptions));

    var envelope = _buildPolymorphicEnvelope(eventData, messageId, hops, jsonb);
    envelope.LocalStreamVersion = row.Version;
    envelope.IsFirstInLocalStream = row.IsFirstInStream;
    // #3193: the event's commit sequence, null while unstamped: a replay decides "committed after" by it alone (#3154).
    envelope.LocalCommitSequence = row.CommitSequence;
    // #2435: the row is a marker, read as the newest copy of its key.
    envelope.BodyMarker = row.Marker;
    return envelope;
  }

  /// <summary>
  /// Resolves a stored event type string to its CLR Type using the canonical resolver.
  /// Unlike the EFCore/base read paths (which skip unknown types), this store throws on an
  /// unrecognized type — preserving its historical fail-loud contract for direct stream reads.
  /// </summary>
  private static Type _resolveEventType(
    string eventType,
    Dictionary<string, Type> typeMap,
    Guid streamId) {

    if (EventTypeMatchingHelper.TryResolveType(typeMap, eventType, out var concreteType)) {
      return concreteType;
    }

    throw new InvalidOperationException(
      $"Event type '{eventType}' in stream {streamId} is not in the provided event types list. " +
      $"Available types: {string.Join(", ", typeMap.Keys)}");
  }

  /// <summary>
  /// Converts an EventRow to a JsonbPersistenceModel.
  /// </summary>
  private static JsonbPersistenceModel _rowToJsonbModel(EventRow row) {
    return new JsonbPersistenceModel {
      DataJson = row.EventData,
      MetadataJson = row.Metadata,
      ScopeJson = row.Scope,
      EventId = row.EventId,
      OriginServiceId = row.OriginServiceId,
      OriginCommitSequence = row.OriginCommitSequence,
      OriginStreamVersion = row.OriginStreamVersion,
    };
  }

  /// <summary>
  /// Deserializes event data from JSONB using the concrete type's JsonTypeInfo.
  /// </summary>
  private object _deserializeEventData(JsonbPersistenceModel jsonb, Type concreteType) {
    var typeInfo = JsonOptions.GetTypeInfo(concreteType);

    // #2850: a protected payload is read under its keys (every read of this store, the drain's included, comes here).
    using var keys = ProtectedPayloads.EnterForRead(concreteType, jsonb.DataJson);
    return JsonSerializer.Deserialize(jsonb.DataJson, typeInfo)
      ?? throw new InvalidOperationException($"Failed to deserialize event of type {TypeNameFormatter.DisplayName(concreteType)}");
  }

  /// <summary>
  /// Builds a polymorphic MessageEnvelope from deserialized event data.
  /// </summary>
  private static MessageEnvelope<IEvent> _buildPolymorphicEnvelope(
    object eventData,
    Guid messageId,
    List<MessageHop> hops,
    JsonbPersistenceModel jsonb) {

    if (eventData is not IEvent eventPayload) {
      throw new InvalidOperationException(
        $"Deserialized event of type {TypeNameFormatter.DisplayName(eventData.GetType())} does not implement IEvent.");
    }

    return new MessageEnvelope<IEvent> {
      MessageId = MessageId.From(messageId),
      Payload = eventPayload,
      Hops = hops,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      // #2509: the event's origin, when the read selected it, as the EF Core store's replay read carries it.
      SourceServiceId = jsonb.OriginServiceId ?? Guid.Empty,
      SourceCommitSequence = jsonb.OriginCommitSequence ?? 0,
      SourceStreamVersion = jsonb.OriginStreamVersion,   // #2800
    };
  }

  private (Guid messageId, List<MessageHop> hops) _deserializeMetadataAndHops(JsonbPersistenceModel jsonb) {
    var metadataDictTypeInfo = JsonOptions.GetTypeInfo(typeof(Dictionary<string, JsonElement>));
    var metadataDict = JsonSerializer.Deserialize(jsonb.MetadataJson, metadataDictTypeInfo) as Dictionary<string, JsonElement>
                       ?? throw new InvalidOperationException("Failed to deserialize metadata JSON");

    // #2323: a row whose message id is its event id leaves it out.
    var messageId = JsonbPersistenceModel.MessageIdOf(metadataDict, jsonb.EventId);

    List<MessageHop> hops;
    if (metadataDict.TryGetValue("hops", out var hopsElem)) {
      var hopsTypeInfo = JsonOptions.GetTypeInfo(typeof(List<MessageHop>));
      hops = JsonSerializer.Deserialize(hopsElem.GetRawText(), hopsTypeInfo) as List<MessageHop> ?? [];
    } else {
      hops = [];
    }

    return (messageId, hops);
  }
}
