// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census finding LG5, across two services (<see cref="TwoServiceHarness"/>): a per-stream ledger row an older release
/// recorded and a repair answered, in a window the consumer and the origin now agree on (1 = 1 on the census). The
/// windowed audit then proves the whole surface and the seal advances past the row's window, but a seal advance heals
/// type lanes only (<c>_healTypeLanesThroughAsync</c>), and the window the row's type appeared in was capped, so the
/// per-type heal never ran for it either. The phantom per-stream row stays open below the seal for good.
/// </summary>
/// <remarks>
/// Passes only when the per-stream row is gone once the seal has passed its window. The type lane recorded over the same
/// window, healed by the same seal advance, is the positive control: the advance did happen and did heal what it covers.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/798_AGapAlreadyClosedIsHealed.sql</code-under-test>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServicePerStreamRowBelowSealTests : EFCoreTestBase {
  private const string ROW_TYPE = "TwoService.Contracts.CatalogRepublishRequested, TwoService.Contracts";
  private const string BUSY_TYPE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";
  private static readonly DateTimeOffset _reportedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task APerStreamRowWhoseCountsAgree_IsHealedOnceTheSealPassesItsWindowAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [ROW_TYPE, BUSY_TYPE],
      configure: o => o.MaxAuditWindowSequences = 10);
    var rowStream = (Guid)TrackedGuid.New();
    var rowEvent = await h.EmitAsync(new TwoServiceEmit(rowStream, ROW_TYPE, 0, null, PAYLOAD));
    var busy = await h.EmitAsync([.. Enumerable.Range(0, 25).Select(_ => new TwoServiceEmit((Guid)TrackedGuid.New(), BUSY_TYPE, 0, null, PAYLOAD))]);
    await h.DeliverAsync([.. rowEvent, .. busy]);
    await h.CheckpointAsync();
    var head = await TwoServiceHarness.CountAsync(h.Origin, "SELECT MAX(commit_sequence) FROM wh_event_store");
    var rowAt = await TwoServiceHarness.CountAsync(h.Origin, "SELECT commit_sequence FROM wh_event_store WHERE event_id = @e", ("e", rowEvent[0]));
    var storedType = await _storedTypeAsync(h, rowEvent[0]);
    var row = new IntegrityRepairLedger.DivergenceKey(h.OriginId, null, storedType, rowStream);
    var lane = new IntegrityRepairLedger.DivergenceKey(h.OriginId, null, storedType, Guid.Empty);
    await using (var ctx = new WorkCoordinationDbContext(h.Consumer.Options)) {
      var consumer = new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, JsonContextRegistry.CreateCombinedOptions());
      // The type lane, as the checkpoint path opens it over the window holding the event, answered by a repair.
      await Assert.That(await consumer.IntegrityTryBeginRepairAsync(lane, _reportedAt, TimeSpan.FromSeconds(300), 8)).IsTrue();
      _ = await consumer.IntegrityMarkAnswerPendingAsync(h.OriginId, [lane], rowAt, rowAt + 1, _reportedAt, TimeSpan.FromMinutes(180));
      _ = await consumer.IntegrityRecordBundleAnswerAsync(h.OriginId, rowEvent, [(long?)null], _reportedAt.AddMinutes(5));
      // An older release's report of the stream over the same window, which its repair's answer stamped answered (the
      // census rows were answered weeks before the answer-time heals of this release existed).
      _ = await consumer.IntegrityTryBeginReportBatchAsync(h.OriginId,
        [new IntegrityReportObservation(row, 11, 21, 0, 0, IsDeficit: true, DeficitEvents: 1)], _reportedAt, TimeSpan.FromMinutes(60));
      await consumer.IntegrityStampRepairWindowsAsync(h.OriginId, [row], rowAt, rowAt + 1);
    }
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      "UPDATE wh_integrity_ledger SET answered_at = @at WHERE stream_id = @s", ("at", _reportedAt.AddMinutes(5)), ("s", rowStream));
    await Assert.That(await _rowsAsync(h, rowStream)).IsEqualTo(1L).Because("precondition: the per-stream row is open");
    await Assert.That(await _rowsAsync(h, Guid.Empty)).IsEqualTo(1L).Because("precondition: the type lane is open");

    for (var cycle = 0; cycle < 6; cycle++) {
      await h.AuditAsync(TwoServiceAudit.TypesWindowed, ROW_TYPE, BUSY_TYPE);
    }

    await Assert.That(await h.SealAsync()).IsGreaterThan(head).Because("precondition: the seal passed every position, the row's window too");
    await Assert.That(await _rowsAsync(h, Guid.Empty)).IsEqualTo(0L)
      .Because("positive control: the seal advance healed the type lane recorded over the same window");
    await Assert.That(await _rowsAsync(h, rowStream)).IsEqualTo(0L)
      .Because("the seal proved every position through the row's window, so the per-stream row's gap is closed as the type lane's is");
  }

  private static Task<long> _rowsAsync(TwoServiceHarness h, Guid stream) =>
    TwoServiceHarness.CountAsync(h.Consumer, "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s", ("s", stream));

  private static async Task<string> _storedTypeAsync(TwoServiceHarness h, Guid eventId) {
    await using var conn = new Npgsql.NpgsqlConnection(h.Consumer.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT event_type FROM wh_event_store WHERE event_id = @e";
    cmd.Parameters.AddWithValue("e", eventId);
    return (string)(await cmd.ExecuteScalarAsync())!;
  }
}
