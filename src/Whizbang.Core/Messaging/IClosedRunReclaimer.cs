// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Reclaims the progress of a run whose books are closed, only once its bookkeeping proves it: the run's retained closed
/// claim exists and was taken at least the grace ago, measured on the database clock, checked inside the statement that
/// removes the progress.
/// </summary>
/// <remarks>
/// <para>
/// Each call is one statement in a transaction of its own (<c>wh_reclaim_closed_saga_run</c>). It locks the closed claim's
/// row first, so the claim cannot be released or pruned before the removal commits, and changes nothing when the claim
/// does not qualify. Otherwise it purges the run's item streams (or, for <see cref="ClosedRunDisposition.Archive"/>, seals
/// them) and truncates the run stream's prefix up to its closing event (archiving it for <see cref="ClosedRunDisposition.Archive"/>),
/// under every guard the purge and the prefix truncate already apply.
/// </para>
/// <para>
/// The caller says when to try, never whether: a call made early, twice or for a run that is not closed changes nothing
/// and says why. A repeated call after a successful one removes nothing more.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperClosedRunReclaimTests.cs</tests>
public interface IClosedRunReclaimer {
  /// <summary>Reclaims one batch of a closed run's progress, if its bookkeeping allows it now.</summary>
  /// <param name="request">The run's closed claim, the grace, and the streams of this batch.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the call did, or why it did nothing.</returns>
  Task<ClosedRunReclaimResult> ReclaimAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken = default);
}

/// <summary>What happens to a closed run's progress once its grace has passed.</summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
public enum ClosedRunDisposition {
  /// <summary>The item streams are purged whole and the run stream's prefix before its closing event is truncated.</summary>
  Delete = 0,

  /// <summary>
  /// The item streams are sealed (the scheduled stream disposition archives them after its own grace) and the run
  /// stream's prefix before its closing event is moved to the archive.
  /// </summary>
  Archive = 1,
}

/// <summary>One batch of a closed run's reclaim.</summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs</tests>
public sealed record ClosedRunReclaimRequest {
  /// <summary>The run's retained closed claim: the bookkeeping that decides.</summary>
  public required string ClosedClaimKey { get; init; }

  /// <summary>How long the claim must have been held before anything is removed.</summary>
  public required TimeSpan Grace { get; init; }

  /// <summary>
  /// The run's own stream, whose prefix before its closing event is truncated; <see langword="null"/> in a batch that
  /// carries only item streams.
  /// </summary>
  public Guid? RunStreamId { get; init; }

  /// <summary>
  /// The closing event's type in its stored form (<c>TypeNameFormatter.Format</c>), which marks the point the run stream
  /// is truncated to. Required with <see cref="RunStreamId"/>.
  /// </summary>
  public string? ClosingEventType { get; init; }

  /// <summary>The run's item streams in this batch. The empty stream id and the run stream are ignored.</summary>
  public IReadOnlyList<Guid> ItemStreamIds { get; init; } = [];

  /// <summary>Delete or archive.</summary>
  public ClosedRunDisposition Disposition { get; init; } = ClosedRunDisposition.Delete;

  /// <summary>The batch's position in the run's reclaim, recorded with the purge audit.</summary>
  public int BatchIndex { get; init; }
}

/// <summary>Why a reclaim call removed what it did, or nothing.</summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
public enum ClosedRunReclaimStatus {
  /// <summary>The batch was reclaimed (or had already been).</summary>
  Reclaimed = 0,

  /// <summary>
  /// The bookkeeping does not prove the run closed for the grace. <see cref="ClosedRunReclaimResult.EligibleAt"/> says
  /// when it will, or is <see langword="null"/> when the run has no closed claim at all.
  /// </summary>
  NotEligible = 1,

  /// <summary><c>debug_mode</c> is on, which keeps every event for forensics. Nothing was removed.</summary>
  DebugSkipped = 2,

  /// <summary>A perspective still has unprocessed work on an event in the range. Nothing was removed.</summary>
  Blocked = 3,

  /// <summary>An active destruction hold covers an event in the range. Nothing was removed.</summary>
  Held = 4,

  /// <summary>A cursor in the range belongs to a perspective that still owes the closing event. Nothing was removed.</summary>
  CursorBehind = 5,

  /// <summary>The range reaches history this service has not sealed yet. Nothing was removed.</summary>
  AwaitingSeal = 6,

  /// <summary>The run stream holds no closing event to keep, so its prefix cannot be truncated. Nothing was removed.</summary>
  NoClosingEvent = 7,

  /// <summary>A status this build does not know, from a newer database function. Nothing is assumed removed.</summary>
  Unrecognized = 8,

  /// <summary>
  /// A stream of the batch waits for the replay of appends it was restored for (#2802). Nothing was removed; the reclaim
  /// goes ahead once they have landed.
  /// </summary>
  AwaitingReplay = 9,
}

/// <summary>What one reclaim call did.</summary>
/// <param name="Status">What happened.</param>
/// <param name="EligibleAt">
/// When the run's bookkeeping allows a reclaim, on the database clock: the closed claim's time plus the grace. Null when
/// the run has no closed claim.
/// </param>
/// <param name="ItemStreams">How many item streams this call purged or sealed.</param>
/// <param name="EventsTruncated">How many events of the run stream this call truncated.</param>
/// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Sagas/ClosedRunReclaimTests.cs</tests>
public sealed record ClosedRunReclaimResult(
  ClosedRunReclaimStatus Status,
  DateTimeOffset? EligibleAt,
  long ItemStreams,
  long EventsTruncated) {

  /// <summary>
  /// Whether a guard of the removal itself refused, so a later try can succeed: debug mode, unprocessed work, a hold, a
  /// cursor that still owes, the seal, a stream waiting for its replay, or a status this build does not know.
  /// </summary>
  public bool IsDeferred => Status is ClosedRunReclaimStatus.DebugSkipped or ClosedRunReclaimStatus.Blocked
    or ClosedRunReclaimStatus.Held or ClosedRunReclaimStatus.CursorBehind or ClosedRunReclaimStatus.AwaitingSeal
    or ClosedRunReclaimStatus.AwaitingReplay or ClosedRunReclaimStatus.Unrecognized;
}
