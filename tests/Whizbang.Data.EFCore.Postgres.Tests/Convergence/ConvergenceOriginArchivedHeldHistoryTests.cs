// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3223: a consumer whose seal against one origin stayed at 0 while the repair ladder gave up on a deficit of one type in
/// one tenant, although it held every event of that type its origin had. The origin had archived the type's whole history
/// to its object store, and the first reading blamed how the origin counts archived history. The measurements said
/// otherwise: the origin answered the window exactly, and the consumer read MORE than its origin. Some of its streams of
/// that type had been archived, their cut's carried detail had rolled off, and a restore before 1255 brought them back
/// counted twice: in their buckets, and as removed in the removed rows their cut wrote, which its sealed epochs fold. The
/// engine's repair of exactly that shape (1312, 1319) walked every stream of the store, a bounded slice per maintenance
/// pass, and had not reached them in days. These pairs run the engine to its end: one guards the first reading (an
/// origin's archive of history the consumer holds), the other the cause.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceOriginArchivedHeldHistoryTests : EFCoreTestBase {
  private const long WIDTH = 10;
  private const string TENANT = "tenant-archived";
  private const int TENANT_STREAMS = 6;
  private const int ORDINARY_STREAMS = 30;
  private const int DOUBLED_STREAMS = 3;

  /// <summary>
  /// The origin archives to its object store every stream it holds of one type in one tenant, history the consumer holds
  /// whole, and the cut's carried detail of half of them rolls off. Both sides hold the same events, so they answer the
  /// same window and the pair seals to the origin's head.
  /// </summary>
  [Test]
  public async Task AnOriginArchivesATenantsTypeTheConsumerHoldsWhole_ThePairSealsPastItAsync() {
    await using var pair = await OriginArchivedATenantsTypeTheConsumerHoldsAsync(ConnectionString, DbContextOptions);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"both sides hold every event of the archived type, so they agree on every window\n{result.Report}");
  }

  /// <summary>
  /// The consumer holds every event of its origin. Some of its streams of one type in one tenant were archived, their
  /// carried detail rolled off, and a restore before 1255 counted them twice; the upgrade's walk that finds such buckets
  /// stopped at the start of a store far larger than one pass (here, one stream a pass behind thirty ordinary ones), and the
  /// repair ladder had given up on a deficit row of the type recorded before the restore. The walk must reach the doubled
  /// buckets in a few passes, whatever the store's size; then they are repaired, their removal given back, the epochs
  /// refolded, the windows agree, the stale row is healed and the seal reaches the origin's head with no operator step.
  /// </summary>
  [Test]
  public async Task DoubledBucketsPastAWalkTheUpgradeLeftUnfinished_AreRepaired_AndTheSealPassesThemAsync() {
    var shape = await DoubledBucketsPastAnUnfinishedWalkAsync(ConnectionString, DbContextOptions);
    await using var pair = shape.Pair;

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"the doubled buckets are reached, repaired and given back, and the windows agree\n{result.Report}");
    await Assert.That(await TwoServiceHarness.CountAsync(pair.Harness.Consumer,
      "SELECT count(*) FROM wh_integrity_ledger WHERE origin_service_id = @o AND stream_id = @z", ("o", pair.Harness.OriginId), ("z", Guid.Empty)))
      .IsEqualTo(0L).Because($"the type row repair gave up on is healed once the windows agree\n{result.Report}");
  }

  /// <summary>
  /// #3312: as above, and the audit of removed rows, which runs between the bucket repair and the give-back, meets a group it
  /// cannot check in time. Its failure once skipped the give-back in every cycle, so the doubled events stayed counted as
  /// removed in the consumer's sealed epochs and the seal never passed them. The repairs behind the audit must run in the
  /// cycle it fails in, and the audit must go on behind the group.
  /// </summary>
  [Test]
  public async Task DoubledBucketsBehindAGroupTheRemovedRowAuditCannotCheckInTime_AreStillGivenBack_AndTheSealPassesThemAsync() {
    var shape = await DoubledBucketsPastAnUnfinishedWalkAsync(ConnectionString, DbContextOptions);
    await using var pair = shape.Pair;
    await _auditMeetsAGroupItCannotCheckInTimeAsync(pair.Harness.Consumer);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"the give-back runs although the audit before it failed, and the audit fails on the group once\n{result.Report}");
  }

  /// <summary>The pair of <see cref="AnOriginArchivesATenantsTypeTheConsumerHoldsWhole_ThePairSealsPastItAsync"/>.</summary>
  internal static async Task<ConvergencePair> OriginArchivedATenantsTypeTheConsumerHoldsAsync(
      string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("a-tenants-type-the-origin-archived-to-objects-that-the-consumer-holds",
      connectionString, options, types, o => o.MaxAuditWindowSequences = (int)WIDTH, objectArchives: true);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var fillers = TrackedGuid.New().Value;
    var delivered = new List<Guid>();
    TwoServiceEmit filler(int n) => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n));
    delivered.Add((await h.EmitAsync(filler(0)))[0]);
    Guid[] streams = [.. Enumerable.Range(0, TENANT_STREAMS).Select(_ => TrackedGuid.New().Value)];
    for (var round = 0; round < 4; round++) {
      delivered.AddRange(await h.EmitAsync([.. streams.Select(s => ConvergenceEmit.Of(s, new EntryAppended(s, round)) with { Tenant = TENANT })]));
    }
    await EraFixtures.FillToAsync(h, ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH, filler, delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);
    foreach (var stream in streams) {
      var status = await h.ArchiveWholeStreamAsync(h.Origin, stream);
      if (status != Whizbang.Core.Archival.ArchiveStatus.ARCHIVED) {
        throw new InvalidOperationException($"the origin did not archive {stream} to its objects: {status}");
      }
    }
    foreach (var stream in streams.Take(TENANT_STREAMS / 2)) {
      await EraFixtures.RollOffCarriedDetailAsync(h.Origin, stream);
    }
    return pair;
  }

  /// <summary>The shape of <see cref="DoubledBucketsPastAWalkTheUpgradeLeftUnfinished_AreRepaired_AndTheSealPassesThemAsync"/>.</summary>
  internal sealed record DoubledPastTheWalk(ConvergencePair Pair, IReadOnlyList<Guid> Doubled);

  /// <summary>
  /// The origin writes thirty ordinary streams, then three streams of one type in one tenant, all delivered. The consumer
  /// archives the three, their carried detail rolls off, a release before 1255 restores them (era "restored after roll-off
  /// under the legacy uncarry") and the consumer is upgraded. Its walk is left at the start of the store (as on a store too
  /// large to walk inside the upgrade) with one stream a pass, the framework index step has built its indexes, and the
  /// ledger holds the type row repair gave up on before the restore.
  /// </summary>
  internal static async Task<DoubledPastTheWalk> DoubledBucketsPastAnUnfinishedWalkAsync(
      string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) {
    string[] types = [ConvergenceEmit.TypeOf<EntryAppended>()];
    var pair = await ConvergencePair.CreateAsync("doubled-buckets-past-a-walk-the-upgrade-left-unfinished", connectionString, options,
      types, o => {
        o.MaxAuditWindowSequences = (int)WIDTH;
        o.DoubledDigestBucketRepair.ScanStreamsPerCycle = 1;
      });
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    // Stream ids in the walk's order (the database's uuid order): the ordinary streams first, the doubled ones last.
    var ids = Enumerable.Range(0, ORDINARY_STREAMS + DOUBLED_STREAMS).Select(_ => TrackedGuid.New().Value)
      .OrderBy(g => g.ToString("N"), StringComparer.Ordinal).ToArray();
    Guid[] ordinary = ids[..ORDINARY_STREAMS];
    Guid[] doubled = ids[ORDINARY_STREAMS..];
    var delivered = new List<Guid>();
    delivered.AddRange(await h.EmitAsync([.. ordinary.Select(s => ConvergenceEmit.Of(s, new EntryAppended(s, 0)))]));
    for (var round = 0; round < 2; round++) {
      delivered.AddRange(await h.EmitAsync([.. doubled.Select(s => ConvergenceEmit.Of(s, new EntryAppended(s, round)) with { Tenant = TENANT })]));
    }
    var fillers = TrackedGuid.New().Value;
    await EraFixtures.FillToAsync(h, ((await EraFixtures.OriginHeadAsync(h) / WIDTH) + 2) * WIDTH,
      n => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n)), delivered);
    _ = await h.DeliverAsync(delivered, withStreamVersion: true);

    foreach (var stream in doubled) {
      await EraFixtures.RestoreAfterRollOffUnderTheLegacyUncarryAsync(h, stream);
    }
    // The upgrade's walk did not get far on a large store: it starts again from the first stream and has marked nothing.
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'doubled_digest_scan_version';
      UPDATE wh_settings SET setting_value = '00000000-0000-0000-0000-000000000000' WHERE setting_key = 'doubled_digest_scan_cursor';
      DELETE FROM wh_doubled_digest_buckets;
      """);
    await _buildFrameworkIndexesAsync(h.Consumer);
    var head = await EraFixtures.OriginHeadAsync(h);
    await TwoServiceHarness.ExecuteAsync(h.Consumer, """
      INSERT INTO wh_integrity_ledger
        (origin_service_id, tenant_scope, event_type, stream_id, origin_lo, origin_hi, local_lo, local_hi,
         repair_attempts, first_seen_at, last_reported_at, last_repair_at, exhausted_at, window_from, window_until,
         is_deficit, deficit_events, given_up_rearms)
      VALUES (@o, @t, normalize_event_type(@ty), @z, 1, 2, 3, 4, 8, NOW() - INTERVAL '10 days', NOW() - INTERVAL '6 days', NOW() - INTERVAL '1 day',
              NOW() - INTERVAL '1 day', 0, @head, true, 2, 5)
      """, ("o", h.OriginId), ("t", TENANT), ("ty", types[0]), ("z", Guid.Empty), ("head", head + 1));
    return new DoubledPastTheWalk(pair, doubled);
  }

  /// <summary>
  /// The removed-row audit at its start on <paramref name="side"/>, and first in its order a group, of an origin no pair
  /// audits, whose check ends every time as a statement that ran out of time does (57014).
  /// </summary>
  private static async Task _auditMeetsAGroupItCannotCheckInTimeAsync(TwoServiceStore side) {
    await using var connection = new NpgsqlConnection(side.ConnectionString);
    await connection.OpenAsync();
    await using var read = new NpgsqlCommand(
      "SELECT pg_get_functiondef('wh_check_removed_row_group(uuid, text, text, timestamptz)'::regprocedure)", connection);
    var definition = (string)(await read.ExecuteScalarAsync())!;
    const string BODY = "BEGIN\n";
    var at = definition.IndexOf(BODY, StringComparison.Ordinal) + BODY.Length;
    await TwoServiceHarness.ExecuteAsync(side, definition.Insert(at,
      "IF p_type = 'Costly' THEN RAISE EXCEPTION 'canceling statement due to statement timeout' USING ERRCODE = '57014'; END IF;\n"));
    await TwoServiceHarness.ExecuteAsync(side, """
      INSERT INTO wh_digest_epoch_removed (origin_service_id, scope_tenant, event_type, epoch_id, removed_lo, removed_hi, removed_count, updated_at)
      VALUES ('00000000-0000-0000-0000-000000000001', '', 'Costly', 0, 1, 1, 1, NOW());
      UPDATE wh_settings SET setting_value = '0' WHERE setting_key = 'removed_row_check_version';
      UPDATE wh_settings SET setting_value = '[]' WHERE setting_key = 'removed_row_check_cursor';
      """);
  }

  /// <summary>The framework's concurrent indexes, built on one side as its index maintenance step builds them.</summary>
  private static async Task _buildFrameworkIndexesAsync(TwoServiceStore side) {
    await using var connection = new NpgsqlConnection(side.ConnectionString);
    await connection.OpenAsync();
    foreach (var index in ConcurrentIndexBuild.FrameworkIndexes.Where(i => i.Table == "wh_stream_digests")) {
      _ = await ConcurrentIndexBuild.EnsureAsync(connection, "public", index, 120);
    }
  }
}
