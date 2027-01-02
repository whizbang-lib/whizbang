// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives.Sync;

namespace Whizbang.Core.Messaging;

/// <summary>
/// Append-only event store for replay/streaming scenarios.
/// Stream ID is inferred from event's [AggregateId] property using PolicyContext.GetAggregateId().
/// Uses ISequenceProvider internally for monotonic sequence numbers per stream.
/// Separate from ITraceStore (which is for observability, not event sourcing).
/// Enables streaming capability on RabbitMQ and Service Bus.
/// </summary>
/// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStoreTests.cs</tests>
/// <docs>fundamentals/events/event-store</docs>
public interface IEventStore {
  /// <summary>
  /// Appends an event to the specified stream (AOT-compatible).
  /// Stream ID is provided explicitly, avoiding reflection.
  /// Events are ordered by sequence number within each stream. A new stream starts at sequence 1, as on the outbox and
  /// inbox paths; an existing stream continues from its highest sequence, whatever it started at (#1913).
  /// Generic for AOT compatibility - allows compile-time type information for JSON serialization.
  /// </summary>
  /// <typeparam name="TMessage">The message payload type (must be registered in JsonSerializerContext)</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID)</param>
  /// <param name="envelope">The message envelope to append</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Task that completes when the event is appended</returns>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ShouldStoreEventAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_WithNullEnvelope_ShouldThrowAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_DifferentStreams_ShouldBeIndependentAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:AppendAsync_ANewStream_StartsAtVersionOneAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_ParallelAppendsToOneStream_AllSucceedWithVersionsZeroToNMinusOneAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_DuplicateEventId_FailsClearly_WithoutRetryingAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperPostgresEventStore.RetryTests.cs:AppendAsync_WithNonUniqueViolationException_ShouldPropagateExceptionAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamSealingSqlTests.cs:DirectAppend_ToASealedStream_ThrowsStreamSealedException_AndStoresNothingAsync</tests>
  /// <exception cref="StreamSealedException">The stream is sealed (finalized, or ended by a terminal event) and refuses
  /// every append; nothing is stored. Raised by the Postgres stores, which keep the stream lifecycle ledger.</exception>
  /// <docs>fundamentals/events/stream-end-of-life#a-sealed-stream-refuses-appends</docs>
  Task AppendAsync<TMessage>(Guid streamId, MessageEnvelope<TMessage> envelope, CancellationToken cancellationToken = default);

  /// <summary>
  /// Appends an event to the specified stream using a raw message (AOT-compatible).
  /// If the message was dispatched through IDispatcher, its envelope is automatically
  /// retrieved from IEnvelopeRegistry, preserving tracing context (hops, correlation, causation).
  /// If no envelope is found, a minimal envelope is created for the message.
  /// </summary>
  /// <typeparam name="TMessage">The message payload type (must be registered in JsonSerializerContext)</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID)</param>
  /// <param name="message">The message payload to append</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Task that completes when the event is appended</returns>
  /// <remarks>
  /// <para>
  /// This overload provides a simpler API for callers who don't need direct envelope access.
  /// The envelope (with tracing context) is looked up automatically via IEnvelopeRegistry.
  /// </para>
  /// <para>
  /// Typical flow:
  /// 1. Dispatcher creates envelope and registers it with IEnvelopeRegistry
  /// 2. Receptor handles message, calls eventStore.AppendAsync(streamId, message)
  /// 3. EventStore retrieves envelope from registry, appending with full tracing context
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_ShouldStoreEventAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_WhenEnvelopeRegistered_ShouldUseEnvelopeAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/InMemoryEventStoreTests.cs:AppendAsync_WithMessage_WhenNoEnvelope_ShouldCreateMinimalEnvelopeAsync</tests>
  Task AppendAsync<TMessage>(Guid streamId, TMessage message, CancellationToken cancellationToken = default) where TMessage : notnull;

  /// <summary>
  /// Appends a BATCH of envelopes to (potentially different) streams in a
  /// single operation. The default implementation loops over
  /// <see cref="AppendAsync{TMessage}"/> serially — backends MUST override
  /// for bulk performance. Used by composite-event receivers (W3 slice 10
  /// expansion) where a single wire message fans out into N inner events
  /// that all need to land in the event store.
  /// </summary>
  /// <typeparam name="TMessage">The message payload type — must be the same for every entry. Heterogeneous batches need a separate overload.</typeparam>
  /// <param name="entries">Stream-id + envelope pairs to append.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <remarks>
  /// <para>
  /// Semantics: ordered append (entries land in the supplied order). Backends
  /// MAY use a single transaction for atomicity. The default loop implementation
  /// makes NO atomicity guarantee across entries — a backend wanting all-or-nothing
  /// composite append MUST override.
  /// </para>
  /// <para>
  /// EFCore Postgres impl notes (for follow-up work): bulk INSERT via
  /// <c>INSERT INTO wh_event_store ... SELECT FROM jsonb_array_elements(@payload)</c>
  /// in a single transaction. One fsync per call regardless of entry count.
  /// Composite expansion at 5K inner events: O(1) round-trip instead of O(N).
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventStoreAppendBatchTests.cs</tests>
  /// <docs>fundamentals/events/event-store#append-batch</docs>
  Task AppendBatchAsync<TMessage>(
      IReadOnlyList<(Guid streamId, MessageEnvelope<TMessage> envelope)> entries,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(entries);
    return _appendBatchDefaultAsync(entries, cancellationToken);
  }

  private async Task _appendBatchDefaultAsync<TMessage>(
      IReadOnlyList<(Guid streamId, MessageEnvelope<TMessage> envelope)> entries,
      CancellationToken cancellationToken) {
    foreach (var (streamId, envelope) in entries) {
      cancellationToken.ThrowIfCancellationRequested();
      await AppendAsync(streamId, envelope, cancellationToken);
    }
  }

  /// <summary>
  /// Slice 26.11 — resolves the <c>commit_sequence</c> stamped on a given event_id. Used by
  /// runners at snapshot creation time to record the snapshot's commit_sequence anchor so
  /// subsequent rewinds can locate the right snapshot deterministically. Returns null when
  /// the row hasn't been stamped yet (stamper is async) or when the underlying store
  /// doesn't track commit_sequence (in-memory test stores). Default impl returns null so
  /// legacy event stores keep compiling.
  /// </summary>
  /// <docs>fundamentals/work-coordinator/commit-sequence</docs>
  Task<long?> GetCommitSequenceAsync(Guid eventId, CancellationToken cancellationToken = default) =>
    Task.FromResult<long?>(null);

  /// <summary>
  /// <see cref="ReadPolymorphicAsync"/> for many streams at once: the events of every stream of a set-based batch, read
  /// with one round trip instead of one per pair (#2246). A stream asked from several positions is read from the
  /// earliest; each stream's events come in its own order, and a stream with none maps to an empty list. The default
  /// returns null, and each pair reads its own events.
  /// </summary>
  /// <param name="streams">Each stream, with the event its read starts after (null for its start).</param>
  /// <param name="eventTypes">The event types to read.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each stream's events, or null when the store does not read streams in batches.</returns>
  /// <docs>fundamentals/perspectives/write-modes#the-batch</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/BatchedPerspectiveStateSourceTests.cs:ReadPolymorphicManyAsync_Default_ReturnsNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:ReadPolymorphicManyAsync_ReadsEveryStreamAsThePerStreamReadDoesAsync</tests>
  Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?> ReadPolymorphicManyAsync(
      IReadOnlyList<(Guid StreamId, Guid? FromEventId)> streams, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) =>
    Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<MessageEnvelope<IEvent>>>?>(null);

  /// <summary>
  /// <see cref="GetCommitSequenceAsync"/> for many events at once: the commit sequences a set-based batch records for
  /// the last event of each of its pairs (<see cref="Perspectives.IPerspectiveStateSource"/>). An event that is not
  /// stored is left out; one not yet stamped maps to null. The default asks each event on its own.
  /// </summary>
  /// <param name="eventIds">The events.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Each stored event's commit sequence, by id.</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/BatchedPerspectiveStateSourceTests.cs:GetCommitSequencesAsync_Default_AsksEachEventAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs:GetCommitSequencesAsync_AnswersEveryEventInOneQueryAsync</tests>
  async Task<IReadOnlyDictionary<Guid, long?>> GetCommitSequencesAsync(
      IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(eventIds);
    var sequences = new Dictionary<Guid, long?>();
    foreach (var eventId in eventIds) {
      sequences[eventId] = await GetCommitSequenceAsync(eventId, cancellationToken).ConfigureAwait(false);
    }
    return sequences;
  }

  /// <summary>
  /// Perspective row retention (resurrection-on-wake): true when the stream holds any event
  /// with an id ordered before <paramref name="beforeEventId"/>. The generated runner probes
  /// this on the row-null branch of a row-TTL Sourced perspective — a missing row plus
  /// pre-batch history means the row was reaped and the stream just woke, so the runner
  /// re-folds via the rewind core instead of applying the batch onto a fresh model. Default
  /// impl returns false (no resurrection — a store that doesn't override keeps today's
  /// behavior; in-memory test stores are unaffected).
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs</tests>
  Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// Perspective row retention (resurrection-on-wake), the perspective-aware probe: true when the
  /// stream holds an event ordered before <paramref name="beforeEventId"/> whose stored type is one
  /// of <paramref name="eventTypes"/>. This is the probe the generated runner uses, with the event
  /// types the perspective folds. The untyped overload asks "any history at all", which is the wrong
  /// question on a stream shared by several contracts: history the perspective never folded read as
  /// "reaped and woken" and every first contact re-folded (issue #696). A genuinely reaped row still
  /// has prior events of the handled types, so real resurrection is unaffected. Stored type names are
  /// matched through <see cref="EventTypeMatchingHelper"/> only, never by a hand-built string. Default
  /// impl returns false.
  /// </summary>
  /// <docs>fundamentals/perspectives/row-retention</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperEventStoreHistoryProbeTests.cs</tests>
  Task<bool> HasStreamEventsBeforeAsync(Guid streamId, Guid beforeEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    Task.FromResult(false);

  /// <summary>
  /// The typed history probe (<see cref="HasStreamEventsBeforeAsync(Guid, Guid, IReadOnlyList{Type}, CancellationToken)"/>)
  /// for many streams at once, which a set-based batch asks for every stream whose row it found missing
  /// (<see cref="Perspectives.IPerspectiveStateSource"/>). The default asks each stream on its own.
  /// </summary>
  /// <param name="probes">Each stream, with the event its history is asked before.</param>
  /// <param name="eventTypes">The event types the perspective folds.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The streams that hold such history (or archived history).</returns>
  /// <docs>fundamentals/perspectives/write-modes#state-source</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/BatchedPerspectiveStateSourceTests.cs:StreamsWithEventsBeforeAsync_Default_AsksEachStreamAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventStoreHistoryProbeSqlTests.cs:StreamsWithEventsBeforeAsync_AnswersEveryStreamInOneQueryAsync</tests>
  async Task<IReadOnlySet<Guid>> StreamsWithEventsBeforeAsync(
      IReadOnlyList<(Guid StreamId, Guid BeforeEventId)> probes, IReadOnlyList<Type> eventTypes,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(probes);
    var found = new HashSet<Guid>();
    foreach (var (streamId, beforeEventId) in probes) {
      if (await HasStreamEventsBeforeAsync(streamId, beforeEventId, eventTypes, cancellationToken).ConfigureAwait(false)) {
        found.Add(streamId);
      }
    }
    return found;
  }

  /// <summary>
  /// The business time a stream started at, when the stream no longer holds its first event (#2152): the superseding
  /// reaper or a prefix truncate removed it. Null while the stream holds its first event, so a perspective row folded
  /// from it is dated by the first event it folds (#2154). The default returns null: a store that does not remove
  /// events never needs it.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The stream's start, or null.</returns>
  /// <docs>fundamentals/events/superseding-events#what-a-rebuild-keeps</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamStartedAtSqlTests.cs:EventStore_GetStreamStartedAt_ReadsTheStreamsStartAsync</tests>
  Task<DateTime?> GetStreamStartedAtAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<DateTime?>(null);

  /// <summary>
  /// Reads events from a stream by stream ID (UUID) with strong typing.
  /// Stream ID corresponds to the aggregate ID from events' [AggregateId] properties.
  /// Supports streaming and replay scenarios.
  /// This generic version provides type-safe deserialization for AOT compatibility.
  /// </summary>
  /// <typeparam name="TMessage">The event type to read, stored under its current name or a former one; the stream's events of other types are skipped</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="fromSequence">The sequence number to start reading from (inclusive)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Async enumerable of strongly-typed message envelopes in sequence order</returns>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromEmptyStream_ShouldReturnEmptyAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_ShouldReturnEventsInOrderAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:ReadAsync_FromMiddle_ShouldReturnSubsetAsync</tests>
  IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, long fromSequence, CancellationToken cancellationToken = default);

  /// <summary>
  /// Reads events from a stream by stream ID (UUID) starting after a specific event ID.
  /// Uses UUIDv7 (the framework's generator) for time-based ordering - events are ordered by event ID directly.
  /// Supports perspective checkpoint processing where last processed event ID is tracked.
  /// </summary>
  /// <typeparam name="TMessage">The event type to read, stored under its current name or a former one; the stream's events of other types are skipped</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="fromEventId">The event ID to start reading after (null = from beginning). Events after this ID are returned.</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Async enumerable of strongly-typed message envelopes ordered by event ID (UUIDv7)</returns>
  IAsyncEnumerable<MessageEnvelope<TMessage>> ReadAsync<TMessage>(Guid streamId, Guid? fromEventId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Reads events from a stream polymorphically, deserializing each event to its concrete type.
  /// Uses the EventType column to determine which concrete type to deserialize to.
  /// Supports perspectives that handle multiple event types.
  /// </summary>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="fromEventId">The event ID to start reading after (null = from beginning)</param>
  /// <param name="eventTypes">The concrete event types to deserialize (must be registered in JsonSerializerContext)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>Async enumerable of message envelopes with polymorphic payloads ordered by event ID (UUIDv7)</returns>
  IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default);

  /// <summary>
  /// Gets events between two checkpoint positions (exclusive start, inclusive end).
  /// Used by lifecycle receptors to load events that were just processed by a perspective.
  /// Events are ordered by UUID v7 (time-ordered).
  /// </summary>
  /// <typeparam name="TMessage">The event type to read, stored under its current name or a former one; the stream's events of other types are skipped</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="afterEventId">The event ID to start reading after (exclusive). Null means start from beginning.</param>
  /// <param name="upToEventId">The event ID to read up to (inclusive).</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>List of message envelopes between the two checkpoints, ordered by event ID (UUID v7)</returns>
  /// <remarks>
  /// This method is primarily used by lifecycle receptors at PostPerspective stages to load
  /// the events that were just processed. The PerspectiveWorker tracks lastProcessedEventId
  /// (before) and result.LastEventId (after), then calls this method to get the events in between.
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_WithEventsInRange_ReturnsEventsBetweenCheckpointsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_NullAfterEventId_ReturnsFromStartAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_NoEventsInRange_ReturnsEmptyListAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenAsync_MultipleEvents_ReturnsInUuidV7OrderAsync</tests>
  /// <docs>fundamentals/receptors/lifecycle-receptors</docs>
  Task<List<MessageEnvelope<TMessage>>> GetEventsBetweenAsync<TMessage>(Guid streamId, Guid? afterEventId, Guid upToEventId, CancellationToken cancellationToken = default);

  /// <summary>
  /// Gets events between two checkpoint positions, deserializing each event to its concrete type.
  /// Uses the EventType column to determine which concrete type to deserialize to.
  /// This is the polymorphic version of GetEventsBetweenAsync for perspectives that handle multiple event types.
  /// Used by lifecycle receptors to load events that were just processed by a perspective.
  /// </summary>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="afterEventId">The event ID to start reading after (exclusive). Null means start from beginning.</param>
  /// <param name="upToEventId">The event ID to read up to (inclusive).</param>
  /// <param name="eventTypes">The concrete event types to deserialize (must be registered in JsonSerializerContext)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>List of message envelopes with polymorphic payloads between the two checkpoints, ordered by event ID (UUID v7)</returns>
  /// <remarks>
  /// <para>
  /// This method is primarily used by lifecycle receptors at PostPerspective stages when a perspective
  /// handles multiple event types. The PerspectiveWorker needs to load the actual events to invoke
  /// lifecycle receptors with concrete event payloads.
  /// </para>
  /// <para>
  /// Unlike GetEventsBetweenAsync&lt;TMessage&gt;, this method can handle mixed event types by looking
  /// up the EventType column and deserializing to the appropriate concrete type. All event types must
  /// be provided in the eventTypes parameter for AOT compatibility.
  /// </para>
  /// </remarks>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_WithMixedEventTypes_ReturnsAllEventsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_NullAfterEventId_ReturnsFromStartAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreEventStoreTests.cs:GetEventsBetweenPolymorphicAsync_NoEventsInRange_ReturnsEmptyListAsync</tests>
  /// <docs>fundamentals/receptors/lifecycle-receptors</docs>
  Task<List<MessageEnvelope<IEvent>>> GetEventsBetweenPolymorphicAsync(Guid streamId, Guid? afterEventId, Guid upToEventId, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default);

  /// <summary>
  /// Gets the last (highest) sequence number for a stream.
  /// Returns -1 if the stream doesn't exist or is empty.
  /// </summary>
  /// <param name="streamId">The stream identifier (aggregate ID as UUID)</param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The last sequence number, or -1 if empty</returns>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_EmptyStream_ShouldReturnMinusOneAsync</tests>
  /// <tests>src/Whizbang.Testing/Contracts/EventStoreContractTests.cs:GetLastSequenceAsync_AfterAppends_ShouldReturnCorrectSequenceAsync</tests>
  Task<long> GetLastSequenceAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>
  /// The stream's head as an append's optimistic-concurrency check reads it (#2659): the version the stream is at for the
  /// check that an append names, 0 for a stream with no events. A read through
  /// <see cref="Perspectives.IStreamModel{TModel}"/> records it, and the store compares the append against the same head.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancels the read.</param>
  /// <returns>The head; never negative.</returns>
  /// <remarks>
  /// It can differ from <see cref="GetLastSequenceAsync"/>, which also answers a stream's archived history: the Postgres
  /// stores read it from <c>wh_stream_head</c>, the one function the append's check reads, so a stream whose hot events
  /// are gone but whose ledger row records a version reads the head an append is checked against, never a version the
  /// check would count as a move. A store with no such check answers its last sequence, and 0 for an empty stream.
  /// </remarks>
  /// <docs>fundamentals/event-store/optimistic-concurrency#the-head</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/EventStoreStreamHeadTests.cs</tests>
  async Task<long> GetStreamHeadAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Math.Max(await GetLastSequenceAsync(streamId, cancellationToken).ConfigureAwait(false), 0);

  /// <summary>
  /// Appends an event and waits for the specified perspective type to process it.
  /// This is the synchronous verification pattern for request-response over event sourcing.
  /// </summary>
  /// <typeparam name="TMessage">The message payload type</typeparam>
  /// <typeparam name="TPerspective">The perspective type to wait for</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID)</param>
  /// <param name="message">The message payload to append</param>
  /// <param name="timeout">Optional timeout for waiting. Defaults to 30 seconds if not specified.</param>
  /// <param name="onWaiting">
  /// Optional callback invoked when waiting begins. Only called if there are events to wait for.
  /// </param>
  /// <param name="onDecisionMade">
  /// Optional callback always invoked when the sync decision is made, regardless of outcome.
  /// </param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The result of the sync operation, including outcome and elapsed time.</returns>
  /// <docs>fundamentals/events/event-store#append-and-wait</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/AppendAndWaitEventStoreDecoratorTests.cs</tests>
  Task<SyncResult> AppendAndWaitAsync<TMessage, TPerspective>(
      Guid streamId,
      TMessage message,
      TimeSpan? timeout = null,
      Action<SyncWaitingContext>? onWaiting = null,
      Action<SyncDecisionContext>? onDecisionMade = null,
      CancellationToken cancellationToken = default)
      where TMessage : notnull
      where TPerspective : class
      => throw new NotSupportedException(
          "AppendAndWaitAsync requires the AppendAndWaitEventStoreDecorator to be registered. " +
          "Ensure AddWhizbang() is called and perspective sync is enabled.");

  /// <summary>
  /// Appends a message to an event stream and waits for ALL perspectives to process the event.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Unlike <see cref="AppendAndWaitAsync{TMessage, TPerspective}"/> which waits for a specific perspective,
  /// this method waits for ALL registered perspectives to process the event.
  /// </para>
  /// <para>
  /// This uses <see cref="IEventCompletionAwaiter"/> to wait for all perspectives.
  /// </para>
  /// </remarks>
  /// <typeparam name="TMessage">The message payload type</typeparam>
  /// <param name="streamId">The stream identifier (aggregate ID)</param>
  /// <param name="message">The message payload to append</param>
  /// <param name="timeout">Optional timeout for waiting. Defaults to 30 seconds if not specified.</param>
  /// <param name="onWaiting">
  /// Optional callback invoked when waiting begins. Only called if there are events to wait for.
  /// </param>
  /// <param name="onDecisionMade">
  /// Optional callback always invoked when the sync decision is made, regardless of outcome.
  /// </param>
  /// <param name="cancellationToken">Cancellation token</param>
  /// <returns>The result of the sync operation, including outcome and elapsed time.</returns>
  /// <docs>fundamentals/events/event-store#append-and-wait-all</docs>
  Task<SyncResult> AppendAndWaitAsync<TMessage>(
      Guid streamId,
      TMessage message,
      TimeSpan? timeout = null,
      Action<SyncWaitingContext>? onWaiting = null,
      Action<SyncDecisionContext>? onDecisionMade = null,
      CancellationToken cancellationToken = default)
      where TMessage : notnull
      => throw new NotSupportedException(
          "AppendAndWaitAsync requires the AppendAndWaitEventStoreDecorator to be registered. " +
          "Ensure AddWhizbang() is called with IEventCompletionAwaiter enabled.");

  /// <summary>
  /// The read a rewind makes from a snapshot an archive covers (#1738): the events after the snapshot, reading the
  /// archived ones above <paramref name="afterVersion"/> back first. Every other read decides for itself whether to look
  /// at the archive (a read from the start reads through a gap; a read that resumes after an event never does); this is
  /// the one resumed read whose resume point may be inside the archive.
  /// </summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="fromEventId">The snapshot's event: the hot events after it are read.</param>
  /// <param name="afterVersion">The snapshot's stream version: the archived events above it are read.</param>
  /// <param name="eventTypes">The event types the reader folds.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The events after the snapshot. The default is the ordinary read after <paramref name="fromEventId"/>: a
  /// store with no archive has nothing archived to read.</returns>
  /// <docs>fundamentals/events/archive-store#rewind-past-an-archived-snapshot</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Archival/ArchiveAwareEventStoreDecoratorTests.cs:TheInterfaceDefault_ForAStoreWithNoArchive_IsTheOrdinaryReadAsync</tests>
  IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicThroughArchiveAsync(
      Guid streamId, Guid? fromEventId, long afterVersion, IReadOnlyList<Type> eventTypes, CancellationToken cancellationToken = default) =>
    ReadPolymorphicAsync(streamId, fromEventId, eventTypes, cancellationToken);

  /// <summary>
  /// Deserializes raw stream event data (from get_stream_events) into typed MessageEnvelope&lt;IEvent&gt;.
  /// Used by drain mode to convert batch-fetched events into the format expected by RunWithEventsAsync.
  /// AOT-compatible: uses the same type resolution and JsonSerializerOptions as ReadPolymorphicAsync.
  /// </summary>
  /// <param name="streamEvents">Raw event data from get_stream_events SQL function</param>
  /// <param name="eventTypes">Known event types for type resolution</param>
  /// <returns>List of deserialized message envelopes</returns>
  List<MessageEnvelope<IEvent>> DeserializeStreamEvents(
    IReadOnlyList<StreamEventData> streamEvents,
    IReadOnlyList<Type> eventTypes);
}
