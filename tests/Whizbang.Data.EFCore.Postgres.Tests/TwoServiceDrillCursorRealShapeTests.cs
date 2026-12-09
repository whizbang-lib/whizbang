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
/// The second set's streams are single-event streams the consumer never received, as in the census; they are written first,
/// so their ids sort before every stream of the first set. The page budget is the first page only (scaled from 8 pages of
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
    var ids = await h.EmitAsync([.. emits]);
    // The consumer holds one event of each first-set stream, and none of the second set's.
    await h.DeliverAsync([.. Enumerable.Range(0, FIRST_SET_STREAMS).Select(s => ids[SECOND_SET_MISSING + (2 * s)])]);
    await h.CheckpointAsync();
    var secondBeforeFirst = await TwoServiceHarness.CountAsync(h.Origin, """
      SELECT COUNT(*) FROM wh_event_store b
      WHERE b.event_type LIKE 'TwoService.Contracts.OrgStructure%'
        AND b.stream_id < (SELECT a.stream_id FROM wh_event_store a WHERE a.event_type LIKE 'TwoService.Contracts.Location%'
                           ORDER BY a.stream_id LIMIT 1)
      """);
    await Assert.That(secondBeforeFirst).IsEqualTo((long)SECOND_SET_MISSING)
      .Because("precondition: every stream of the second set sorts before the first set's streams, so before any cursor its walk keeps");

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, FIRST_SET);    // drills the first set; its walk stops after one page
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, SECOND_SET);   // drills the second set over the same window

    var recorded = await TwoServiceHarness.CountAsync(h.Consumer, """
      SELECT COUNT(*) FROM wh_integrity_ledger
      WHERE is_deficit AND stream_id <> '00000000-0000-0000-0000-000000000000' AND event_type LIKE 'TwoService.Contracts.OrgStructure%'
      """);
    await Assert.That(recorded).IsEqualTo((long)SECOND_SET_MISSING)
      .Because("the second set's walk compares its streams from the window's first stream, not after where the first set's stopped");
  }
}
