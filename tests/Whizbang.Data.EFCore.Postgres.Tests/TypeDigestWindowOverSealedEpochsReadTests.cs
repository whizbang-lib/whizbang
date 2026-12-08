// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A type-level window over sealed epochs reads the event store only outside them. The window's sealed epochs are
/// answered from their stored digests (<c>wh_digest_epochs</c>), and only the positions outside them fold live: the low
/// fringe below the first whole epoch, and what lies above the last sealed one. The live fold read the window's every row
/// and dropped the sealed ones afterwards, so an answer over sealed history cost the window's width in event-store reads
/// although none of them was folded: an origin answering wide windows over its sealed history read every row of them.
/// </summary>
/// <remarks>
/// Each test seeds 20,000 events of this service's own lane, seals them into epochs 1,000 positions wide, and counts the
/// event-store rows one call reads in its own transaction (<c>pg_stat_xact_user_tables</c>), under the generic plan a
/// function's queries settle on after a few calls. The answer is also compared with the same window folded live (every
/// epoch hidden), so the epochs serve the same digests.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1037_ATypeWindowReadsOnlyThePositionsItFoldsLive.sql</code-under-test>
/// <docs>resilience/stream-integrity#windowed-manifests</docs>
[Category("Integration")]
[Category("Shard5")]
public class TypeDigestWindowOverSealedEpochsReadTests : EFCoreTestBase {
  private const int LANE_ROWS = 20_000;
  private const int EPOCH_WIDTH = 1_000;

  /// <summary>
  /// An aligned window (the start and end on epoch boundaries, as an origin answers an asker that aligns) whose epochs are
  /// all sealed folds nothing live, so it reads no more than a few rows, against the 10,000 it spans.
  /// </summary>
  [Test]
  public async Task AnAlignedWindowOverSealedEpochs_ReadsNoEventsAsync() {
    await _seedAndSealAsync();

    var (read, answer) = await _foldAsync(2_000, 12_000, hideEpochs: false);
    var (_, live) = await _foldAsync(2_000, 12_000, hideEpochs: true);

    await Assert.That(answer).IsEqualTo(live).Because("the sealed epochs answer what folding the window live answers");
    await Assert.That(read).IsLessThan(EPOCH_WIDTH / 10)
      .Because($"every position of the 10,000-position window lies in a sealed epoch, so none is read ({read} were)");
  }

  /// <summary>
  /// A window that starts and ends inside an epoch (an asker on a release before the epoch-aligned ask) folds its two
  /// fringes live, 500 positions each, and reads those alone, not the 9,000 it spans.
  /// </summary>
  [Test]
  public async Task AnUnalignedWindowOverSealedEpochs_ReadsOnlyItsFringesAsync() {
    await _seedAndSealAsync();

    var (read, answer) = await _foldAsync(2_500, 11_500, hideEpochs: false);
    var (_, live) = await _foldAsync(2_500, 11_500, hideEpochs: true);

    await Assert.That(answer).IsEqualTo(live).Because("the sealed epochs and the fringes answer what folding the window live answers");
    await Assert.That(read).IsLessThan(2 * EPOCH_WIDTH)
      .Because($"only the fringes [2,500, 3,000) and [11,000, 11,500) fold live, 1,000 positions ({read} were read)");
  }

  /// <summary>A window above the last sealed epoch folds live whole: the read is the window, as before.</summary>
  [Test]
  public async Task AWindowAboveTheSealedEpochs_FoldsLive_AndAnswersAsTheLiveFoldAsync() {
    await _seedAndSealAsync();
    var frontier = await _frontierAsync();
    var since = (frontier + 1) * EPOCH_WIDTH;

    var (read, answer) = await _foldAsync(since, LANE_ROWS + 1, hideEpochs: false);
    var (_, live) = await _foldAsync(since, LANE_ROWS + 1, hideEpochs: true);

    await Assert.That(answer).IsEqualTo(live);
    await Assert.That(read).IsGreaterThanOrEqualTo(LANE_ROWS + 1 - since)
      .Because("no epoch above the frontier is sealed, so the window folds every one of its events live");
  }

  /// <summary>Seeds the local lane (positions 1 to 20,000, all settled) and seals it into epochs 1,000 wide.</summary>
  private async Task _seedAndSealAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var seed = connection.CreateCommand();
    seed.CommandText = """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', @width, 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value;
      -- The lane's frontier, as the sealing pins it on first contact with a lane it finds through its digests.
      INSERT INTO wh_digest_epoch_frontiers (origin_service_id, closed_through_epoch, epoch_width, updated_at)
      VALUES ('00000000-0000-0000-0000-000000000000', -1, @width::bigint, NOW())
      ON CONFLICT (origin_service_id) DO NOTHING;
      INSERT INTO wh_event_store
        (event_id, stream_id, aggregate_id, aggregate_type, event_type, version, commit_sequence, flags, created_at,
         scope, origin_service_id, origin_commit_sequence)
      SELECT x.id, x.id, x.id, 'Probe',
             normalize_event_type(CASE WHEN g % 3 = 0 THEN 'Contracts.ProbeA, Contracts' ELSE 'Contracts.ProbeB, Contracts' END),
             1, g, 0, NOW() - interval '1 day', jsonb_build_object('t', 'tenant-' || (g % 2)), NULL, NULL
      FROM generate_series(1, @rows) AS g, LATERAL (SELECT gen_random_uuid() AS id, g AS n) x;
      ANALYZE wh_event_store;
      SELECT close_digest_epochs(NOW(), 0, 1000);
      """;
    seed.Parameters.AddWithValue("width", EPOCH_WIDTH.ToString(CultureInfo.InvariantCulture));
    seed.Parameters.AddWithValue("rows", LANE_ROWS);
    seed.CommandTimeout = 300;
    await seed.ExecuteNonQueryAsync();
    await Assert.That(await _frontierAsync()).IsGreaterThanOrEqualTo(11L)
      .Because("the precondition: the epochs the windows span are sealed");
  }

  private async Task<long> _frontierAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var cmd = connection.CreateCommand();
    cmd.CommandText = """
      SELECT closed_through_epoch FROM wh_digest_epoch_frontiers
      WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'
      """;
    return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? -1L, CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Folds the local lane's window <c>[since, until)</c> in a transaction of its own, under the generic plan, and returns
  /// the event-store rows it read and its answer. With <paramref name="hideEpochs"/>, the lane's frontier is removed first
  /// (and restored by the rollback), so the window folds live whole.
  /// </summary>
  private async Task<(long Read, string Answer)> _foldAsync(long since, long until, bool hideEpochs) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    await using (var setup = connection.CreateCommand()) {
      setup.Transaction = transaction;
      setup.CommandText = "SET LOCAL plan_cache_mode = force_generic_plan"
        + (hideEpochs ? "; DELETE FROM wh_digest_epoch_frontiers WHERE origin_service_id = '00000000-0000-0000-0000-000000000000'" : "");
      await setup.ExecuteNonQueryAsync();
    }
    var before = await _readSoFarAsync(connection, transaction);
    string answer;
    await using (var fold = connection.CreateCommand()) {
      fold.Transaction = transaction;
      fold.CommandText = """
        SELECT COALESCE(string_agg(tenant || '|' || event_type || '|' || digest_lo || '|' || digest_hi || '|' || event_count,
                                   ';' ORDER BY tenant, event_type), '')
        FROM compute_type_digests_epoch_window(NULL, NULL, @since, @until, NOW(), 0)
        """;
      fold.Parameters.AddWithValue(nameof(since), since);
      fold.Parameters.AddWithValue(nameof(until), until);
      answer = (string)(await fold.ExecuteScalarAsync())!;
    }
    var read = await _readSoFarAsync(connection, transaction) - before;
    await transaction.RollbackAsync();
    return (read, answer);
  }

  /// <summary>The event-store rows this transaction has read so far: sequentially scanned plus fetched through an index.</summary>
  private static async Task<long> _readSoFarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction) {
    await using var stats = connection.CreateCommand();
    stats.Transaction = transaction;
    stats.CommandText = """
      SELECT COALESCE(SUM(COALESCE(seq_tup_read, 0) + COALESCE(idx_tup_fetch, 0)), 0)::bigint
      FROM pg_stat_xact_user_tables WHERE relname = 'wh_event_store'
      """;
    return (long)(await stats.ExecuteScalarAsync() ?? 0L);
  }
}
