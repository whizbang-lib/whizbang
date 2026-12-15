// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The catch-up at a record's return (#3028 addendum A.7): the applies that passed the record while it was away, decided
/// at the point it came back, in apply order, at most <c>MaxCatchUpAppliesPerRewind</c> per rewind.
/// </summary>
public sealed partial class CollectiveReplayApplier {
  /// <summary>
  /// The catch-ups this replay folds: for each absence of the row that returned at an event the replay passes (or at the
  /// start's own event), its pending applies right after that event, each to be decided there. An absence with nothing
  /// pending is closed; one with more than the cap pending keeps its cursor flagged, and the next rewind takes the rest.
  /// </summary>
  private async Task<List<PlacedFold>> _catchUpsAsync(
      Type modelType, IReadOnlyList<MessageEnvelope<IEvent>> streamEvents, CollectiveReplayStart start, CollectiveStampRead stamping,
      List<MessageEnvelope<IEvent>> read, CancellationToken cancellationToken) {
    var placed = new List<PlacedFold>();
    if (_pending is null || start.PerspectiveName is not { } perspective) {
      return placed;
    }
    foreach (var (absenceId, returnEventId) in stamping.Returns) {
      var cut = returnEventId == start.AfterEventId ? -1 : _indexOf(streamEvents, returnEventId);
      if (cut is not int at) {
        continue;
      }
      var pending = await _pending(absenceId, _maxCatchUp + 1, cancellationToken).ConfigureAwait(false);
      if (pending.Count == 0) {
        await _closeAbsence!(absenceId, start.RowId.GetValueOrDefault(), perspective, cancellationToken).ConfigureAwait(false);
        continue;
      }
      var taken = pending.Take(_maxCatchUp).ToList();
      var done = pending.Count <= _maxCatchUp;
      var collectives = await _referencedCollectivesAsync(
        modelType, [.. taken.Select(static p => (p.CollectiveId, p.Tenant))], read, start, cancellationToken).ConfigureAwait(false);
      for (var i = 0; i < taken.Count; i++) {
        var apply = taken[i];
        placed.Add(new PlacedFold(at, _asRedecided(
          collectives[apply.CollectiveId], apply.EntryKey, apply.ApplyId, _anchorAt(at, streamEvents, start), wasReached: false,
          apply.Coverage, (absenceId, done && i == taken.Count - 1))));
      }
    }
    return placed;
  }
}
