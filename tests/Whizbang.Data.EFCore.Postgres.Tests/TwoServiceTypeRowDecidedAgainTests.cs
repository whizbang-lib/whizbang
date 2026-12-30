// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3223 across two services (<see cref="TwoServiceHarness"/>): a type lane recorded short by one windowed audit, whose
/// repair the ladder then gave up on, is compared again over the same window after the consumer came to hold more than its
/// origin there. The comparison decides the row again: no longer a deficit, its difference recorded, its exhausted ladder
/// cleared, so the seal is not reported pinned by a deficit no repair could close.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1521_ATypeRowItsWindowNoLongerFindsShortIsDecidedAgain.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceTypeRowDecidedAgainTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.ConversationCreated, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task ATypeRowRepairGaveUpOn_ItsWindowNowHoldingMoreHere_IsNoLongerADeficit_AndItsLadderIsClearedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
      configure: o => o.BulkBackfillThresholdEvents = 1);
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 6).Select(_ => new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync([.. ids.Where((_, i) => i != 1)]);
    await h.CheckpointAsync();
    // The first audit finds the type one short and asks for it; the ask is lost, so the row stays a deficit.
    h.Interceptor = hop => Task.FromResult(hop.Direction != TwoServiceWireDirection.ToOrigin);
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
    h.Interceptor = null;
    await Assert.That(await _rowAsync(h)).IsEqualTo("deficit 1")
      .Because($"precondition: the window found the type short; ledger: {await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger")}");
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_integrity_ledger SET repair_attempts = 8, exhausted_at = NOW(), last_repair_at = NOW(), given_up_rearms = 5
      WHERE origin_service_id = @o
      """, ("o", h.OriginId));
    // The missing event arrives, and the origin no longer counts another one this service holds: the window holds more here.
    await h.DeliverAsync([ids[1]]);
    await TwoServiceHarness.ExecuteAsync(h.Origin, "DELETE FROM wh_event_store WHERE event_id = @e", ("e", ids[3]));

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _rowAsync(h)).IsEqualTo("over 1")
      .Because($"the window holds one more here than at the origin: the row records that, and is no deficit; ledger: {ledger}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, """
      SELECT count(*) FROM wh_integrity_ledger
      WHERE origin_service_id = @o AND (exhausted_at IS NOT NULL OR repair_attempts > 0 OR last_repair_at IS NOT NULL)
      """, ("o", h.OriginId))).IsEqualTo(0L)
      .Because($"the ladder of a deficit that is gone no longer pins the seal; ledger: {ledger}");
  }

  private static async Task<string> _rowAsync(TwoServiceHarness h) {
    var deficit = await TwoServiceHarness.CountAsync(h.Consumer, """
      SELECT CASE WHEN is_deficit THEN deficit_events ELSE -1000000 + deficit_events END
      FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @z
      """, ("o", h.OriginId), ("z", Guid.Empty));
    return deficit > -500000 ? $"deficit {deficit}" : $"over {-(deficit + 1000000)}";
  }
}
