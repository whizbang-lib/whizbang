// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// The repair of digest buckets a restore before migration 1255 counted twice
/// (<c>Whizbang:StreamIntegrity:DoubledDigestBucketRepair</c>, #3072). The upgrade starts a walk that marks them; the
/// driver's maintenance step carries the walk on and repairs what it marked, each bounded per cycle, so a large store is
/// repaired over several cycles without an operator step.
/// </summary>
/// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs</tests>
public sealed class DoubledDigestBucketRepairOptions {
  /// <summary>
  /// The most streams one cycle's walk visits (<c>...:DoubledDigestBucketRepair:ScanStreamsPerCycle</c>, default 2000).
  /// Once the framework index step has built the index of rolled-off buckets, the walk visits only the streams holding one
  /// (#3223); until then every stream, and a stream with no bucket whose carried detail rolled off costs one index probe.
  /// At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs:DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync</tests>
  public int ScanStreamsPerCycle { get; set; } = 2000;

  /// <summary>
  /// The most marked buckets one cycle repairs (<c>...:DoubledDigestBucketRepair:MaxRepairsPerCycle</c>, default 100). Each
  /// reads one stream's events under its append lock. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-bucket-an-older-restore-counted-twice</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs:DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync</tests>
  public int MaxRepairsPerCycle { get; set; } = 100;

  /// <summary>
  /// The most (lane, tenant, type) groups the give-back of the events the bucket repair recorded, and the rebuild from the
  /// archive of a group the give-back cannot decide, each take per cycle (<c>...:DoubledDigestBucketRepair:GroupsPerCycle</c>,
  /// default 4, #3074). Each reads a group's buckets and the events of its streams that carried. The walk that checks every
  /// group once is paced by <see cref="RemovedRowCheckRowsPerCycle"/> instead (#3237). At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs:DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync</tests>
  public int GroupsPerCycle { get; set; } = 4;

  /// <summary>
  /// The budget, in rows, of one cycle of the walk that checks every group once for a removed count with no event behind it
  /// (<c>...:DoubledDigestBucketRepair:RemovedRowCheckRowsPerCycle</c>, default 10,000, #3237). The walk visits only the
  /// groups a removed row or a recorded event names, and checks them until their removed rows and recorded events reach the
  /// budget; a cycle always checks at least one group, whole. So a store is walked in a number of cycles set by how much was
  /// removed from it, not by how many groups it has. At least 1.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs:DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkPace.cs:ALargeStore_IsWalkedInPassesSetByTheRowsItChecks_AndEachPassReportsWhatIsLeftAsync</tests>
  public int RemovedRowCheckRowsPerCycle { get; set; } = 10_000;

  /// <summary>
  /// The time one cycle of the walk that checks every group once for a removed count with no event behind it runs for
  /// (<c>...:DoubledDigestBucketRepair:RemovedRowCheckMaxDuration</c>, default 10 seconds, #3312). What a group costs is set
  /// by its buckets and events, not by its removed rows, so a cycle also stops once it has run this long, whatever is left
  /// of <see cref="RemovedRowCheckRowsPerCycle"/>. It is read between groups: a group once started runs to its end or to the
  /// connection's command timeout, each group keeps its own progress, and a cycle always checks at least one. A group that
  /// reaches the command timeout as the first of a cycle is set aside and reported, so it cannot hold the walk; once the
  /// walk is done, the same time bounds the laps that try such groups again. Must be positive.
  /// </summary>
  /// <docs>resilience/stream-integrity#a-removed-count-with-no-event-behind-it</docs>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DoubledDigestBucketRepairOptionsTests.cs:DoubledDigestBucketRepair_WalksTwoThousandStreams_AndRepairsAHundredBucketsPerCycle_ByDefaultAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CutsCarryTheirDigestSqlTests.RemovedRowWalkProgress.cs:APass_StartsNoFurtherGroup_OnceItHasRunForItsTimeBound_AndTheNextGoesOnFromThereAsync</tests>
  public TimeSpan RemovedRowCheckMaxDuration { get; set; } = TimeSpan.FromSeconds(10);
}
