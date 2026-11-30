// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2664: a type-lane deficit with no recorded window, larger than the origin's per-request event cap, over two real
/// stores. The paced drain asks it over the type's whole history; the origin answers at most its cap. Asked from the
/// start each time, every attempt re-shipped the same first events and the row ended exhausted with the rest still
/// missing. Asked as a walk, each answer says where it stopped and the next ask continues from there, so the gap heals
/// within the attempt budget; and a row whose origin holds none of the events still ends exhausted.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/RepairDrainWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/BackfillWindowAnswerReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/793_AWholeHistoryAskWalksTheHistory.sql</code-under-test>
/// <docs>resilience/stream-integrity#a-whole-history-ask-walks-the-history</docs>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceTypeLaneWalkTests : EFCoreTestBase {
  private const string TYPE = "Contracts.WalkProbe, Contracts";
  private const int CAP = 3;
  private const int EVENTS = 7;
  // The comparison's grant spends the first attempt; three walk steps (3, 3 and 1 events) spend the rest.
  private const int BUDGET = 4;

  private static readonly DateTimeOffset _asked = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task Drain_AWindowlessTypeLaneDeficitLargerThanTheOriginsCap_IsWalked_AndHealsWithinTheBudgetAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], repairDrainEnabled: true,
      configure: o => o.MaxRepairAttemptsPerBucket = BUDGET, originMaxEventsPerRequest: CAP);
    var ids = await h.EmitAsync([.. Enumerable.Range(0, EVENTS)
      .Select(i => new TwoServiceEmit(TrackedGuid.New().Value, TYPE, 0, null, $$"""{"n":{{i}}}"""))]);
    var lane = await _seedWindowlessLaneAsync(h, EVENTS);

    for (var step = 1; step < BUDGET; step++) {
      await h.RunConsumerDrainAsync();
    }

    var held = 0;
    foreach (var id in ids) {
      held += await h.ConsumerHoldsAsync(id) ? 1 : 0;
    }
    await Assert.That(held).IsEqualTo(EVENTS)
      .Because("each step continues where the origin's cap stopped the last one, so the whole history arrives");
    await Assert.That(h.RedeliveryRequests().Count).IsEqualTo(BUDGET - 1).Because("one ask per step, within the budget");

    await h.AuditAsync(TwoServiceAudit.TypesTable, TYPE);

    await Assert.That(await _laneRowsAsync(h, lane)).IsEqualTo(0L)
      .Because("compared again, the type matches and its type lane heals");
  }

  [Test]
  public async Task Drain_AWindowlessTypeLaneDeficitTheOriginNoLongerHolds_EndsExhaustedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], repairDrainEnabled: true,
      configure: o => o.MaxRepairAttemptsPerBucket = BUDGET, originMaxEventsPerRequest: CAP);
    // The origin holds none of the type's history: nothing it could ship would heal the deficit.
    _ = await _seedWindowlessLaneAsync(h, EVENTS);
    var timeout = TimeSpan.FromMinutes(new StreamIntegrityOptions().RepairAnswerTimeoutMinutes);

    var at = _asked.AddDays(1);
    for (var step = 1; step <= BUDGET + 1; step++) {
      await h.RunConsumerDrainAsync(at);
      at += timeout + TimeSpan.FromMinutes(1);
    }

    await Assert.That(h.RedeliveryRequests().Count).IsEqualTo(BUDGET - 1).Because("the budget bounds the asking");
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @s AND exhausted_at IS NOT NULL",
      ("o", h.OriginId), ("s", Guid.Empty))).IsEqualTo(1L)
      .Because("a walk that finds nothing to ship still ends the row exhausted, not open for good");
  }

  // The consumer's ledger holds a type-lane deficit with no window, the comparison's ask spent and never sent: the shape a
  // long-running deployment kept from before #2658. The type is keyed in its stored form, as every digest keys it.
  private static async Task<IntegrityRepairLedger.DivergenceKey> _seedWindowlessLaneAsync(TwoServiceHarness h, long deficit) {
    string storedType;
    await using (var conn = new NpgsqlConnection(h.Consumer.ConnectionString)) {
      await conn.OpenAsync();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = "SELECT normalize_event_type(@t)";
      cmd.Parameters.AddWithValue("t", TYPE);
      storedType = (string)(await cmd.ExecuteScalarAsync())!;
    }
    var lane = new IntegrityRepairLedger.DivergenceKey(h.OriginId, "", storedType, Guid.Empty);
    await using var ctx = new WorkCoordinationDbContext(h.Consumer.Options);
    var consumer = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
    _ = await consumer.IntegrityTryBeginReportBatchAsync(h.OriginId,
      [new IntegrityReportObservation(lane, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: deficit)], _asked, TimeSpan.Zero);
    var granted = await consumer.IntegrityTryBeginRepairBatchAsync(h.OriginId, [lane], _asked, TimeSpan.Zero, BUDGET, 1);
    if (granted is not [true]) {
      throw new InvalidOperationException("precondition: the comparison's ask is granted");
    }
    return lane;
  }

  private static Task<long> _laneRowsAsync(TwoServiceHarness h, IntegrityRepairLedger.DivergenceKey lane) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND event_type = @t AND stream_id = @s",
      ("o", lane.OriginServiceId), ("t", lane.EventType), ("s", Guid.Empty));
}
