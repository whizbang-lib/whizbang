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
/// Census finding LG2, across two services over two real stores (<see cref="TwoServiceHarness"/>): a checkpoint gap on an
/// EPHEMERAL type opens a type lane, as the checkpoint path opens it (checkpoints count ephemeral events,
/// __INTEGRITY_COUNTED_V2__). Both sides then hold the identical events of the type (on the census, 52 = 52 in the lane's
/// window). The idle re-check asks the origin for the type's whole-history roll-up, but digests leave ephemeral events out
/// (__DIGEST_ELIGIBLE_V2__), so the origin's answer has no row for the type, the heal's matched list never names it, and
/// the lane stays open forever.
/// </summary>
/// <remarks>
/// The durable case is the positive control: the same lane over the same events of a durable type heals on the same
/// re-check (#2905). The ephemeral case passes only when its lane is healed too (or, with a fix that never opens such a
/// lane, when the re-check closes one an older release opened).
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/997_AnAnsweredTypeLaneIsRechecked.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/constants.txt</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceEphemeralTypeLaneTests : EFCoreTestBase {
  private const string TYPE = "Contracts.SessionTabSelected, Contracts";
  private const int EPHEMERAL = 8;
  private static readonly DateTimeOffset _gapAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  [Arguments(0)]            // positive control: a durable type's lane heals
  [Arguments(EPHEMERAL)]    // the census shape
  public async Task Recheck_ATypeLaneOverEventsBothSidesHoldAlike_HealsWhateverTheTypesFlagsAsync(int flags) {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions,
      new Dictionary<string, EventFlags> { ["Contracts.SessionTabSelected"] = (EventFlags)flags });
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, flags, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, flags, null, """{"n":2}"""),
      new TwoServiceEmit(stream, TYPE, flags, null, """{"n":3}"""));
    await h.DeliverAsync(ids);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COUNT(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND flags & 8 = @f", ("ids", ids), ("f", flags & 8)))
      .IsEqualTo(3L).Because("precondition: the consumer holds the same three events, with the type's flags");
    // The audit teaches the consumer the origin's address; every event is here, so it finds nothing to repair.
    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);
    var lane = new IntegrityRepairLedger.DivergenceKey(h.OriginId, null, await _storedTypeAsync(h, ids[0]), Guid.Empty);
    await using (var ctx = new WorkCoordinationDbContext(h.Consumer.Options)) {
      var consumer = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      // The checkpoint gap, as the checkpoint receptor asks for it, and the repair's answer, which found every event here.
      await Assert.That(await consumer.IntegrityTryBeginRepairAsync(lane, _gapAt, TimeSpan.FromSeconds(300), 8)).IsTrue();
      _ = await consumer.IntegrityMarkAnswerPendingAsync(h.OriginId, [lane], 1, 4, _gapAt, TimeSpan.FromMinutes(180));
      _ = await consumer.IntegrityRecordBundleAnswerAsync(h.OriginId, ids, [.. ids.Select(_ => (long?)null)], _gapAt.AddMinutes(5));
    }
    await Assert.That(await _laneRowsAsync(h)).IsEqualTo(1L).Because("precondition: the checkpoint gap's type lane is open");

    await h.RunConsumerRecheckAsync();
    await h.RunConsumerRecheckAsync();

    await Assert.That(await _laneRowsAsync(h)).IsEqualTo(0L)
      .Because($"both sides hold the same events of the type (flags {flags}), so nothing can ever be repaired and the lane must close");
  }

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
