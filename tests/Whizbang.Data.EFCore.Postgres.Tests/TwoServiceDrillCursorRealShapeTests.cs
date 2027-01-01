// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2966 on the REAL shape a census of two consumers found, across two services (<see cref="TwoServiceHarness"/>), scaled
/// down: an audit drills one set of mismatched types, its stream walk stops at the page budget and keeps its cursor; the
/// next audit drills the OTHER set of types over the same window and resumed from that cursor, walked to the end, and
/// recorded nothing, although every stream of the second set the consumer lacks sorts before the cursor. The cursor is now
/// kept per type, so the second set's walk starts from the window's first stream and records them.
/// </summary>
/// <remarks>
/// The second set's streams the consumer lacks are single-event streams it never received, as in the census; they are
/// written first, so their ids sort before every stream of the first set. It holds the second set's last streams, so the
/// set is mismatched, not absent. The page budget is the first page only (scaled from 8 pages of
/// 500), and each audit compares one set of types, as the rotation of <see cref="StreamIntegrityOptions.MaxDrillDownTypesPerAudit"/>
/// least recently drilled types handed it.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1174_EachTypesWalkResumesWhereItsOwnStopped.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceDrillCursorRealShapeTests : EFCoreTestBase {
  private const string FIRST_SET = "TwoService.Contracts.LocationAppliedToJob, TwoService.Contracts";
  private const string SECOND_SET = "TwoService.Contracts.OrgStructureAppliedToJob, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int PAGE = 5;
  private const int FIRST_SET_STREAMS = 12;
  private const int SECOND_SET_MISSING = 4;
  private const int SECOND_SET_HELD = 3;
  private const string FILLER = "TwoService.Contracts.Unrelated, TwoService.Contracts";
  private const int EPOCH_WIDTH = 40;

  [Test]
  public async Task AWalkOfAnotherTypeSet_RecordsTheStreamsItLacks_ThatSortBeforeWhereTheFirstSetsWalkStoppedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [FIRST_SET, SECOND_SET],
      configure: o => {
        o.MaxDigestsPerManifest = PAGE;
        o.MaxManifestPagesPerAudit = 0;
        o.MaxDrillDownTypesPerAudit = 1;
      });
    var emits = new List<TwoServiceEmit>();
    for (var s = 0; s < SECOND_SET_MISSING; s++) {
      emits.Add(new TwoServiceEmit((Guid)TrackedGuid.New(), SECOND_SET, 0, null, PAYLOAD));
    }
    var firstSetStreams = new List<Guid>();
    for (var s = 0; s < FIRST_SET_STREAMS; s++) {
      var stream = (Guid)TrackedGuid.New();
      firstSetStreams.Add(stream);
      emits.Add(new TwoServiceEmit(stream, FIRST_SET, 0, null, PAYLOAD));
      emits.Add(new TwoServiceEmit(stream, FIRST_SET, 0, null, PAYLOAD));
    }
    // Streams of the second set the consumer does hold, written last: their ids sort after the first set's.
    for (var s = 0; s < SECOND_SET_HELD; s++) {
      emits.Add(new TwoServiceEmit((Guid)TrackedGuid.New(), SECOND_SET, 0, null, PAYLOAD));
    }
    // Events of an unrelated type after them, so the origin's head passes the first epoch and seals it: inside a sealed
    // epoch the audit cannot narrow the window, so the drill-down's walk is the only way to find the missing streams.
    for (var s = 0; s < EPOCH_WIDTH; s++) {
      emits.Add(new TwoServiceEmit((Guid)TrackedGuid.New(), FILLER, 0, null, PAYLOAD));
    }
    await TwoServiceHarness.ExecuteAsync(h.Origin, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{EPOCH_WIDTH}', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    var ids = await h.EmitAsync([.. emits]);
    // The consumer holds one event of each first-set stream, the second set's last streams, and none of its first ones.
    var firstSetIds = Enumerable.Range(0, FIRST_SET_STREAMS).Select(s => ids[SECOND_SET_MISSING + (2 * s)]);
    await h.DeliverAsync([.. firstSetIds, .. ids.Skip(SECOND_SET_MISSING + (2 * FIRST_SET_STREAMS)).Take(SECOND_SET_HELD)]);
    await h.CheckpointAsync();
    await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT close_digest_epochs(NOW() + INTERVAL '1 hour', 0, 100)");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin,
        "SELECT COUNT(*) FROM wh_digest_epoch_frontiers WHERE origin_service_id = '00000000-0000-0000-0000-000000000000' AND closed_through_epoch >= 0"))
      .IsEqualTo(1L).Because("precondition: the origin sealed the epoch the two sets' streams sit in");
    var secondBeforeFirst = await TwoServiceHarness.CountAsync(h.Origin, """
      SELECT COUNT(*) FROM wh_event_store b
      WHERE b.event_type LIKE 'TwoService.Contracts.OrgStructure%'
        AND b.stream_id < (SELECT a.stream_id FROM wh_event_store a WHERE a.event_type LIKE 'TwoService.Contracts.Location%'
                           ORDER BY a.stream_id LIMIT 1)
      """);
    await Assert.That(secondBeforeFirst).IsEqualTo((long)SECOND_SET_MISSING)
      .Because("precondition: every stream of the second set sorts before the first set's streams, so before any cursor its walk keeps");

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, FIRST_SET);    // drills the first set; its walk stops after one page
    // The cursor is kept per window before the fix and per type after it; either table says the walk stopped.
    var kept = await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_drill_cursors");
    if (await TwoServiceHarness.CountAsync(h.Consumer,
          "SELECT COUNT(*) FROM pg_class WHERE relname = 'wh_integrity_drill_type_cursors' AND relkind = 'r'") > 0) {
      kept += await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_drill_type_cursors");
    }
    await Assert.That(kept).IsGreaterThan(0L).Because("precondition: the first set's walk stopped at the page budget and kept its cursor");
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SECOND_SET);   // drills the second set over the same window

    var recorded = await TwoServiceHarness.CountAsync(h.Consumer, """
      SELECT COUNT(*) FROM wh_integrity_ledger
      WHERE is_deficit AND stream_id <> '00000000-0000-0000-0000-000000000000' AND event_type LIKE 'TwoService.Contracts.OrgStructure%'
      """);
    await Assert.That(recorded).IsEqualTo((long)SECOND_SET_MISSING)
      .Because("the second set's walk compares its streams from the window's first stream, not after where the first set's stopped");
  }
}
