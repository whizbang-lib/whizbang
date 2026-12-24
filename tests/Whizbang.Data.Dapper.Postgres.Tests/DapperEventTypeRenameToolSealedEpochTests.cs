// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Dapper;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.Dapper.Postgres.Tests;

// The Rename/ExecuteAsync apply path is [Obsolete] (superseded by the ledger-aware reconcile), but it still ships, so this
// test locks in that what it writes keeps every sealed digest epoch true.
#pragma warning disable CS0618

/// <summary>
/// #3236: the rename tool rewrites the event store's <c>event_type</c>, which every digest epoch folds by. A sealed epoch
/// whose events it renames is refolded at the tool's commit (migration 1620), so it still equals a fresh fold of its rows;
/// before, the epoch kept counting the old type and every comparison against it saw a deficit and a surplus.
/// </summary>
/// <docs>resilience/stream-integrity#what-keeps-a-seal-true</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperEventTypeRenameTool.cs</code-under-test>
public class DapperEventTypeRenameToolSealedEpochTests : PostgresTestBase {
  private const string FORMER = "Whizbang.Tests.RenameSealedFormerEvent";
  private const string CURRENT = "Whizbang.Tests.RenameSealedCurrentEvent";
  private const string ASSEMBLY = "Whizbang.Tests";

  [Test]
  public async Task TheRenameTool_RunOnASealedEpoch_LeavesItEqualToAFreshFoldAsync() {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    var origin = TrackedGuid.New().Value;
    await connection.ExecuteAsync("""
      INSERT INTO wh_settings (setting_key, setting_value, value_type, description) VALUES ('integrity_epoch_width', '10', 'integer', 'test')
      ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value
      """);
    foreach (var seq in new long[] { 1, 2, 15, 25 }) {
      var id = TrackedGuid.New().Value;
      await connection.ExecuteAsync("""
        INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, version, event_type, flags, created_at,
                                    origin_service_id, origin_commit_sequence)
        VALUES (@id, @id, @id, 'TestAggregate', 1, @type, 0, NOW() - INTERVAL '2 hours', @origin, @seq)
        """, new { id, type = $"{FORMER}, {ASSEMBLY}", origin, seq });
    }
    await connection.ExecuteAsync("SELECT close_digest_epochs(NOW(), 3600, 100)");
    await Assert.That(await _typesAsync(connection, origin, 0)).IsEqualTo($"{FORMER}, {ASSEMBLY}")
      .Because("setup: epoch 0 is sealed counting the events under their former type");

    var tool = new DapperEventTypeRenameTool(new Catalog(), ConnectionFactory);
    tool.Rename(FORMER, CURRENT);
    await tool.ExecuteAsync();

    await Assert.That(await _typesAsync(connection, origin, 0)).IsEqualTo($"{CURRENT}, {ASSEMBLY}")
      .Because("the sealed epoch counts the renamed events under the type they now carry");
    foreach (var epoch in new long[] { 0, 1 }) {
      await Assert.That(await connection.ExecuteScalarAsync<bool>("""
          SELECT (SELECT array_agg((de.scope_tenant, de.event_type, de.digest_lo, de.digest_hi, de.event_count)::text
                                   ORDER BY de.scope_tenant, de.event_type)
                  FROM wh_digest_epochs de WHERE de.origin_service_id = @origin AND de.epoch_id = @epoch)
            IS NOT DISTINCT FROM
                 (SELECT array_agg((b.b_tenant, b.b_type, b.b_lo, b.b_hi, b.b_cnt)::text ORDER BY b.b_tenant, b.b_type)
                  FROM _wh_epoch_buckets(@origin, @epoch, 10) b)
          """, new { origin, epoch }))
        .IsTrue().Because("a sealed epoch must equal a fresh fold of the events it covers, or every audit against it mismatches");
    }
  }

  private static Task<string?> _typesAsync(NpgsqlConnection connection, Guid origin, long epoch) =>
    connection.ExecuteScalarAsync<string?>(
      "SELECT string_agg(DISTINCT event_type, '|') FROM wh_digest_epochs WHERE origin_service_id = @origin AND epoch_id = @epoch",
      new { origin, epoch });

  /// <summary>A catalog that carries no type, so a manual rename keeps the stored assembly.</summary>
  private sealed class Catalog : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => [];
  }
}
