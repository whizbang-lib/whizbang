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
      var (collectives, missing) = await _referencedCollectivesAsync(
        [.. taken.Select(static p => (p.CollectiveId, p.Tenant))], read, modelType, cancellationToken).ConfigureAwait(false);
      // #3028 D8: a collective that cannot be read fails the replay naming it, unless an operator forced it away; the
      // pending read leaves those out (payload_lost_at), and one forced away since is left out here, as every replay does.
      await _leaveOutForcedLossesAsync(modelType, start, missing, [.. taken.Select(static p => (p.CollectiveId, p.ApplyId))], cancellationToken)
        .ConfigureAwait(false);
      var reachable = taken.Where(p => collectives.ContainsKey(p.CollectiveId)).ToList();
      for (var i = 0; i < reachable.Count; i++) {
        var apply = reachable[i];
        placed.Add(new PlacedFold(at, _asRedecided(
          new RedecidedApply(collectives[apply.CollectiveId], apply.EntryKey, apply.ApplyId, WasReached: false,
            CollectiveCoverageBits.SoftDeletedRows(apply.Coverage)),
          _anchorAt(at, streamEvents, start), (absenceId, done && i == reachable.Count - 1)), apply.ApplyId));
      }
    }
    return placed;
  }

  /// <summary>
  /// Puts the catch-ups among the folds at their return points (#3028 A.7): every apply decided at a return point folds
  /// there in apply order, so a catch-up that a cap left for the next rewind continues after the ones an earlier rewind
  /// stamped there, and the record reads the same however many rewinds caught it up (H44).
  /// </summary>
  private static List<PlacedFold> _withCatchUps(List<PlacedFold> placed, List<PlacedFold> catchUps) {
    var returnPoints = catchUps.Select(static c => c.After).ToHashSet();
    return [
      .. placed.Where(f => !returnPoints.Contains(f.After)),
      .. placed.Where(f => returnPoints.Contains(f.After)).Concat(catchUps).OrderBy(static f => f.ApplyId),
    ];
  }
}
