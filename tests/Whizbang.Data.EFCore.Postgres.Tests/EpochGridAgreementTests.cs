// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3157: the digest epoch grid is computed once in each language: <c>wh_epoch_of</c> and <c>wh_epoch_start</c> in SQL,
/// <see cref="IntegrityEpochGrid.EpochOf"/> and <see cref="IntegrityEpochGrid.EpochStart"/> in C#. They agree over
/// generated positions and widths, the no-position mark (-1) and the boundaries among them; and the SQL pair is inlined,
/// so the closure, the fold, the re-check and the type reads that ask it run without one call of either.
/// </summary>
/// <docs>resilience/stream-integrity#a-window-over-cut-history-follows-the-epochs</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/1442_TheEpochGridIsComputedOnce.sql</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityEpochGrid.cs</code-under-test>
[Category("Integration")]
[Category("Shard2")]
public class EpochGridAgreementTests : EFCoreTestBase {
  private const string NOW = "2026-06-01T12:00:00Z";
  private const string TYPE = "Contracts.EpochGridProbe";
  private const string LANE = "31570000-0000-4000-8000-0000000000aa";

  [Test]
  public async Task TheGrid_InSqlAndInCSharp_AgreesOverGeneratedPositionsAndWidthsAsync() {
    var random = new Random(3157);
    var cases = new List<(long Position, long Width)>();
    foreach (var width in new long[] { 1, 7, 10, 100, 100_000, random.NextInt64(2, 1_000_000) }) {
      foreach (var position in new long[] { -1, 0, 1, width - 1, width, width + 1, 2 * width, (1L << 40) + 3, random.NextInt64(0, 1_000_000_000) }) {
        cases.Add((position, width));
      }
    }
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "SELECT wh_epoch_of(t.p, t.w), wh_epoch_start(t.p, t.w) FROM unnest(@p, @w) WITH ORDINALITY AS t(p, w, n) ORDER BY t.n", connection);
    command.Parameters.Add(new NpgsqlParameter("p", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = cases.Select(c => c.Position).ToArray() });
    command.Parameters.Add(new NpgsqlParameter("w", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = cases.Select(c => c.Width).ToArray() });
    var bySql = new List<(long Epoch, long Start)>();
    await using (var reader = await command.ExecuteReaderAsync()) {
      while (await reader.ReadAsync()) {
        bySql.Add((reader.GetInt64(0), reader.GetInt64(1)));
      }
    }

    var byCSharp = cases.ConvertAll(c => (IntegrityEpochGrid.EpochOf(c.Position, c.Width), IntegrityEpochGrid.EpochStart(c.Position, c.Width)));

    await Assert.That(bySql).IsEquivalentTo(byCSharp, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because($"the grid is one rule in both languages, over {cases.Count} positions and widths");
  }

  [Test]
  public async Task TheGridFunctions_AreInlined_NeverCalledByTheEpochPathsAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await _executeAsync(connection, null, """
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description)
      VALUES ('integrity_epoch_width', '100', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    // A received lane: every event the store holds from an origin makes the lane, with no digest bucket needed.
    var n = 0;
    foreach (var position in new long[] { 5, 105, 205, 305, 450 }) {
      n++;
      await _executeAsync(connection, null, $"""
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version, commit_sequence, flags, created_at,
           origin_service_id, origin_commit_sequence)
        VALUES ('31570000-0000-4000-8000-{n:x12}', '31570000-0000-4000-8000-000000000000', '31570000-0000-4000-8000-000000000000',
                'TestAggregate', '{TYPE}', 'null'::jsonb, {n}, nextval('wh_commit_seq'), 0, '{NOW}'::timestamptz - interval '2 hours',
                '{LANE}', {position})
        """);
    }
    await using var transaction = await InlinedFunctionCalls.BeginAsync(connection);

    await _executeAsync(connection, transaction, $"SELECT * FROM wh_close_digest_epochs('{NOW}', 3600, 10)");
    await _executeAsync(connection, transaction, $"SELECT * FROM wh_recheck_digest_epochs('{NOW}', 3600, 10, NULL, 0, TRUE)");
    await _executeAsync(connection, transaction, $"SELECT * FROM compute_type_digests_epoch_window('{LANE}', NULL, 50, 460, '{NOW}', 3600)");
    await _executeAsync(connection, transaction, $"SELECT * FROM compute_type_digests_epoch('{LANE}', NULL, '{NOW}', 3600)");
    await _executeAsync(connection, transaction, $"SELECT * FROM wh_integrity_seal_reading(NULL, 0, '{NOW}', 10)");
    var calls = await InlinedFunctionCalls.CountAsync(connection, transaction,
      "wh_epoch_of", "wh_epoch_start", "wh_close_digest_epochs", "_wh_read_epoch_buckets", "compute_type_digests_epoch_window");

    await Assert.That(calls["wh_close_digest_epochs"]).IsGreaterThan(0L).Because("precondition: calls are tracked");
    await Assert.That(calls["_wh_read_epoch_buckets"]).IsGreaterThan(0L).Because("precondition: the epochs were read");
    await Assert.That(calls["compute_type_digests_epoch_window"]).IsGreaterThan(0L);
    await Assert.That((calls["wh_epoch_of"], calls["wh_epoch_start"])).IsEqualTo((0L, 0L))
      .Because("the grid's two functions are inlined into every caller: their arithmetic is in the plan, never a call");
  }

  private static async Task _executeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql) {
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    await command.ExecuteNonQueryAsync();
  }
}
