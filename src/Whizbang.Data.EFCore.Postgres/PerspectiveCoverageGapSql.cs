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
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageGapWalkPageTests.cs</tests>
/// <docs>resilience/stream-integrity#the-walk-is-bounded-by-events-and-runs-one-at-a-time</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveCoverageWalkBoundedWorkTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/FanOutRoutingSqlTests.cs:AddingAFanOut_ToADeployedService_ReportsNoCoverageGap_ForHistoryStoredBeforeItAsync</tests>
/// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-no-rebuild-on-add</docs>
internal static class PerspectiveCoverageGapSql {
  /// <summary>
  /// The base of the advisory lock keys a statement of the walk takes one of (#3349): each slot's key is this plus the
  /// slot's number. Hashed from the schema, since advisory locks are per database and services may share one, with the
  /// framework's process-stable hash, so every instance and version of a service computes the same keys.
  /// </summary>
  /// <param name="schema">The schema the coordinator resolved for its tables.</param>
  /// <returns>The key base.</returns>
  internal static long SlotKeyBase(string schema) => FnvHash64.Compute("whizbang-coverage-walk|" + schema);

  // Lower than every version, as text for the query: a stream is read from its first event.
  private const string ANY_VERSION = "'-2147483648'::int";

  /// <summary>What a row of the result says.</summary>
  internal enum RowKind {
    /// <summary>A gap: its stream, perspective and event count.</summary>
    Gap = 0,

    /// <summary>Where the next page starts: its stream and the version it starts after, null for the stream's start.</summary>
    Next = 1,

    /// <summary>An event type found so far in the stream the page ended inside of: its name, count and highest commit sequence.</summary>
    Held = 2,

    /// <summary>No slot was free: nothing was read.</summary>
    Refused = 3,

    /// <summary>A pair that waits for an event at or below the coverage mark (#3496): its stream and perspective.</summary>
    Waiting = 4,

    /// <summary>How many events the page read (#3496), as its amount.</summary>
    Read = 5,
  }

  // #3496: the pairs of the page that no cursor covers and that are no gap only because an event at or below the mark is not
  // settled or has work pending. An event above the mark, or not stamped, is judged when the mark reaches it.
  private static string _waiting(string schema) => $"""
    ,
    waiting AS (
      SELECT DISTINCT p.stream_id, ma.target_name::text AS target_name
      FROM page p
      JOIN {schema}.wh_message_associations ma
        ON ma.normalized_message_type = p.event_type AND ma.association_type = 'perspective'
      WHERE p.commit_sequence <= @p_judged_through
        -- not the digest rule: an ephemeral event owes no perspective a row
        AND COALESCE(p.flags, 0) & 8 = 0
        AND ma.target_name <> '{CollectiveRouting.SINK_PERSPECTIVE_NAME}'
        AND NOT EXISTS (
          SELECT 1 FROM {schema}.wh_perspective_cursors c
          WHERE c.stream_id = p.stream_id AND c.perspective_name = ma.target_name)
        AND (p.created_at >= NOW() - @p_settle::interval
          OR EXISTS (
            SELECT 1 FROM {schema}.wh_perspective_events pe
            WHERE pe.stream_id = p.stream_id AND pe.event_id = p.event_id AND pe.processed_at IS NULL))
        AND NOT {PurgeMarkerSql.Covers(schema + ".", "p.stream_id", "ma.target_name")}
    )
    """;

  private const string WAITING_ROWS = """
    UNION ALL
    SELECT 4, w.stream_id, w.target_name, NULL, NULL FROM waiting w
    UNION ALL
    SELECT 5, NULL, NULL, (SELECT COUNT(*) FROM page), NULL
    """;

  // #3496: the next stream of the walk, from the store or from the streams it was given.
  private static string _nextStream(string schema, bool ofStreams, string condition) => ofStreams
    ? $"SELECT es.stream_id FROM unnest(@p_streams) AS es(stream_id) WHERE {condition} ORDER BY es.stream_id LIMIT 1"
    : $"SELECT es.stream_id FROM {schema}.wh_event_store es WHERE {condition} ORDER BY es.stream_id LIMIT 1";

  /// <summary>
  /// The query text for one schema. It takes <c>@p_settle</c> (an interval), <c>@p_max</c> (the report cap),
  /// <c>@p_max_streams</c> and <c>@p_max_events</c> (the streams one page visits and the events it reads), <c>@p_slots</c>
  /// and <c>@p_slot_key</c> (how many pages may run at once and <see cref="SlotKeyBase"/>), the position to start at,
  /// <c>@p_from_stream</c>, <c>@p_after_version</c> and <c>@p_after_perspective</c> (the empty uuid, the lowest integer and
  /// the empty string start from the beginning), and what earlier pages found in that stream, <c>@p_held_types</c>,
  /// <c>@p_held_counts</c> and <c>@p_held_through</c>. It returns <c>(kind, stream_id, name, amount, folds_through)</c>
  /// rows, each a <see cref="RowKind"/>, the gaps ordered by stream and perspective. Without a <see cref="RowKind.Next"/>
  /// row the walk reached the end of the store; one that fills the report cap is resumed after its last gap instead.
  /// </summary>
  /// <remarks>
  /// <para>
  /// An event counts toward a gap only once it is settled (older than the settle window), durable (not ephemeral)
  /// and stamped (#1791): an event without a commit sequence is held back from every perspective by the stamp fence,
  /// so its missing cursor is the fence at work, not a perspective that never folded it. History an upgrade leaves
  /// unstamped is old by its creation time and would otherwise be reported, and rebuilt, until the stamper reaches it.
  /// </para>
  /// <para>
  /// The caps bound what the query reads, not only what it returns. The page's streams are found one at a time through
  /// <c>idx_event_store_stream</c> (a recursive step finds the next stream id above the last one), and their rows are
  /// grouped by type before they meet the perspective associations. A grouped join of the whole store followed by a limit
  /// reads and groups every event before it can return the first gap.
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
  /// <para>
  /// One statement visits at most <c>@p_max_streams</c> streams (#3087). With no gap to fill the report cap, the walk read
  /// every stream of the store in one statement, its events and a work-item probe per event, which at production volume
  /// was a hundred passes over the event table in a single call. The walk takes one step past its page and returns that
  /// stream as the next page's start, and <see cref="Whizbang.Core.Workers.PerspectiveCoverageWalk"/> runs the pages one
  /// after another, so one call still walks the whole store and a gap is reported on the first audit that reaches it, while
  /// no statement's work grows with the store.
  /// </para>
  /// <para>
  /// One statement reads at most <c>@p_max_events</c> events (#3349). Bounded by streams alone, a page holding one stream
  /// of 114,016 ephemeral events read all of them, since the flags, the stamp and the settle window are tests on the row
  /// and no index knows them. Each step of the walk counts how many events of its stream still fit in the page, from the
  /// index, and the page reads that many: the bound holds by construction, one stream at a time, and does not rest on the
  /// planner choosing an ordered index scan over a range of streams (on a small store it chose to read the whole table).
  /// The tests on the rows come after the bound. A page that ends inside a stream judges the streams before it and returns, for that one, the version it
  /// reached and what it found there per event type; the next page adds its own events of the stream to that. The stream
  /// is judged once, by the page that finds no more of it, so its event count and the highest commit sequence the eviction
  /// test needs are those of all its events. A stream whose events are gone by the next page is not judged.
  /// </para>
  /// <para>
  /// Work items are looked up only for the event types some perspective with no cursor on the stream folds, so a page of
  /// covered streams looks up none.
  /// </para>
  /// <para>
  /// The statement runs only while it holds one of <c>@p_slots</c> transaction-scoped advisory locks (#3349), tried in turn
  /// and never waited for; with none free it reads no event and says so. The lock lives exactly as long as the statement's
  /// own transaction, so it counts the walks of every instance of the service, costs no write, needs no release or expiry,
  /// and holds behind a transaction pooler, where a session's lock would not.
  /// </para>
  /// <para>
  /// For a walk whose findings are kept (<paramref name="verifying"/>, #3496) it also takes <c>@p_judged_through</c>, the
  /// coverage mark, and returns the <see cref="RowKind.Waiting"/> and <see cref="RowKind.Read"/> rows. A walk of the open
  /// list (<paramref name="ofStreams"/>) takes its streams from <c>@p_streams</c> instead of the store; everything else,
  /// and so what a gap is, stays the same one query.
  /// </para>
  /// </remarks>
  /// <param name="schema">The schema-qualified prefix the coordinator resolved for its tables.</param>
  /// <param name="verifying">Whether the page also names the waiting pairs and the events it read.</param>
  /// <param name="ofStreams">Whether the walk visits the streams it is given instead of the store's.</param>
  /// <returns>The SQL text.</returns>
  internal static string Build(string schema, bool verifying = false, bool ofStreams = false) => $"""
    WITH RECURSIVE walk(stream_id, depth, after_version, events, events_through) AS (
      -- each step: the next stream, and how many of its events fit in what is left of the page (#3349)
      SELECT n.stream_id, 1, n.after_version, c.events, c.events
      FROM (
        SELECT f.stream_id, CASE WHEN f.stream_id = @p_from_stream THEN @p_after_version ELSE {ANY_VERSION} END AS after_version
        FROM ({_nextStream(schema, ofStreams, "es.stream_id >= @p_from_stream AND EXISTS (SELECT 1 FROM slot)")}) f
      ) n
      CROSS JOIN LATERAL (
        SELECT COUNT(*)::int AS events FROM (
          SELECT 1 FROM {schema}.wh_event_store es
          WHERE es.stream_id = n.stream_id AND es.version > n.after_version
          -- ordered, so it stops after the entries it counts; unordered, it was planned as a read of the whole stream
          ORDER BY es.version LIMIT @p_max_events) fits
      ) c
      UNION ALL
      SELECT n.stream_id, w.depth + 1, {ANY_VERSION}, c.events, w.events_through + c.events
      FROM walk w
      CROSS JOIN LATERAL ({_nextStream(schema, ofStreams, "es.stream_id > w.stream_id")}) n
      CROSS JOIN LATERAL (
        SELECT COUNT(*)::int AS events FROM (
          SELECT 1 FROM {schema}.wh_event_store es
          WHERE es.stream_id = n.stream_id
          -- one step past the page: the stream the next page starts at, of which it reads nothing (#3087)
          ORDER BY es.version LIMIT CASE WHEN w.depth < @p_max_streams THEN @p_max_events - w.events_through ELSE 0 END) fits
      ) c
      WHERE w.depth <= @p_max_streams AND w.events_through < @p_max_events
    ),
    -- the service's walks take turns: the first free slot, held for this statement's transaction (#3349)
    slot AS MATERIALIZED (
      SELECT s.n FROM generate_series(1, @p_slots) AS s(n)
      WHERE pg_try_advisory_xact_lock(@p_slot_key + s.n)
      LIMIT 1
    ),
    -- every event the statement reads, before any test on it: the bound is on the rows read (#3349)
    page AS MATERIALIZED (
      SELECT w.stream_id, e.version, e.event_id, e.event_type, e.commit_sequence, e.created_at, e.flags
      FROM walk w
      CROSS JOIN LATERAL (
        SELECT es.version, es.event_id, es.event_type, es.commit_sequence, es.created_at, es.flags
        FROM {schema}.wh_event_store es
        WHERE es.stream_id = w.stream_id AND es.version > w.after_version
        ORDER BY es.version LIMIT w.events
      ) e
      WHERE w.events > 0
    ),
    -- the last event of a full page: its stream may hold more, so the next page judges it (#3349)
    cut AS MATERIALIZED (
      SELECT w.stream_id, (SELECT MAX(p.version) FROM page p WHERE p.stream_id = w.stream_id) AS version
      FROM walk w
      WHERE w.events_through >= @p_max_events
    ),
    durable AS MATERIALIZED (
      SELECT p.stream_id, p.event_id, p.event_type, p.commit_sequence FROM page p
      WHERE p.commit_sequence IS NOT NULL
        AND p.created_at < NOW() - @p_settle::interval
        -- not the digest rule: an ephemeral event owes no perspective a row
        AND COALESCE(p.flags, 0) & 8 = 0
    ),
    -- the types of each stream that some perspective with no cursor there folds: only their events can be owed
    owed AS MATERIALIZED (
      SELECT t.stream_id, t.event_type FROM (SELECT DISTINCT d.stream_id, d.event_type FROM durable d) t
      WHERE EXISTS (
        SELECT 1 FROM {schema}.wh_message_associations ma
        WHERE ma.normalized_message_type = t.event_type AND ma.association_type = 'perspective'
          AND NOT EXISTS (
            SELECT 1 FROM {schema}.wh_perspective_cursors c
            WHERE c.stream_id = t.stream_id AND c.perspective_name = ma.target_name))
    ),
    held AS MATERIALIZED (
      SELECT f.stream_id, f.event_type, SUM(f.event_count)::bigint AS event_count, MAX(f.folds_through) AS folds_through
      FROM (
        SELECT d.stream_id, d.event_type::text AS event_type, 1::bigint AS event_count, d.commit_sequence AS folds_through
        FROM durable d
        JOIN owed o ON o.stream_id = d.stream_id AND o.event_type = d.event_type
        WHERE NOT EXISTS (
          SELECT 1 FROM {schema}.wh_perspective_events pe
          WHERE pe.stream_id = d.stream_id AND pe.event_id = d.event_id AND pe.processed_at IS NULL)
        UNION ALL
        -- what earlier pages found in the stream this one starts inside of (#3349)
        SELECT @p_from_stream, h.event_type, h.event_count, h.folds_through
        FROM unnest(@p_held_types, @p_held_counts, @p_held_through) AS h(event_type, event_count, folds_through)
        WHERE EXISTS (SELECT 1 FROM walk w WHERE w.stream_id = @p_from_stream)
      ) f
      GROUP BY f.stream_id, f.event_type
    ){(verifying ? _waiting(schema) : "")}
    SELECT 0 AS kind, gap.stream_id, gap.target_name::text AS name, gap.event_count AS amount, NULL::bigint AS folds_through
    FROM (
      SELECT h.stream_id, ma.target_name, SUM(h.event_count)::bigint AS event_count
      FROM held h
      JOIN {schema}.wh_message_associations ma
        ON ma.normalized_message_type = h.event_type AND ma.association_type = 'perspective'
      -- the collective sink is no perspective: a fan-out routes its type to it, and history stored before the fan-out
      -- was added was never routed there, which is no gap (#2623)
      WHERE ma.target_name <> '{CollectiveRouting.SINK_PERSPECTIVE_NAME}'
        -- a stream the page ended inside of is judged by the page that ends it (#3349)
        AND NOT EXISTS (SELECT 1 FROM cut WHERE cut.stream_id = h.stream_id)
        -- resumed after the previous page's last (stream, perspective) pair (#2719)
        AND (h.stream_id > @p_from_stream OR ma.target_name > @p_after_perspective)
        -- a stream purged for the perspective owes it no row: the rebuild ends "purged, nothing to write" (#2719)
        AND NOT {PurgeMarkerSql.Covers(schema + ".", "h.stream_id", "ma.target_name")}
        AND NOT EXISTS (
          SELECT 1 FROM {schema}.wh_perspective_cursors c
          WHERE c.stream_id = h.stream_id AND c.perspective_name = ma.target_name)
      GROUP BY h.stream_id, ma.target_name
      -- a row retention evicted after folding every one of these events owes the perspective nothing (#2726)
      HAVING NOT {PerspectiveEvictionSql.Covers(schema + ".", "h.stream_id", "ma.target_name", "MAX(h.folds_through)")}
      ORDER BY h.stream_id, ma.target_name
      LIMIT @p_max
    ) gap
    UNION ALL
    -- the page ended on its event cap: the next goes on after the last event it read (#3349)
    SELECT 1, cut.stream_id, NULL, cut.version, NULL FROM cut
    UNION ALL
    -- the page ended on its stream cap: the stream the next page starts at (#3087)
    SELECT 1, w.stream_id, NULL, NULL, NULL
    FROM walk w
    WHERE w.depth = @p_max_streams + 1
    UNION ALL
    SELECT 2, h.stream_id, h.event_type, h.event_count, h.folds_through FROM held h JOIN cut ON cut.stream_id = h.stream_id
    UNION ALL
    SELECT 3, NULL, NULL, NULL, NULL WHERE NOT EXISTS (SELECT 1 FROM slot)
    {(verifying ? WAITING_ROWS : "")}
    ORDER BY 1, 2, 3
    """;
}
