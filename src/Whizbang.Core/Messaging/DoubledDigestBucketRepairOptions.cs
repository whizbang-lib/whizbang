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
  /// A stream with no bucket whose carried detail rolled off costs one index probe. At least 1.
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
}
