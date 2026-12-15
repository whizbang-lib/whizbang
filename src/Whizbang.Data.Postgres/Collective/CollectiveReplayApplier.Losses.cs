// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The collectives applied before stamping whose payload is gone (#3031, the owner's option b): the replay does not fail.
/// Each is recorded once on its apply, alerted once and counted by the replay that records it, and reported to a caller
/// that collects losses, as a rebuild does.
/// </summary>
public sealed partial class CollectiveReplayApplier {
  // The losses found per tenant and model, so a replay scope asks once (a rebuild folds every row through one applier).
  private readonly Dictionary<(string? Tenant, Type Model), List<CollectiveLoss>> _lossesFound = [];

  /// <summary>
  /// Finds the collectives of <paramref name="modelType"/>'s handlers in <paramref name="tenant"/> that the replay could not
  /// read (<paramref name="read"/> is every one it read), records each new one with its one alert and count, and reports
  /// them all to this flow's collection.
  /// </summary>
  private async Task _recordLossesAsync(Type modelType, string? tenant, HashSet<Guid> read, CancellationToken cancellationToken) {
    if (_losses is null) {
      return;
    }
    if (!_lossesFound.TryGetValue((tenant, modelType), out var found)) {
      var keys = _entries.Where(e => e.ModelType == modelType).Select(static e => e.EntryKey).Distinct(StringComparer.Ordinal).ToList();
      var rows = await _losses(new CollectiveLossQuery(keys, _collectiveStreamTypes, tenant, [.. read]), cancellationToken)
        .ConfigureAwait(false);
      var model = TypeNameFormatter.FormatClrTypeName(modelType);
      found = [];
      foreach (var row in rows) {
        found.Add(new CollectiveLoss(row.ApplyId, row.CollectiveId, row.EntryKey, row.Tenant, model));
        if (row.RecordedNow) {
          LogCollectiveLost(_logger, row.CollectiveId, row.ApplyId, row.EntryKey, row.Tenant, model);
          _metrics?.CollectivesLost.Add(1);
        }
      }
      _lossesFound[(tenant, modelType)] = found;
    }
    foreach (var loss in found) {
      CollectiveReplayLosses.Record(loss);
    }
  }

  /// <summary>
  /// The collectives among <paramref name="applyIds"/>' whose stream an operator purged anyway (#3028 D8, the owner's
  /// decision 2): each is reported to this flow's collection as a lost legacy collective is, and alerted and counted by
  /// the one replay that reports it first. Returns their collective ids; none when no source is registered.
  /// </summary>
  private async Task<HashSet<Guid>> _forcedLossesAsync(Type modelType, List<long> applyIds, CancellationToken cancellationToken) {
    if (_forcedLosses is null) {
      return [];
    }
    var rows = await _forcedLosses(applyIds, cancellationToken).ConfigureAwait(false);
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    var lost = new HashSet<Guid>();
    foreach (var row in rows) {
      lost.Add(row.CollectiveId);
      CollectiveReplayLosses.Record(new CollectiveLoss(row.ApplyId, row.CollectiveId, row.EntryKey, row.Tenant, model));
      if (row.RecordedNow) {
        LogForcedCollectiveLost(_logger, row.CollectiveId, row.ApplyId, row.EntryKey, row.Tenant, model);
        _metrics?.CollectivesLost.Add(1);
      }
    }
    return lost;
  }

  [LoggerMessage(EventId = 4, Level = LogLevel.Error,
    Message = "Collective {CollectiveId} (apply {ApplyId}, handler {EntryKey}) of tenant {TenantId} can no longer be read: an operator purged its stream with ForceCollectiveLoss, and its loss report names it. Replays of {ModelName} leave it out, so the rows it reached, rebuilt or rewound, lack it (#3028 D8). This is its one alert")]
  static partial void LogForcedCollectiveLost(ILogger logger, Guid collectiveId, long applyId, string entryKey, string? tenantId, string modelName);

  [LoggerMessage(EventId = 2, Level = LogLevel.Error,
    Message = "Collective {CollectiveId} (apply {ApplyId}, handler {EntryKey}) of tenant {TenantId} was applied before stamping and can no longer be read: its stream was archived and the archive deleted, or purged. Replays of {ModelName} leave it out, so rows rebuilt or rewound lack it (#3031). The loss is recorded on the apply; this is its one alert")]
  static partial void LogCollectiveLost(ILogger logger, Guid collectiveId, long applyId, string entryKey, string? tenantId, string modelName);
}
