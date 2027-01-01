// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The one test of whether retention's eviction of a (stream, perspective) row still covers the stream (#2726): a record
/// in <c>wh_perspective_evictions</c> (migration 854) whose position is at or past every event the perspective would
/// fold. Every eviction path writes the record through the companion cleanup, and the coverage-gap query leaves out the
/// pairs it covers, so an evicted row is not reported, nor rebuilt by auto-repair, until an event past the eviction is
/// owed to the perspective. The position is the highest commit sequence the row had folded (#3444, migration 1955), which
/// is what the query compares; a record an earlier release stored at the last version's is corrected when it is read.
/// </summary>
/// <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.CommitOrder.cs</tests>
internal static class PerspectiveEvictionSql {
  /// <summary>The record table's name, unqualified.</summary>
  internal const string TABLE = "wh_perspective_evictions";

  /// <summary><c>EXISTS</c> an eviction record for the pair whose position is at or past <paramref name="foldsThrough"/>.</summary>
  /// <param name="prefix">The schema prefix with its trailing dot, or the empty string for the search path.</param>
  /// <param name="streamId">The SQL expression naming the stream.</param>
  /// <param name="perspectiveName">The SQL expression naming the perspective.</param>
  /// <param name="foldsThrough">The SQL expression for the highest commit sequence the perspective would fold.</param>
  internal static string Covers(string prefix, string streamId, string perspectiveName, string foldsThrough) =>
    $"EXISTS (SELECT 1 FROM {prefix}{TABLE} ev WHERE ev.stream_id = {streamId} " +
    $"AND ev.perspective_name = {perspectiveName} AND ev.folded_through >= {foldsThrough})";

  /// <summary>
  /// Raises the records behind <paramref name="gaps"/> that an earlier release stored below what the evicted row had folded,
  /// where the stored data proves it (<c>_wh_correct_eviction_records</c>, migration 1956). Any other record is left alone.
  /// </summary>
  /// <param name="cmd">A command on the caller's connection.</param>
  /// <param name="prefix">The schema prefix with its trailing dot, or the empty string for the search path.</param>
  /// <param name="gaps">The pairs a coverage page is about to report.</param>
  /// <param name="margin">How long before its eviction an event must have been stored: the audit's settle window.</param>
  /// <param name="cancellationToken">Stops the correction.</param>
  /// <returns>The records corrected.</returns>
  [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2077:Formatting SQL queries is security-sensitive", Justification = "The schema prefix cannot be a parameter and is built from the model's schema, never from input; every value is a bound parameter.")]
  internal static async Task<int> CorrectEarlierRecordsAsync(
      DbCommand cmd, string prefix, IReadOnlyList<PerspectiveCoverageGap> gaps, TimeSpan margin, CancellationToken cancellationToken) {
    cmd.CommandText = $"SELECT {prefix}_wh_correct_eviction_records(@p_streams, @p_names, @p_margin)";
    cmd.Parameters.Add(new NpgsqlParameter("p_streams", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = gaps.Select(g => g.StreamId).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("p_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = gaps.Select(g => g.PerspectiveName).ToArray() });
    cmd.Parameters.Add(new NpgsqlParameter("p_margin", NpgsqlDbType.Interval) { Value = margin });
    return ScalarResult.IntOrZero(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
  }
}
