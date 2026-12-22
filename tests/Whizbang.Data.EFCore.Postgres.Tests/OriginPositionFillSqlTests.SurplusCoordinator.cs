// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>#3266: the EF Core coordinator records a sealed epoch's surplus buckets through <c>wh_origin_surplus_record</c>.</summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
public partial class OriginPositionFillSqlTests {
  [Test]
  public async Task Coordinator_RecordsEachSurplusBucket_AndReadsItsOutcomeAsync() {
    await using var conn = await _openAsync();
    var origin = await _surplusOriginAsync(conn);
    _ = await _seedAsync(conn, origin, 21, minutesAgo: 60);
    _ = await _seedAsync(conn, origin, 24, minutesAgo: 60);
    _ = await _seedAsync(conn, origin, 25, minutesAgo: 60, type: OTHER_TYPE);
    await using var ctx = CreateDbContext();
    var coordinator = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

    var outcomes = await coordinator.IntegrityRecordSurplusAsync(origin, 20, 30,
      [new SurplusBucket(null, TYPE, 1, 2), new SurplusBucket("", OTHER_TYPE, 0, 1)], maxEventsPerBucket: 100);

    await Assert.That(outcomes).IsEquivalentTo([new SurplusAskOutcome("", TYPE, "asked", 2), new SurplusAskOutcome("", OTHER_TYPE, "asked", 1)])
      .Because("each bucket's events in the epoch are recorded, a tenantless bucket under the empty tenant");
    await Assert.That((await _checksAsync(conn, origin)).Count).IsEqualTo(3);
  }
}
