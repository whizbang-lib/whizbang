// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using static Whizbang.Data.EFCore.Postgres.Tests.DrainStorePassFixture;
using static Whizbang.Data.EFCore.Postgres.Tests.HolderReleaseFixture;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// What the claim's store pass guarantees today (#1256, migration 202), locked before the pass gets a home on the drain
/// side (#2958, round 6 D5): the claim stores every event it leased, in the same call, after its ledger pass, so the
/// event is in the event store before the drain can fetch it, and its perspective work is queued to the claimer: in
/// legacy mode through the ledger row the claim just wrote, in map mode because the claimer owns the partition.
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1016_TheClaimPollKeepsThePlansOfItsProbes.sql</code-under-test>
[Category("Shard5")]
public class DrainStorePassCharacterizationSqlTests : EFCoreTestBase {
  [Test]
  public async Task ClaimWork_InLegacyMode_StoresTheEventsItLeased_AndQueuesTheirPerspectiveWorkToTheClaimerAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    await HeartbeatAsync(conn, A);
    var received = Received((Guid)TrackedGuid.New());
    await StoreAsync(dbContext, conn, received);

    await ClaimAsync(conn, A);

    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
    await Assert.That(await PerspectiveHolderAsync(conn, received.MessageId)).IsEqualTo(A)
      .Because("the claim wrote the stream's ledger row before its store pass, which routes the work to the ledger's owner");
    await Assert.That(await ScalarAsync<bool>(conn, "SELECT chain_emitted_at IS NOT NULL FROM wh_inbox_state WHERE message_id = @m",
      ("m", received.MessageId))).IsTrue();
  }

  [Test]
  public async Task ClaimWork_InMapMode_StoresTheEventsItLeased_AndQueuesTheirPerspectiveWorkToTheOwnerAsync() {
    await using var dbContext = CreateDbContext();
    await using var conn = await OpenAsync(ConnectionString);
    _ = await MapModeAsync(conn);
    var received = Received((Guid)TrackedGuid.New());
    await StoreAsync(dbContext, conn, received);

    await ClaimAsync(conn, A);

    await Assert.That(await StoredCountAsync(conn, received.MessageId)).IsEqualTo(1L);
    await Assert.That(await PerspectiveHolderAsync(conn, received.MessageId)).IsEqualTo(A);
  }
}
