// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2927 on the REAL shape a read of live rows found, across two services (<see cref="TwoServiceHarness"/>), scaled by ten
/// thousand: the origin cut a stream's prefix AFTER cuts carried their digest (migration 460), so the stream's bucket keeps
/// the whole stream (carried_at set; the per-stream detail rolled off on most streams, kept on some), the epochs it closed
/// before the cut keep the cut events' digests, and the removed rows and the epoch frontier are kept. The consumer holds the
/// whole stream live, numbered its own way (an audit event of its own beside each received one, so its versions run about
/// twice the origin's) and without the origin's stream version. Its seal is 1, off the origin's epoch grid (width 10; on the
/// live rows, a seal of 16 against a width of 100,000).
/// </summary>
/// <remarks>
/// <para>
/// A window starting at the seal starts mid-epoch, and the origin folds that partial epoch from its live rows, where the cut
/// events no longer exist, while the consumer still holds them: the type window diverges, the drill-down reads the cut
/// stream as a surplus, and the seal never passes it. The same audit from a seal on the grid (0) is the positive control.
/// </para>
/// <para>
/// The other tests cover what a fix must also keep: a whole-history surplus row an earlier release recorded is healed by the
/// re-check once the bucket's detail rolled off (the bucket alone still says what was cut), a real gap beside the cut is
/// still found and repaired, and an origin's announced floor for a cut made before 460 is applied by the origin's positions,
/// not by stream versions the consumer numbers differently.
/// </para>
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/460_CutsCarryTheirDigest.sql</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceCutHistoryRealShapeTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.PermissionsMaterialized, TwoService.Contracts";
  private const string OWN_TYPE = "Consumer.Contracts.EventAudited, Consumer.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int EVENTS = 92;        // scaled from 925
  private const int CUT_THROUGH = 87;   // scaled from 875
  private const int EPOCH_WIDTH = 10;   // scaled from 100,000
  private const int WINDOW = 50;        // scaled from 500,000

  /// <summary>Whether the origin's per-stream carried detail rolled off (80 of 133 real streams) or is kept (53).</summary>
  public enum Detail {
    /// <summary>The resting period passed: the bucket keeps its comparable digest, the detail is gone.</summary>
    RolledOff,
    /// <summary>Still inside the resting period.</summary>
    Kept,
  }

  [Test]
  [Arguments(1L, Detail.RolledOff)]   // the real shape: a seal off the grid
  [Arguments(1L, Detail.Kept)]
  [Arguments(0L, Detail.RolledOff)]   // positive control: the same audit from a seal on the grid
  public async Task AStreamCutAfterCutsCarried_AuditedFromTheConsumersSeal_DoesNotHoldItAsync(long seal, Detail detail) {
    await using var h = await _harnessAsync();
    var (stream, ids) = await _cutStreamAsync(h, detail);
    await _sealAsync(h, seal);
    await h.CheckpointAsync();
    var last = await _lastAsync(h, ids);

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because($"both sides hold every event that should exist; the cut is the origin's, not a loss; ledger: {ledger}");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(0L)
      .Because($"no surplus is recorded for history the origin's own cut carried; ledger: {ledger}");
  }

  [Test]
  [Arguments(Detail.RolledOff)]   // the real shape: 80 of the 133 streams
  [Arguments(Detail.Kept)]        // positive control: the recompute adds the carried detail
  public async Task AWholeHistorySurplusRowAnEarlierAuditRecorded_IsHealedByTheRecheckAsync(Detail detail) {
    await using var h = await _harnessAsync();
    var (stream, _) = await _cutStreamAsync(h, detail);
    await _sealAsync(h, 1);
    await h.CheckpointAsync();
    // The row exactly as the live rows hold it: whole history (no window), a surplus, the origin's digest the live fold of the
    // survivors and the local one the consumer's stored bucket.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
        last_reported_at, repair_attempts, last_touched, first_seen_at, window_from, window_until, is_deficit, deficit_events)
      SELECT d.origin_service_id, d.scope_tenant, d.event_type, d.stream_id, @olo, @ohi, d.digest_lo, d.digest_hi,
        NOW() - INTERVAL '1 hour', 0, NOW(), NOW() - INTERVAL '10 days', NULL, NULL, false, @deficit
      FROM wh_stream_digests d WHERE d.stream_id = @s AND d.origin_service_id = @o
      """, ("s", stream), ("o", h.OriginId), ("olo", await _survivorsFoldAsync(h, stream, 0)), ("ohi", await _survivorsFoldAsync(h, stream, 1)),
      ("deficit", (long)(EVENTS - CUT_THROUGH - EVENTS)));
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(1L).Because("precondition: the surplus row is open");

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(0L)
      .Because($"the origin's bucket still says what its cut removed, so its whole-history answer matches the consumer's; ledger: {ledger}");
  }

  [Test]
  public async Task ARealGapBesideTheCut_IsStillFoundAndRepaired_FromASealOffTheGridAsync() {
    await using var h = await _harnessAsync();
    var (_, ids) = await _cutStreamAsync(h, Detail.RolledOff, lostVersion: CUT_THROUGH + 3);
    var lost = ids[CUT_THROUGH + 2];
    await _sealAsync(h, 1);
    await h.CheckpointAsync();
    var last = await _lastAsync(h, ids);
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsFalse().Because("precondition: one event above the cut never arrived");

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because($"a real gap is still a gap; ledger: {ledger}");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last).Because($"once repaired, every window matches; ledger: {ledger}");
  }

  /// <summary>
  /// The cut 1033 announces (made before cuts carried: the bucket and the epochs describe only the survivors), held by a
  /// consumer that numbers the stream its own way and holds no origin stream version, as the live consumers do. The floor
  /// is a stream version of the ORIGIN's; reading it against the consumer's own versions leaves out the wrong events.
  /// </summary>
  [Test]
  public async Task AnAnnouncedCutFloor_IsAppliedByTheOriginsPositions_NotTheConsumersVersionsAsync() {
    await using var h = await _harnessAsync();
    var (stream, ids) = await _cutStreamAsync(h, Detail.RolledOff, beforeCutsCarried: true);
    await h.CheckpointAsync();
    var last = await _lastAsync(h, ids);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT MAX(version) FROM wh_event_store WHERE stream_id = @s", ("s", stream))).IsEqualTo((long)(2 * EVENTS))
      .Because("precondition: the consumer numbers the stream twice as far as the origin");

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunConsumerDrainAsync();
    }

    var ledger = await TwoServiceHarness.DescribeTableAsync(h.Consumer, "wh_integrity_ledger");
    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because($"the consumer leaves out exactly the events the origin cut, found by the origin's positions; ledger: {ledger}");
    await Assert.That(await _rowsAsync(h, stream)).IsEqualTo(0L).Because($"no surplus is left; ledger: {ledger}");
  }

  // ===== the real shape =====

  private Task<TwoServiceHarness> _harnessAsync() =>
    TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE], repairDrainEnabled: true,
      configure: o => o.MaxAuditWindowSequences = WINDOW);

  /// <summary>
  /// The origin emits the stream (and a one-event control stream); the consumer receives each event without the origin's
  /// stream version and appends an audit event of its own after it. The origin closes its epochs, THEN archives the prefix
  /// (carried, epochs, removed rows and frontier kept), or, <paramref name="beforeCutsCarried"/>, truncates it as a release
  /// before 460 did and records the floor (1033). <paramref name="lostVersion"/> names an origin version never delivered.
  /// </summary>
  private static async Task<(Guid Stream, Guid[] Ids)> _cutStreamAsync(TwoServiceHarness h, Detail detail, int? lostVersion = null,
      bool beforeCutsCarried = false) {
    await TwoServiceHarness.ExecuteAsync(h.Origin, $"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '{EPOCH_WIDTH}', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      """);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS).Select(_ => new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD))]);
    var control = await h.EmitAsync(new TwoServiceEmit((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD));
    for (var i = 0; i < ids.Length; i++) {
      if (lostVersion != i + 1) {
        await h.DeliverAsync([ids[i]]);
      }
      _ = await h.EmitOnConsumerAsync(new TwoServiceEmit(stream, OWN_TYPE, 0, null, PAYLOAD));
    }
    await h.DeliverAsync(control);
    await TwoServiceHarness.ExecuteAsync(h.Origin, """
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
    if (beforeCutsCarried) {
      await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_truncate_stream_prefix(@s, @v)", ("s", stream), ("v", (long)CUT_THROUGH));
      // Before 460 a truncate subtracted what it removed from the bucket and refolded the epochs it sat in.
      await TwoServiceHarness.ExecuteAsync(h.Origin, """
        DELETE FROM wh_digest_epoch_removed;
        DELETE FROM wh_stream_digests WHERE stream_id = @s;
        SELECT _wh_fold_stream_digests(
          array_agg(COALESCE(e.origin_service_id, '00000000-0000-0000-0000-000000000000'::uuid)),
          array_agg(COALESCE(e.scope ->> 't', '')), array_agg(e.event_type), array_agg(e.stream_id), array_agg(e.event_id), 'fold', NOW())
        FROM wh_event_store e WHERE e.stream_id = @s;
        DELETE FROM wh_digest_epochs;
        DELETE FROM wh_digest_epoch_frontiers;
        UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
        SELECT close_digest_epochs(NOW(), 0, 1000);
        SELECT * FROM wh_integrity_record_uncarried_cuts();
        """, ("s", stream));
    } else {
      await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT * FROM wh_archive_stream(@s, @v, 'test://archive')",
        ("s", stream), ("v", (long)CUT_THROUGH));
    }
    if (detail == Detail.RolledOff) {
      await TwoServiceHarness.ExecuteAsync(h.Origin, "SELECT wh_roll_off_carried_detail(INTERVAL '0 seconds', 1000)");
    }
    await Assert.That(await TwoServiceHarness.CountAsync(h.Origin, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo((long)(EVENTS - CUT_THROUGH)).Because("precondition: the origin holds only the stream's suffix");
    return (stream, ids);
  }

  private static Task _sealAsync(TwoServiceHarness h, long seal) =>
    TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_seals (origin_service_id, sealed_through, updated_at) VALUES (@o, @s, NOW())
      ON CONFLICT (origin_service_id) DO UPDATE SET sealed_through = EXCLUDED.sealed_through
      """, ("o", h.OriginId), ("s", seal));

  private static Task<long> _lastAsync(TwoServiceHarness h, Guid[] ids) =>
    TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));

  private static Task<long> _rowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));

  // The origin's live fold of the stream's survivors, one digest lane.
  private static Task<long> _survivorsFoldAsync(TwoServiceHarness h, Guid stream, int lane) =>
    TwoServiceHarness.CountAsync(h.Origin,
      $"SELECT COALESCE(bit_xor(_wh_digest_lane(event_id, {lane})), 0) FROM wh_event_store WHERE stream_id = @s", ("s", stream));
}
