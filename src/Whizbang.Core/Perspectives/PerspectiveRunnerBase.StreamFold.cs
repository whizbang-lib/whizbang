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
      Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(pendingEvents);
    var (stored, position) = await _readRowForFoldAsync(streamId, cancellationToken).ConfigureAwait(false);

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

    var fold = new StreamFoldState(stored, _serviceProvider.GetRequiredService<TPerspective>(), streamId);
    var folded = new HashSet<Guid>();
    foreach (var envelope in StreamOrder.InStreamOrder(committed)) {
      folded.Add(envelope.MessageId.Value);
      _foldOnRead(fold, envelope.MessageId.Value, envelope.Payload, envelope.IsFirstInLocalStream);
    }
    // The unit of work's own events, after the committed ones, in the order it emitted them. The first of them is the
    // stream's first event only when nothing at all was read before it.
    var nothingBefore = after is null && committed.Count == 0;
    foreach (var pending in pendingEvents) {
      if (!folded.Add(pending.MessageId) || Array.IndexOf(_handledEventTypes, pending.Event.GetType()) < 0) {
        continue;
      }
      _foldOnRead(fold, pending.MessageId, pending.Event, nothingBefore);
      nothingBefore = false;
    }
    return fold.Exists ? fold.Model : null;
  }

  /// <inheritdoc/>
  Task<StreamFold<TModel>> IPerspectiveStreamFold<TModel>.FoldAsync(
      Guid streamId, IReadOnlyList<PendingStreamEvent> pendingEvents, StreamFoldOptions options, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <summary>The model a fold on read carries from event to event.</summary>
  private sealed class StreamFoldState(TModel? stored, TPerspective perspective, Guid streamId) {
    public TModel? Model { get; set; } = stored;
    public bool Exists { get; set; } = stored is not null;
    public bool Purged { get; set; }
    public TPerspective Perspective { get; } = perspective;
    public Guid StreamId { get; } = streamId;
  }

  /// <summary>
  /// Folds one event as the live apply does (<see cref="_takeApplyAction"/>, <see cref="_foldOntoPurged"/>): the model an
  /// Apply returns replaces it, a soft delete keeps it, a purge removes it, and after a purge only a resurrect recreates
  /// it, from an empty model. An Apply that throws is a transient read error, never a skipped event: the live apply skips
  /// it and moves on, but a read that skipped it would answer with a model the stream does not have.
  /// </summary>
  private void _foldOnRead(StreamFoldState fold, Guid eventId, IEvent @event, bool isFirstEventInStream) {
    var current = fold.Model ?? CreateEmptyModel(fold.StreamId);
    TModel? applied;
    ModelAction action;
    try {
      (applied, action) = _applyEvent(fold.Perspective, current, @event, isFirstEventInStream);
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
    switch (action) {
      case ModelAction.Purge:
        fold.Purged = true;
        fold.Model = null;
        fold.Exists = false;
        break;
      case ModelAction.Delete:
        fold.Model = applied ?? fold.Model;
        fold.Exists |= applied is not null;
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
  /// Reads the row and the position it was last applied at as one consistent pair. A store that tracks versions is read
  /// position first, then model, then position again: a writer that commits between the two reads moves the version, and
  /// the pair is read again, because a model newer than its position would fold the newer events a second time.
  /// </summary>
  private async Task<(TModel? Model, PerspectiveMetadata? Position)> _readRowForFoldAsync(
      Guid streamId, CancellationToken cancellationToken) {
    for (var attempt = 1; attempt <= MAX_FOLD_READ_ATTEMPTS; attempt++) {
      var before = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (before.Version.State == PerspectiveRowVersionState.Absent) {
        return (null, null);
      }
      var model = await _perspectiveStore.GetByStreamIdAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (!before.Version.IsChecked) {
        return model is null
          ? (null, null)
          : (model, await _perspectiveStore.GetMetadataByStreamIdAsync(streamId, cancellationToken).ConfigureAwait(false));
      }
      var afterRead = await _perspectiveStore.ReadForApplyAsync(streamId, cancellationToken).ConfigureAwait(false);
      if (afterRead.Version == before.Version) {
        return (model, before.Metadata);
      }
    }
    throw new StreamModelReadException(
      typeof(TModel), streamId, eventId: null,
      $"its row changed under each of {MAX_FOLD_READ_ATTEMPTS} reads.");
  }
}
