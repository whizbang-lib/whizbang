// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2959: one consumer fed by two origins at once (<see cref="ThreeServiceHarness"/>). C consumes from A and from B,
/// each writing its own streams of the same type. Seals, epochs, audits and repair caps are kept per origin, so what
/// happens with one origin never holds back, triggers or uses up anything of the other's: A cuts or archives history C
/// holds whole (#2927's epochs and the rolled-off detail of a cut) while B keeps writing and loses an event on the way.
/// </summary>
/// <docs>resilience/stream-integrity</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/RepairDrainWorker.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ThreeServiceTwoOriginsTests : EFCoreTestBase {
  private const string TYPE = "ThreeService.Contracts.LedgerPosted, ThreeService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private const int A_EVENTS = 60;
  private const int CUT_THROUGH = 50;

  /// <summary>How A removes history C holds.</summary>
  public enum OriginCut {
    /// <summary>A archives the stream's prefix; the carried detail then rolls off.</summary>
    ArchivePrefix,
    /// <summary>A archives the stream whole; the carried detail then rolls off. See
    /// <see cref="AnOriginThatArchivedEveryStreamItHolds_IsSealedPastTheHistoryItAnnouncedAsync"/>.</summary>
    ArchiveWhole,
    /// <summary>A truncates the stream's prefix; the carried detail then rolls off.</summary>
    TruncatePrefix,
  }

  [Test]
  [Arguments(OriginCut.ArchivePrefix)]
  [Arguments(OriginCut.TruncatePrefix)]
  public async Task OneOriginCutsHistoryWhileTheOtherIsBusy_EachSealsAuditsAndRepairsOnItsOwnAsync(OriginCut cut) {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      o => o.RepairDrainEnabled = true);
    var streamA = (Guid)TrackedGuid.New();
    var fromA = await h.WriteAndDeliverAsync(h.A, [h.C], _events(streamA, A_EVENTS));
    var streamB = (Guid)TrackedGuid.New();
    var fromB = await h.WriteAsync(h.B, _events(streamB, 10));
    await h.PublishAsync(h.B, fromB);
    var lost = fromB[4];
    await h.DeliverAsync(h.B, h.C, [.. fromB.Where(id => id != lost)]);
    var aLast = await ThreeServiceHarness.CountAsync(h.A.Store,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", fromA));
    await h.CheckpointAsync(h.A, h.C);
    await _cutOnAAsync(h, streamA, cut);
    var lostAt = await ThreeServiceHarness.CountAsync(h.B.Store, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id",
      ("id", lost));

    for (var cycle = 0; cycle < 4; cycle++) {
      // B is busy: it writes on, and C receives it all, while the cut's history is being audited.
      await h.WriteAndDeliverAsync(h.B, [h.C], _events(streamB, 2));
      await h.CheckpointAsync(h.A, h.C);
      await h.CheckpointAsync(h.B, h.C);
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
      await h.AuditAsync(h.C, h.B, TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunDrainAsync(h.C);
    }

    var ledger = await ThreeServiceHarness.LedgerAsync(h.C);
    await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [lost])).IsEqualTo(ThreeServiceHarness.Expected([lost], h.B.Id.ToString()))
      .Because($"B's loss is found and repaired from B, the cut on A notwithstanding; C's ledger: {ledger}");
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).IsEmpty()
      .Because($"nothing of A's is missing at C: the history A removed is the cut's, not a loss; C's ledger: {ledger}");
    await Assert.That(ThreeServiceHarness.BundlesFrom(h.A)).IsEmpty().Because("so A redelivers nothing");
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.B).SelectMany(r => r.StreamIds ?? []).Distinct())
      .IsEquivalentTo([streamB]).Because("and every repair asked of B names B's stream only");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.B)).IsGreaterThan(lostAt)
      .Because($"once repaired, C's seal for B passes the lost event's position; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThan(aLast)
      .Because($"C's seal for A passes the history both agree on, held by nothing of B's; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store,
      "SELECT COUNT(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", streamA))).IsEqualTo(0L)
      .Because($"the stream A cut leaves no open row at C; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", streamA))).IsEqualTo((long)A_EVENTS).Because("C keeps the whole stream it legitimately holds");
  }

  /// <summary>
  /// A archives the only stream it holds whole, before C's seal reached it, and writes nothing more; B is busy all the
  /// while. A announced its history (its checkpoint stands at the stream's last position) and still holds its digest
  /// (the type's bucket and the closed epochs count all of it), so both sides agree on it and C's seal for A passes it,
  /// as it does when A cut only a prefix.
  /// </summary>
  /// <remarks>
  /// RED on develop (#2959): C's seal for A stays at 0 through every cycle. A answers each windowed ask with "nothing
  /// settled above" (no digests, computed through 0) because it reads its settled head from its live event store first,
  /// which an archive of everything it held has emptied. The answer counts as a full match, so nothing is requested, but
  /// the seal never moves past history A itself announced, for as long as A writes nothing new.
  /// </remarks>
  [Test]
  public async Task AnOriginThatArchivedEveryStreamItHolds_IsSealedPastTheHistoryItAnnouncedAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      o => o.RepairDrainEnabled = true);
    var streamA = (Guid)TrackedGuid.New();
    var fromA = await h.WriteAndDeliverAsync(h.A, [h.C], _events(streamA, A_EVENTS));
    var streamB = (Guid)TrackedGuid.New();
    var aLast = await ThreeServiceHarness.CountAsync(h.A.Store,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", fromA));
    await h.CheckpointAsync(h.A, h.C);
    await _cutOnAAsync(h, streamA, OriginCut.ArchiveWhole);

    for (var cycle = 0; cycle < 4; cycle++) {
      await h.WriteAndDeliverAsync(h.B, [h.C], _events(streamB, 2));
      await h.CheckpointAsync(h.A, h.C);
      await h.CheckpointAsync(h.B, h.C);
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
      await h.AuditAsync(h.C, h.B, TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunDrainAsync(h.C);
    }

    var ledger = await ThreeServiceHarness.LedgerAsync(h.C);
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).IsEmpty()
      .Because($"nothing of A's is missing at C; C's ledger: {ledger}");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.B)).IsGreaterThan(0L)
      .Because("positive control: the same cycles seal B");
    await Assert.That(await ThreeServiceHarness.SealAsync(h.C, h.A)).IsGreaterThan(aLast)
      .Because($"A announced its history through {aLast} and still holds its digest, so C's seal for A passes it; C's ledger: {ledger}");
  }

  /// <summary>
  /// #2961's consequence at the consumer: C's own cut of the stream it holds from A waits for C's seal for A (the cut gate,
  /// on as a turnkey service runs it), so while the seal could not pass A's archived history C could never reclaim its
  /// copy. Once the seal moves past it, C's cut of its copy's prefix goes through.
  /// </summary>
  [Test]
  public async Task AConsumersOwnCutOfAnArchivedOriginsLane_IsReclaimedOnceTheSealMovesPastItAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      o => o.RepairDrainEnabled = true);
    var streamA = (Guid)TrackedGuid.New();
    await h.WriteAndDeliverAsync(h.A, [h.C], _events(streamA, A_EVENTS));
    await h.CheckpointAsync(h.A, h.C);
    await _cutOnAAsync(h, streamA, OriginCut.ArchiveWhole);
    for (var cycle = 0; cycle < 2; cycle++) {
      await h.CheckpointAsync(h.A, h.C);
      await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesWindowed, TYPE);
      await h.RunDrainAsync(h.C);
    }
    // C runs its own lifecycle: its epochs close as it runs, and its cuts wait for the seal.
    await ThreeServiceHarness.ExecuteAsync(h.C.Store, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'true', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);

    await ThreeServiceHarness.ExecuteAsync(h.C.Store, "SELECT * FROM wh_archive_stream(@s, 50, 'test://consumer-archive')", ("s", streamA));

    await Assert.That(await ThreeServiceHarness.CountAsync(h.C.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", streamA))).IsEqualTo((long)(A_EVENTS - CUT_THROUGH))
      .Because($"C's seal for A ({await ThreeServiceHarness.SealAsync(h.C, h.A)}) passes the prefix, so C's cut of it goes through");
  }

  /// <summary>
  /// Both origins lose an event of the same type at the same moment, with a repair cap of one attempt per bucket. Each
  /// origin's bucket is its own: the attempt C spends on A's loss is not the attempt B's loss needed, so both heal.
  /// </summary>
  [Test]
  public async Task BothOriginsLoseAnEventOfTheSameTypeAtOnce_EachIsRepairedWithinItsOwnCapAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE],
      o => o.MaxRepairAttemptsPerBucket = 1);
    var lostAtC = new List<(IntegrityServiceNode Origin, Guid Id)>();
    foreach (var origin in new[] { h.A, h.B }) {
      var ids = await h.WriteAsync(origin, _events((Guid)TrackedGuid.New(), 5));
      await h.PublishAsync(origin, ids);
      await h.DeliverAsync(origin, h.C, [.. ids.Where(id => id != ids[2])]);
      lostAtC.Add((origin, ids[2]));
    }

    await h.AuditAsync(h.C, h.A, TwoServiceAudit.TypesTable, TYPE);
    await h.AuditAsync(h.C, h.B, TwoServiceAudit.TypesTable, TYPE);

    foreach (var (origin, id) in lostAtC) {
      await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [id])).IsEqualTo(ThreeServiceHarness.Expected([id], origin.Id.ToString()))
        .Because($"{origin.Name}'s loss is repaired within {origin.Name}'s own cap; C's ledger: {await ThreeServiceHarness.LedgerAsync(h.C)}");
    }
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.A)).Count().IsEqualTo(1);
    await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, h.B)).Count().IsEqualTo(1);
  }

  /// <summary>
  /// C's real audit worker asks every origin it has heard from in one cycle: with a loss from each of A and B, one cycle
  /// repairs both, each from its own author, and the next cycle asks for nothing more.
  /// </summary>
  [Test]
  public async Task OneCycleOfTheRealAuditWorker_RepairsEachOriginsLossFromThatOriginAsync() {
    await using var h = await ThreeServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [TYPE]);
    var lostAtC = new List<(IntegrityServiceNode Origin, Guid Id)>();
    foreach (var origin in new[] { h.A, h.B }) {
      var ids = await h.WriteAsync(origin, _events((Guid)TrackedGuid.New(), 4));
      await h.PublishAsync(origin, ids);
      await h.DeliverAsync(origin, h.C, [.. ids.Where(id => id != ids[1])]);
      lostAtC.Add((origin, ids[1]));
      await h.CheckpointAsync(origin, h.C);
    }
    var audit = new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.AutoRepairCapped, AuditSettleWindowMinutes = 0, RepairDrainEnabled = false };

    await h.RunAuditAsync(h.C, audit);

    foreach (var (origin, id) in lostAtC) {
      await Assert.That(await ThreeServiceHarness.OriginsAsync(h.C, [id])).IsEqualTo(ThreeServiceHarness.Expected([id], origin.Id.ToString()))
        .Because($"{origin.Name}'s loss is repaired from {origin.Name}; C's ledger: {await ThreeServiceHarness.LedgerAsync(h.C)}");
      await Assert.That(ThreeServiceHarness.RepairsAsked(h.C, origin)).Count().IsEqualTo(1);
    }
  }

  private static ThreeServiceEmit[] _events(Guid stream, int count) =>
    [.. Enumerable.Range(0, count).Select(_ => new ThreeServiceEmit(stream, TYPE, PAYLOAD))];

  /// <summary>
  /// A removes history of the stream, as its lifecycle does: it closes digest epochs as it runs (so the removed part is
  /// recorded beside sealed epochs), cuts, and after the resting period the carried per-stream detail rolls off.
  /// </summary>
  private static async Task _cutOnAAsync(ThreeServiceHarness h, Guid stream, OriginCut cut) {
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_cut_waits_for_seal', 'false', 'boolean', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      UPDATE wh_stream_digests SET updated_at = NOW() - INTERVAL '2 hours';
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """);
    var through = await ThreeServiceHarness.CountAsync(h.A.Store,
      "SELECT version FROM wh_event_store WHERE stream_id = @s ORDER BY version OFFSET @n LIMIT 1", ("s", stream), ("n", CUT_THROUGH - 1));
    var sql = cut switch {
      OriginCut.ArchivePrefix => "SELECT * FROM wh_archive_stream(@s, @v, 'test://archive')",
      OriginCut.ArchiveWhole => "SELECT * FROM wh_archive_stream(@s, NULL, 'test://archive')",
      _ => "SELECT * FROM wh_truncate_stream_prefix(@s, @v)",
    };
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, sql, ("s", stream), ("v", through));
    await ThreeServiceHarness.ExecuteAsync(h.A.Store, "SELECT wh_roll_off_carried_detail(INTERVAL '0 seconds', 1000)");
    var kept = cut == OriginCut.ArchiveWhole ? 0 : A_EVENTS - CUT_THROUGH;
    await Assert.That(await ThreeServiceHarness.CountAsync(h.A.Store, "SELECT COUNT(*) FROM wh_event_store WHERE stream_id = @s",
      ("s", stream))).IsEqualTo((long)kept).Because("precondition: A removed the history it cut");
  }
}
