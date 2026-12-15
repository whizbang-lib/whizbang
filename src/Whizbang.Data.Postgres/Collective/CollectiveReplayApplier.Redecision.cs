// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The re-decision a history change asks of a rewind (#3028 I3): every decided apply whose cut on the row is at or after
/// the change point is decided again at its cut, on the new history.
/// </summary>
public sealed partial class CollectiveReplayApplier {
  /// <summary>
  /// The row's decisions this replay folds, each placed after the stream event at its cut (#3028 I1, I3). Without a change
  /// point every stamp folds as recorded. With one, a stamp whose cut is at or after it, or whose anchor the replay no
  /// longer folds, is decided again at its cut, and so is each marker (an apply that did not reach the row) whose
  /// commit-order cut is there. A change point the replay does not fold cannot be placed, so every decision it reads is
  /// made again. Recorded stamps come first at a cut, in stamp order, then the markers, in commit order.
  /// </summary>
  private async Task<List<PlacedFold>> _decisionsAsync(
      Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CollectiveStampRead stamping,
      List<StampedFold> folds, List<MessageEnvelope<IEvent>> read, CancellationToken cancellationToken) {
    var ordered = folds.OrderBy(static f => f.Stamp.Seq).ToList();
    if (stamping.HistoryChangedAt is not Guid changedAt) {
      return ordered.ConvertAll(static f => new PlacedFold(f.After, _asStampedFold(f), f.Stamp.ApplyId));
    }
    var from = _indexOf(streamEvents, changedAt);
    var placed = new List<PlacedFold>(ordered.Count);
    foreach (var fold in ordered) {
      var anchorGone = fold.Stamp.AnchorEventId is not Guid anchor
        || (anchor != start.AfterEventId && _indexOf(streamEvents, anchor) is null);
      placed.Add(from is int index && fold.After < index && !anchorGone
        ? new PlacedFold(fold.After, _asStampedFold(fold), fold.Stamp.ApplyId)
        : new PlacedFold(fold.After, _asRedecided(
          fold.Collective, fold.Stamp.EntryKey!, fold.Stamp.ApplyId, _anchorAt(fold.After, streamEvents, start), wasReached: true,
          fold.Stamp.Coverage), fold.Stamp.ApplyId));
    }
    placed.AddRange(await _markerDecisionsAsync(modelType, streamEvents, start, from ?? 0, read, cancellationToken).ConfigureAwait(false));
    _recordRedecisions(modelType, start, placed.Count(static p => p.Envelope.Payload is RedecidedCollectiveEvent));
    return placed;
  }

  /// <summary>
  /// Records how many applies this rewind decides again, and warns, naming the row, when they pass the threshold: the
  /// rewind is one unit and decides them all, so the warning is the operator's only sign of a costly history change.
  /// </summary>
  private void _recordRedecisions(Type modelType, CollectiveReplayStart start, int count) {
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    _metrics?.CollectiveRedecisions.Record(count, new KeyValuePair<string, object?>("model", model));
    if (count > _redecisionWarnThreshold) {
      LogManyRedecisions(_logger, count, model, start.RowId, _redecisionWarnThreshold);
    }
  }

  [Microsoft.Extensions.Logging.LoggerMessage(EventId = 3, Level = Microsoft.Extensions.Logging.LogLevel.Warning,
    Message = "A rewind of {ModelName} row {RowId} decides {Count} collective applies again after its history changed, past the warning threshold of {Threshold} (CollectiveDefaults.RedecisionWarnThreshold, #3028 I3)")]
  static partial void LogManyRedecisions(Microsoft.Extensions.Logging.ILogger logger, int count, string modelName, Guid? rowId, int threshold);

  /// <summary>
  /// The row's markers whose commit-order cut is at or after the stream event at <paramref name="from"/>, each decided
  /// again there (#3028 E1b). Only an apply committed after the earliest commit sequence from there on can have its cut
  /// there, so only those are read, a page at a time.
  /// </summary>
  private async Task<List<PlacedFold>> _markerDecisionsAsync(
      Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, int from,
      List<MessageEnvelope<IEvent>> read, CancellationToken cancellationToken) {
    var earliest = streamEvents.Skip(from).Min(static e => e.LocalCommitSequence);
    // A change point is read only for a replay that names its row, so the row is known here.
    if (_markers is null || earliest is not long after) {
      return [];
    }
    var row = start.RowId.GetValueOrDefault();
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var markers = new List<CollectiveMarker>();
    (long, long)? last = null;
    while (true) {
      var page = await _markers(new CollectiveMarkerQuery(model, row, start.TenantId, after, last, _markerPage), cancellationToken)
        .ConfigureAwait(false);
      markers.AddRange(page);
      if (page.Count < _markerPage) {
        break;
      }
      last = (page[^1].CommitSequence, page[^1].ApplyId);
    }
    if (markers.Count == 0) {
      return [];
    }
    var (collectives, missing) = await _referencedCollectivesAsync(
      [.. markers.Select(m => (m.CollectiveId, start.TenantId))], read, modelType, cancellationToken).ConfigureAwait(false);
    await _leaveOutForcedLossesAsync(modelType, start, missing, [.. markers.Select(static m => (m.CollectiveId, m.ApplyId))], cancellationToken)
      .ConfigureAwait(false);
    return [.. markers.Where(m => collectives.ContainsKey(m.CollectiveId)).Select(m => {
      var cut = _afterCommitted(streamEvents, m.CommitSequence);
      return new PlacedFold(cut, _asRedecided(
        collectives[m.CollectiveId], m.EntryKey, m.ApplyId, _anchorAt(cut, streamEvents, start), wasReached: false, m.Coverage),
        m.ApplyId);
    })];
  }

  /// <summary>The index of the stream event <paramref name="eventId"/>, or null when the replay does not fold it.</summary>
  private static int? _indexOf(IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, Guid eventId) {
    for (var i = 0; i < streamEvents.Count; i++) {
      if (streamEvents[i].MessageId.Value == eventId) {
        return i;
      }
    }
    return null;
  }

  // A decision made again at its cut: the collective it names, wrapped with the apply, the anchor at the cut (the stream
  // event there, or the start's event before every one) and the apply's recorded coverage, under an id of its own, at the
  // collective's commit position.
  private static MessageEnvelope<IEvent> _asRedecided(
      MessageEnvelope<IEvent> collective, string entryKey, long applyId, (Guid? EventId, long? CommitSequence) anchorAt, bool wasReached,
      short coverage, (long Id, bool Closes)? absence = null) {
    var (anchor, anchorSequence) = anchorAt;
    return new MessageEnvelope<IEvent> {
      MessageId = global::Whizbang.Core.ValueObjects.MessageId.From(_decisionId(collective.MessageId.Value, applyId)),
      Payload = new RedecidedCollectiveEvent((ICollectiveEvent)collective.Payload, entryKey, applyId, anchor, anchorSequence, wasReached) {
        AbsenceId = absence?.Id,
        ClosesAbsence = absence?.Closes == true,
        CollectiveEventId = collective.MessageId.Value,
        SoftDeletedRows = _softDeletedRowsOf(coverage),
      },
      Hops = [],
      DispatchContext = collective.DispatchContext,
      Flags = collective.Flags,
      LocalCommitSequence = collective.LocalCommitSequence,
      LocalStreamVersion = collective.LocalStreamVersion,
    };
  }

  // What an apply recorded for soft-deleted records: bits 0 and 1 of its coverage (ResolvedCollectiveOptions.Coverage). An
  // apply that recorded none (coverage 0) applies in place, as every apply did before coverage was recorded.
  private static SoftDeletedRowTreatment _softDeletedRowsOf(short coverage) =>
    (SoftDeletedRowTreatment)(coverage & 3) switch {
      SoftDeletedRowTreatment.Defer => SoftDeletedRowTreatment.Defer,
      SoftDeletedRowTreatment.Skip => SoftDeletedRowTreatment.Skip,
      _ => SoftDeletedRowTreatment.Apply,
    };

  // The anchor at a cut: the stream event there, or the start's event before every one.
  private static (Guid? EventId, long? CommitSequence) _anchorAt(
      int cut, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start) =>
    cut >= 0
      ? (streamEvents[cut].MessageId.Value, streamEvents[cut].LocalCommitSequence)
      : (start.AfterEventId, start.AfterCommitSequence);

  // The decision's id: its collective's id with the apply's id mixed into its first eight bytes, unique per apply, and
  // apart from a stamp's id, which mixes the stamp's order into the last eight.
  private static Guid _decisionId(Guid collectiveId, long applyId) {
    Span<byte> bytes = stackalloc byte[16];
    collectiveId.TryWriteBytes(bytes);
    var apply = BitConverter.GetBytes(applyId);
    for (var i = 0; i < 8; i++) {
      bytes[i] ^= apply[i];
    }
    return new Guid(bytes);
  }

  /// <summary>
  /// Decides one apply again on one row (#3028 I3): the handler's predicate, evaluated on the row as the replay folded it at
  /// the cut. A match folds the setters and records "reached"; no match folds nothing and records "not reached". A handler
  /// this release no longer has reaches nothing.
  /// </summary>
  private object _applyRedecided(Type modelType, object currentModel, Guid streamId, RedecidedCollectiveEvent redecided) {
    var collective = redecided.Collective;
    var eventType = collective.GetType();
    redecided.Reached = false;
    for (var apply = 0; apply < _entries.Count; apply++) {
      var entry = _entries[apply];
      if (entry.ModelType != modelType || entry.EventType != eventType
          || !string.Equals(entry.EntryKey, redecided.EntryKey, StringComparison.Ordinal)) {
        continue;
      }
      var handler = _services.GetRequiredService(entry.HandlerType);
      object build() => entry.Invoker(handler, collective, NoReplayQuery.Instance);
      var executor = _resolveExecutor(modelType);
      if (!_matches(executor, apply, collective, build, currentModel, streamId)) {
        return currentModel;
      }
      redecided.Reached = true;
      return _fold(executor, apply, collective, build, currentModel, streamId, reached: true);
    }
    return currentModel;
  }

  /// <summary>
  /// Whether the row is in the apply's cohort: through the collective's compiled spec when this replay keeps one, as
  /// <see cref="_fold"/> folds it, else through the executor.
  /// </summary>
  private bool _matches(
      ICollectiveInMemoryExecutor executor, int apply, IEvent collectiveEvent, Func<object> build, object model, Guid streamId) {
    if (executor is not ICompilingCollectiveInMemoryExecutor compiling
        || _specs is null || !_eventIds.TryGetValue(collectiveEvent, out var eventId)) {
      return executor.Matches(build(), model, streamId);
    }
    return _specs.GetOrAdd(apply, eventId.Value, () => compiling.Compile(build()), out _).InCohort(model, streamId);
  }
}
