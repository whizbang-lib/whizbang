// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Generated;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.EFCore.Postgres.Serialization;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// EF Core implementation of IEventStore using PostgreSQL with JSONB columns.
/// Provides append-only event storage for event sourcing and streaming scenarios.
/// Stores events with stream-based organization using sequence numbers.
/// </summary>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs</tests>
#pragma warning disable S2743 // Static diagnostic flag is intentionally per-generic-type (reads same env var)
public sealed class EFCoreEventStore<TDbContext>(
  TDbContext context,
  JsonSerializerOptions? jsonOptions = null,
  ILogger<EFCoreEventStore<TDbContext>>? logger = null,
  Whizbang.Core.IEphemeralModeResolver? ephemeralModeResolver = null,
  Whizbang.Core.Validation.GuidOrderingValidator? guidOrdering = null,
  Whizbang.Core.DataProtection.ProtectedPayloadLeases? protectedPayloads = null,
  Whizbang.Core.Lifecycle.SupersedeLayouts? supersedeLayouts = null) : IEventStore
  where TDbContext : DbContext {
  // #2435: what a read does with a marker of each superseding type; none delivers every marker.
  private readonly Whizbang.Core.Lifecycle.SupersedeLayouts? _supersedeLayouts = supersedeLayouts;
  // #2850: resolves the keys of a protected payload before it is written or read; none refuses such a payload.
  private readonly Whizbang.Core.DataProtection.ProtectedPayloadLeases _protectedPayloads =
    protectedPayloads ?? Whizbang.Core.DataProtection.ProtectedPayloadLeases.None;
  // #2528: an appended event id must be a UUIDv7; checked before anything is stored.
  private readonly Whizbang.Core.Validation.GuidOrderingValidator _guidOrdering = guidOrdering ?? Whizbang.Core.Validation.GuidOrderingValidator.Default;

  private const string APPEND_EVENT_FUNCTION = "wh_append_event";

  private readonly TDbContext _context = context ?? throw new ArgumentNullException(nameof(context));
  private readonly JsonSerializerOptions _jsonOptions = jsonOptions ?? EFCoreJsonContext.CreateCombinedOptions();
  // Null-object default so a drain deserialize failure is ALWAYS logged: DI supplies a real logger in
  // production; the NullLogger fallback only applies to manual construction / a log-free host.
  private readonly ILogger<EFCoreEventStore<TDbContext>> _logger = logger ?? NullLogger<EFCoreEventStore<TDbContext>>.Instance;
  // #1546: resolves [Ephemeral] declared on a type, so an appended event's kind is the one the dispatch path stamps.
  private readonly Whizbang.Core.IEphemeralModeResolver? _ephemeralModeResolver = ephemeralModeResolver;

  /// <summary>
  /// Body-aware read projection (E1 #13b4-1). Since the body offload (072) an ephemeral event's
  /// payload/metadata live in <c>wh_event_body</c> and the pointer's inline columns are NULL — so reads
  /// must resolve body-first with inline fallback (the same COALESCE the SQL read functions use), and a
  /// projection is required because materializing the full <see cref="EventStoreRecord"/> throws on the
  /// NULL inline columns. A row with BOTH sides NULL is a reaped ephemeral body: consumed,
  /// snapshot-covered history that readers skip rather than throw on.
  /// </summary>
  private sealed class EventRow {
    public Guid Id { get; init; }
    public Guid StreamId { get; init; }
    public string EventType { get; init; } = string.Empty;
    public int Version { get; init; }
    public bool IsFirstInStream { get; init; }
    public long? CommitSequence { get; init; }
    public Guid? OriginServiceId { get; init; }
    public long? OriginCommitSequence { get; init; }
    public long? OriginStreamVersion { get; init; }
    public JsonElement? EventData { get; init; }
    public EnvelopeMetadata? Metadata { get; init; }
    public PerspectiveScope? Scope { get; init; }
    // #2435: set when EventData and EventType are another event's, read at this event's position.
    public EventBodyMarker? Marker { get; init; }

    // A body row with no content: the body is not stored inline, so its locator says what the read returns (#2435).
    public bool IsLocated => EventData is null && Metadata is not null;
  }

  /// <summary>
  /// Projects a (filtered, ordered) pointer query into body-aware rows via LEFT JOIN on
  /// <c>wh_event_body</c>. Apply Where/OrderBy on the pointer query BEFORE calling this.
  /// </summary>
  /// <remarks>
  /// #3414: every lookup here is one index probe per row the pointer query returns, in every plan. PostgreSQL guesses a
  /// stream's length from the distinct stream ids in a sample, many times too long when most events are in long streams,
  /// and with that guess it answered an <c>EXISTS</c> by hashing the whole event store once per call, and joined the
  /// bodies by reading the whole body table. A subquery with a <c>LIMIT</c> can be neither hashed nor flattened into a join.
  /// The body's version test holds for every event and is there for Entity Framework, which turns a correlated
  /// <c>Take(1)</c> whose only condition is an equality into a <c>row_number()</c> over the whole body table; with a
  /// condition it cannot make a join key of, it stays a <c>LATERAL ... LIMIT 1</c>, a probe of the body's primary key.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadManyCostTests.cs</tests>
  // IDE0031 (use null propagation) is off across this projection: it is an EF Core expression
  // tree, where `b?.Metadata` is a compile error (CS8072, "an expression tree lambda may not
  // contain a null propagating operator"). The explicit null check is the only legal spelling,
  // and `dotnet format style` rewrites it to the illegal one on every run without this.
#pragma warning disable IDE0031
  private IQueryable<EventRow> _bodyAwareRows(IQueryable<EventStoreRecord> pointers) =>
    from e in pointers
    from b in _context.Set<EventBodyRecord>().AsNoTracking()
      .Where(body => body.EventId == e.Id && e.Version >= 0).Take(1).DefaultIfEmpty()
    select new EventRow {
      Id = e.Id,
      StreamId = e.StreamId,
      EventType = e.EventType,
      Version = e.Version,
      // The first event in its stream (#1878): version 0, or version 1 when the stream holds no version 0. The
      // lookup is a probe of the (stream_id, version) unique index, made for version-1 rows only.
      IsFirstInStream = e.Version == 0
        || (e.Version == 1 && _context.Set<EventStoreRecord>().Where(z => z.StreamId == e.StreamId && z.Version == 0)
          .Select(z => (int?)z.Version).FirstOrDefault() == null),
      CommitSequence = e.CommitSequence,
      OriginServiceId = e.OriginServiceId,
      OriginCommitSequence = e.OriginCommitSequence,
      OriginStreamVersion = e.OriginStreamVersion,
      Scope = e.Scope,
      // #13b4-3 (078): the inline columns are dropped — the body table IS the body. A missing body
      // row (reaped ephemeral) surfaces as NULL and the caller skips it.
      EventData = b != null ? (JsonElement?)b.EventData : null,
      Metadata = b != null ? b.Metadata : null,
    };
#pragma warning restore IDE0031

  /// <summary>
  /// The rows of a read with every body resolved (#2435): the one path under every read of this store. A row whose body
  /// is stored inline is returned as it is read, so a stream that holds no locator is streamed exactly as before and pays
  /// nothing. From the first row whose body is not inline, the rest of the read is taken to its end (one statement runs
  /// on the connection at a time) and those rows are resolved together in one statement
  /// (<see cref="Whizbang.Data.Postgres.EventBodyLocatorSql"/>), then returned in their order: a marker as the newest copy
  /// of its key, under that copy's type, with its marker context; a marker its type skips, or one no copy of whose key is
  /// stored whole, with no body, which every caller passes over as it passes over a reaped body.
  /// </summary>
  /// <docs>fundamentals/events/body-locator#the-read-path</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersededMarkerReadTests.cs</tests>
  private async IAsyncEnumerable<EventRow> _rowsAsync(
      IQueryable<EventStoreRecord> pointers, [EnumeratorCancellation] CancellationToken cancellationToken) {
    List<EventRow>? held = null;
    await foreach (var row in _bodyAwareRows(pointers).AsAsyncEnumerable().WithCancellation(cancellationToken)) {
      if (held is null && !row.IsLocated) {
        yield return row;
        continue;
      }
      (held ??= []).Add(row);
    }
    if (held is null) {
      yield break;
    }
    var located = await _locateAsync([.. held.Where(r => r.IsLocated).Select(r => r.Id)], cancellationToken).ConfigureAwait(false);
    foreach (var row in held) {
      yield return row.IsLocated ? _located(row, located[row.Id]) : row;
    }
  }

  /// <summary><see cref="_rowsAsync"/>, read to its end.</summary>
  private async Task<List<EventRow>> _rowListAsync(IQueryable<EventStoreRecord> pointers, CancellationToken cancellationToken) {
    var rows = new List<EventRow>();
    await foreach (var row in _rowsAsync(pointers, cancellationToken).ConfigureAwait(false)) {
      rows.Add(row);
    }
    return rows;
  }

  // What the store holds for the bodies of the given events, resolved; on the context's connection and in its transaction.
  private async Task<Dictionary<Guid, Whizbang.Data.Postgres.LocatedEventBody>> _locateAsync(Guid[] eventIds, CancellationToken cancellationToken) {
    var prefix = PgIdentifier.QualifyPrefix(
      EFCoreWorkCoordinator<TDbContext>.ResolveSchema(_context.Model, typeof(EventStoreRecord), logger: null));
    await _context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
    try {
      await using var command = _context.Database.GetDbConnection().CreateWhizbangCommand();
      command.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
      return await Whizbang.Data.Postgres.EventBodyLocatorSql.ResolveAsync(
        command, prefix, eventIds, _supersedeLayouts, _logger, cancellationToken).ConfigureAwait(false);
    } finally {
      await _context.Database.CloseConnectionAsync().ConfigureAwait(false);
    }
  }

  // The row as the read returns it: a marker carries its source's body and type; anything else keeps no body.
  private static EventRow _located(EventRow row, Whizbang.Data.Postgres.LocatedEventBody located) {
    var body = located.Body;
    if (body.Resolution != EventBodyResolution.Marker) {
      return row;
    }
    using var document = JsonDocument.Parse(body.Data!);
    return new EventRow {
      Id = row.Id,
      StreamId = row.StreamId,
      EventType = body.EventType,
      Version = row.Version,
      IsFirstInStream = row.IsFirstInStream,
      CommitSequence = row.CommitSequence,
      OriginServiceId = row.OriginServiceId,
      OriginCommitSequence = row.OriginCommitSequence,
      OriginStreamVersion = row.OriginStreamVersion,
      EventData = document.RootElement.Clone(),
      Metadata = row.Metadata,
      Scope = row.Scope,
      Marker = body.Marker,
    };
  }

  /// <summary>
  /// Appends an event to the specified stream.
  /// The database assigns the next version under the stream's advisory lock (<c>wh_append_event</c>,
  /// migration 224), so concurrent appends to one stream serialize rather than collide (#1555).
  /// Pending changes tracked by the context are saved first, as the append always flushed them.
  /// </summary>
  /// <docs>fundamentals/events/event-store#appending-and-concurrency</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreConcurrentAppendTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:AppendAsync_WithValidEnvelope_AppendsEventToStreamAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:AppendAsync_WithMultipleEvents_AssignsSequentialSequenceNumbersAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DirectAppendMixedStreamGuardTests.cs:DirectAppend_SourcedEventOnAnEphemeralStream_ThrowsAndStoresNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:DirectAppend_ToASealedStream_ThrowsStreamSealedException_AndStoresNothingAsync</tests>
  /// <exception cref="MixedStreamEventException">The event would make its stream hold both ephemeral and Sourced
  /// events (WHIZ133); nothing is stored.</exception>
  /// <exception cref="StreamSealedException">The stream is sealed (#1733); nothing is stored.</exception>
  public Task AppendAsync<TMessage>(
      Guid streamId,
      MessageEnvelope<TMessage> envelope,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(envelope);
    _guidOrdering.ValidateAppend(streamId, envelope, "EFCoreEventStore.Append");
    return _appendCoreAsync(streamId, envelope, cancellationToken);
  }

  /// <inheritdoc />
  public Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull {
    ArgumentNullException.ThrowIfNull(message);

    // Create a minimal envelope - registry-based lookup would require constructor injection. The book closer (#1741)
    // stores its events with the same one.
    return AppendAsync(streamId, EFCoreEventStoreRows.MinimalEnvelope(message), cancellationToken);
  }

  private async Task _appendCoreAsync<TMessage>(
      Guid streamId,
      MessageEnvelope<TMessage> envelope,
      CancellationToken cancellationToken) {
    // Serialize envelope.Payload for type-erased storage
    var typeInfo = (JsonTypeInfo<TMessage>)_jsonOptions.GetTypeInfo(typeof(TMessage));
    string eventDataJson;
    // #2850: a protected payload is sealed under its keys, resolved before it is serialized.
    await using (var keys = await _protectedPayloads.AcquireForWriteAsync(envelope.Payload, cancellationToken).ConfigureAwait(false)) {
      using (keys.Enter()) {
        eventDataJson = JsonSerializer.Serialize(envelope.Payload, typeInfo);
      }
    }

    // Envelope metadata is serialized with the options the data source is configured with, the default profile of the
    // registry, so the stored document is the one the column's converter reads. Bound as text, not as the object:
    // binding the object needs Npgsql's dynamic JSON, which native AOT cannot run (#3105).
    var metadata = InfrastructureDocumentSerialization.Serialize(EFCoreEventStoreRows.MetadataOf(envelope));

    // The append used to ride SaveChangesAsync, which also flushed whatever else the shared, scoped
    // context was tracking. Callers may depend on that, so pending changes are still saved first.
    if (_context.ChangeTracker.HasChanges()) {
      await _context.SaveChangesAsync(cancellationToken);
    }

    var eventId = envelope.MessageId.Value;  // event_id = the envelope's MessageId (matches outbox message_id)
    var functionName = EFCoreWorkCoordinator<TDbContext>.BuildSchemaQualifiedName(
      EFCoreWorkCoordinator<TDbContext>.ResolveSchema(_context.Model, typeof(EventStoreRecord), logger: null),
      APPEND_EVENT_FUNCTION);

    // The database assigns the version under the stream's advisory lock, the lock the emit chain
    // takes (migration 224, #1555), so concurrent appends to one stream serialize instead of
    // colliding on (stream_id, version). The command runs on the context's connection and in its
    // current transaction, so an ambient transaction covers the append.
    await _context.Database.OpenConnectionAsync(cancellationToken);
    try {
      await using var command = _context.Database.GetDbConnection().CreateWhizbangCommand();
      command.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
#pragma warning disable S2077 // The function name is schema-qualified from the EF model, never from input.
      command.CommandText = $"SELECT {functionName}(@p_event_id, @p_stream_id, @p_aggregate_id, @p_aggregate_type, @p_event_type, @p_event_data, @p_metadata, @p_scope, @p_created_at, @p_flags)";
#pragma warning restore S2077
      command.Parameters.Add(new NpgsqlParameter("p_event_id", NpgsqlDbType.Uuid) { Value = eventId });
      command.Parameters.Add(new NpgsqlParameter("p_stream_id", NpgsqlDbType.Uuid) { Value = streamId });
      // Backwards compatibility: AggregateId = StreamId
      command.Parameters.Add(new NpgsqlParameter("p_aggregate_id", NpgsqlDbType.Uuid) { Value = streamId });
      // CLR full type name (no assembly, '+'-nested) via the shared formatter: identical across
      // EF Core and Dapper stores and matchable by IEventTypeRenameTool's clr_type_name UPDATE.
      command.Parameters.Add(new NpgsqlParameter("p_aggregate_type", NpgsqlDbType.Text) { Value = TypeNameFormatter.FormatClrTypeName(typeof(TMessage)) });
      // "TypeName, AssemblyName" (medium form), matching wh_message_associations.
      command.Parameters.Add(new NpgsqlParameter("p_event_type", NpgsqlDbType.Text) { Value = TypeNameFormatter.Format(typeof(TMessage)) });
      command.Parameters.Add(new NpgsqlParameter("p_event_data", NpgsqlDbType.Jsonb) { Value = eventDataJson });
      command.Parameters.Add(new NpgsqlParameter("p_metadata", NpgsqlDbType.Jsonb) { Value = metadata });
      // This store never wrote the scope column; the scope travels in the hops.
      command.Parameters.Add(new NpgsqlParameter("p_scope", NpgsqlDbType.Jsonb) { Value = DBNull.Value });
      command.Parameters.Add(new NpgsqlParameter("p_created_at", NpgsqlDbType.TimestampTz) { Value = DateTime.UtcNow });
      // #1546: the event's kind, stored on the row and checked against its stream's (WHIZ133).
      command.Parameters.Add(new NpgsqlParameter("p_flags", NpgsqlDbType.Integer) { Value = Whizbang.Data.Postgres.DirectAppendKind.Of(envelope.Payload, _ephemeralModeResolver) });
      // The caller awaits the append, so a refusal reaches it as MixedStreamEventException, as StreamSealedException
      // for a sealed stream (#1733), or as StreamArchivedException for a stream archived whole (#1738), with nothing stored.
      await Whizbang.Data.Postgres.StreamArchivedRefusal.RunAsync(() => Whizbang.Data.Postgres.StreamSealedRefusal.RunAsync(() =>
        Whizbang.Data.Postgres.MixedStreamRefusal.RunAsync(() => command.ExecuteScalarAsync(cancellationToken))));
    } catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation) {
      // The version can no longer collide, so a unique violation is the event id: this event is already stored.
      throw new InvalidOperationException(
        $"Event {eventId} was not appended to stream {streamId}: it violates unique constraint '{ex.ConstraintName}'. " +
        "Versions are assigned by the database under the stream's lock, so this is not a concurrent append; " +
        "an event with this id is already stored.",
        ex);
    } finally {
      await _context.Database.CloseConnectionAsync();
    }

    // NOTE: Inline perspective invocation removed - perspectives are now processed via PerspectiveWorker
    // using checkpoint-based processing for better reliability and scalability.
    // See: Stage 4 of perspective worker refactoring (2025-12-18)
  }

  /// <summary>
  /// Reads events from a stream with strong typing.
  /// Returns events in sequence order starting from the specified sequence number.
  /// Uses IAsyncEnumerable for efficient streaming of large event sequences.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:ReadAsync_WithExistingEvents_ReturnsEventsInSequenceOrderAsync</tests>
  [SuppressMessage("Major Bug", "S2955:Generic could be value type", Justification = "Event payload types in Whizbang are always reference types (records/classes implementing IEvent). Adding `class` constraint would break IEventStore.ReadAsync public contract.")]
  public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId,
      long fromSequence,
      [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    // Query events from the specified sequence onwards (body-aware: offloaded bodies join in,
    // reaped pointer-only rows are skipped).
    var query = _rowsAsync(_context.Set<EventStoreRecord>()
      .AsNoTracking()
      .Where(e => e.StreamId == streamId && e.Version >= fromSequence)
      .OrderBy(e => e.Version), cancellationToken);

    await foreach (var record in query.ConfigureAwait(false)) {
      if (record.EventData is null || record.Metadata is null) {
        continue;   // reaped ephemeral body — consumed, snapshot-covered history
      }
      // Deserialize the event payload using JsonTypeInfo for AOT compatibility
      var eventData = (TMessage)_deserializePayload(record, record.EventData.Value, typeof(TMessage));

      var hops = _restoreScopeInHops(record.Metadata, record.Scope);

      // Reconstruct the message envelope - ServiceInstanceInfo is already in the hops
      // CRITICAL: Use record.Id (event_id column) as MessageId, NOT metadata.MessageId
      // This ensures the MessageId matches the event_id in wh_event_store for FK constraint integrity
      var envelope = new MessageEnvelope<TMessage> {
        MessageId = MessageId.From(record.Id),
        Payload = eventData,
        Hops = hops,
        DispatchContext = record.Metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
        // #1738: every read carries the stream version, which is how the archive seam sees a gap at the start of a stream
        // without asking the archive.
        LocalStreamVersion = record.Version,
        BodyMarker = record.Marker,
      };

      yield return envelope;
    }
  }

  /// <summary>
  /// Reads events from a stream with strong typing starting after a specific event, in the order the stream was written
  /// (its version) and after that event's place in it (#2801). An id is identity, never a stream position: ids derived
  /// inside one cascade sort by a hash. An anchor the stream does not hold has no place in it, so the read keeps the order
  /// it always had for one: after its id.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:ReadAsync_ByEventId_ReadsTheStreamInTheOrderItWasWritten_WhateverTheIdsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:ReadAsync_ByEventId_AfterAnEventTheStreamDoesNotHold_ReadsAfterItsIdAsync</tests>
  [SuppressMessage("Major Bug", "S2955:Generic could be value type", Justification = "Event payload types in Whizbang are always reference types (records/classes implementing IEvent). Adding `class` constraint would break IEventStore.ReadAsync public contract.")]
  public async IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(
      Guid streamId,
      Guid? fromEventId,
      [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    // #2801: in stream order, after the anchor's place in the stream (body-aware).
    var pointers = fromEventId is { } from
      ? _afterInStream(streamId, from)
      : _context.Set<EventStoreRecord>().AsNoTracking().Where(e => e.StreamId == streamId);
    var query = _rowsAsync(pointers.OrderBy(e => e.Version).ThenBy(e => e.Id), cancellationToken);

    await foreach (var record in query.ConfigureAwait(false)) {
      if (record.EventData is null || record.Metadata is null) {
        continue;   // reaped ephemeral body — consumed, snapshot-covered history
      }
      // Deserialize the event payload using JsonTypeInfo for AOT compatibility
      var eventData = (TMessage)_deserializePayload(record, record.EventData.Value, typeof(TMessage));

      var hops = _restoreScopeInHops(record.Metadata, record.Scope);

      // Reconstruct the message envelope - ServiceInstanceInfo is already in the hops
      // CRITICAL: Use record.Id (event_id column) as MessageId, NOT metadata.MessageId
      // This ensures the MessageId matches the event_id in wh_event_store for FK constraint integrity
      var envelope = new MessageEnvelope<TMessage> {
        MessageId = MessageId.From(record.Id),
        Payload = eventData,
        Hops = hops,
        DispatchContext = record.Metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
        // #1738: every read carries the stream version, which is how the archive seam sees a gap at the start of a stream
        // without asking the archive.
        LocalStreamVersion = record.Version,
        BodyMarker = record.Marker,
      };

      yield return envelope;
    }
  }

  /// <summary>
  /// Slice 26.11: the commit_sequence stamped on a given event_id, used at snapshot creation time so the snapshot anchors
  /// on commit_sequence for deterministic rewind, and where a replay starts. #3193: read wherever the event lives (the hot
  /// store, else the table archive, else an object archive's position index, <c>ArchivedStreamHistorySql.CommitSequenceOf</c>),
  /// so a replay from a snapshot whose event was archived does not read it as unstamped.
  /// </summary>
  /// <docs>fundamentals/events/archive-store#version-questions</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventCommitSequenceLookupTests.cs:AHotEvent_AnswersItsStamp_OrNoneWhileUnstampedAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventCommitSequenceLookupTests.cs:AnEventInTheTableArchive_AnswersTheStampItWasArchivedWithAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventCommitSequenceLookupTests.cs:AnEventInAnObjectArchive_AnswersTheStampItsPositionIndexKeepsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventCommitSequenceLookupTests.cs:InsideTheContextsTransaction_TheLookupReadsWhatThatTransactionWroteAsync</tests>
  public async Task<long?> GetCommitSequenceAsync(Guid eventId, CancellationToken cancellationToken = default) {
    var prefix = Whizbang.Data.Postgres.PgIdentifier.QualifyPrefix(
      EFCoreWorkCoordinator<TDbContext>.ResolveSchema(_context.Model, typeof(EventStoreRecord), logger: null));
    await _context.Database.OpenConnectionAsync(cancellationToken);
    try {
      await using var command = _context.Database.GetDbConnection().CreateWhizbangCommand();
      command.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
#pragma warning disable S2077 // The schema prefix is quoted from the EF model, never from input; values are parameters.
      command.CommandText = Whizbang.Data.Postgres.ArchivedStreamHistorySql.CommitSequenceOf(prefix);
#pragma warning restore S2077
      command.Parameters.Add(new NpgsqlParameter("EventId", NpgsqlDbType.Uuid) { Value = eventId });
      return await command.ExecuteScalarAsync(cancellationToken) as long?;
    } finally {
      await _context.Database.CloseConnectionAsync();
    }
  }

  /// <summary>
  /// The commit sequences of many events in one statement (#2246): what a set-based batch records for the last event of
  /// each of its pairs, read once for the batch instead of once per pair.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs:GetCommitSequencesAsync_AnswersEveryEventInOneQueryAsync</tests>
  public async Task<IReadOnlyDictionary<Guid, long?>> GetCommitSequencesAsync(
      IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(eventIds);
    if (eventIds.Count == 0) {
      return new Dictionary<Guid, long?>();
    }
    var ids = eventIds.ToArray();
    var records = await _context.Set<EventStoreRecord>()
      .AsNoTracking()
      .Where(e => ids.Contains(e.Id))
      .Select(e => new { e.Id, e.CommitSequence })
      .ToListAsync(cancellationToken);
    return records.ToDictionary(r => r.Id, r => r.CommitSequence);
  }

  /// <summary>
  /// Perspective row retention — the resurrection-on-wake history probe: does this stream hold
  /// any event ordered before the given id? An indexed EXISTS over the stream's pointer rows;
  /// UUIDv7 ordering is safe at this granularity (a reaped row's history predates the waking
  /// batch by at least the row TTL — days, far beyond any concurrent-emission id inversion).
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamHistoryProbeSqlTests.cs</tests>
  public async Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, CancellationToken cancellationToken = default) {
    // #1933: one statement that also reads the stream's ledger row, so archived history counts and a stream never
    // archived costs the one round trip it always did.
    return await _queryHistoryAsync(Whizbang.Data.Postgres.ArchivedStreamHistorySql.HasEventsBefore, streamId, beforeEventId,
      async reader => {
        _ = await reader.ReadAsync(cancellationToken);
        return reader.GetBoolean(0);
      }, cancellationToken);
  }

  /// <summary>
  /// The perspective-aware history probe (issue #696): does this stream hold an event ordered
  /// before the given id whose stored type is one the perspective folds? The stream's distinct
  /// pre-batch <c>event_type</c> values are read (an indexed range over the stream's pointer rows;
  /// a stream carries few distinct types) and matched in process through
  /// <see cref="EventTypeMatchingHelper"/>, the one strategy every read path shares, so a name a
  /// producer wrote in the decorated assembly-qualified form still matches.
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamHistoryProbeSqlTests.cs</tests>
  public async Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(eventTypes);
    if (eventTypes.Count == 0) {
      return false;
    }
    var storedTypes = await _queryHistoryAsync(Whizbang.Data.Postgres.ArchivedStreamHistorySql.EventTypesBefore, streamId, beforeEventId,
      async reader => {
        var rows = new List<string?>();
        while (await reader.ReadAsync(cancellationToken)) {
          rows.Add(await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0));
        }
        return rows;
      }, cancellationToken);
    return Whizbang.Data.Postgres.ArchivedStreamHistorySql.AnyHandledOrArchived(storedTypes, eventTypes);
  }

  /// <summary>
  /// The typed history probe for many streams in one statement (#2246): the batched probe a set-based batch asks for
  /// the streams whose rows it found missing. Each stream's stored types are matched exactly as the per-stream probe
  /// matches them, and archived history counts the same way.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs:StreamsWithEventsBeforeAsync_AnswersEveryStreamInOneQueryAsync</tests>
  public async Task<IReadOnlySet<Guid>> StreamsWithEventsBeforeAsync(
      IReadOnlyList<(Guid StreamId, Guid BeforeEventId)> probes, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(probes);
    ArgumentNullException.ThrowIfNull(eventTypes);
    var found = new HashSet<Guid>();
    if (probes.Count == 0 || eventTypes.Count == 0) {
      return found;
    }
    var prefix = Whizbang.Data.Postgres.PgIdentifier.QualifyPrefix(
      EFCoreWorkCoordinator<TDbContext>.ResolveSchema(_context.Model, typeof(EventStoreRecord), logger: null));
    var storedByStream = new Dictionary<Guid, List<string?>>();
    await _context.Database.OpenConnectionAsync(cancellationToken);
    try {
      await using var command = _context.Database.GetDbConnection().CreateWhizbangCommand();
      command.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
#pragma warning disable S2077 // The schema prefix is quoted from the EF model, never from input; values are parameters.
      command.CommandText = Whizbang.Data.Postgres.ArchivedStreamHistorySql.EventTypesBeforeMany(prefix);
#pragma warning restore S2077
      command.Parameters.Add(new NpgsqlParameter("StreamIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
        Value = probes.Select(p => p.StreamId).ToArray()
      });
      command.Parameters.Add(new NpgsqlParameter("BeforeEventIds", NpgsqlDbType.Array | NpgsqlDbType.Uuid) {
        Value = probes.Select(p => p.BeforeEventId).ToArray()
      });
      await using var reader = await command.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken)) {
        var streamId = reader.GetGuid(0);
        if (!storedByStream.TryGetValue(streamId, out var stored)) {
          storedByStream[streamId] = stored = [];
        }
        stored.Add(await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetString(1));
      }
    } finally {
      await _context.Database.CloseConnectionAsync();
    }
    foreach (var (streamId, stored) in storedByStream) {
      if (Whizbang.Data.Postgres.ArchivedStreamHistorySql.AnyHandledOrArchived(stored, eventTypes)) {
        found.Add(streamId);
      }
    }
    return found;
  }

  /// <summary>
  /// The stream's start once its first event is gone (#2152): the business time the superseding reaper or a prefix
  /// truncate recorded on the stream's ledger row when it removed that event. Null while the stream holds it.
  /// </summary>
  /// <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartedAtSqlTests.cs:EventStore_GetStreamStartedAt_ReadsTheStreamsStartAsync</tests>
  public Task<DateTime?> GetStreamStartedAtAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    _queryHistoryAsync(Whizbang.Data.Postgres.StreamStartSql.StartedAt, streamId, beforeEventId: null,
      async reader => {
        _ = await reader.ReadAsync(cancellationToken);
        return await reader.IsDBNullAsync(0, cancellationToken)
          ? (DateTime?)null
          : DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc);
      }, cancellationToken);

  // Runs one of the version questions (#1933) on the context's connection and in its current transaction, qualified with
  // the schema the event store table is mapped to.
  private async Task<T> _queryHistoryAsync<T>(Func<string, string> sql, Guid streamId, Guid? beforeEventId,
      Func<System.Data.Common.DbDataReader, Task<T>> read, CancellationToken cancellationToken) {
    var prefix = Whizbang.Data.Postgres.PgIdentifier.QualifyPrefix(
      EFCoreWorkCoordinator<TDbContext>.ResolveSchema(_context.Model, typeof(EventStoreRecord), logger: null));
    T result;
    await _context.Database.OpenConnectionAsync(cancellationToken);
    try {
      await using var command = _context.Database.GetDbConnection().CreateWhizbangCommand();
      command.Transaction = _context.Database.CurrentTransaction?.GetDbTransaction();
#pragma warning disable S2077 // The schema prefix is quoted from the EF model, never from input; values are parameters.
      command.CommandText = sql(prefix);
#pragma warning restore S2077
      command.Parameters.Add(new NpgsqlParameter("StreamId", NpgsqlDbType.Uuid) { Value = streamId });
      if (beforeEventId is { } before) {
        command.Parameters.Add(new NpgsqlParameter("BeforeEventId", NpgsqlDbType.Uuid) { Value = before });
      }
      await using var reader = await command.ExecuteReaderAsync(cancellationToken);
      result = await read(reader);
    } finally {
      await _context.Database.CloseConnectionAsync();
    }
    return result;
  }

  /// <summary>
  /// Reads events from a stream polymorphically, deserializing each event to its concrete type.
  /// Uses the EventType column to determine which concrete type to deserialize to.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataRowValuesReadTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
      Guid streamId,
      Guid? fromEventId,
      IReadOnlyList<Type> eventTypes,
      [EnumeratorCancellation] CancellationToken cancellationToken = default) {

    // Canonical normalized stored-EventType -> Type lookup, shared by every read path.
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);

    // Query events from the specified event ID onwards, in the stream's own order: its version, the position the
    // local store appended each event at (#1352). Slice 26 read in commit_sequence order, which matches the version
    // only when every row was stamped as it was written; rows stamped after the fact carry sequences that run
    // backward against their versions, and a replay in that order folded the stream's last event first.
    // ReplayEventOrder makes the final call from the envelope (LocalStreamVersion); reading in the same order keeps
    // the two agreeing for any caller that takes the read as it comes.
    // "After" an event is after its position in the stream, its version (#2379): reading after its id selected nothing
    // when the event carries the stream's highest id, and a rewind from a snapshot there replayed nothing, forever.
    var query = _rowsAsync((fromEventId == null
      ? _context.Set<EventStoreRecord>()
          .AsNoTracking()
          .Where(e => e.StreamId == streamId)
      : _afterInStream(streamId, fromEventId.Value))
          .OrderBy(e => e.Version)
          .ThenBy(e => e.Id), cancellationToken);

    await foreach (var record in query.ConfigureAwait(false)) {
      if (_envelopeOf(record, typeMap) is { } envelope) {
        yield return envelope;
      }
    }
  }

  /// <summary>
  /// <see cref="ReadPolymorphicAsync"/> for many streams with at most two statements (#2246): one for the streams read
  /// from their start, one for the rest, each read after the earliest of its anchors by version (#2379). Each stream's
  /// events come in its own order, as the per-stream read returns them. Null, so each pair reads its own events, when an
  /// anchor is not held by its stream.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#the-batch</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadAfterVersionTests.cs:ReadPolymorphicManyAsync_CutsEachStreamAtItsAnchorsVersion_FromTheEarliestByVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadAfterVersionTests.cs:ReadPolymorphicManyAsync_AnAnchorItsStreamDoesNotHold_LeavesEachPairToItsOwnReadAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:ReadPolymorphicManyAsync_ReadsEveryStreamAsThePerStreamReadDoesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataRowValuesReadTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
      IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(streams);
    ArgumentNullException.ThrowIfNull(eventTypes);
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);
    // A stream asked from its start (null) is read whole; every other stream from the earliest of its anchors in stream
    // order, its version (#2379).
    var whole = streams.Where(s => s.FromEventId is null).Select(s => s.StreamId).ToHashSet();
    var anchorsByStream = streams
      .Where(s => s.FromEventId is not null && !whole.Contains(s.StreamId))
      .GroupBy(s => s.StreamId)
      .ToDictionary(g => g.Key, g => g.Select(s => s.FromEventId!.Value).Distinct().ToArray());
    var read = new Dictionary<Guid, List<MessageEnvelope<IEvent>>>();
    foreach (var (stream, _) in streams) {
      read[stream] = [];
    }
    if (whole.Count > 0) {
      var wholeIds = whole.ToArray();
      await _readManyIntoAsync(_context.Set<EventStoreRecord>().AsNoTracking().Where(e => wholeIds.Contains(e.StreamId)),
        typeMap, read, cancellationToken);
    }
    if (anchorsByStream.Count > 0 && !await _readManyAfterAnchorsAsync(anchorsByStream, typeMap, read, cancellationToken)) {
      return null;
    }
    return read.ToDictionary(r => r.Key, r => (IReadOnlyList<MessageEnvelope<IEvent>>)r.Value);
  }

  /// <summary>
  /// The anchored streams of a batched read, in one statement (#2379): each stream's events above the earliest of its
  /// anchors by version, read together with the anchors themselves, whose rows give their positions. False, with nothing
  /// added, when an anchor is not held by its stream: it has no position the batch can cut at, so each pair reads its own.
  /// </summary>
  private async Task<bool> _readManyAfterAnchorsAsync(
      Dictionary<Guid, Guid[]> anchorsByStream, Dictionary<string, Type> typeMap,
      Dictionary<Guid, List<MessageEnvelope<IEvent>>> read, CancellationToken cancellationToken) {
    var ids = anchorsByStream.Keys.ToArray();
    var anchorIds = anchorsByStream.Values.SelectMany(a => a).Distinct().ToArray();
    var events = _context.Set<EventStoreRecord>().AsNoTracking();
    // Each stream's floor is found once and joined (#3414). Asked for inside the filter it was asked for every event, and a
    // generic plan answered it by looking up every anchor of the batch each time.
    var floorOf = events.Where(a => ids.Contains(a.StreamId) && anchorIds.Contains(a.Id))
      .GroupBy(a => a.StreamId)
      .Select(g => new { StreamId = g.Key, Version = g.Min(a => a.Version) });
    var pointers = from e in events
                   join floor in floorOf on e.StreamId equals floor.StreamId
                   where e.Version >= floor.Version
                   select e;
    var rows = await _rowListAsync(pointers.OrderBy(e => e.StreamId).ThenBy(e => e.Version).ThenBy(e => e.Id), cancellationToken);
    var held = rows.Where(r => anchorIds.Contains(r.Id)).ToDictionary(r => r.Id, r => (r.StreamId, r.Version));
    var floors = new Dictionary<Guid, int>();
    foreach (var (stream, anchors) in anchorsByStream) {
      if (anchors.Any(a => !held.TryGetValue(a, out var position) || position.StreamId != stream)) {
        return false;
      }
      floors[stream] = anchors.Min(a => held[a].Version);
    }
    foreach (var record in rows.Where(r => r.Version > floors[r.StreamId])) {
      if (_envelopeOf(record, typeMap) is { } envelope) {
        read[record.StreamId].Add(envelope);
      }
    }
    return true;
  }

  /// <summary>
  /// The stream's events after <paramref name="fromEventId"/>'s position in it, its version (#2379). An anchor the stream
  /// does not hold has no position in it, so the read keeps the order it always had for one: after its id.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadAfterVersionTests.cs</tests>
  private IQueryable<EventStoreRecord> _afterInStream(Guid streamId, Guid fromEventId) {
    var events = _context.Set<EventStoreRecord>().AsNoTracking();
    var anchor = events.Where(a => a.StreamId == streamId && a.Id == fromEventId);
    return events.Where(e => e.StreamId == streamId
      && (e.Version > anchor.Select(a => (int?)a.Version).FirstOrDefault()
        || (!anchor.Any() && e.Id.CompareTo(fromEventId) > 0)));
  }

  /// <summary>
  /// The stream's events after <paramref name="afterEventId"/>'s position in it, through <paramref name="upToEventId"/>'s,
  /// in stream order (#2381): the batch a perspective just processed, as its cursor and its replay count it. A checkpoint
  /// the stream does not hold has no position in it and is compared by id, as <see cref="_afterInStream"/> does;
  /// <see cref="Guid.Empty"/> as the upper checkpoint is no bound, and a null lower one reads from the stream's start.
  /// </summary>
  /// <docs>fundamentals/perspectives/rewind#one-order-for-a-stream</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadAfterVersionTests.cs</tests>
  private IQueryable<EventStoreRecord> _betweenInStream(Guid streamId, Guid? afterEventId, Guid upToEventId) {
    var events = _context.Set<EventStoreRecord>().AsNoTracking();
    var query = afterEventId is { } after
      ? _afterInStream(streamId, after)
      : events.Where(e => e.StreamId == streamId);
    if (upToEventId != Guid.Empty) {
      var upTo = events.Where(a => a.StreamId == streamId && a.Id == upToEventId);
      query = query.Where(e => e.Version <= upTo.Select(a => (int?)a.Version).FirstOrDefault()
        || (!upTo.Any() && e.Id.CompareTo(upToEventId) <= 0));
    }
    return query.OrderBy(e => e.Version).ThenBy(e => e.Id);
  }

  private async Task _readManyIntoAsync(
      IQueryable<EventStoreRecord> pointers, Dictionary<string, Type> typeMap, Dictionary<Guid, List<MessageEnvelope<IEvent>>> read,
      CancellationToken cancellationToken) {
    var rows = _rowsAsync(pointers.OrderBy(e => e.StreamId).ThenBy(e => e.Version).ThenBy(e => e.Id), cancellationToken);
    await foreach (var record in rows.ConfigureAwait(false)) {
      if (_envelopeOf(record, typeMap) is { } envelope) {
        read[record.StreamId].Add(envelope);
      }
    }
  }

  /// <summary>
  /// The envelope of one stored event as the polymorphic read builds it, or null for an event of a type not asked for, or
  /// whose body was reaped. The one mapping <see cref="ReadPolymorphicAsync"/> and its batched form share.
  /// </summary>
  private MessageEnvelope<IEvent>? _envelopeOf(EventRow record, Dictionary<string, Type> typeMap) {
    // Look up the concrete type from the EventType column (canonical resolver, skip unknowns)
    if (!EventTypeMatchingHelper.TryResolveType(typeMap, record.EventType, out var concreteType)) {
      return null;
    }
    if (record.EventData is null || record.Metadata is null) {
      return null;   // reaped ephemeral body, consumed, snapshot-covered history
    }

    // Deserialize the event payload to the concrete type
    var eventData = _deserializePayload(record, record.EventData.Value, concreteType);

    var hops = _restoreScopeInHops(record.Metadata, record.Scope);

    // Reconstruct the message envelope with the polymorphic payload cast to IEvent.
    // LocalCommitSequence carries the wh_event_store.commit_sequence stamp so the
    // perspective runner's idempotency filter can compare against
    // metadata.CommitSequence, required to keep UUIDv7 generation-time inversions
    // from silently dropping late events (production forensic G5).
    var envelope = new MessageEnvelope<IEvent> {
      MessageId = EnvelopeMetadata.MessageIdOf(record.Metadata, record.Id),
      Payload = (IEvent)eventData,
      Hops = hops,
      DispatchContext = record.Metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      LocalCommitSequence = record.CommitSequence,
      // The stream's own order (#1352): replay folds by version, because a commit sequence stamped after the fact
      // can run backward against the order the stream was written in.
      LocalStreamVersion = record.Version,
      BodyMarker = record.Marker,
      // Decided by the query from the event's position, whatever the read starts after (#1878).
      IsFirstInLocalStream = record.IsFirstInStream,
      // Origin identity rides the replay read: the rewind's origin-order slotting keys on it
      // (a reconciled straggler's local sequence is arrival-fresh, but its origin sequence is
      // its true position in the stream). Dropping it demotes single-origin streams to
      // local-commit order and re-applies stragglers last.
      SourceServiceId = record.OriginServiceId ?? Guid.Empty,
      SourceCommitSequence = record.OriginCommitSequence ?? 0,
      // #2800: and the version its origin appended it at, which places an event received before its origin's stamp.
      SourceStreamVersion = record.OriginStreamVersion,
    };

    return envelope;
  }

  /// <summary>
  /// Gets events between two checkpoint positions (exclusive start, inclusive end), by their positions in the stream and
  /// in stream order (#2381). Used by lifecycle receptors to load events that were just processed by a perspective.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_WithEventsInRange_ReturnsEventsBetweenCheckpointsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_NullAfterEventId_ReturnsFromStartAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_NoEventsInRange_ReturnsEmptyListAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_MultipleEvents_ReturnsInUuidV7OrderAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataRowValuesReadTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public async Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      CancellationToken cancellationToken = default) {

    var records = await _rowListAsync(_betweenInStream(streamId, afterEventId, upToEventId), cancellationToken);

    // Deserialize to message envelopes
    var envelopes = new List<MessageEnvelope<TMessage>>(records.Count);

    foreach (var record in records) {
      if (record.EventData is null || record.Metadata is null) {
        continue;   // reaped ephemeral body — consumed, snapshot-covered history
      }
      var eventData = (TMessage)_deserializePayload(record, record.EventData.Value, typeof(TMessage));

      var hops = _restoreScopeInHops(record.Metadata, record.Scope);

      envelopes.Add(new MessageEnvelope<TMessage> {
        MessageId = EnvelopeMetadata.MessageIdOf(record.Metadata, record.Id),
        Payload = eventData,
        Hops = hops,
        DispatchContext = record.Metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
        LocalStreamVersion = record.Version,  // #1738: see ReadAsync
        BodyMarker = record.Marker,
      });
    }

    return envelopes;
  }

  /// <summary>
  /// Gets events between two checkpoint positions, deserializing each event to its concrete type.
  /// Uses the EventType column to determine which concrete type to deserialize to.
  /// This is the polymorphic version of GetEventsBetweenAsync for perspectives that handle multiple event types.
  /// Used by lifecycle receptors to load events that were just processed by a perspective, selected and ordered by their
  /// positions in the stream (#2381).
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreReadAfterVersionTests.cs:GetEventsBetweenPolymorphicAsync_AfterTheFirstEvent_WhoseIdIsTheHighest_ReadsThroughTheUpperVersionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_WithMixedEventTypes_ReturnsAllEventsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_NullAfterEventId_ReturnsFromStartAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_NoEventsInRange_ReturnsEmptyListAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_UnknownEventType_SkipsUnknownEventsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataRowValuesReadTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {

    ArgumentNullException.ThrowIfNull(eventTypes);
    return _getEventsBetweenPolymorphicCoreAsync(streamId, afterEventId, upToEventId, eventTypes, cancellationToken);
  }

  private async Task<List<MessageEnvelope<IEvent>>> _getEventsBetweenPolymorphicCoreAsync(
      Guid streamId,
      Guid? afterEventId,
      Guid upToEventId,
      IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken) {
    var records = await _rowListAsync(_betweenInStream(streamId, afterEventId, upToEventId), cancellationToken);

    // Canonical normalized stored-EventType -> Type lookup, shared by every read path.
    var typeLookup = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);

    // Deserialize to message envelopes with polymorphic payloads
    var envelopes = new List<MessageEnvelope<IEvent>>(records.Count);

    foreach (var record in records) {
      // Skip events that aren't in the perspective's list
      if (!EventTypeMatchingHelper.TryResolveType(typeLookup, record.EventType, out var concreteType)) {
        continue;
      }
      if (record.EventData is null || record.Metadata is null) {
        continue;   // reaped ephemeral body — consumed, snapshot-covered history
      }

      var eventData = _deserializePayload(record, record.EventData.Value, concreteType);

      var hops = _restoreScopeInHops(record.Metadata, record.Scope);

      envelopes.Add(new MessageEnvelope<IEvent> {
        MessageId = EnvelopeMetadata.MessageIdOf(record.Metadata, record.Id),
        Payload = (IEvent)eventData,
        Hops = hops,
        DispatchContext = record.Metadata.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
        LocalStreamVersion = record.Version,  // #1738: see ReadAsync
        BodyMarker = record.Marker,
      });
    }

    return envelopes;
  }

  /// <summary>
  /// Gets the last (highest) sequence number for a stream.
  /// Returns -1 if the stream doesn't exist or is empty.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetLastSequenceAsync_WithEmptyStream_ReturnsMinusOneAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetLastSequenceAsync_WithExistingEvents_ReturnsHighestSequenceAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ArchivedStreamHistoryProbeSqlTests.cs</tests>
  public async Task<long> GetLastSequenceAsync(
      Guid streamId,
      CancellationToken cancellationToken = default) {

    // #1933: a stream archived whole keeps its versions on its tombstone; one statement either way.
    return await _queryHistoryAsync(Whizbang.Data.Postgres.ArchivedStreamHistorySql.LastSequence, streamId, beforeEventId: null,
      async reader => {
        _ = await reader.ReadAsync(cancellationToken);
        return reader.GetInt64(0);
      }, cancellationToken);
  }

  /// <inheritdoc/>
  /// <remarks>Reads <c>wh_stream_head</c>, the head the append's check reads (#2659).</remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs:Store_AStreamOnlyItsLedgerRowRecords_ReadThroughTheEventStore_ThenAppended_IsStoredAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs:GetStreamHead_OfAStreamArchivedWhole_IsTheVersionItsLedgerRowRecordsAsync</tests>
  public Task<long> GetStreamHeadAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    _queryHistoryAsync(Whizbang.Data.Postgres.StreamHeadSql.Head, streamId, beforeEventId: null,
      async reader => {
        _ = await reader.ReadAsync(cancellationToken);
        return reader.GetInt64(0);
      }, cancellationToken);

  /// <summary>
  /// Restores scope from the dedicated scope column into the first hop's ScopeDelta.
  /// Returns the (possibly modified) hops list.
  /// </summary>
  /// <summary>
  /// Deserializes one stored event payload. A payload stored as JSON null holds no event, and handing a
  /// reader a null in its place would fail later and further from the cause, so it is refused here, for
  /// every read path, naming the row.
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs</tests>
  private object _deserializePayload(EventRow record, JsonElement eventData, Type payloadType) {
    // The row's payload column was already parsed once into a JsonElement when the row was materialized;
    // this is the second parse, from its raw text into the event's own type.
    // #2850: a protected payload is read under its keys.
    using var keys = _protectedPayloads.EnterForRead(payloadType, eventData);
    var payload = JsonSerializer.Deserialize(eventData.GetRawText(), _jsonOptions.GetTypeInfo(payloadType))
      ?? throw new InvalidOperationException(
        $"Failed to deserialize event ID {record.Id} at version {record.Version} of type {record.EventType}: the stored payload is JSON null.");
    MessageParseDiagnostics.Record(record.Id, MessageParseSource.EventStoreRead, MessageParseKind.Payload);
    return payload;
  }

  private static List<MessageHop> _restoreScopeInHops(EnvelopeMetadata? metadata, PerspectiveScope? scope) {
    var hops = metadata?.Hops?.ToList() ?? [];
    if (scope == null || (hops.Count > 0 && hops[0].Scope != null)) {
      return hops;
    }

    var scopeDelta = ScopeDelta.FromPerspectiveScope(scope);
    if (scopeDelta == null) {
      return hops;
    }

    if (hops.Count == 0) {
      // No hops to hang it on. That is the normal shape when an event is read back from the store:
      // the row keeps its scope in a column but carries no envelope metadata, so there are no hops
      // to restore into.
      //
      // Returning early here dropped a scope that had already been read and deserialized.
      // GetCurrentScope() walks hops, so it returned null, and any perspective requiring a security
      // context threw on every replayed event — a retry that could never succeed, ten times per
      // event, then a permanent park.
      //
      // Synthesizing a hop restores exactly what the store persisted. No authority is invented: an
      // event with no stored scope still yields none, because scope == null returns above.
      hops.Add(new MessageHop {
        ServiceInstance = _replayInstance(),
        Scope = scopeDelta,
      });
      return hops;
    }

    hops[0] = hops[0] with { Scope = scopeDelta };
    return hops;
  }

  /// <summary>
  /// Identity stamped on a hop synthesized while reading an event back from the store. The
  /// originating instance is not recorded on the row, and inventing one would misattribute the hop;
  /// this names the reader, which is what actually produced it.
  /// </summary>
  private static ServiceInstanceInfo _replayInstance() => new() {
    InstanceId = Guid.Empty,
    ServiceName = "replay",
    HostName = Environment.MachineName,
    ProcessId = Environment.ProcessId,
  };

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DeserializeStreamEventsTests.cs:DeserializeStreamEvents_WhenEventDataIsCorrupt_LogsWarningAndKeepsGoodEventsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredMetadataRowValuesReadTests.cs:EveryReader_ReadsATrimmedRow_AsItReadTheSameRowInTheSlimFormAsync</tests>
  public List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
      IReadOnlyList<StreamEventData> streamEvents,
      IReadOnlyList<Type> eventTypes) {
    if (streamEvents.Count == 0) {
      return [];
    }

    // Canonical normalized stored-EventType -> Type lookup, shared by every read path.
    var typeMap = EventTypeMatchingHelper.BuildTypeLookup(eventTypes);

    var results = new List<MessageEnvelope<IEvent>>(streamEvents.Count);
    var deserializeFailures = 0;
    foreach (var raw in streamEvents) {
      MessageEnvelope<IEvent>? envelope;
      try {
        envelope = _tryBuildEnvelopeFromStreamEvent(raw, typeMap);
      } catch (Exception ex) {
        // A stored event failed to deserialize — corrupt data, a schema/type mismatch, or a
        // polymorphic payload whose "$type" was reordered out of first position by jsonb (see
        // JsonContextRegistry.CreateCombinedOptions). Don't let one bad event block the batch, but
        // NEVER swallow it silently: a silent skip here previously turned a TOTAL read failure into
        // "0 typed events" with no diagnostic, stalling perspective completion for days. Log the
        // first failure per batch in full (with the exception), then summarize the count.
        if (deserializeFailures == 0) {
          EFCoreEventStoreLog.DrainDeserializeFailure(_logger, ex, raw.EventId, raw.EventType);
        }
        deserializeFailures++;
        continue;
      }

      if (envelope is not null) {
        results.Add(envelope);
      }
    }

    if (deserializeFailures > 0) {
      EFCoreEventStoreLog.DrainDeserializeSkipped(_logger, deserializeFailures, streamEvents.Count);
    }

    return results;
  }

  /// <summary>
  /// Deserializes a single StreamEventData row into a MessageEnvelope. Returns null for an EXPECTED
  /// skip — an unknown/unresolvable event type or a null deserialization result. THROWS on a genuine
  /// deserialization failure (corrupt data, schema mismatch, reordered polymorphic discriminator);
  /// the caller (<see cref="DeserializeStreamEvents"/>) catches, logs, and continues so one bad event
  /// doesn't block the batch — but the failure is never silently swallowed.
  /// </summary>
  private MessageEnvelope<IEvent>? _tryBuildEnvelopeFromStreamEvent(
      StreamEventData raw,
      Dictionary<string, Type> typeMap) {
    if (!EventTypeMatchingHelper.TryResolveType(typeMap, raw.EventType, out var concreteType)) {
      return null;
    }

    var typeInfo = _jsonOptions.GetTypeInfo(concreteType);
    // #2850: a protected payload is read under its keys; the drain resolved them for the whole batch, so this is a hit.
    object? eventData;
    using (_protectedPayloads.EnterForRead(concreteType, raw.EventData)) {
      eventData = JsonSerializer.Deserialize(raw.EventData, typeInfo);
    }
    MessageParseDiagnostics.Record(raw.EventId, MessageParseSource.EventStoreRead, MessageParseKind.Payload);
    if (eventData is null) {
      return null;
    }

    var metadata = _deserializeMetadataIfPresent(raw.EventId, raw.Metadata);
    var scope = _deserializeScopeIfPresent(raw.EventId, raw.Scope);

    // Same restore path the read methods use, so drain mode and ReadPolymorphicAsync cannot
    // drift apart on scope handling again — they previously did, and the drain-mode copy was
    // fixed while the shared one kept dropping scope for events with no hops.
    var hops = _restoreScopeInHops(metadata, scope);
    return new MessageEnvelope<IEvent> {
      MessageId = EnvelopeMetadata.MessageIdOf(metadata, raw.EventId),
      Payload = (IEvent)eventData,
      Hops = hops,
      DispatchContext = metadata?.DispatchContext ?? new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Local },
      // Drain-mode parity with ReadPolymorphicAsync — carry the local commit_sequence stamp
      // through to the perspective runner so the idempotency filter can compare commit_sequence
      // when both sides have it (production forensic G5).
      LocalCommitSequence = raw.CommitSequence,
      // The drain query decided it from the event's position (264, #1878).
      IsFirstInLocalStream = raw.IsFirstInStream,
      // 576 (#2551): the event's stream position, which the drain applies the stream in, never its id.
      LocalStreamVersion = raw.Version,
      // #2435: the row is a marker, read as the newest copy of its key; the drain resolved it.
      BodyMarker = raw.BodyMarker,
    };
  }

  private EnvelopeMetadata? _deserializeMetadataIfPresent(Guid eventId, string? raw) {
    if (string.IsNullOrEmpty(raw)) {
      return null;
    }
    MessageParseDiagnostics.Record(eventId, MessageParseSource.EventStoreRead, MessageParseKind.Metadata);
    var metadataTypeInfo = _jsonOptions.GetTypeInfo(typeof(EnvelopeMetadata));
    return (EnvelopeMetadata?)JsonSerializer.Deserialize(raw, metadataTypeInfo);
  }

  private PerspectiveScope? _deserializeScopeIfPresent(Guid eventId, string? raw) {
    if (string.IsNullOrEmpty(raw)) {
      return null;
    }
    MessageParseDiagnostics.Record(eventId, MessageParseSource.EventStoreRead, MessageParseKind.Scope);
    var scopeTypeInfo = _jsonOptions.GetTypeInfo(typeof(PerspectiveScope));
    return (PerspectiveScope?)JsonSerializer.Deserialize(raw, scopeTypeInfo);
  }
}

/// <summary>
/// Source-generated log messages for <see cref="EFCoreEventStore{TDbContext}"/>. Kept as a separate
/// non-generic class because the <c>[LoggerMessage]</c> source generator does not emit into generic
/// containing types.
/// </summary>
internal static partial class EFCoreEventStoreLog {
  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Failed to deserialize stream event {EventId} of type {EventType} during drain; skipping this event (first failure this batch).")]
  public static partial void DrainDeserializeFailure(ILogger logger, Exception ex, Guid eventId, string eventType);

  [LoggerMessage(
    Level = LogLevel.Warning,
    Message = "Drain deserialization skipped {SkippedCount} of {TotalCount} stream event(s) this batch; see the first-failure detail logged above.")]
  public static partial void DrainDeserializeSkipped(ILogger logger, int skippedCount, int totalCount);
}
