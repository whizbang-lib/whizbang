// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;

namespace Whizbang.Data.EFCore.Postgres.Tests.Migrations;

/// <summary>
/// #3010: 1176 shipped twice; the second in run order is renumbered 1177. A database that applied it as 1176 (simulated
/// here by naming its ledger row the old way) starts this release: the schema pass carries the row over to the new name
/// before it reads the ledger, so the file is not applied again, nothing after it re-runs through the redefinition
/// closure, and the row keeps its hash, who applied it (what the startup gate reads, so no older instance reads it as a
/// change a newer release made) and how it is reversed.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/Templates/DbContextSchemaExtensionTemplate.cs</code-under-test>
/// <docs>operations/infrastructure/migrations#a-renumbered-migration</docs>
[Category("Integration")]
[Category("Shard5")]
public class MigrationFileRenameSqlTests : EFCoreTestBase {
  private const string OLD_NAME = "1176_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql";
  private const string NEW_NAME = "1177_AnEventPurgedBeforeItsPositionWasKeptIsPlacedByVerification.sql";
  private const string ROW = "content_hash, applied_version_id, reversal, down_sql, status, status_description";

  private sealed record LedgerRow(string Hash, int? AppliedBy, string? Reversal, string? DownSql, short Status, string? Description);

  [Test]
  public async Task ADatabaseThatAppliedTheOldName_KeepsItsRowUnderTheNewName_AndAppliesNothingAgainAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var applied = await _rowAsync(conn, NEW_NAME);
    await Assert.That(applied).IsNotNull().Because("precondition: this build applied the renamed file under its new name");
    var later = await _rowAsync(conn, "1301_AParkedWalkWakesForEveryEventTheCheckpointCounts.sql");
    await _execAsync(conn, "UPDATE wh_schema_migrations SET file_name = @old WHERE file_name = @new");

    await using (var context = new WorkCoordinationDbContext(DbContextOptions)) {
      await context.EnsureWhizbangDatabaseInitializedAsync();
    }

    await Assert.That(await _rowAsync(conn, OLD_NAME)).IsNull().Because("no row is left under a name no build defines");
    await Assert.That(await _rowAsync(conn, NEW_NAME)).IsEqualTo(applied)
      .Because("the row is carried over whole: its hash, who applied it, its reversal and its status; the file did not run again");
    await Assert.That(await _rowAsync(conn, "1301_AParkedWalkWakesForEveryEventTheCheckpointCounts.sql")).IsEqualTo(later)
      .Because("nothing later re-ran through the redefinition closure");
  }

  private static async Task<LedgerRow?> _rowAsync(NpgsqlConnection conn, string name) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT {ROW} FROM wh_schema_migrations WHERE file_name = @name";
    cmd.Parameters.AddWithValue(nameof(name), name);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync()) {
      return null;
    }
    return new LedgerRow(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt16(4), reader.IsDBNull(5) ? null : reader.GetString(5));
  }

  private static async Task _execAsync(NpgsqlConnection conn, string sql) {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue("old", OLD_NAME);
    cmd.Parameters.AddWithValue("new", NEW_NAME);
    _ = await cmd.ExecuteNonQueryAsync();
  }
}
