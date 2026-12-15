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
    // #3028 addendum A.6, D5: the applies a recapture or the legacy settling pass decides again on this row, under their
    // targets, wherever their cut is.
    var coverage = _redecisionTargets(modelType, stamping);
    var historyChanged = stamping.HistoryChangedAt is Guid;
    if (!historyChanged && coverage.Count == 0) {
      return ordered.ConvertAll(static f => new PlacedFold(f.After, _asStampedFold(f), f.Stamp.ApplyId));
    }
    // #3028 A.7: an apply a request decides again that passed the record while it was away is decided at the record's
    // return, under the target's treatment of where it was; the record's absence rows say where those episodes were.
    var targets = new DecisionTargets(coverage, coverage.Count > 0 && _episodes is not null
      ? await _episodes(TypeNameFormatter.FormatClrTypeName(modelType), start.RowId.GetValueOrDefault(), cancellationToken).ConfigureAwait(false)
      : []);
    int? from = stamping.HistoryChangedAt is Guid changedAt ? _indexOf(streamEvents, changedAt) : null;
    var placed = ordered.ConvertAll(fold => _placeStamp(fold, streamEvents, start, targets, historyChanged ? from ?? -1 : null));
    if (historyChanged) {
      placed.AddRange(await _markerDecisionsAsync(
        modelType, streamEvents, start, new MarkerRead(from ?? 0, null, targets, Legacy: false), read, cancellationToken).ConfigureAwait(false));
    }
    var decided = placed.Select(static p => p.Envelope.Payload).OfType<RedecidedCollectiveEvent>().Select(static r => r.ApplyId)
      .Concat(ordered.Select(static f => f.Stamp.ApplyId)).ToHashSet();
    var remaining = coverage.Keys.Where(id => !decided.Contains(id)).ToList();
    if (remaining.Count > 0) {
      placed.AddRange(await _markerDecisionsAsync(
        modelType, streamEvents, start, new MarkerRead(0, remaining, targets, _isLegacy(modelType)), read, cancellationToken)
        .ConfigureAwait(false));
    }
    _recordRedecisions(modelType, start, placed.Count(static p => p.Envelope.Payload is RedecidedCollectiveEvent));
    return placed;
  }

  /// <summary>
  /// Where one stamp folds: as recorded, or decided again at its cut. It is decided again when a recapture or the legacy
  /// settling pass targets its apply, or when the history changed at or before its cut (<paramref name="changedFrom"/>, the
  /// index of the first event the change touched, -1 when the replay does not fold that event; null when nothing changed),
  /// or when the replay no longer folds its anchor after a change.
  /// </summary>
  private static PlacedFold _placeStamp(
      StampedFold fold, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start,
      DecisionTargets targets, int? changedFrom) {
    var stamp = fold.Stamp;
    var targeted = targets.Coverage.TryGetValue(stamp.ApplyId, out var target);
    if (!targeted && _keepsRecorded(fold, streamEvents, start, changedFrom)) {
      return new PlacedFold(fold.After, _asStampedFold(fold), stamp.ApplyId);
    }
    var coverage = targeted ? target : stamp.Coverage;
    var (after, leftOut) = targets.Place(fold.After, fold.Collective.MessageId.Value, fold.Collective.LocalCommitSequence, coverage, streamEvents, start);
    return new PlacedFold(after, _asRedecided(
      new RedecidedApply(fold.Collective, stamp.EntryKey!, stamp.ApplyId, WasReached: true, CollectiveCoverageBits.SoftDeletedRows(coverage)) {
        LeftOut = leftOut,
      }, _anchorAt(after, streamEvents, start)),
      stamp.ApplyId);
  }

  // Whether a stamp no request targets folds as recorded: nothing changed, or the change is after its cut and its anchor is
  // still folded.
  private static bool _keepsRecorded(
      StampedFold fold, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, int? changedFrom) {
    if (changedFrom is not int from) {
      return true;
    }
    var anchorGone = fold.Stamp.AnchorEventId is not Guid anchor
      || (anchor != start.AfterEventId && _indexOf(streamEvents, anchor) is null);
    return from >= 0 && fold.After < from && !anchorGone;
  }

  /// <summary>
  /// One apply decided again: the collective, the handler, the apply, its recorded decision and its treatment, and whether
  /// the record was away under a treatment that leaves it out (<see cref="RedecidedCollectiveEvent.LeftOut"/>).
  /// </summary>
  private readonly record struct RedecidedApply(
    MessageEnvelope<IEvent> Collective, string EntryKey, long ApplyId, bool WasReached, SoftDeletedRowTreatment SoftDeletedRows) {
    public bool LeftOut { get; init; }
  }

  /// <summary>
  /// What a request asks a replay to decide again (#3028 addendum A.6, A.7): each apply's coverage, and the record's episodes
  /// away from its table that ended in a return.
  /// </summary>
  private sealed record DecisionTargets(IReadOnlyDictionary<long, short> Coverage, IReadOnlyList<CollectiveAbsenceEpisode> Episodes) {
    /// <summary>
    /// Where a targeted apply is decided: an apply that passed the record while it was archived, dropped or evicted is
    /// decided at the record's return under <paramref name="coverage"/>'s treatment of that state, or left out (not reached)
    /// under Skip; any other at <paramref name="cut"/>. A return the replay does not fold keeps the cut.
    /// </summary>
    public (int After, bool LeftOut) Place(
        int cut, Guid collectiveId, long? commitSequence, short coverage, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents,
        CollectiveReplayStart start) =>
      CollectiveAbsenceEpisode.Place(Episodes, cut, collectiveId, commitSequence, coverage, id => _cutAt(id, streamEvents, start));
  }

  /// <summary>
  /// The applies a recapture or the legacy settling pass decides again on the row being replayed (#3028 addendum A.6, D5),
  /// each with the coverage its decision is made under: those an open recapture whose delta has passed the row names (read
  /// with the row's stamps), and those this flow's request names.
  /// </summary>
  private static Dictionary<long, short> _redecisionTargets(Type modelType, CollectiveStampRead stamping) {
    var targets = new Dictionary<long, short>(stamping.Recaptured);
    if (CollectiveRedecisionScope.For(TypeNameFormatter.FormatClrTypeName(modelType)) is { } request) {
      foreach (var (applyId, target) in request.Applies) {
        targets[applyId] = target.Coverage;
      }
    }
    return targets;
  }

  // Whether this flow's request for the model names applies recorded before stamping (the legacy settling pass).
  private static bool _isLegacy(Type modelType) =>
    CollectiveRedecisionScope.For(TypeNameFormatter.FormatClrTypeName(modelType)) is { Legacy: true };

  /// <summary>
  /// Which markers <see cref="_markerDecisionsAsync"/> reads: those whose commit-order cut is at or after the stream event at
  /// <paramref name="From"/>, or, when <paramref name="ApplyIds"/> names them, those applies wherever they were committed.
  /// </summary>
  /// <param name="From">The index of the first stream event a history change touched.</param>
  /// <param name="ApplyIds">The applies to read by id, or null.</param>
  /// <param name="Targets">The applies decided again under a target, with its coverage, and the record's episodes away.</param>
  /// <param name="Legacy">Whether the applies named are recorded before stamping, so a stamp one left counts as reached.</param>
  private sealed record MarkerRead(int From, IReadOnlyList<long>? ApplyIds, DecisionTargets Targets, bool Legacy);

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
  /// The row's markers <paramref name="which"/> names, each decided again at its commit-order cut: those whose cut is at or
  /// after the first event a history change touched (#3028 E1b), of which only an apply committed after the earliest commit
  /// sequence from there on can have its cut there, so only those are read; or the applies a request names, by id. Read a
  /// page at a time.
  /// </summary>
  private async Task<List<PlacedFold>> _markerDecisionsAsync(
      Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, MarkerRead which,
      List<MessageEnvelope<IEvent>> read, CancellationToken cancellationToken) {
    var earliest = which.ApplyIds is null ? streamEvents.Skip(which.From).Min(static e => e.LocalCommitSequence) : long.MinValue;
    // A change point is read only for a replay that names its row, so the row is known here.
    if (_markers is null || earliest is not long after) {
      return [];
    }
    var row = start.RowId.GetValueOrDefault();
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var markers = new List<CollectiveMarker>();
    (long, long)? last = null;
    while (true) {
      var page = await _markers(new CollectiveMarkerQuery(model, row, start.TenantId, after, last, _markerPage) { ApplyIds = which.ApplyIds },
          cancellationToken)
        .ConfigureAwait(false);
      markers.AddRange(page);
      if (page.Count < _markerPage) {
        break;
      }
      last = (page[^1].CommitSequence, page[^1].ApplyId);
    }
    // A recaptured apply's stamp that the replay does not fold is held by where the replay starts, so it is not decided
    // again here; a legacy apply's stamp is an earlier settling attempt's, and the decision is made again over it.
    markers.RemoveAll(m => m.Stamped && !which.Legacy);
    if (markers.Count == 0) {
      return [];
    }
    var (collectives, missing) = await _referencedCollectivesAsync(
      [.. markers.Select(m => (m.CollectiveId, start.TenantId))], read, modelType, cancellationToken).ConfigureAwait(false);
    await _leaveOutForcedLossesAsync(modelType, start, missing, [.. markers.Select(static m => (m.CollectiveId, m.ApplyId))], cancellationToken)
      .ConfigureAwait(false);
    return [.. markers.Where(m => collectives.ContainsKey(m.CollectiveId)).Select(m => {
      var cut = _afterCommitted(streamEvents, m.CommitSequence);
      var coverage = which.Targets.Coverage.TryGetValue(m.ApplyId, out var target) ? target : m.Coverage;
      var (after, leftOut) = which.Targets.Place(cut, m.CollectiveId, m.CommitSequence, coverage, streamEvents, start);
      return new PlacedFold(after, _asRedecided(
        new RedecidedApply(collectives[m.CollectiveId], m.EntryKey, m.ApplyId, m.Stamped, CollectiveCoverageBits.SoftDeletedRows(coverage)) {
          LeftOut = leftOut,
        }, _anchorAt(after, streamEvents, start)),
        m.ApplyId);
    })];
  }

  /// <summary>
  /// The replay's cut at <paramref name="eventId"/>: after that stream event, -1 at the start's own event (before every one),
  /// or null when the replay does not fold it.
  /// </summary>
  private static int? _cutAt(Guid eventId, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start) =>
    eventId == start.AfterEventId ? -1 : _indexOf(streamEvents, eventId);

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
  // event there, or the start's event before every one), the soft-deleted treatment it is decided under (its recorded
  // coverage's, or a recapture's target) and, for a catch-up, its absence, under an id of its own, at the collective's
  // commit position. A record soft deleted at the cut is reached only under Apply: the runner sees to that (H43).
  private static MessageEnvelope<IEvent> _asRedecided(
      RedecidedApply apply, (Guid? EventId, long? CommitSequence) anchorAt, (long Id, bool Closes)? absence = null) {
    var (collective, entryKey, applyId, wasReached, softDeletedRows) = apply;
    var (anchor, anchorSequence) = anchorAt;
    return new MessageEnvelope<IEvent> {
      MessageId = global::Whizbang.Core.ValueObjects.MessageId.From(_decisionId(collective.MessageId.Value, applyId)),
      Payload = new RedecidedCollectiveEvent((ICollectiveEvent)collective.Payload, entryKey, applyId, anchor, anchorSequence, wasReached) {
        AbsenceId = absence?.Id,
        ClosesAbsence = absence?.Closes == true,
        CollectiveEventId = collective.MessageId.Value,
        SoftDeletedRows = softDeletedRows,
        LeftOut = apply.LeftOut,
      },
      Hops = [],
      DispatchContext = collective.DispatchContext,
      Flags = collective.Flags,
      LocalCommitSequence = collective.LocalCommitSequence,
      LocalStreamVersion = collective.LocalStreamVersion,
    };
  }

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
    // #3028 A.7: the record was away when the apply passed it, under a treatment that never applies it to the record.
    if (redecided.LeftOut) {
      return currentModel;
    }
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
