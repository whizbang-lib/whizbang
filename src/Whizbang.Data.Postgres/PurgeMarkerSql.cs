// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The one test of whether a stream is purged for a perspective: a row in <c>wh_stream_purge_markers</c> for that
/// perspective, or one for every perspective (<see cref="PerspectivePurgeMarkers.ALL_PERSPECTIVES"/>). The purge marker
/// store answers the runner and the rebuild with it, and the coverage-gap query leaves out the pairs it covers (#2719),
/// so a rebuild that ends "purged, nothing to write" is never asked for again.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#purge-stays-purged</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectivePurgeMarkerStoreTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs:CoverageGaps_LeaveOutAStreamPurgedForThePerspective_ByItsOwnMarkerOrOneForEveryPerspectiveAsync</tests>
internal static class PurgeMarkerSql {
  /// <summary>The marker table's name, unqualified.</summary>
  internal const string TABLE = "wh_stream_purge_markers";

  /// <summary>
  /// The predicate a marker row must meet to cover <paramref name="perspectiveName"/>: its perspective name is that
  /// perspective or <c>'*'</c>.
  /// </summary>
  /// <param name="alias">The marker row's alias, or the empty string for an unaliased table.</param>
  /// <param name="perspectiveName">The SQL expression naming the perspective (a parameter or a column).</param>
  internal static string MatchesPerspective(string alias, string perspectiveName) =>
    $"{(alias.Length == 0 ? string.Empty : alias + ".")}perspective_name IN ({perspectiveName}, '{PerspectivePurgeMarkers.ALL_PERSPECTIVES}')";

  /// <summary>
  /// <c>EXISTS</c> a marker covering the stream for the perspective.
  /// </summary>
  /// <param name="prefix">The schema prefix with its trailing dot, or the empty string for the search path.</param>
  /// <param name="streamId">The SQL expression naming the stream.</param>
  /// <param name="perspectiveName">The SQL expression naming the perspective.</param>
  internal static string Covers(string prefix, string streamId, string perspectiveName) =>
    $"EXISTS (SELECT 1 FROM {prefix}{TABLE} pm WHERE pm.stream_id = {streamId} AND {MatchesPerspective("pm", perspectiveName)})";
}
