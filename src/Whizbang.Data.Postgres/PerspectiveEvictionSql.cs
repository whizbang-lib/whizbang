// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// The one test of whether retention's eviction of a (stream, perspective) row still covers the stream (#2726): a record
/// in <c>wh_perspective_evictions</c> (migration 854) whose position is at or past every event the perspective would
/// fold. Every eviction path writes the record through the companion cleanup, and the coverage-gap query leaves out the
/// pairs it covers, so an evicted row is not reported, nor rebuilt by auto-repair, until an event past the eviction is
/// owed to the perspective.
/// </summary>
/// <docs>fundamentals/perspectives/row-retention#what-an-eviction-removes</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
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
}
