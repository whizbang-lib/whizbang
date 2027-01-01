// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2930 on the REAL shape a read of live rows found, across two services (<see cref="TwoServiceHarness"/>): per-stream
/// ledger rows whose windows lie wholly below a seal that is ALREADY far above them when the fix ships, so the heal fires at
/// the next advance, not at the advance that first passed the row. Two shapes, as found: three answered rows from before
/// windows kept their parts (window_parts NULL, a deficit of 1, six attempts), and one row given up on as unhealable (its
/// deficit NULL, eight given-up re-arms). Their counts agree on both sides; only the rows are left.
/// </summary>
/// <remarks>
/// Passes only when one audit whose window matches and advances the seal removes all four rows. The control is a row whose
/// window reaches above the advanced position, which must stay.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1031_ASealAdvanceHealsTheStreamRowsBelowIt.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServicePerStreamRowBelowSealRealShapeTests : EFCoreTestBase {
  private const string ROW_TYPE = "TwoService.Contracts.ToolCatalogRepublishRequested, TwoService.Contracts";
  private const string BUSY_TYPE = "TwoService.Contracts.TemplateFieldsReordered, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const long SEAL = 15;   // scaled: the seal stood far above every row before the release shipped
  private const string TENANT = "tenant-e5";
  private static readonly DateTimeOffset _now = new(2026, 12, 8, 4, 30, 0, TimeSpan.Zero);

  [Test]
  public async Task RowsWhollyBelowASealAlreadyFarAboveThem_AreHealedByTheNextAdvance_AndARowAboveItStaysAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [ROW_TYPE, BUSY_TYPE],
      configure: o => o.MaxAuditWindowSequences = 10);
    var busy = await h.EmitAsync([.. Enumerable.Range(0, 25).Select(_ => new TwoServiceEmit((Guid)TrackedGuid.New(), BUSY_TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync(busy);
    await h.CheckpointAsync();
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store");
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @s, @at)",
      ("o", h.OriginId), ("s", SEAL), ("at", _now));
    Guid[] answered = [(Guid)TrackedGuid.New(), (Guid)TrackedGuid.New(), (Guid)TrackedGuid.New()];
    foreach (var stream in answered) {
      // Answered weeks ago, from before windows kept their parts: window [3, 9), deficit 1, six attempts.
      await _rowAsync(h, stream, 3, 9, deficit: 1, attempts: 6, unhealable: false, rearms: 0);
    }
    var givenUp = (Guid)TrackedGuid.New();
    await _rowAsync(h, givenUp, 0, 12, deficit: null, attempts: 1, unhealable: true, rearms: 8);
    var above = (Guid)TrackedGuid.New();
    await _rowAsync(h, above, 14, head + 100, deficit: 1, attempts: 1, unhealable: false, rearms: 0);
    await Assert.That(await _rowsAsync(h)).IsEqualTo(5L).Because("precondition: the four real rows and the control are open");

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, ROW_TYPE, BUSY_TYPE);

    await Assert.That(await h.SealAsync()).IsGreaterThan(SEAL).Because("precondition: the audit's window matched and advanced the seal");
    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _rowsAsync(h)).IsEqualTo(1L)
      .Because($"every row whose window lies below the advanced seal is a closed gap, answered or given up on; ledger: {ledger}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", above))).IsEqualTo(1L)
      .Because("control: a row whose window reaches above the advanced position is not proven by it");
  }

  private static Task<long> _rowsAsync(TwoServiceHarness h) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o", ("o", h.OriginId));

  private static Task _rowAsync(TwoServiceHarness h, Guid stream, long from, long until, long? deficit, int attempts, bool unhealable,
      int rearms) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events,
        answered_at, rechecked_at, unhealable_at, given_up_rearms)
      VALUES (@o, @t, normalize_event_type(@type), @s, 11, 12, 21, 22,
        @now - INTERVAL '31 days', @attempts, @now, @now - INTERVAL '32 days', @from, @until, true, @deficit,
        @now - INTERVAL '30 days', @now - INTERVAL '1 hour', CASE WHEN @unhealable THEN @now - INTERVAL '16 hours' END, @rearms)
      """, ("o", h.OriginId), ("t", TENANT), ("type", ROW_TYPE), ("s", stream), ("now", _now), ("attempts", attempts),
      ("from", from), ("until", until), ("deficit", (object?)deficit ?? DBNull.Value), ("unhealable", unhealable), ("rearms", rearms));
}
