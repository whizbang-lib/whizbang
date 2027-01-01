// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2905: a checkpoint gap whose repair succeeded leaves no type-lane row once the idle re-check has run, over two real
/// stores. The gap's type lane is opened as the checkpoint path opens it (a grant and a pending answer, no reported
/// deficit), the repair's answer brings every event and stamps it answered, and one re-check tick asks the origin for
/// the type's whole-history roll-up; the consumer's comparison of that answer heals the lane. The harness pumps both sides
/// until they are quiet, so the assertion reads the state after the comparison has completed, never after a wait.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/997_AnAnsweredTypeLaneIsRechecked.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/998_ACheckpointGapsUnansweredAskIsAskedAgain.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/RepairDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/IntegrityLedgerRecheckWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <docs>resilience/stream-integrity#an-answered-type-lane-is-rechecked-over-the-whole-history</docs>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceRepairedTypeLaneTests : EFCoreTestBase {
  private const string TYPE = "Contracts.RepairedLaneProbe, Contracts";
  private static readonly DateTimeOffset _gapAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Recheck_ATypeLaneWhoseCheckpointGapWasRepaired_IsComparedOverTheWholeHistory_AndHealsAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":2}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":3}"""));
    await h.DeliverAsync(ids);
    // The audit teaches the consumer the origin's address; every event is here, so it finds nothing to repair.
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
    var lane = new IntegrityRepairLedger.DivergenceKey(h.OriginId, null, await _storedTypeAsync(h, ids[0]), Guid.Empty);
    await using (var ctx = new WorkCoordinationDbContext(h.Consumer.Options)) {
      var consumer = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      // The checkpoint gap, as the checkpoint receptor asks for it, and the repair's answer that brought its events.
      await Assert.That(await consumer.IntegrityTryBeginRepairAsync(lane, _gapAt, TimeSpan.FromSeconds(300), 8)).IsTrue();
      _ = await consumer.IntegrityMarkAnswerPendingAsync(h.OriginId, [lane], 1, 4, _gapAt, TimeSpan.FromMinutes(180));
      _ = await consumer.IntegrityRecordBundleAnswerAsync(h.OriginId, ids, [.. ids.Select(_ => (long?)null)], _gapAt.AddMinutes(5));
    }
    await Assert.That(await _answeredLanesAsync(h)).IsEqualTo(1L)
      .Because("precondition: the repaired gap's type lane is open and answered, with no answer awaited");

    await h.RunConsumerRecheckAsync();

    await Assert.That(await _laneRowsAsync(h)).IsEqualTo(0L)
      .Because("the re-check compared the type over its whole history, found it complete, and healed its type lane");
  }

  [Test]
  public async Task Drain_ACheckpointGapWhoseFirstAskTheOriginDropped_IsAskedAgain_Repaired_AndHealedAsync() {
    // #2907: the checkpoint path's ask never reached the origin (it is recorded and the request is lost), so no answer
    // comes. Once the wait lapses the drain asks again, the origin's answer repairs the gap, and the re-check heals the lane.
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var stream = TrackedGuid.New().Value;
    var held = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":2}"""));
    await h.DeliverAsync(held);
    // The audit teaches the consumer the origin's address while nothing is missing.
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
    var missing = (await h.EmitAsync(new TwoServiceEmit(stream, TYPE, 0, null, """{"n":3}""")))[0];
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT COALESCE(MAX(commit_sequence), 0) FROM wh_event_store");
    var lane = new IntegrityRepairLedger.DivergenceKey(h.OriginId, null, await _storedTypeAsync(h, held[0]), Guid.Empty);
    await using (var ctx = new WorkCoordinationDbContext(h.Consumer.Options)) {
      var consumer = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      // The gap over the origin's whole range, granted and recorded as the checkpoint receptor records it; the request
      // itself is dropped.
      await Assert.That(await consumer.IntegrityTryBeginRepairAsync(lane, _gapAt, TimeSpan.FromSeconds(300), 8)).IsTrue();
      _ = await consumer.IntegrityMarkAnswerPendingAsync(h.OriginId, [lane], 1, head + 1, _gapAt, TimeSpan.FromMinutes(180));
    }
    await Assert.That(await h.ConsumerHoldsAsync(missing)).IsFalse().Because("precondition: the gap is open");

    await h.RunConsumerDrainAsync(_gapAt.AddDays(1));
    await h.RunConsumerRecheckAsync();

    await Assert.That(await h.ConsumerHoldsAsync(missing)).IsTrue()
      .Because("the drain asked again once the dropped ask's wait lapsed, and the origin's answer brought the event");
    await Assert.That(await _laneRowsAsync(h)).IsEqualTo(0L)
      .Because("the answered lane was compared over the whole history and healed");
  }

  private static Task<long> _answeredLanesAsync(TwoServiceHarness h) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = '00000000-0000-0000-0000-000000000000' "
      + "AND answered_at IS NOT NULL AND answer_pending_until IS NULL AND unhealable_at IS NULL AND exhausted_at IS NULL");

  private static Task<long> _laneRowsAsync(TwoServiceHarness h) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = '00000000-0000-0000-0000-000000000000'");

  private static async Task<string> _storedTypeAsync(TwoServiceHarness h, Guid eventId) {
    await using var conn = new Npgsql.NpgsqlConnection(h.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_event_store WHERE event_id = @e";
    cmd.Parameters.AddWithValue("e", eventId);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
