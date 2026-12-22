// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// #3256: repair rewinds yield to live work. A repair rewind is one a writer flagged on a stream that holds no new event for
/// the perspective (the received-stream re-sequence's, a position fill's, a carried flag's): nothing live waits on it. Its
/// replay can be long, and it holds the consumer loop that runs it, so the instance runs at most
/// <see cref="PerspectiveRewindOptions.MaxConcurrentRepairRewinds"/> at a time and leaves the next one's rows pending for a
/// later claim. A rewind live work waits on is never a repair: it runs at once, at the priority of that work.
/// </summary>
/// <docs>fundamentals/perspectives/rewind#repair-rewinds-yield-to-live-work</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveWorkerDeepPathDrainTests.RepairRewindBudget.cs</tests>
public partial class PerspectiveWorker {
  /// <summary>
  /// Whether a drain pair's rewind is a repair: a writer flagged it, and every event the pair holds sits at or below the
  /// cursor's commit sequence, so none is new to the perspective. An inversion a live event found, a pair with an event
  /// past the cursor, and a pair whose position cannot be told (no cursor sequence, an unstamped event) are live work.
  /// </summary>
  private static bool _isRepairRewind(DrainPair pair) =>
    IsRepairRewind(pair.RewindFlagged, pair.LastProcessedCommitSequence,
      pair.FilteredEvents.Select(e => pair.BatchContext.RawByEventId[e.MessageId.Value].Select(raw => raw.CommitSequence).FirstOrDefault()));

  /// <summary>
  /// #3256: the one rule for a repair rewind: flagged by a writer, and every event the pair holds at or below the cursor's
  /// commit sequence.
  /// </summary>
  /// <param name="flagged">The cursor is flagged RewindRequired by a writer.</param>
  /// <param name="cursorCommitSequence">The cursor's commit sequence, or null when it has none.</param>
  /// <param name="eventCommitSequences">The commit sequence of each event the pair holds; null for one not stamped.</param>
  /// <returns>True for a repair rewind.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/PerspectiveWorkerRepairRewindTests.cs</tests>
  internal static bool IsRepairRewind(bool flagged, long? cursorCommitSequence, IEnumerable<long?> eventCommitSequences) =>
    flagged && cursorCommitSequence is long cursor && eventCommitSequences.All(sequence => sequence is long at && at <= cursor);

  /// <summary>Takes a repair rewind slot without waiting; true with no bound configured.</summary>
  private bool _tryTakeRepairRewindSlot() => _repairRewindSlots?.Wait(0, CancellationToken.None) ?? true;

  /// <summary>Gives back a slot <see cref="_tryTakeRepairRewindSlot"/> took.</summary>
  private void _releaseRepairRewindSlot() => _repairRewindSlots?.Release();

  /// <summary>Counts and logs a repair rewind left pending for a later claim.</summary>
  private void _deferRepairRewind(Guid streamId, string perspectiveName, Guid trigger) {
    _metrics?.RepairRewindsDeferred.Add(1, new KeyValuePair<string, object?>(METRIC_TAG_PERSPECTIVE_NAME, perspectiveName));
    LogRepairRewindDeferred(_logger, perspectiveName, streamId, trigger, _rewindOptions.MaxConcurrentRepairRewinds);
  }

  /// <summary>The completion of a repair rewind left pending: nothing replayed, the cursor left where it is.</summary>
  private static PerspectiveCursorCompletion _repairRewindDeferred(Guid streamId, string perspectiveName) => new() {
    StreamId = streamId,
    PerspectiveName = perspectiveName,
    LastEventId = Guid.Empty,
    Status = PerspectiveProcessingStatus.None,
    RowChanged = false,
  };

  [LoggerMessage(Level = LogLevel.Debug,
    Message = "Repair rewind of {PerspectiveName} stream {StreamId} (trigger {TriggerEventId}) left for a later claim: "
      + "{MaxConcurrentRepairRewinds} repair rewind(s) already run on this instance "
      + "(Whizbang:Perspectives:Rewind:MaxConcurrentRepairRewinds), and live work comes first (#3256)")]
  private static partial void LogRepairRewindDeferred(ILogger logger, string perspectiveName, Guid streamId, Guid triggerEventId,
    int maxConcurrentRepairRewinds);
}
