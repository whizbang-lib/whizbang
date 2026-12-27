-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1720_AnOriginProvesWhatAPurgeOfAWholeStreamCovered.sql
-- Date: 2026-12-27
-- Description: An origin asked about events it does not hold says which of them a purge of their whole stream covered, and
--              it no longer counts, from its own records (#3345).
--
--              A purge before 460 removed a stream's events, its digest buckets and their share of the sealed epochs, and
--              kept no position (1175). A consumer that still holds those events with their positions has more in the epoch
--              than the origin, asks about them by id (1578), and is answered unknown: the origin has nothing under the id.
--              What it does have is the stream's purge marker (180, perspective '*'). A marker is about the stream, and a
--              stream may be written to again after its purge, so the marker alone proves nothing about one event. The asker
--              therefore says where it holds each event: its stream and its position here.
--
--                wh_origin_purged_events (new): of the named events, those for which every one of these holds:
--                  - the stream carries a whole-stream marker (1258's rule), whose time is its last purge;
--                  - the purge covered the event's position: the next event this service holds after that position was stored
--                    at least p_margin before the purge. Positions are given in commit order (116, 197), and within one
--                    stamping batch in insertion order, so an event at a lower position was stored before that one unless
--                    that one's transaction, or a lock on its stream, spanned the purge; the margin rules that out, and
--                    the difference between the clocks of this service's instances;
--                  - the last event this service holds before that position, if any, was stored as long before the purge too. An
--                    event archived before 262 kept its time and not its position, so a restore stamps it anew: it stands,
--                    old, after events stored later than it was, and the event after a position proves nothing there;
--                  - the position is empty: an event held there under another id (a composite child the asker derived another
--                    id for) is held, not purged;
--                  - this service no longer counts the event: the stream has no digest bucket with a carried part (460), or
--                    one whose carried detail rolled off, and no position a purge kept (1175). A purge since 460 carries the
--                    digest, so the epoch still counts what it removed, and excluding it at the asker would leave the asker
--                    short;
--                  - the stream is not archived, in the database or in an object: an archived event can come back.
--                It says nothing of an event it cannot prove. The caller names only events it answered unknown.
--
--              Cost: nothing on the emit, claim, inbox, drain or apply path. It runs once per answer to an ask that says where
--              the events are held (a sealed epoch's surplus, at most a batch of 500, once a day while unsettled).
--              Measured on PostgreSQL 17 in a container, 1,000,000 stored events, 100,000 purge markers, 200,000 digest
--              buckets and 100,000 kept positions, all in cache: one event 1.5 ms; a batch of 500 proven events 9,017 buffers
--              (18 an event), 16 ms.
--
--              Rolling deploys: a new function only. An asker of an earlier release does not say where it holds the events, and
--              nothing is read; an origin of an earlier release answers unknown and nothing more.
--
--              Number 1720: 1720 to 1729 are #3345's.
--
-- Reversal: reversible (the down file drops the function)
-- Dependencies: 180 (wh_stream_purge_markers), 046 (idx_event_store_commit_sequence), 085 (wh_event_archive), 268
--               (wh_archive_manifest), 301 (idx_stream_digests_stream), 460 (carried_count), 1257 (the kept positions' stream index)
-- Objects: wh_origin_purged_events
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_origin_purged_events');
-- <docs>resilience/stream-integrity#an-event-of-a-stream-the-origin-purged</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.PurgedSurplus.cs:PurgedOf_ProvesOnlyAnEventThePurgeCovered_ThatTheOriginNoLongerCountsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergencePurgedSurplusTests.cs:AStreamPurgedAndWrittenAgain_OnlyTheEventsThePurgeCoveredAreExcludedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_origin_purged_events(
  p_event_ids  UUID[],
  p_stream_ids UUID[],
  p_positions  BIGINT[],
  p_margin     INTERVAL
) RETURNS TABLE (event_id UUID) AS $$
  SELECT a.eid
  FROM unnest(p_event_ids, p_stream_ids, p_positions) AS a(eid, sid, pos)
  JOIN __SCHEMA__.wh_stream_purge_markers m ON m.stream_id = a.sid AND m.perspective_name = '*'
  -- The first event held at the position or after it, whoever wrote it: every stored event takes its position from the one
  -- stamper. One probe of idx_event_store_commit_sequence.
  CROSS JOIN LATERAL (
    SELECT es.commit_sequence, es.created_at
    FROM __SCHEMA__.wh_event_store es
    WHERE es.commit_sequence >= a.pos
    ORDER BY es.commit_sequence
    LIMIT 1
  ) n
  WHERE n.commit_sequence > a.pos
    AND n.created_at <= m.purged_at - p_margin
    -- The event before the position is as old: else the one after it is a restored event stamped anew (see the header).
    AND COALESCE((SELECT es.created_at <= m.purged_at - p_margin
                  FROM __SCHEMA__.wh_event_store es
                  WHERE es.commit_sequence < a.pos
                  ORDER BY es.commit_sequence DESC
                  LIMIT 1), TRUE)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_stream_digests d
                    WHERE d.stream_id = a.sid AND d.origin_service_id = __EMPTY_UUID__::uuid AND d.carried_count IS DISTINCT FROM 0)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_purged_event_positions p WHERE p.stream_id = a.sid)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_event_archive ea WHERE ea.stream_id = a.sid)
    AND NOT EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest am WHERE am.stream_id = a.sid)
  ORDER BY a.eid;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_origin_purged_events(UUID[], UUID[], BIGINT[], INTERVAL) IS
'1720 (#3345): of events this service answered unknown, each with its stream and its position here as the asker holds them, those a purge of the whole stream covered (the events held next after and next before the position were stored p_margin or more before the purge) and this service no longer counts (no carried digest, no kept position), of a stream that is not archived. An event it cannot prove is left out.';
