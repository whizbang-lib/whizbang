// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using NpgsqlTypes;

namespace Whizbang.Data.Postgres.Collective;

/// <summary>
/// What a purge removes of a record's collective state (#3028 D15, addendum A.1): a purged record is out of its model's
/// dataset for good, so its stamps (every life's, hot or archived with their anchors, D4) and its absences go with it. A
/// record a later event starts again is a new life, which no apply reached and none is pending for (H48).
/// </summary>
/// <docs>fundamentals/messaging/collective-events#absences</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveCoverageAbsenceTests.cs:H48_PurgeThenResurrect_NoCatchUp_AndThePurgeRemovesTheStampsAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/CollectiveStampingRetentionTests.cs:H24_ErasureOfAStampedStream_RemovesItsStampsAsync</tests>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/Collective/DapperCollectivePurgeStampsTests.cs:APurge_RemovesTheRecordsStamps_AndUnderAStaleFenceRemovesNothingAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "Only identifiers quoted by PgIdentifier and the caller's own id expression are formatted in; every value is a bound parameter.")]
public static class CollectivePurgeSql {
  /// <summary>The name of the model parameter <see cref="Ctes"/> reads, without its <c>@</c>.</summary>
  public const string MODEL = "wc_model";

  /// <summary>
  /// Three data-modifying common table expressions, comma separated, that delete the stamps (hot, and archived with their
  /// anchors, #3028 D4) and absences of the records <paramref name="rowIds"/> names: they run with the statement whether
  /// or not it reads them.
  /// </summary>
  /// <param name="schema">The schema of the collective tables, or null for unqualified names.</param>
  /// <param name="rowIds">The right side of a comparison with a record id: <c>= @id</c> or <c>= ANY(@ids)</c>.</param>
  /// <returns>The expressions.</returns>
  public static string Ctes(string? schema, string rowIds) {
    ArgumentException.ThrowIfNullOrWhiteSpace(rowIds);
    var stamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS);
    var archivedStamps = PgIdentifier.Qualify(schema, CollectiveTables.STAMPS_ARCHIVE);
    var models = PgIdentifier.Qualify(schema, CollectiveTables.MODELS);
    var absences = PgIdentifier.Qualify(schema, CollectiveTables.ABSENCES);
    return $"wc_stamps AS (DELETE FROM {stamps} s USING {models} m WHERE m.model_name = @{MODEL} AND s.model_key = m.model_key "
      + $"AND s.row_id {rowIds}), "
      + $"wc_stamps_archive AS (DELETE FROM {archivedStamps} s USING {models} m WHERE m.model_name = @{MODEL} "
      + $"AND s.model_key = m.model_key AND s.row_id {rowIds}), "
      + $"wc_absences AS (DELETE FROM {absences} a WHERE a.model_name = @{MODEL} AND a.row_id {rowIds})";
  }

  /// <summary>The model parameter: the model's CLR name, as its stamps record it.</summary>
  /// <param name="modelName">The model's CLR name.</param>
  /// <returns>The parameter.</returns>
  public static NpgsqlParameter ModelParameter(string modelName) {
    ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
    return new NpgsqlParameter(MODEL, NpgsqlDbType.Text) { Value = modelName };
  }
}
