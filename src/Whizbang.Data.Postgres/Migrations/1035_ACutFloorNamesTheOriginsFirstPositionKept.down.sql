-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1035_ACutFloorNamesTheOriginsFirstPositionKept.sql (#2927): restores 1033's
-- wh_integrity_uncarried_cut_floors, which announces each floor by stream version alone, copied verbatim.
-- Objects: wh_integrity_uncarried_cut_floors
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_uncarried_cut_floors');

-- The uncarried cuts an integrity answer announces: of p_stream_ids (NULL: every stream), ordered by stream, at most
-- p_limit, each only while the lifecycle ledger still records its cut (a truncation floor or archive reaching it, or the
-- stream archived), so a stream restored since is not announced. Reads the table by its primary key and each row's
-- lifecycle row by its key.
-- <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:Floors_AreAnnouncedOnlyWhileTheCutStands_ForTheStreamsAskedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorIntegrityLedgerDegradationTests.cs:IntegrityUncarriedCutFloors_WithTheLedgerUnavailable_AnnouncesNoneAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_uncarried_cut_floors(
  p_stream_ids UUID[],
  p_limit      INTEGER
) RETURNS TABLE (stream_id UUID, through_version BIGINT)
LANGUAGE sql STABLE
AS $$
  SELECT u.stream_id, u.through_version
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
'1033 (#2927): the uncarried cuts an integrity answer announces (of p_stream_ids, NULL every stream; at most p_limit, by stream), each only while the lifecycle ledger still records its cut.';
