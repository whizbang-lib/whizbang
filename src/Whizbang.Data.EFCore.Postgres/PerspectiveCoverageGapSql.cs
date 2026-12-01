// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The stream-integrity Phase L query behind <see cref="Whizbang.Core.Messaging.IWorkCoordinator.GetPerspectiveCoverageGapsAsync"/>:
/// the (stream, perspective) pairs a registered perspective should fold and has never touched.
/// </summary>
/// <docs>resilience/stream-integrity#phase-l-local-perspective-coverage-audit</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs:CoverageGaps_LeaveOutAStreamPurgedForThePerspective_ByItsOwnMarkerOrOneForEveryPerspectiveAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamDigestTests.cs:CoverageGaps_ResumeAfterTheLastGapOfThePreviousPage_AndCoverEveryGapOnceAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EvictedRowCoverageSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutRoutingSqlTests.cs:AddingAFanOut_ToADeployedService_ReportsNoCoverageGap_ForHistoryStoredBeforeItAsync</tests>
/// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-no-rebuild-on-add</docs>
internal static class PerspectiveCoverageGapSql {
  /// <summary>
  /// The query text for one schema. It takes <c>@p_settle</c> (an interval), <c>@p_max</c> (the report cap) and the
  /// pair to resume after, <c>@p_after_stream</c> and <c>@p_after_perspective</c> (the empty uuid and the empty string
  /// start from the beginning), and returns <c>(stream_id, target_name, event_count)</c> ordered by stream and perspective.
  /// </summary>
  /// <remarks>
  /// <para>
  /// An event counts toward a gap only once it is settled (older than the settle window), durable (not ephemeral)
  /// and stamped (#1791): an event without a commit sequence is held back from every perspective by the stamp fence,
  /// so its missing cursor is the fence at work, not a perspective that never folded it. History an upgrade leaves
  /// unstamped is old by its creation time and would otherwise be reported, and rebuilt, until the stamper reaches it.
  /// </para>
  /// <para>
  /// The cap bounds what the query reads, not only what it returns. The streams are walked one at a time through
  /// <c>idx_event_store_stream</c> (a recursive step finds the next stream id above the last one), each stream's
  /// rows are read once and grouped by type before they meet the perspective associations, and the walk stops as soon as the cap is reached. A grouped join
  /// of the whole store followed by a limit reads and groups every event before it can return the first gap.
  /// </para>
  /// <para>
  /// The collective sink (<see cref="CollectiveRouting.SINK_PERSPECTIVE_NAME"/>) is left out. A fan-out routes its event
  /// type to the sink through a <c>perspective</c> association, and the history a service stored before it added the
  /// fan-out was never routed there; reported as gaps, it would ask on every audit for a rebuild of the sink, which has no
  /// runner and no rows of its own. Adding a fan-out rebuilds nothing (#2623): a rebuild or rewind of the targeted
  /// perspective folds that history.
  /// </para>
  /// <para>
  /// A pair is owed a row only while the stream is not purged for the perspective (<see cref="PurgeMarkerSql"/>, the same
  /// test the purge marker store answers the runner and the rebuild with). A stream whose fold ends purged has no row and,
  /// once maintenance removes the purged row's cursor, no cursor either; its rebuild ends "purged, nothing to write", so
  /// reporting it asked for the same rebuild on every audit (#2719).
  /// </para>
  /// <para>
  /// A pair is not owed a row either while retention's eviction of it still covers it (<see cref="PerspectiveEvictionSql"/>,
  /// #2726): the eviction removed the row and its cursor and recorded how far the row had folded, so the pair is covered
  /// until an event it would fold lies past that point. Reported as a gap, an evicted row was rebuilt by auto-repair,
  /// undoing retention.
  /// </para>
  /// <para>
  /// The walk resumes after the previous page's last pair (#2719): it starts at that stream, and on it takes only the
  /// perspectives ordered after the last one. A cap that filled on the same leading gaps every audit never named a gap
  /// further on. The resume bound is a plain range on the stream id, so the walk's first step is still an index seek.
  /// </para>
  /// </remarks>
  /// <param name="schema">The schema-qualified prefix the coordinator resolved for its tables.</param>
  /// <returns>The SQL text.</returns>
  internal static string Build(string schema) => $"""
    WITH RECURSIVE walk(stream_id) AS (
      (SELECT es.stream_id FROM {schema}.wh_event_store es
       WHERE es.stream_id >= @p_after_stream
       ORDER BY es.stream_id LIMIT 1)
      UNION ALL
      SELECT (SELECT es.stream_id FROM {schema}.wh_event_store es
              WHERE es.stream_id > w.stream_id
              ORDER BY es.stream_id LIMIT 1)
      FROM walk w
      WHERE w.stream_id IS NOT NULL
    )
    SELECT found.stream_id, found.target_name, found.event_count
    FROM (
      SELECT w.stream_id, gap.target_name, gap.event_count
      FROM walk w
      CROSS JOIN LATERAL (
        SELECT ma.target_name, SUM(held.event_count)::int AS event_count
        FROM (
          SELECT es.event_type, COUNT(*) AS event_count, MAX(es.commit_sequence) AS folds_through
          FROM {schema}.wh_event_store es
          WHERE es.stream_id = w.stream_id
            AND es.commit_sequence IS NOT NULL
            AND es.created_at < NOW() - @p_settle::interval
            -- not the digest rule: an ephemeral event owes no perspective a row
            AND COALESCE(es.flags, 0) & 8 = 0
            AND NOT EXISTS (
              SELECT 1 FROM {schema}.wh_perspective_events pe
              WHERE pe.stream_id = w.stream_id AND pe.event_id = es.event_id AND pe.processed_at IS NULL)
          GROUP BY es.event_type
        ) held
        JOIN {schema}.wh_message_associations ma
          ON ma.normalized_message_type = held.event_type AND ma.association_type = 'perspective'
        -- the collective sink is no perspective: a fan-out routes its type to it, and history stored before the fan-out
        -- was added was never routed there, which is no gap (#2623)
        WHERE ma.target_name <> '{CollectiveRouting.SINK_PERSPECTIVE_NAME}'
          -- resumed after the previous page's last (stream, perspective) pair (#2719)
          AND (w.stream_id > @p_after_stream OR ma.target_name > @p_after_perspective)
          -- a stream purged for the perspective owes it no row: the rebuild ends "purged, nothing to write" (#2719)
          AND NOT {PurgeMarkerSql.Covers(schema + ".", "w.stream_id", "ma.target_name")}
          AND NOT EXISTS (
          SELECT 1 FROM {schema}.wh_perspective_cursors c
          WHERE c.stream_id = w.stream_id AND c.perspective_name = ma.target_name)
        GROUP BY ma.target_name
        -- a row retention evicted after folding every one of these events owes the perspective nothing (#2726)
        HAVING NOT {PerspectiveEvictionSql.Covers(schema + ".", "w.stream_id", "ma.target_name", "MAX(held.folds_through)")}
        ORDER BY ma.target_name
      ) gap
      WHERE w.stream_id IS NOT NULL
      LIMIT @p_max
    ) found
    ORDER BY 1, 2
    """;
}
