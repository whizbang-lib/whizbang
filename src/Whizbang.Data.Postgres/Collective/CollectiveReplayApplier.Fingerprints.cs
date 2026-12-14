// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// The comparison of each stamped apply a replay folds with what today's code and defaults resolve (#3028 addendum A.5):
/// once per apply per process, reported and never acted on. The recorded decisions stand; only a recapture re-decides.
/// </summary>
public sealed partial class CollectiveReplayApplier {
  private const string KIND_OPTIONS = "options";
  private const string KIND_PREDICATE = "predicate";
  private const string KIND_SETTERS = "setters";

  /// <summary>
  /// Compares each apply among <paramref name="folds"/> this process has not compared yet: its recorded options fingerprint
  /// with the one its handler and today's defaults resolve, and its recorded predicate and <c>SET</c> fingerprints with the
  /// ones the driver renders today. A difference is counted in <c>whizbang.collective.apply.fingerprint_mismatch</c> and
  /// logged once: options at Information, a predicate at Warning, setters at Warning with the model reported rebuild advised.
  /// A comparison that cannot be made (the handler is gone, the driver renders nothing) reports nothing; one that throws is
  /// logged and the replay goes on, since the comparison is a report and never a reason to fail a replay.
  /// </summary>
  private async Task _compareFingerprintsAsync(Type modelType, List<StampedFold> folds, CancellationToken cancellationToken) {
    if (_fingerprintChecks is null) {
      return;
    }
    foreach (var fold in folds) {
      var stamp = fold.Stamp;
      if (!_fingerprintChecks.TryBegin(stamp.ApplyId)) {
        continue;
      }
      var entry = _entries.FirstOrDefault(e => e.ModelType == modelType && string.Equals(e.EntryKey, stamp.EntryKey, StringComparison.Ordinal));
      if (entry is null) {
        continue;
      }
      try {
        _reportMismatches(modelType, stamp, await _mismatchesAsync(entry, stamp.Fingerprints, (ICollectiveEvent)fold.Collective.Payload,
          cancellationToken).ConfigureAwait(false));
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        LogFingerprintCompareFailed(_logger, ex, stamp.ApplyId, stamp.EntryKey!);
      }
    }
  }

  /// <summary>The kinds whose recorded fingerprint differs from today's, for one apply.</summary>
  private async Task<List<string>> _mismatchesAsync(
      CollectiveApplyEntry entry, CollectiveRecordedFingerprints recorded, ICollectiveEvent collective, CancellationToken cancellationToken) {
    var kinds = new List<string>(3);
    var handler = _services.GetRequiredService(entry.HandlerType);
    var options = (entry.Invoker(handler, collective, NoReplayQuery.Instance) as ICollectiveSpecSetters)?.UntypedOptions;
    if (recorded.Options is { } optionsFingerprint
        && !optionsFingerprint.AsSpan().SequenceEqual(_defaults.Resolve(entry, options).Fingerprint())) {
      kinds.Add(KIND_OPTIONS);
    }
    if (recorded.Predicate is null && recorded.Setters is null) {
      return kinds;
    }
    var dispatcher = _services.GetService<ICollectiveDispatcher>();
    var session = _services.GetService<ICollectiveSessionAccessor>()?.GetSession(_services);
    if (dispatcher is null || session is null
        || await dispatcher.FingerprintAsync(entry, collective, session, cancellationToken).ConfigureAwait(false) is not { } today) {
      return kinds;
    }
    if (recorded.Predicate is { } predicate && !predicate.AsSpan().SequenceEqual(today.Predicate)) {
      kinds.Add(KIND_PREDICATE);
    }
    if (recorded.Setters is { } setters && !setters.AsSpan().SequenceEqual(today.Setters)) {
      kinds.Add(KIND_SETTERS);
    }
    return kinds;
  }

  /// <summary>Counts and logs each mismatch of one apply, at the level its kind carries.</summary>
  private void _reportMismatches(Type modelType, CollectiveStampFold stamp, List<string> kinds) {
    var model = TypeNameFormatter.FormatClrTypeName(modelType);
    foreach (var kind in kinds) {
      _metrics?.CollectiveFingerprintMismatches.Add(1,
        new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("model", model));
      switch (kind) {
        case KIND_OPTIONS:
          LogOptionsMismatch(_logger, stamp.ApplyId, stamp.EntryKey!, stamp.CollectiveId);
          break;
        case KIND_PREDICATE:
          LogPredicateMismatch(_logger, stamp.ApplyId, stamp.EntryKey!, stamp.CollectiveId);
          break;
        default:
          LogSettersMismatch(_logger, stamp.ApplyId, stamp.EntryKey!, stamp.CollectiveId, model);
          break;
      }
    }
  }

  [LoggerMessage(EventId = 4, Level = LogLevel.Information,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) recorded options that today's defaults no longer resolve; replay keeps the recorded options. A recapture re-decides it (#3028 addendum A.5)")]
  static partial void LogOptionsMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId);

  [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) ran a predicate the handler no longer renders; its recorded decisions stand, and a history change re-decides with today's predicate. A recapture re-decides it (#3028 addendum A.5)")]
  static partial void LogPredicateMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId);

  [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
    Message = "Collective apply {ApplyId} ({EntryKey}, collective {CollectiveId}) ran setters the handler no longer renders; a replay folds today's setters at the recorded anchors, so a rebuilt row can differ from its live row. Rebuild advised for {ModelName} (#3028 addendum A.5)")]
  static partial void LogSettersMismatch(ILogger logger, long applyId, string entryKey, Guid? collectiveId, string modelName);

  [LoggerMessage(EventId = 7, Level = LogLevel.Warning,
    Message = "Could not compare collective apply {ApplyId} ({EntryKey}) with today's code and defaults; the replay goes on without the comparison (#3028 addendum A.5)")]
  static partial void LogFingerprintCompareFailed(ILogger logger, Exception exception, long applyId, string entryKey);
}
