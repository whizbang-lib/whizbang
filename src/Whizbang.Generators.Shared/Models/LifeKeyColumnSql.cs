// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Generators.Shared.Models;

/// <summary>
/// The SQL that adds a perspective table's key column <c>deleted_id</c> to a table an earlier release created, for both
/// schema generators.
/// </summary>
/// <remarks>
/// <para>
/// The column is added with its constant default, so every row reads as live at once and no row is rewritten. PostgreSQL
/// keeps that default in the catalog and never writes it into the older rows, and pg_squeeze indexed such rows as empty
/// (#3442). It writes every column out when the table has a dropped column, so an empty one is added and dropped in the same
/// transaction, under the lock the column's own addition holds already.
/// </para>
/// <para>
/// Only when the column was really added, and only when the table has no dropped column yet: a dropped column counts toward
/// the 1,600 a table may have and never goes away, so a start that finds the column there adds nothing and takes no lock.
/// </para>
/// </remarks>
/// <docs>operations/infrastructure/storage-maintenance#blank-index-entries</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:TheSchemaPass_LeavesAnEarlierReleasesTableSafeToSqueeze_AndNoLaterStartAddsAColumnAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Perspectives/DapperMixedCaseColumnsTests.cs:TheSchema_LeavesAnEarlierReleasesTableSafeToSqueeze_AndApplyingItAgainAddsNoColumnAsync</tests>
public static class LifeKeyColumnSql {
  /// <summary>Adds the column when the table lacks it, and leaves the table safe to squeeze.</summary>
  /// <param name="table">The table as the generated SQL names it.</param>
  /// <param name="liveKeyLiteral">The live record's key as a SQL literal.</param>
  /// <returns>One statement.</returns>
  public static string Add(string table, string liveKeyLiteral) => $"""
    DO $wb$
    BEGIN
      IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = '{table}'::regclass AND attname = 'deleted_id' AND NOT attisdropped) THEN
        ALTER TABLE {table} ADD COLUMN deleted_id UUID NOT NULL DEFAULT {liveKeyLiteral};
        IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = '{table}'::regclass AND attnum > 0 AND attisdropped) THEN
          ALTER TABLE {table} ADD COLUMN wh_squeeze_guard INT;
          ALTER TABLE {table} DROP COLUMN wh_squeeze_guard;
        END IF;
      END IF;
    END
    $wb$;
    """;
}
