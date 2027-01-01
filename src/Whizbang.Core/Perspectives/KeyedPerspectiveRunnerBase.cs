// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The runner every keyed perspective's generated runner derives from: it applies one stream's events in stream order,
/// each to the one row its <see cref="IRouteOne{TModel, TEvent}"/> names or to the rows its
/// <see cref="IRouteMany{TModel, TEvent}"/> change matches, inside one transaction.
/// </summary>
/// <remarks>
/// <para>
/// A one-row event loads its row (or makes a new one with its key fields set), runs <c>Apply</c>, writes the key fields
/// back and holds the row as pending; a later event for the same row starts from the pending row. A many-row event first
/// writes every pending row, then runs its one statement, so it sees every earlier event of the stream, and a later
/// one-row event reads its row back after the statement. The remaining pending rows are written at the end.
/// </para>
/// <para>
/// The generated runner supplies only what the perspective decides: the route of each event, a new row, and the row
/// with its key fields written. Rewinding a keyed perspective arrives with its rebuild and is refused until then.
/// </para>
/// </remarks>
/// <typeparam name="TPerspective">The keyed perspective.</typeparam>
/// <typeparam name="TModel">The row model.</typeparam>
/// <docs>fundamentals/perspectives/keyed-perspectives#stream-order</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveIntegrationTests.cs:OneRowThenManyRowThenOneRow_InOneBatch_ApplyInStreamOrderAsync</tests>
public abstract class KeyedPerspectiveRunnerBase<TPerspective, TModel> : IKeyedPerspectiveRunner
    where TPerspective : class
    where TModel : class {
  private readonly IServiceProvider _services;
  private readonly IEventStore _eventStore;
  private readonly IKeyedPerspectiveStore<TModel> _store;
  private readonly Type[] _eventTypes;
  private readonly IPerspectiveApplyCoordinator? _applyCoordinator;

  /// <summary>Creates the runner over the perspective's store and the event types it routes.</summary>
  /// <param name="services">Resolves the perspective.</param>
  /// <param name="eventStore">Reads the stream's events.</param>
  /// <param name="store">The perspective's rows.</param>
  /// <param name="eventTypes">The event types the perspective routes.</param>
  /// <param name="applyCoordinator">Serializes the applies of one stream on this instance, when registered.</param>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:New_WithAMissingDependency_ThrowsAsync</tests>
  protected KeyedPerspectiveRunnerBase(
      IServiceProvider services,
      IEventStore eventStore,
      IKeyedPerspectiveStore<TModel> store,
      IReadOnlyList<Type> eventTypes,
      IPerspectiveApplyCoordinator? applyCoordinator = null) {
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(eventStore);
    ArgumentNullException.ThrowIfNull(store);
    ArgumentNullException.ThrowIfNull(eventTypes);
    _services = services;
    _eventStore = eventStore;
    _store = store;
    _eventTypes = [.. eventTypes];
    _applyCoordinator = applyCoordinator;
  }

  /// <inheritdoc />
  public Type PerspectiveType => typeof(TPerspective);

  /// <summary>Where <paramref name="eventData"/> goes: one row by its key, or many rows by a change.</summary>
  /// <param name="perspective">The perspective.</param>
  /// <param name="eventData">An event of a type the perspective routes.</param>
  /// <returns>The route.</returns>
  protected abstract KeyedRoute<TModel> Route(TPerspective perspective, IEvent eventData);

  /// <summary>A new row of <paramref name="streamId"/> keyed <paramref name="key"/>: defaults, with the key fields set.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="key">The row-key parts.</param>
  /// <returns>The new row.</returns>
  protected abstract TModel NewRow(Guid streamId, KeyedRowKey key);

  /// <summary><paramref name="row"/> with its stream id and key parts written, as a copy or in place.</summary>
  /// <param name="row">The row an <c>Apply</c> returned.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="key">The row-key parts.</param>
  /// <returns>The row, agreeing with its key.</returns>
  protected abstract TModel WithKey(TModel row, Guid streamId, KeyedRowKey key);

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunAsync_ReadsTheStreamAfterTheCursor_AndAppliesItAsync</tests>
  public async Task<PerspectiveCursorCompletion> RunAsync(
      Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) {
    var events = await ReadEventsAsync(streamId, lastProcessedEventId, cancellationToken).ConfigureAwait(false);
    return await RunWithEventsAsync(streamId, perspectiveName, lastProcessedEventId, events!, cancellationToken).ConfigureAwait(false);
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunAsync_ReadsTheStreamAfterTheCursor_AndAppliesItAsync</tests>
  public async Task<IReadOnlyList<MessageEnvelope<IEvent>>?> ReadEventsAsync(
      Guid streamId, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) {
    var events = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(streamId, lastProcessedEventId, _eventTypes, cancellationToken)
        .ConfigureAwait(false)) {
      events.Add(envelope);
    }
    return events;
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:SelectEvents_KeepsTheTypesThePerspectiveRoutes_InOrderAsync</tests>
  public IReadOnlyList<MessageEnvelope<IEvent>>? SelectEvents(IReadOnlyList<MessageEnvelope<IEvent>> streamEvents) {
    ArgumentNullException.ThrowIfNull(streamEvents);
    return [.. streamEvents.Where(envelope => Array.IndexOf(_eventTypes, envelope.Payload.GetType()) >= 0)];
  }

  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunWithEventsAsync_NoEvents_WritesNothing_AndKeepsTheCursorAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunWithEventsAsync_OneRowEvents_FoldIntoOneWritePerRow_InStreamOrderAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunWithEventsAsync_AManyRowEvent_FlushesThePendingRowsFirst_ThenALaterEventReadsTheRowBackAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunWithEventsAsync_TheRowsOwnEventRedelivered_IsNotAppliedTwiceAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunWithEventsAsync_ARowAheadOfAnEvent_ReplacesTheStreamsRowsFromItsStartAsync</tests>
  public async Task<PerspectiveCursorCompletion> RunWithEventsAsync(
      Guid streamId,
      string perspectiveName,
      Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(events);
    if (events.Count == 0) {
      return _completion(streamId, perspectiveName, lastProcessedEventId ?? Guid.Empty, [], rowChanged: false);
    }

    await using IAsyncDisposable? applyLock = _applyCoordinator is null
      ? null
      : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);

    var ordered = StreamOrder.InStreamOrder(events);
    var perspective = _services.GetRequiredService<TPerspective>();
    var outcome = new BatchOutcome(ordered);
    await _store.RunInTransactionAsync(streamId, async ct => {
      if (!await _applyAsync(perspective, streamId, ordered, filter: true, outcome, ct).ConfigureAwait(false)) {
        // A row records an event after one of the batch's (an inversion, or a batch replayed after a crash): the
        // stream's rows are derived again from its start, which is right whether or not the row had the event.
        await _replaceAsync(perspective, streamId, events: null, outcome, keepRowsWhenEmpty: false, ct).ConfigureAwait(false);
      }
    }, cancellationToken).ConfigureAwait(false);

    return _completion(streamId, perspectiveName, outcome.Applied[^1].MessageId.Value, outcome.Applied, outcome.Wrote);
  }

  /// <summary>
  /// Rewinds the stream: its rows are deleted and the stream is replayed from its start, in one transaction, so readers
  /// see the old rows or the new ones. A keyed perspective keeps no snapshots, so every rewind starts from the stream's
  /// first event; the triggering event only says why. A stream with no event to apply keeps its rows (#3464).
  /// </summary>
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RewindAndRunAsync_DeletesTheStreamsRows_AndReplaysItFromItsStartAsync</tests>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RewindAndRunAsync_AStreamWithNoEvents_KeepsItsRows_MovesNoCursor_AndSaysItFoundNothingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveRebuildIntegrationTests.cs:ALateEvent_Rewinds_AndTheRowsMatchALiveApplyInStreamOrderAsync</tests>
  public async Task<PerspectiveCursorCompletion> RewindAndRunAsync(
      Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) {
    await using IAsyncDisposable? applyLock = _applyCoordinator is null
      ? null
      : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);
    var result = await _replaceStreamAsync(streamId, perspectiveName, events: null, keepRowsWhenEmpty: true, cancellationToken).ConfigureAwait(false);
    return result with { NothingToReplay = result.EventsProcessed == 0 };
  }

  /// <summary>Rebuilds the stream: its rows are deleted and the stream is replayed from its start, in one transaction.</summary>
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunRebuildAsync_DeletesTheStreamsRows_AndReplaysItFromItsStartAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/KeyedPerspectiveRebuildIntegrationTests.cs:RebuildingOneStream_ReproducesTheLiveRows_AndLeavesOtherStreamsAloneAsync</tests>
  public async Task<IReadOnlyList<PerspectiveCursorCompletion>> RunRebuildAsync(
      Guid physicalStreamId, string perspectiveName, CancellationToken cancellationToken = default) =>
    [await _replaceLockedAsync(physicalStreamId, perspectiveName, events: null, cancellationToken).ConfigureAwait(false)];

  /// <summary>
  /// Rebuilds the stream from the events the rebuild read for it: its rows are deleted and the events replayed, in one
  /// transaction.
  /// </summary>
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:RunRebuildWithEventsAsync_ReplaysTheEventsItIsGiven_AfterDeletingTheRowsAsync</tests>
  public async Task<IReadOnlyList<PerspectiveCursorCompletion>> RunRebuildWithEventsAsync(
      Guid physicalStreamId,
      string perspectiveName,
      IReadOnlyList<MessageEnvelope<IEvent>> events,
      IPerspectiveBatchState? batchState = null,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(events);
    return [await _replaceLockedAsync(physicalStreamId, perspectiveName, events, cancellationToken).ConfigureAwait(false)];
  }

  /// <summary>Nothing to do: a keyed perspective keeps no snapshots.</summary>
  /// <inheritdoc />
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRunnerBaseTests.cs:BootstrapSnapshotAsync_DoesNothingAsync</tests>
  public Task BootstrapSnapshotAsync(
      Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
    Task.CompletedTask;

  private async Task<PerspectiveCursorCompletion> _replaceLockedAsync(
      Guid streamId, string perspectiveName, IReadOnlyList<MessageEnvelope<IEvent>>? events, CancellationToken cancellationToken) {
    await using IAsyncDisposable? applyLock = _applyCoordinator is null
      ? null
      : await _applyCoordinator.AcquireAsync(streamId, perspectiveName, cancellationToken).ConfigureAwait(false);
    return await _replaceStreamAsync(streamId, perspectiveName, events, keepRowsWhenEmpty: false, cancellationToken).ConfigureAwait(false);
  }

  private async Task<PerspectiveCursorCompletion> _replaceStreamAsync(
      Guid streamId, string perspectiveName, IReadOnlyList<MessageEnvelope<IEvent>>? events, bool keepRowsWhenEmpty,
      CancellationToken cancellationToken) {
    var perspective = _services.GetRequiredService<TPerspective>();
    var outcome = new BatchOutcome([]);
    await _store.RunInTransactionAsync(
      streamId, ct => _replaceAsync(perspective, streamId, events, outcome, keepRowsWhenEmpty, ct), cancellationToken).ConfigureAwait(false);
    return outcome.Applied.Count == 0
      ? _completion(streamId, perspectiveName, Guid.Empty, [], outcome.Wrote)
      : _completion(streamId, perspectiveName, outcome.Applied[^1].MessageId.Value, outcome.Applied, outcome.Wrote);
  }

  // Deletes the stream's rows and applies its events from the start: the given ones, or the stream read whole. A rewind
  // (keepRowsWhenEmpty) of a stream with no event to apply leaves the rows, as an ordinary perspective's row is left.
  private async Task _replaceAsync(
      TPerspective perspective, Guid streamId, IReadOnlyList<MessageEnvelope<IEvent>>? events, BatchOutcome outcome,
      bool keepRowsWhenEmpty, CancellationToken cancellationToken) {
    var all = StreamOrder.InStreamOrder(
      events ?? (await ReadEventsAsync(streamId, null, cancellationToken).ConfigureAwait(false))!);
    if (keepRowsWhenEmpty && all.Count == 0) {
      return;
    }
    var deleted = await _store.DeleteStreamAsync(streamId, cancellationToken).ConfigureAwait(false);
    outcome.Applied = all;
    outcome.Wrote = deleted > 0;
    await _applyAsync(perspective, streamId, all, filter: false, outcome, cancellationToken).ConfigureAwait(false);
  }

  // Applies the events in order. With the filter on, a one-row event its stored row already records is skipped, and an
  // event a stored row is ahead of stops the batch (false) so the caller replays the stream; nothing is written then.
  private async Task<bool> _applyAsync(
      TPerspective perspective, Guid streamId, List<MessageEnvelope<IEvent>> events, bool filter, BatchOutcome outcome,
      CancellationToken cancellationToken) {
    var pending = new Dictionary<KeyedRowKey, KeyedRowWrite<TModel>>();
    var pendingOrder = new List<KeyedRowKey>();

    async Task flushAsync() {
      foreach (var key in pendingOrder) {
        await _store.UpsertAsync(pending[key], cancellationToken).ConfigureAwait(false);
        outcome.Wrote = true;
      }
      pending.Clear();
      pendingOrder.Clear();
    }

    foreach (var envelope in events) {
      var route = Route(perspective, envelope.Payload);
      var metadata = _metadataOf(envelope);
      if (route.Key is not { } key) {
        await flushAsync().ConfigureAwait(false);
        await _store.ApplyChangeAsync(streamId, route.Change!, metadata, cancellationToken).ConfigureAwait(false);
        outcome.Wrote = true;
        continue;
      }
      pending.TryGetValue(key, out var held);
      var (current, position) = held is null
        ? await _readRowAsync(streamId, key, envelope, filter, cancellationToken).ConfigureAwait(false)
        : (held.Model, RowPosition.Before);
      if (position == RowPosition.AtTheEvent) {
        continue;
      }
      if (position == RowPosition.AfterTheEvent) {
        return false;
      }
      var applied = route.Apply!(current)
        ?? throw new InvalidOperationException(
          $"{TypeNameFormatter.ForLog(typeof(TPerspective))}.Apply returned null for {TypeNameFormatter.ForLog(envelope.Payload.GetType())}; " +
          "a one-row route returns the row.");
      if (held is null) {
        pendingOrder.Add(key);
      }
      pending[key] = new KeyedRowWrite<TModel>(
        streamId, key, WithKey(applied, streamId, key),
        held?.Scope ?? envelope.GetCurrentScope()?.Scope ?? new PerspectiveScope(), metadata);
    }
    await flushAsync().ConfigureAwait(false);
    return true;
  }

  // The stored row a one-row event starts from (a new one when there is none), and, with the filter on, where it stands
  // against the event.
  private async Task<(TModel Row, RowPosition Position)> _readRowAsync(
      Guid streamId, KeyedRowKey key, MessageEnvelope<IEvent> envelope, bool filter, CancellationToken cancellationToken) {
    var stored = await _store.ReadForApplyAsync(streamId, key, cancellationToken).ConfigureAwait(false);
    var position = filter && stored?.Metadata is { } recorded ? _positionOf(recorded, envelope) : RowPosition.Before;
    return (stored?.Model ?? NewRow(streamId, key), position);
  }

  // Where a stored row stands against an event, by the idempotency filter ordinary rows are read with: the row's own
  // event; a row ahead of the event by commit sequence; or neither (an unstamped side cannot be compared, and is applied).
  private static RowPosition _positionOf(PerspectiveMetadata recorded, MessageEnvelope<IEvent> envelope) {
    if (!PerspectiveIdempotencyFilter.IsAlreadyApplied(
        recorded.EventId, recorded.CommitSequence, envelope.MessageId.Value, envelope.LocalCommitSequence)) {
      return RowPosition.Before;
    }
    return Guid.TryParse(recorded.EventId, out var own) && own == envelope.MessageId.Value
      ? RowPosition.AtTheEvent
      : RowPosition.AfterTheEvent;
  }

  private enum RowPosition {
    Before,
    AtTheEvent,
    AfterTheEvent,
  }

  private sealed class BatchOutcome(List<MessageEnvelope<IEvent>> applied) {
    public List<MessageEnvelope<IEvent>> Applied { get; set; } = applied;
    public bool Wrote { get; set; }
  }

  private static PerspectiveMetadata _metadataOf(MessageEnvelope<IEvent> envelope) => new() {
    EventType = PerspectiveRunnerTypeNames.Recorded(envelope.Payload.GetType()),
    EventId = envelope.MessageId.Value.ToString("D"),
    Timestamp = envelope.Hops is { Count: > 0 } ? envelope.Hops[^1].Timestamp.UtcDateTime : DateTime.UtcNow,
    CommitSequence = envelope.LocalCommitSequence,
  };

  private static PerspectiveCursorCompletion _completion(
      Guid streamId, string perspectiveName, Guid lastEventId, List<MessageEnvelope<IEvent>> events, bool rowChanged) => new() {
        StreamId = streamId,
        PerspectiveName = perspectiveName,
        PerspectiveType = typeof(TPerspective),
        LastEventId = lastEventId,
        Status = events.Count > 0 ? PerspectiveProcessingStatus.Completed : PerspectiveProcessingStatus.None,
        EventsProcessed = events.Count,
        RowChanged = rowChanged,
        ProcessedEventIds = [.. events.Select(e => e.MessageId.Value)],
        LastCommitSequence = events.Count > 0 ? events[^1].LocalCommitSequence : null,
      };
}
