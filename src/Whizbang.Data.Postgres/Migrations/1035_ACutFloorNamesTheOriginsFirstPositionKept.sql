-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1035_ACutFloorNamesTheOriginsFirstPositionKept.sql
-- Date: 2026-12-08
-- Description: An announced cut floor also names the lowest position this origin still holds of the stream, so a consumer
--              leaves out exactly the events the cut removed by the origin's positions, whatever stream versions it
--              numbered them at (#2927, amending 1033).
--
--              1033 announces a cut by the stream version it reached. A consumer that holds no origin stream version
--              for an event (a release before #2800 stored none) compared the floor with its OWN version of the event,
--              and a consumer numbers a stream its own way: a service that appends an audit event of its own beside each
--              received one holds the origin's version v at about 2v. The floor then left out about half of the cut
--              history, and the rest stayed a surplus.
--
--                the position   wh_integrity_uncarried_cut_floors also answers below_sequence: the lowest commit
--                               sequence of this service's own events of the stream it still holds; a stream cut whole
--                               holds none and answers NULL with its floor at its last version. A removed event is
--                               usually below every kept one, though not always (an import writes history out of commit
--                               order); every kept event is at or above below_sequence, so a consumer that leaves out what
--                               it holds below it never leaves out an event the origin still holds, and a removed event
--                               above it stays visible, as an unannounced cut does.
--                the consumer   leaves out an event it holds with the origin's position when that position is below
--                               below_sequence (every such event when the stream was cut whole), and an event held
--                               without it only when it carries the origin's stream version at or below the floor. Its own
--                               numbering is never compared with the origin's.
--
-- Reversal: reversible (the down file restores 1033's function)
-- Dependencies: 1033 (wh_integrity_uncarried_cuts, wh_integrity_uncarried_cut_floors, copied with the delta above)
-- Objects: wh_integrity_uncarried_cut_floors
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_uncarried_cut_floors');

-- The uncarried cuts an integrity answer announces: of p_stream_ids (NULL: every stream), ordered by stream, at most
-- p_limit, each only while the lifecycle ledger still records its cut (a truncation floor or archive reaching it, or the
-- stream archived), so a stream restored since is not announced; with each, the lowest position of this service's own
-- events of the stream it still holds (NULL when it holds none). Reads the table by its primary key, each row's lifecycle
-- row by its key, and the stream's own events through the stream index.
-- <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:Floors_AreAnnouncedOnlyWhileTheCutStands_ForTheStreamsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceCutHistoryRealShapeTests.cs:AnAnnouncedCutFloor_IsAppliedByTheOriginsPositions_NotTheConsumersVersionsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityUncarriedCutFloors_WithTheLedgerUnavailable_AnnouncesNoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_uncarried_cut_floors(
  p_stream_ids UUID[],
  p_limit      INTEGER
) RETURNS TABLE (stream_id UUID, through_version BIGINT, below_sequence BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT u.stream_id, u.through_version,
         (SELECT min(es.commit_sequence) FROM __SCHEMA__.wh_event_store es
          WHERE es.stream_id = u.stream_id AND es.origin_service_id IS NULL)
  FROM __SCHEMA__.wh_integrity_uncarried_cuts u
  JOIN __SCHEMA__.wh_stream_lifecycle sl ON sl.stream_id = u.stream_id
  WHERE (p_stream_ids IS NULL OR u.stream_id = ANY(p_stream_ids))
    AND (sl.state = 'Archived'
         OR COALESCE(sl.truncated_through_version, 0) >= u.through_version
         OR EXISTS (SELECT 1 FROM __SCHEMA__.wh_archive_manifest am
                    WHERE am.stream_id = u.stream_id AND am.last_version >= u.through_version))
  ORDER BY u.stream_id
  LIMIT GREATEST(p_limit, 0);
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_uncarried_cut_floors(UUID[], INTEGER) IS
'1035 (#2927): also the lowest position of this service''s own events of the stream it still holds (NULL: none), so a consumer leaves out the cut history by the origin''s positions. 1033 (#2927): the uncarried cuts an integrity answer announces (of p_stream_ids, NULL every stream; at most p_limit, by stream), each only while the lifecycle ledger still records its cut.';
