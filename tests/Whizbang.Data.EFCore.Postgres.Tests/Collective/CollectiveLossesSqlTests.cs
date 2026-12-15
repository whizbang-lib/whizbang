// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Collective;

/// <summary>
/// The statement that finds and records the collectives applied before stamping whose payload is gone (#3031, the owner's
/// option b): an unstamped apply of the model's handlers whose collective the replay did not read and no table holds,
/// recorded once on its apply; one with no tenant taken as a tenant's only when that tenant has a deleted collective archive.
/// </summary>
/// <docs>fundamentals/messaging/collective-events#a-collective-whose-payload-is-gone</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Collective/CollectiveLosses.cs</code-under-test>
[Category("Integration")]
[Category("CollectiveEvents")]
[Category("Shard3")]
public class CollectiveLossesSqlTests : EFCoreTestBase {
  private const string KEY = "Losses.Apply:Model";
  private const string TYPE = "Tests.LostBonus";

  [Test]
  public async Task Losses_AreTheUnstampedAppliesNothingHolds_RecordedOnce_ATenantlessOneOnlyWhereAnArchiveWasDeletedAsync() {
    var tenant = "tenant-" + Guid.CreateVersion7().ToString("N")[..8];
    var (lost, tenantless, read, hot, archived, stamped) = (
      Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var lostApply = await _applyAsync(lost, tenant, stamped: false);
    var tenantlessApply = await _applyAsync(tenantless, null, stamped: false);
    _ = await _applyAsync(read, tenant, stamped: false);
    _ = await _applyAsync(hot, tenant, stamped: false);
    _ = await _applyAsync(archived, tenant, stamped: false);
    _ = await _applyAsync(stamped, tenant, stamped: true);
    await _executeAsync("INSERT INTO wh_event_store (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
      + "VALUES (@e, @e, @e, 'Collective', 'Tests.LostBonus, Tests', 1)", ("e", hot));
    await _executeAsync("INSERT INTO wh_event_archive (event_id, stream_id, aggregate_id, aggregate_type, event_type, version) "
      + "VALUES (@e, @e, @e, 'Collective', 'Tests.LostBonus, Tests', 1)", ("e", archived));

    var beforeAnyDeletion = await _lossesAsync(tenant, read);
    await _executeAsync("INSERT INTO wh_stream_lifecycle (stream_id, state, stream_type, tenant, first_appended_at, last_appended_bucket, "
      + "last_version, archive_deleted_at) VALUES (@s, 'Archived', @t, @tenant, NOW(), NOW(), 1, NOW())",
      ("s", Guid.CreateVersion7()), ("t", TYPE), ("tenant", tenant));
    var afterADeletion = await _lossesAsync(tenant, read);
    var ofNoTenant = await _lossesAsync(null, read);

    await Assert.That(beforeAnyDeletion).IsEquivalentTo(new[] { new CollectiveLossRow(lostApply, lost, KEY, tenant, RecordedNow: true) })
      .Because("read, hot, archived or stamped is not lost; an apply with no tenant is no tenant's without a deleted archive");
    await Assert.That(afterADeletion).IsEquivalentTo(new[] {
      new CollectiveLossRow(lostApply, lost, KEY, tenant, RecordedNow: false),
      new CollectiveLossRow(tenantlessApply, tenantless, KEY, null, RecordedNow: true),
    }, TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("each is recorded once, by the read that first finds it");
    await Assert.That(ofNoTenant).IsEquivalentTo(new[] { new CollectiveLossRow(tenantlessApply, tenantless, KEY, null, RecordedNow: false) })
      .Because("a row of no tenant takes the applies of no tenant");
  }

  private Task<IReadOnlyList<CollectiveLossRow>> _lossesAsync(string? tenant, Guid read) =>
    CollectiveLosses.RecordAsync(
      new PostgresArchiveConnection(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync, Schema: null),
      new CollectiveLossQuery([KEY], [TYPE], tenant, [read]), CancellationToken.None);

  private async Task<long> _applyAsync(Guid eventId, string? tenant, bool stamped) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "INSERT INTO wh_collective_apply_progress (event_id, entry_key, completed, applied_at, stamped, tenant) "
      + "VALUES (@e, @k, true, now(), @s, @t) RETURNING apply_id", connection);
    command.Parameters.AddWithValue("e", eventId);
    command.Parameters.AddWithValue("k", KEY);
    command.Parameters.AddWithValue("s", stamped);
    command.Parameters.Add(new NpgsqlParameter("t", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)tenant ?? DBNull.Value });
    return (long)(await command.ExecuteScalarAsync())!;
  }

  private async Task _executeAsync(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    await command.ExecuteNonQueryAsync();
  }
}
