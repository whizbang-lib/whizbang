// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the inbox store's ring does in map mode today, locked before the store resolves each partition's owner once for
/// both the row and the ring (#2958, round 6 C7): a stream with no pending row rings the owner of its partition, once
/// per call however many messages the stream receives, and never the other owners.
/// </summary>
/// <docs>fundamentals/work-coordinator/partition-assignment#ownership-by-map</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/994_AnInboxStorePinsItsStreamsAfterItsMessages.sql</code-under-test>
[Category("Shard5")]
public class IntakeOwnerCharacterizationSqlTests : EFCoreTestBase {
  [Test]
  public async Task Store_InMapMode_RingsThePartitionsOwnerOnce_AndNoOtherAsync() {
    await using var conn = await OpenAsync(ConnectionString);
    _ = await SplitMapModeAsync(conn);
    var odd = await StreamOnAsync(conn, odd: true);
    await ClearDoorbellsAsync(conn);

    _ = await StoreAsync(conn, odd);

    await Assert.That(await QueuedDoorbellsAsync(conn, B)).IsEquivalentTo(["inbox"]);
    await Assert.That(await QueuedDoorbellsAsync(conn, A)).IsEmpty();
  }
}
