// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3085, against real Postgres: a table that holds few rows and a large out-of-line (TOAST) relation is a rewrite
/// candidate. The dead-letter store keeps whole envelopes, so a purge of large ones leaves their TOAST space behind, and
/// the table, small in rows, never reached the detector's row floor (<c>table_rewrite_min_rows</c>), so nothing returned
/// it. A table at or above <c>table_rewrite_min_bytes</c> in all is now measured whatever its row count.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1331_ASmallTableHoldingLargeSpaceIsMeasuredForRewrite.sql</code-under-test>
/// <docs>operations/infrastructure/storage-maintenance#how-bloat-is-measured</docs>
[Category("Shard5")]
public class TableRewriteDetectionSqlTests : EFCoreTestBase {
  /// <summary>Waits for deleted rows to become removable, so it needs a cleanup horizon no other test holds (#3257).</summary>
  protected internal override bool UsesTheCleanupHorizonServer => true;

  private const string DEAD_LETTERS = "wh_dead_letters";
  private const int PURGED = 1200;
  private const int KEPT = 20;

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(WorkCoordinationDbContext ctx) =>
    new(ctx, Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions());

  private async Task _executeAsync(string sql, CancellationToken cancellationToken) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync(cancellationToken);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    await cmd.ExecuteNonQueryAsync(cancellationToken);
  }

  /// <summary>
  /// <see cref="PURGED"/> dead letters whose envelopes are stored out of line (about 8 kB of incompressible text each),
  /// then <see cref="KEPT"/> more after them, so their chunks sit at the end of the TOAST relation and a VACUUM cannot
  /// truncate it; then the first ones are purged and the table vacuumed, as the retention purge and autovacuum leave it.
  /// </summary>
  private async Task _purgeLargeEnvelopesAsync(CancellationToken cancellationToken) {
    await _executeAsync($"""
      ALTER TABLE {DEAD_LETTERS} SET (autovacuum_enabled = false, toast.autovacuum_enabled = false);
      INSERT INTO {DEAD_LETTERS}
        (dead_letter_id, source_table, source_id, message_type, envelope, failure_reason, attempts_when_dlq, generation)
      SELECT gen_random_uuid(), 'wh_outbox', gen_random_uuid(), 'Probe.Large, Probe',
             jsonb_build_object('p', (SELECT string_agg(md5(random()::TEXT || g || h), '') FROM generate_series(1, 250) h)),
             5, 1, CASE WHEN g <= {PURGED} THEN 'purged' ELSE 'kept' END
      FROM generate_series(1, {PURGED + KEPT}) g;
      DELETE FROM {DEAD_LETTERS} WHERE generation = 'purged';
      """, cancellationToken);
    await using (var conn = new NpgsqlConnection(ConnectionString)) {
      await conn.OpenAsync(cancellationToken);
      await TableBloat.WaitUntilTheDeletedRowsAreRemovableAsync(conn, cancellationToken);
    }
    await _executeAsync($"VACUUM ANALYZE {DEAD_LETTERS}", cancellationToken);
  }

  [Test]
  [Timeout(180000)]
  public async Task ADeadLetterTableWhosePurgedEnvelopesLeftToast_IsACandidateAsync(CancellationToken cancellationToken) {
    await _purgeLargeEnvelopesAsync(cancellationToken);
    await _executeAsync($"""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('{TableRewriteSettings.MIN_BYTES_KEY}', '1048576', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """, cancellationToken);
    await using var ctx = CreateDbContext();

    var candidates = await _coordinator(ctx).GetTablesNeedingRewriteAsync(cancellationToken);

    var candidate = candidates.Where(c => c.TableName == DEAD_LETTERS).Cast<Whizbang.Core.Messaging.TableRewriteCandidate?>().SingleOrDefault();
    await Assert.That(candidate.HasValue).IsTrue()
      .Because($"{KEPT} live rows hold a TOAST relation the purged envelopes left, and only a rewrite returns that space");
    await Assert.That(candidate!.Value.BloatRatio).IsGreaterThanOrEqualTo(TableRewriteSettings.DEFAULT_BLOAT_THRESHOLD);
  }

  [Test]
  [Timeout(180000)]
  public async Task ASmallTableBelowTheByteFloor_IsStillNotMeasuredAsync(CancellationToken cancellationToken) {
    await _purgeLargeEnvelopesAsync(cancellationToken);
    await using var ctx = CreateDbContext();

    var candidates = await _coordinator(ctx).GetTablesNeedingRewriteAsync(cancellationToken);

    await Assert.That(candidates.Any(c => c.TableName == DEAD_LETTERS)).IsFalse()
      .Because($"under {TableRewriteSettings.DEFAULT_MIN_BYTES} bytes in all, a table of so few rows is page overhead, not reclaimable space");
  }
}
