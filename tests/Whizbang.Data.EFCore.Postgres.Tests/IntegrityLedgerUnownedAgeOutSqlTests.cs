// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2185: the audit forgets ledger rows for a type no service owns once the origin that reported them has been silent
/// past a threshold. The ledger hands each (origin, type) pair to the audit's judge with the pair's own last report
/// (migration 799, #2703): the latest report on any of its rows, or its first sighting when none was reported since.
/// The origin's checkpoints do not count: an origin that checkpoints the types it owns says nothing about a type it
/// never answers for, so with them (372) such a pair was never judged silent.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/799_AnUnownedTypeIsSilentByItsOwnReports.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <docs>resilience/stream-integrity#a-type-no-service-owns</docs>
[Category("Shard5")]
public class IntegrityLedgerUnownedAgeOutSqlTests : EFCoreTestBase {
  private const string SAGA = "Contracts.Sagas.StepTaken, Contracts";
  private const string LOOSE = "Contracts.Loose.Happened, Contracts";
  private static readonly DateTimeOffset _now = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);

  private readonly List<WorkCoordinationDbContext> _contexts = [];

  private IWorkCoordinator _coordinator() {
    var ctx = CreateDbContext();
    _contexts.Add(ctx);
    return new EFCoreWorkCoordinator<WorkCoordinationDbContext>(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());
  }

  [After(Test)]
  public async Task DisposeContextsAsync() {
    foreach (var ctx in _contexts) {
      await ctx.DisposeAsync();
    }
  }

  private async Task<Guid> _trackAsync(Guid origin, string eventType, DateTimeOffset? lastReported, DateTimeOffset firstSeen) {
    var stream = TrackedGuid.New().Value;
    var key = new IntegrityRepairLedger.DivergenceKey(origin, "tenant-a", eventType, stream);
    _ = await _coordinator().IntegrityTryBeginReportBatchAsync(
      origin, [new IntegrityReportObservation(key, 10, 20, 0, 0, IsDeficit: true)], _now, TimeSpan.FromMinutes(5));
    await using var ctx = CreateDbContext();
    if (lastReported is { } reported) {
      await ctx.Database.ExecuteSqlRawAsync(
        "UPDATE wh_integrity_ledger SET last_reported_at = {0}, first_seen_at = {1} WHERE stream_id = {2}", reported, firstSeen, stream);
    } else {
      await ctx.Database.ExecuteSqlRawAsync(
        "UPDATE wh_integrity_ledger SET last_reported_at = NULL, first_seen_at = {0} WHERE stream_id = {1}", firstSeen, stream);
    }
    return stream;
  }

  [Test]
  public async Task Read_ReportsEachPairsOwnLastReport_NeverTheOriginsCheckpointAsync() {
    var checkpointed = TrackedGuid.New().Value;   // checkpointed yesterday, rows last reported 20 days ago
    var neverKept = TrackedGuid.New().Value;      // no checkpoint on record, rows never reported since first seen 30 days ago
    var reportedLater = TrackedGuid.New().Value;  // last checkpoint 40 days ago, one row reported 5 days ago
    await _coordinator().IntegrityRecordOriginCheckpointAsync(checkpointed, "checkpointed-svc", null, _now.AddDays(-1));
    await _coordinator().IntegrityRecordOriginCheckpointAsync(reportedLater, "later-svc", null, _now.AddDays(-40));
    await _trackAsync(checkpointed, SAGA, _now.AddDays(-20), _now.AddDays(-25));
    await _trackAsync(neverKept, SAGA, null, _now.AddDays(-30));
    await _trackAsync(reportedLater, LOOSE, _now.AddDays(-50), _now.AddDays(-60));
    await _trackAsync(reportedLater, LOOSE, _now.AddDays(-5), _now.AddDays(-60));
    var seen = new Dictionary<(Guid, string), DateTimeOffset>();

    var forgotten = await _coordinator().IntegrityForgetNonOwnerLedgerRowsAsync((origin, type, lastReported) => {
      seen[(origin, type)] = lastReported;
      return false;
    });

    await Assert.That(forgotten).IsEqualTo(0);
    await Assert.That(seen.Count).IsEqualTo(3).Because("each distinct (origin, type) pair is judged once");
    await Assert.That(seen[(checkpointed, SAGA)]).IsEqualTo(_now.AddDays(-20))
      .Because("#2703: an origin's checkpoints say nothing about a type it never answers for, so the pair's own report is its clock");
    await Assert.That(seen[(neverKept, SAGA)]).IsEqualTo(_now.AddDays(-30))
      .Because("a pair never reported since its first sighting is judged from that sighting");
    await Assert.That(seen[(reportedLater, LOOSE)]).IsEqualTo(_now.AddDays(-5))
      .Because("the pair's latest report on any of its rows is the latest evidence the origin answered for it");
  }

  /// <summary>
  /// 372's rule, which 799's reverse restores: the pair's clock is the later of its origin's last checkpoint and its own
  /// last report. Proven on the definition the reverse installs, so a reversal that restored anything else fails here.
  /// </summary>
  [Test]
  public async Task Read_ReportsEachPairsOriginLastReport_TheLaterOfItsCheckpointAndItsRowsAsync() {
    await _applyReverseOf799Async();
    var checkpointed = TrackedGuid.New().Value;   // last checkpoint 10 days ago, rows last reported 20 days ago
    var neverKept = TrackedGuid.New().Value;      // no checkpoint on record, rows never reported since first seen 30 days ago
    var reportedLater = TrackedGuid.New().Value;  // last checkpoint 40 days ago, one row reported 5 days ago
    await _coordinator().IntegrityRecordOriginCheckpointAsync(checkpointed, "checkpointed-svc", null, _now.AddDays(-10));
    await _coordinator().IntegrityRecordOriginCheckpointAsync(reportedLater, "later-svc", null, _now.AddDays(-40));
    await _trackAsync(checkpointed, SAGA, _now.AddDays(-20), _now.AddDays(-25));
    await _trackAsync(neverKept, SAGA, null, _now.AddDays(-30));
    await _trackAsync(reportedLater, LOOSE, _now.AddDays(-50), _now.AddDays(-60));
    await _trackAsync(reportedLater, LOOSE, _now.AddDays(-5), _now.AddDays(-60));
    var seen = new Dictionary<(Guid, string), DateTimeOffset>();

    var forgotten = await _coordinator().IntegrityForgetNonOwnerLedgerRowsAsync((origin, type, lastReported) => {
      seen[(origin, type)] = lastReported;
      return false;
    });

    await Assert.That(forgotten).IsEqualTo(0);
    await Assert.That(seen.Count).IsEqualTo(3).Because("each distinct (origin, type) pair is judged once");
    await Assert.That(seen[(checkpointed, SAGA)]).IsEqualTo(_now.AddDays(-10))
      .Because("under 372 the origin's last checkpoint is the clock when it is the later");
    await Assert.That(seen[(neverKept, SAGA)]).IsEqualTo(_now.AddDays(-30))
      .Because("with no checkpoint on record, the pair's last report on the ledger (its first sighting) is the latest known");
    await Assert.That(seen[(reportedLater, LOOSE)]).IsEqualTo(_now.AddDays(-5))
      .Because("a report on the ledger after the last kept checkpoint is the later evidence");
  }

  /// <summary>Installs the definition 799's reverse restores (372's), as the migration runner would on a rollback.</summary>
  private async Task _applyReverseOf799Async() {
    var down = typeof(Whizbang.Data.Postgres.PostgresMigrationProvider).Assembly.GetManifestResourceStream(
      "Whizbang.Data.Postgres.MigrationReversals.799_AnUnownedTypeIsSilentByItsOwnReports.down.sql")
      ?? throw new InvalidOperationException("799 ships its reverse");
    using var reader = new StreamReader(down);
    var sql = Whizbang.Data.Postgres.MigrationConstants.Apply(
      (await reader.ReadToEndAsync()).Replace("__SCHEMA__", "public", StringComparison.Ordinal));
    await using var ctx = CreateDbContext();
    await ctx.Database.OpenConnectionAsync();
    await using var cmd = ctx.Database.GetDbConnection().CreateCommand();
    cmd.CommandText = sql;
    _ = await cmd.ExecuteNonQueryAsync();
  }

  [Test]
  public async Task Forget_ARowOfAnUnownedTypeReportedTenDaysAgo_GoesThoughItsOriginCheckpointsOtherTypesTodayAsync() {
    // #2703: the shape measured on a deployed environment. The origin checkpoints its own types every cycle and never
    // answers for the unowned one, so the unowned type's rows were never judged silent and pinned the seal for good.
    const string OWNED = "Contracts.Orders.Placed, Contracts";
    var origin = TrackedGuid.New().Value;
    await _coordinator().IntegrityRecordOriginCheckpointAsync(origin, "orders-svc", null, _now);
    await _trackAsync(origin, SAGA, _now.AddDays(-10), _now.AddDays(-12));
    await _trackAsync(origin, OWNED, _now.AddDays(-10), _now.AddDays(-12));
    var silentBefore = _now.AddDays(-7);

    // The audit's judge: an unowned pair silent past the threshold goes; the owned type is never judged by silence.
    var forgotten = await _coordinator().IntegrityForgetNonOwnerLedgerRowsAsync(
      (_, type, lastReported) => type == SAGA && lastReported < silentBefore);

    await Assert.That(forgotten).IsEqualTo(1).Because("the unowned type's row was last reported ten days ago");
    await using var ctx = CreateDbContext();
    var left = await ctx.Database.SqlQueryRaw<string>("SELECT event_type AS \"Value\" FROM wh_integrity_ledger").ToListAsync();
    await Assert.That(left).IsEquivalentTo([OWNED]);
  }

  [Test]
  public async Task Forget_ThePairsTheJudgeAgesOut_GoesWithTheOthersInOneSweepAsync() {
    var silent = TrackedGuid.New().Value;
    var live = TrackedGuid.New().Value;
    await _coordinator().IntegrityRecordOriginCheckpointAsync(silent, "silent-svc", null, _now.AddDays(-1));
    await _coordinator().IntegrityRecordOriginCheckpointAsync(live, "live-svc", null, _now.AddDays(-1));
    await _trackAsync(silent, SAGA, _now.AddDays(-9), _now.AddDays(-9));
    await _trackAsync(silent, SAGA, _now.AddDays(-9), _now.AddDays(-9));
    await _trackAsync(live, SAGA, _now.AddDays(-2), _now.AddDays(-9));
    var cutoff = _now.AddDays(-7);

    var forgotten = await _coordinator().IntegrityForgetNonOwnerLedgerRowsAsync((_, _, lastReported) => lastReported < cutoff);

    await Assert.That(forgotten).IsEqualTo(2).Because("every row of the silent pair goes, though its origin checkpointed yesterday");
    await using var ctx = CreateDbContext();
    var left = await ctx.Database.SqlQueryRaw<Guid>("SELECT origin_service_id AS \"Value\" FROM wh_integrity_ledger").ToListAsync();
    await Assert.That(left).IsEquivalentTo([live]).Because("a pair reported two days ago is not silent");
  }
}
