// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3236 in the convergence harness: an update of a column a sealed digest epoch folds, made by the engine's own
/// mechanism, must leave the pair converging. The superseding history reconcile stamps keys on history both sides sealed
/// before the type was declared superseding; the stamp changes what the epoch folds, and the pair converges only when
/// the store refolds the sealed epochs the update changed (migration 1620).
/// </summary>
/// <docs>resilience/stream-integrity#every-column-the-fold-reads</docs>
[Category("Integration")]
[Category("Shard14")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceSealedEpochFoldedColumnTests : EFCoreTestBase {
  private const string SCENARIO = "superseding-history-sealed-before-its-declaration";

  [Test]
  public async Task SupersedingHistorySealedBeforeItsDeclaration_IsStampedIntoSealedEpochs_AndThePairConvergesAsync() {
    var scenario = ConvergenceScenarios.All.Single(s => s.Name == SCENARIO);
    await using var pair = await scenario.BuildAsync(ConnectionString, DbContextOptions);

    var result = await ConvergenceRunner.RunAsync(pair);

    var originKeyed = await _keyedInASealedEpochAsync(pair.Harness.Origin);
    var originStale = await _sealedEpochsWhoseFoldDiffersAsync(pair.Harness.Origin);
    var consumerKeyed = await _keyedInASealedEpochAsync(pair.Harness.Consumer);
    var consumerStale = await _sealedEpochsWhoseFoldDiffersAsync(pair.Harness.Consumer);
    var seen = $"origin keyed {originKeyed} stale {originStale} [{await _staleEpochsAsync(pair.Harness.Origin)}]; "
      + $"consumer keyed {consumerKeyed} stale {consumerStale} [{await _staleEpochsAsync(pair.Harness.Consumer)}]; verdict {result.Verdict}";

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"{scenario.Name} converges once {scenario.Issues} lands; until then {scenario.FailsTodayBecause} ({seen})\n{result.Report}");
    await Assert.That((originKeyed, consumerKeyed)).IsEqualTo((3L, 3L))
      .Because($"setup: each side's reconcile stamped every event's key into an epoch its lane had sealed ({seen})");
    await Assert.That((originStale, consumerStale)).IsEqualTo((0L, 0L))
      .Because($"every sealed epoch on either side equals a fresh fold of its rows once the stamp is refolded ({seen})\n{result.Report}");
  }

  /// <summary>The scenario's superseding events that carry a key and sit in an epoch at or below their lane's frontier.</summary>
  private static async Task<long> _keyedInASealedEpochAsync(TwoServiceStore store) {
    await using var conn = new NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM wh_event_store es
      JOIN wh_digest_epoch_frontiers f ON f.origin_service_id = COALESCE(es.origin_service_id, '00000000-0000-0000-0000-000000000000')
      WHERE es.event_type = @t AND es.supersede_key IS NOT NULL
        AND CASE WHEN es.origin_service_id IS NULL THEN es.commit_sequence ELSE es.origin_commit_sequence END / f.epoch_width
            <= f.closed_through_epoch
      """;
    cmd.Parameters.AddWithValue("t", ConvergenceEmit.TypeOf<ItemSettingChanged>());
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The sealed epochs of every lane whose stored fold differs from the canonical fold of the store, as
  /// "lane:epoch stored [..] fresh [..]" each, so a failure names them.</summary>
  private static async Task<string> _staleEpochsAsync(TwoServiceStore store) {
    await using var conn = new NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT COALESCE(string_agg(f.origin_service_id || ':' || e.epoch || ' stored ' || COALESCE(st.v, '-') || ' fresh ' || COALESCE(fr.v, '-'), '; '), '')
      FROM wh_digest_epoch_frontiers f
      CROSS JOIN LATERAL generate_series(0, f.closed_through_epoch) AS e(epoch)
      CROSS JOIN LATERAL (SELECT string_agg((de.event_type, de.digest_lo, de.event_count)::text, ',' ORDER BY de.scope_tenant, de.event_type) AS v
                          FROM wh_digest_epochs de WHERE de.origin_service_id = f.origin_service_id AND de.epoch_id = e.epoch) st
      CROSS JOIN LATERAL (SELECT string_agg((b.b_type, b.b_lo, b.b_cnt)::text, ',' ORDER BY b.b_tenant, b.b_type) AS v
                          FROM _wh_epoch_buckets(f.origin_service_id, e.epoch, f.epoch_width) b) fr
      WHERE st.v IS DISTINCT FROM fr.v
      """;
    return (string)(await cmd.ExecuteScalarAsync())!;
  }

  /// <summary>The sealed epochs of every lane whose stored fold differs from the canonical fold of the store.</summary>
  private static async Task<long> _sealedEpochsWhoseFoldDiffersAsync(TwoServiceStore store) {
    await using var conn = new NpgsqlConnection(store.ConnectionString);
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
      SELECT count(*) FROM wh_digest_epoch_frontiers f
      CROSS JOIN LATERAL generate_series(0, f.closed_through_epoch) AS e(epoch)
      WHERE (SELECT array_agg((de.scope_tenant, de.event_type, de.digest_lo, de.digest_hi, de.event_count)::text
                              ORDER BY de.scope_tenant, de.event_type)
             FROM wh_digest_epochs de WHERE de.origin_service_id = f.origin_service_id AND de.epoch_id = e.epoch)
        IS DISTINCT FROM
            (SELECT array_agg((b.b_tenant, b.b_type, b.b_lo, b.b_hi, b.b_cnt)::text ORDER BY b.b_tenant, b.b_type)
             FROM _wh_epoch_buckets(f.origin_service_id, e.epoch, f.epoch_width) b)
      """;
    return (long)(await cmd.ExecuteScalarAsync())!;
  }
}
