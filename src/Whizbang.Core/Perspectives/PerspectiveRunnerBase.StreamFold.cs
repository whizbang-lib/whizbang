// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The fold on read (#2640): the model of one stream as of every event committed to it, folded in memory from the stored
/// row, its last-applied position and the events after it, with the generated Apply the live apply uses. It writes
/// nothing, takes no apply lock, fires no lifecycle stage and waits for no worker.
/// </summary>
/// <docs>fundamentals/perspectives/fold-on-read</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/RunnerBase/RunnerBaseStreamFoldTests.cs</tests>
public abstract partial class PerspectiveRunnerBase<TPerspective, TModel> {
  /// <summary>
  /// How many times the fold reads the row again when it changed between the read of its position and the read of its
  /// model, before it gives up with a transient error.
  /// </summary>
  private const int MAX_FOLD_READ_ATTEMPTS = 5;

  /// <inheritdoc/>
  IReadOnlyList<Type> IPerspectiveStreamFold<TModel>.EventTypes => _handledEventTypes;

  /// <inheritdoc/>
  async Task<TModel?> IPerspectiveStreamFold<TModel>.FoldAsync(
      Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken) =>
    (await ((IPerspectiveStreamFold<TModel>)this).FoldAsync(streamId, pendingEvents, StreamFoldOptions.Unscoped, cancellationToken)
      .ConfigureAwait(false)).Model;

  /// <inheritdoc/>
  async Task<StreamFold<TModel>> IPerspectiveStreamFold<TModel>.FoldAsync(
      Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(pendingEvents);
    ArgumentNullException.ThrowIfNull(options);
    // #2659: the stream's version, read before anything else.
    var streamVersion = options.ReadsStreamVersion ? await _streamVersionAsync(streamId, cancellationToken).ConfigureAwait(false) : null;
    var (stored, position, rowScope, deleted) = await _readFoldStartAsync(streamId, cancellationToken).ConfigureAwait(false);
    // #2674: the row keeps its stored scope whatever the fold reads, so a scoped read judges the row that exists.
    var rowExists = stored is not null;

    // The row's own position anchors the read, never the cursor, which can lag the row write. A row that records no
    // position cannot say which events it holds, so the stream is folded from its start onto an empty model.
    Guid? after = null;
    if (stored is not null && Guid.TryParse(position?.EventId, out var lastApplied)) {
      after = lastApplied;
    } else {
      stored = null;
    }

    var committed = new List<MessageEnvelope<IEvent>>();
    await foreach (var envelope in _eventStore.ReadPolymorphicAsync(streamId, after, _handledEventTypes, cancellationToken)
        .ConfigureAwait(false)) {
      // The read is after the row's event by stream version; one the row's commit sequence already covers is in the row.
      if (!PerspectiveIdempotencyFilter.IsAlreadyApplied(
          position?.EventId, position?.CommitSequence, envelope.MessageId.Value, envelope.LocalCommitSequence)) {
        committed.Add(envelope);
      }
    }

    var fold = new StreamFoldState(stored, _serviceProvider.GetRequiredService<TPerspective>(), streamId, rowScope) {
      Deleted = deleted && stored is not null,
    };
    var folded = new HashSet<Guid>();
    foreach (var envelope in StreamOrder.InStreamOrder(committed)) {
      folded.Add(envelope.MessageId.Value);
      _foldOnRead(fold, envelope.MessageId.Value, envelope.Payload, envelope.IsFirstInLocalStream, envelope.GetCurrentScope()?.Scope,
        envelope.BodyMarker);
    }
    // The unit of work's own events, after the committed ones, in the order it emitted them. The first of them is the
    // stream's first event only when nothing at all was read before it.
    var nothingBefore = after is null && committed.Count == 0;
    foreach (var pending in pendingEvents) {
      if (!folded.Add(pending.MessageId) || Array.IndexOf(_handledEventTypes, pending.Event.GetType()) < 0) {
        continue;
      }
      _foldOnRead(fold, pending.MessageId, pending.Event, nothingBefore, pending.Scope);
      nothingBefore = false;
    }
    return new StreamFold<TModel>(_visibleModel(fold, rowExists, options)) { StreamVersion = streamVersion };
  }

  /// <summary>
  /// The stream's version for a fold that carries it to an append (#2659): a commit between this read and the fold can
  /// only make it older than what is folded, so the append it guards is refused and retried, never accepted over an event
  /// the read did not see. It is the head the append's check reads (<see cref="IEventStore.GetStreamHeadAsync"/>), never
  /// the stream's last sequence, which can answer a version its archived history records and the append never numbers
  /// from.
  /// </summary>
  private async Task<long?> _streamVersionAsync(Guid streamId, CancellationToken cancellationToken) =>
    await _eventStore.GetStreamHeadAsync(streamId, cancellationToken).ConfigureAwait(false);

  /// <summary>
  /// The folded model, or null when there is none or (#2674) a scoped read's caller may not see it: a scoped read answers
  /// only a model whose row, as the perspective would write it after these events, the caller's scope passes; a lens read
  /// of another scope's row finds none, and so does this one.
  /// </summary>
  private TModel? _visibleModel(StreamFoldState fold, bool rowExists, StreamFoldOptions options) {
    if (!fold.Exists || fold.Deleted) {
      return null;
    }
    return options.Scope is not { } scope || ScopeFilterMatcher.Matches(scope, _foldedScope(fold, rowExists)) ? fold.Model : null;
  }

  /// <summary>
  /// The scope the row has once the perspective applies the folded events, decided as the live apply decides it
  /// (<see cref="_resolveScopeWrite"/>, <see cref="_heldRowOf"/>): an existing row keeps its stored scope unless the
  /// model's [InheritScope] Always fields or a scope event change it, and a new row takes the scope of the events that
  /// create it.
  /// </summary>
  private PerspectiveScope? _foldedScope(StreamFoldState fold, bool rowExists) {
    var write = ScopeInheritance.Resolve(
      fold.LastScope, fold.RowScope, rowExists, _traits.InheritScopeOnCreate, _traits.InheritScopeAlways, fold.ScopeEventScope);
    return !rowExists || write.ForceUpdate ? write.Scope : fold.RowScope;
  }

  /// <summary>The model a fold on read carries from event to event.</summary>
  private sealed class StreamFoldState(TModel? stored, TPerspective perspective, Guid streamId, PerspectiveScope? rowScope) {
    public TModel? Model { get; set; } = stored;
    public PerspectiveScope? RowScope { get; } = rowScope;
    /// <summary>The scope of the latest folded event that carried one, as the live apply tracks it.</summary>
    public PerspectiveScope? LastScope { get; set; }
    /// <summary>The scope the latest folded scope event set, or null when none did.</summary>
    public PerspectiveScope? ScopeEventScope { get; set; }
    public bool Exists { get; set; } = stored is not null;
    public bool Purged { get; set; }
    // #3063: the stream's record is soft-deleted, so the fold reads no model until an event undeletes it or starts anew.
    public bool Deleted { get; set; }
    public TPerspective Perspective { get; } = perspective;
    public Guid StreamId { get; } = streamId;
  }

  /// <summary>
  /// Folds one event as the live apply does (<see cref="_takeApplyAction"/>, <see cref="_foldOntoPurged"/>): the model an
  /// Apply returns replaces it, a soft delete keeps it, a purge removes it, and after a purge only a resurrect recreates
  /// it, from an empty model. An Apply that throws is a transient read error, never a skipped event: the live apply skips
  /// it and moves on, but a read that skipped it would answer with a model the stream does not have.
  /// </summary>
  private void _foldOnRead(
      StreamFoldState fold, Guid eventId, IEvent @event, bool isFirstEventInStream, PerspectiveScope? scope,
      global::Whizbang.Core.Messaging.EventBodyMarker? bodyMarker = null) {
    // #2674: the scope the row would take, tracked as the live apply tracks it (_foldEvent, _applyScopeEvent).
    if (scope is not null) {
      fold.LastScope = scope;
    }
    if (@event is IScopeEvent scopeEvent) {
      fold.ScopeEventScope = _traits.HasScopeInterface && fold.Perspective is IPerspectiveScopeFor<TModel> decides
        ? decides.ApplyScope(fold.ScopeEventScope ?? fold.RowScope ?? new PerspectiveScope(), scopeEvent.Scope)
        : scopeEvent.Scope;
    }
    var current = fold.Model ?? CreateEmptyModel(fold.StreamId);
    TModel? applied;
    ModelAction action;
    try {
      (applied, action) = _applyEvent(fold.Perspective, current, @event, isFirstEventInStream, bodyMarker);
    } catch (Exception applyEx) when (applyEx is not OperationCanceledException) {
      throw new StreamModelReadException(
        typeof(TModel), fold.StreamId, eventId,
        $"applying {TypeNameFormatter.SimpleName(@event.GetType())} ({eventId}) threw.", applyEx);
    }
    if (fold.Purged) {
      if (action == ModelAction.Resurrect && applied is not null) {
        fold.Purged = false;
        fold.Model = applied;
        fold.Exists = true;
      }
      return;
    }
    if (fold.Deleted) {
      _foldOnDeleted(fold, applied, action);
      return;
    }
    _foldOnLive(fold, applied, action);
  }

  /// <summary>An event read onto a live stream: a purge, a soft delete (#3063), or an update.</summary>
  private static void _foldOnLive(StreamFoldState fold, TModel? applied, ModelAction action) {
    switch (action) {
      case ModelAction.Purge:
        fold.Purged = true;
        fold.Model = null;
        fold.Exists = false;
        break;
      case ModelAction.Delete:
        // #3063: the record is deleted; it keeps its final state for an undelete, and the fold reads no model.
        fold.Model = applied ?? fold.Model;
        fold.Deleted = fold.Model is not null && (fold.Exists || applied is not null);
        fold.Exists |= applied is not null;
        break;
      case ModelAction.Undelete:
        // A live stream has nothing to undelete: a conflict that changes nothing.
        break;
      default:
        if (applied is not null) {
          fold.Model = applied;
          fold.Exists = true;
        }
        break;
    }
  }

  /// <summary>
  /// The record a fold starts from: the live one, or, for a stream with no live record, its most recent deleted one
  /// (#3063), which the fold continues without showing a model until an event undeletes it or starts a new life.
  /// </summary>
  private async Task<(TModel? Model, PerspectiveMetadata? Position, PerspectiveScope? Scope, bool Deleted)> _readFoldStartAsync(
      Guid streamId, CancellationToken cancellationToken) {
    var (stored, position, rowScope) = await _readRowForFoldAsync(streamId, cancellationToken).ConfigureAwait(false);
    if (stored is not null || !_traits.KeepsLives
        || await _perspectiveStore.ReadLatestDeletedLifeAsync(streamId, cancellationToken).ConfigureAwait(false) is not { } deleted) {
      return (stored, position, rowScope, false);
    }
    return (deleted.Model, deleted.Read.Metadata, deleted.Read.Scope, true);
  }

  /// <summary>
  /// An event read onto a soft-deleted stream (#3063), decided as the live fold decides it: an Undelete makes the record
  /// visible again from its state (or the model returned), a Resurrect starts a new life, anything else is skipped.
  /// </summary>
  private void _foldOnDeleted(StreamFoldState fold, TModel? applied, ModelAction action) {
    if (action == ModelAction.Undelete) {
      fold.Deleted = false;
      fold.Model = applied ?? fold.Model;
    } else if (action == ModelAction.Resurrect) {
      fold.Deleted = false;
      fold.Model = applied ?? CreateEmptyModel(fold.StreamId);
    }
  }

  /// <summary>
  /// Reads the row and the position it was last applied at as one consistent pair. A store that tracks versions is read
  /// position first, then model, then position again: a writer that commits between the two reads moves the version, and
  /// the pair is read again, because a model newer than its position would fold the newer events a second time.
  /// </summary>
  private async Task<(TModel? Model, PerspectiveMetadata? Position, PerspectiveScope? Scope)> _readRowForFoldAsync(
      Guid streamId, CancellationToken cancellationToken) {
    for (var attempt = 1; attempt <= MAX_FOLD_READ_ATTEMPTS; attempt++) {
      var before = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (before.Version.State == PerspectiveRowVersionState.Absent) {
        return (null, null, null);
      }
      var model = await _perspectiveStore.GetByStreamIdAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (!before.Version.IsChecked) {
        // A store that tracks no versions reads no scope with the row either (#2674): a scoped read cannot show the row
        // is the caller's, so it answers none.
        return model is null
          ? (null, null, null)
          : (model, await _perspectiveStore.GetMetadataByStreamIdAsync(streamId, cancellationToken).ConfigureAwait(false), null);
      }
      var afterRead = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (afterRead.Version == before.Version) {
        return (model, before.Metadata, before.Scope);
      }
    }
    throw new StreamModelReadException(
      typeof(TModel), streamId, eventId: null,
      $"its row changed under each of {MAX_FOLD_READ_ATTEMPTS} reads.");
  }
}
