// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Observability;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Where a replay of one row starts, for the collectives it folds (#1956): a rewind, or a rebuild that starts from a
/// stream's newest snapshot, or where a row took a fan-out key (#2621). A replay from a snapshot that records its
/// collectives' mark (#1963) folds the collectives stamped past that mark, plus every unstamped one; a replay from a
/// snapshot written before the mark existed folds the collectives committed after the snapshot's event. A replay from the
/// stream's start names no event and folds every collective, as a full rebuild does.
/// </summary>
/// <remarks>
/// "Committed after the start" is decided by commit sequences alone (#3154), the order a replay folds in. The stamper
/// numbers an event after every event it numbered before (migration 197), so an unstamped collective follows every start,
/// and a stamped collective precedes a start whose event is not stamped yet. When neither is stamped their order is not
/// decided yet, and the collective folds, as an unstamped one past a snapshot's mark always has. An id is never
/// compared: a derived id keeps its cause's timestamp (#2274), so it sorts before events it commits after. The rule is
/// <see cref="FollowsStart(bool, long?, long?)"/>, and <c>wh_collective_follows_start</c> is the same rule in SQL, held
/// to it by a property test.
/// </remarks>
/// <param name="TenantId">The tenant whose collectives fold into the row; null for a row whose events carry no tenant.</param>
/// <param name="AfterEventId">The event the replay starts after (the snapshot's), or null for a replay from the stream's start.</param>
/// <param name="AfterCommitSequence">That event's commit sequence, or null while it is not stamped.</param>
/// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AReplayFromTheStart_FollowsEveryCollectiveAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStart_ComparesCommitSequences_WhenBothCarryOneAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStart_IsFollowedByEveryUnstampedCollective_WhateverItsIdAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AnUnstampedStart_IsFollowedByNoStampedCollective_WhateverItsIdAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AnUnstampedStart_IsFollowedByAnUnstampedCollective_WhateverItsIdAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStartNamingOnlyACommitSequence_IsPlacedByItAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFollowsStartAgreementTests.cs:FollowsStart_InCSharpAndInSql_AgreeOnEveryCaseAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStart_RefusesANullCollectiveAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStart_FromASnapshotThatRecordsItsCollectives_FollowsTheStampedCollectivesAboveTheMark_OnlyAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveReplayRunnerTests.cs:AStart_FromASnapshotThatRecordsItsCollectives_FollowsAnUnstampedCollective_WhateverItsIdAsync</tests>
public sealed record CollectiveReplayStart(string? TenantId, Guid? AfterEventId = null, long? AfterCommitSequence = null) {
  /// <summary>
  /// The commit sequence through which every collective of the row was complete (applied in full) when the snapshot the
  /// replay starts from was taken (#1963), or null for a snapshot that records none (one taken before the mark existed),
  /// which keeps the snapshot-event rule. A collective in flight when the snapshot was taken counts as after the mark,
  /// whatever its position against the snapshot's event, so the replay folds it.
  /// </summary>
  /// <docs>fundamentals/perspectives/snapshots#collectives</docs>
  public long? CollectivesThroughSequence { get; init; }

  /// <summary>
  /// The row the replay folds (#3028): the record whose stamps it reads. Null for a caller that names no row, whose replay
  /// folds no stamp and keeps the rule before stamping for every collective.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
  public Guid? RowId { get; init; }

  /// <summary>
  /// The highest stamp the snapshot the replay starts from holds (#3028 I5): the replay folds the row's stamps above it.
  /// Zero for a replay from the stream's start, and null for a snapshot that records no stamp mark (one an earlier release
  /// wrote), from which the replay folds the stamps anchored at the snapshot's event or at an event it folds.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#stamped-applies-on-replay</docs>
  public long? StampMark { get; init; }

  /// <summary>
  /// The perspective the replay rebuilds the row of (#3028 I3): its cursor says where the row's history changed, so a
  /// rewind decides again the collectives whose cut is at or after that point. Null reads no change point, and the replay
  /// folds the row's stamps as they are.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
  public string? PerspectiveName { get; init; }

  /// <summary>
  /// Whether the start names a position: a snapshot's collectives mark, an event, or a commit sequence. A start that names
  /// none is the stream's start, which every collective follows.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
  public bool NamesAStart => AfterEventId is not null || StartSequence is not null;

  /// <summary>
  /// The commit sequence the start sits at: the snapshot's <see cref="CollectivesThroughSequence"/> when it records one
  /// (a collective in flight when the snapshot was taken counts as after it, whatever its position against the snapshot's
  /// event), else the start event's <see cref="AfterCommitSequence"/>; null for a start whose event is not stamped yet.
  /// </summary>
  /// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
  public long? StartSequence => CollectivesThroughSequence ?? AfterCommitSequence;

  /// <summary>
  /// Whether <paramref name="collective"/> was committed after the replay's start, so the replay folds it
  /// (<see cref="FollowsStart(bool, long?, long?)"/> at this start).
  /// </summary>
  /// <param name="collective">A collective the replay may fold.</param>
  /// <returns>True when the replay folds it.</returns>
  public bool Follows(MessageEnvelope<IEvent> collective) {
    ArgumentNullException.ThrowIfNull(collective);
    return FollowsCommitSequence(collective.LocalCommitSequence);
  }

  /// <summary>
  /// <see cref="Follows(MessageEnvelope{IEvent})"/> for a collective known only by its local commit sequence, as the
  /// positions read gives it: a replay reads back only the collective streams that hold one that follows (#2936).
  /// </summary>
  /// <param name="localCommitSequence">The collective's local commit sequence; null while unstamped.</param>
  /// <returns>True when the replay folds it.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveReplayReadsAfterStartTests.cs:AReplayStartingAfterNineOfTenCollectives_ReadsOnlyTheOneAfterItAsync</tests>
  public bool FollowsCommitSequence(long? localCommitSequence) => FollowsStart(NamesAStart, StartSequence, localCommitSequence);

  /// <summary>
  /// The one rule for "committed after a start" (#3154), by commit sequences alone: every event follows a start that names
  /// no position; an unstamped event follows every start (the stamper numbers it after every event it numbered before);
  /// a stamped event follows a stamped start when its sequence is higher, and never follows a start that is not stamped
  /// yet (it was numbered first). <c>wh_collective_follows_start</c> is the same rule in SQL.
  /// </summary>
  /// <param name="startNamed">Whether the start names a position (<see cref="NamesAStart"/>).</param>
  /// <param name="startSequence">The start's commit sequence (<see cref="StartSequence"/>); null while unstamped.</param>
  /// <param name="commitSequence">The event's commit sequence; null while unstamped.</param>
  /// <returns>True when the event follows the start.</returns>
  /// <docs>fundamentals/messaging/collective-events#collective-replay-from-a-start</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFollowsStartAgreementTests.cs:FollowsStart_InCSharpAndInSql_AgreeOnEveryCaseAsync</tests>
  public static bool FollowsStart(bool startNamed, long? startSequence, long? commitSequence) =>
    !startNamed || commitSequence is not long stamped || (startSequence is long start && stamped > start);
}
