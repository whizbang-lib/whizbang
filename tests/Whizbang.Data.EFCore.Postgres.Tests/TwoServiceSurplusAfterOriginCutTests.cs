// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census finding SUR1 (and SUR2, its archive twin), across two services (<see cref="TwoServiceHarness"/>): the consumer
/// holds a stream's whole history, legitimately, and the origin later cut a prefix of it. The origin's cut is one of the
/// shapes the census found: a truncate whose carried per-stream detail has rolled off (the resting period passed), a
/// truncate made before cuts carried anything, or an archive. The origin's windowed per-stream answer folds only the rows it
/// still holds, so the consumer looks long (a surplus). The drain repairs deficits only, so a surplus is never resolved and
/// its window never seals: the seal is held forever by history both sides agree on.
/// </summary>
/// <remarks>
/// <para>
/// Passes only when, after audit and drain cycles that change nothing on either side, the consumer's seal passes the
/// stream's last position and no surplus row is left open. The positive control is a second, uncut stream the same audit
/// proves in the same window, so the seal not moving is the cut stream's doing.
/// </para>
/// <para>
/// On develop only the truncate made before cuts carried (its bucket and epochs hold only the survivors) holds the seal
/// (at 1, with a surplus row of -50). The shapes whose carried detail rolled off, the truncate and the archive, pass:
/// the bucket and the epochs keep the comparable digest, so the type-level window matches and the seal advances, also
/// when a loss beside the cut makes the audit drill down to the streams. They stay here as the evidence that the census
/// cause for those shapes (the per-stream windowed fold of live rows) does not hold the seal on its own.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/460_CutsCarryTheirDigest.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceSurplusAfterOriginCutTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.PermissionsMaterialized, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 60;
  private const int CUT_THROUGH = 50;

  /// <summary>How the origin cut the stream's prefix.</summary>
  public enum OriginCut {
    /// <summary>A truncate whose per-stream carried detail rolled off after its resting period (the census example).</summary>
    TruncateDetailRolledOff,
    /// <summary>A truncate made before cuts carried their digest: the bucket and the epochs hold only the survivors.</summary>
    TruncateBeforeCutsCarried,
    /// <summary>An archive of the prefix, its carried detail rolled off.</summary>
    ArchiveDetailRolledOff,
    /// <summary>As <see cref="TruncateDetailRolledOff"/>, with a genuine loss of another stream of the type in the same
    /// window, so the type-level window does not match and the audit drills down to the streams (as on the census, where
    /// the type's window held other divergences).</summary>
    TruncateDetailRolledOffBesideALoss,
  }

  [Test]
  [Arguments(OriginCut.TruncateDetailRolledOff)]
  [Arguments(OriginCut.TruncateBeforeCutsCarried)]
  [Arguments(OriginCut.ArchiveDetailRolledOff)]
  [Arguments(OriginCut.TruncateDetailRolledOffBesideALoss)]
  public async Task AStreamTheOriginCutButTheConsumerHoldsWhole_DoesNotHoldTheSealForeverAsync(OriginCut cut) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    var control = await h.EmitAsync(new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD));
    var lost = cut == OriginCut.TruncateDetailRolledOffBesideALoss
      ? await h.EmitAsync(new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD))
      : [];
    await h.DeliverAsync([.. ids, .. control]);
    await _cutOnTheOriginAsync(h, stream, cut == OriginCut.TruncateDetailRolledOffBesideALoss ? OriginCut.TruncateDetailRolledOff : cut);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo((long)(EVENTS - CUT_THROUGH)).Because("precondition: the origin holds only the stream's suffix");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo((long)EVENTS).Because("precondition: the consumer holds the whole stream, as it legitimately may");
    await h.CheckpointAsync();
    var last = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", (Guid[])[.. ids, .. control, .. lost]));

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    foreach (var id in lost) {
      await Assert.That(await h.ConsumerHoldsAsync(id)).IsTrue().Because("positive control: the genuine loss beside the cut was repaired");
    }
    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because($"both sides agree on every event the origin still holds, and the consumer's extra history is the cut's, not a loss; ledger: {ledger}");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream))).IsEqualTo(0L)
      .Because($"a surplus the origin's own cut explains is resolved, not left open; ledger: {ledger}");
  }

  private static async Task _cutOnTheOriginAsync(TwoServiceHarness h, Guid stream, OriginCut cut, bool announces = true) {
    // An origin closes digest epochs as it runs, so the removed part is recorded beside sealed epochs, as on a real origin.
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
    var through = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT version FROM wh_event_store WHERE stream_id = @s ORDER BY version OFFSET @n LIMIT 1", ("s", stream), ("n", CUT_THROUGH - 1));
    if (cut == OriginCut.ArchiveDetailRolledOff) {
      await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_archive_stream(@s, @v, 'test://archive')", ("s", stream), ("v", through));
    } else {
      await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_truncate_stream_prefix(@s, @v)", ("s", stream), ("v", through));
    }
    // The resting period passed: the per-stream carried detail rolls off, the bucket keeps its comparable digest.
    await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT wh_roll_off_carried_detail(INTERVAL '0 seconds', 1000)");
    if (cut == OriginCut.TruncateBeforeCutsCarried) {
      // Before cuts carried (460), a truncate subtracted what it removed from the stream's bucket and refolded the epochs it
      // sat in: the origin's store describes only the survivors, as the live fold does.
      await TwoServiceHarness.ExecuteAsync(h.Origin, """
        DELETE FROM wh_digest_epoch_removed;
        DELETE FROM wh_stream_digests WHERE stream_id = @s;
        SELECT _wh_fold_stream_digests(
          array_agg(COALESCE(e.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
          array_agg(COALESCE(e.scope ->> 't', '')), array_agg(e.event_type), array_agg(e.stream_id), array_agg(e.event_id), 'fold', NOW())
        FROM wh_event_store e WHERE e.stream_id = @s;
        DELETE FROM wh_digest_epochs;
        -- With the epochs, their frontiers: the closure below then refolds every epoch from the survivors, as the cut's
        -- refold left them. Kept, the frontiers marked the deleted epochs closed, and the origin's window answer left out
        -- its own survivors, which no consumer (one holding only the survivors either) could ever match.
        DELETE FROM wh_digest_epoch_frontiers;
        UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
        SELECT close_digest_epochs(NOW(), 0, 1000);
        """, ("s", stream));
      if (announces) {
        // The upgrade's one-time record of the cuts that carried nothing (1033) runs on an origin that already holds this
        // history; here the history is made after the migrations ran, so the record runs after it.
        await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_integrity_record_uncarried_cuts()");
      }
    }
  }

  [Test]
  public async Task AGapAboveACutTheOriginCouldNotCarry_IsStillFoundAndRepairedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    var lostAboveTheFloor = ids[CUT_THROUGH + 5];
    await h.DeliverAsync([.. ids.Where(id => id != lostAboveTheFloor)]);
    await _cutOnTheOriginAsync(h, stream, OriginCut.TruncateBeforeCutsCarried);
    await Assert.That(await h.ConsumerHoldsAsync(lostAboveTheFloor)).IsFalse().Because("precondition: one event above the cut never arrived");
    await h.CheckpointAsync();
    var last = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.ConsumerHoldsAsync(lostAboveTheFloor)).IsTrue()
      .Because($"the floor leaves out only what this service holds at or below the cut; an event above it missing here is a gap; ledger: {ledger}");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last).Because($"once repaired, both sides hold the same above the cut; ledger: {ledger}");
  }

  [Test]
  public async Task AnOriginThatAnnouncesNoCut_LeavesTheSurplusVisible_AndTheSealHeldAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync(ids);
    // An origin on a release before 1033 (or one whose record found no floor for the cut) announces nothing.
    await _cutOnTheOriginAsync(h, stream, OriginCut.TruncateBeforeCutsCarried, announces: false);
    await h.CheckpointAsync();
    var first = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MIN(commit_sequence) FROM wh_event_store WHERE stream_id = @s", ("s", stream));

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    await Assert.That(await h.SealAsync()).IsLessThan(first)
      .Because("without the origin's word the consumer's extra history is never counted as matched; the seal holds before the stream");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s AND deficit_events < 0", ("s", stream))).IsEqualTo(1L)
      .Because("the surplus stays recorded, visible to an operator");
  }
}
