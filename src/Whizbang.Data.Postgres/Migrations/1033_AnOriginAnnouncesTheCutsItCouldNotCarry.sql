-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1033_AnOriginAnnouncesTheCutsItCouldNotCarry.sql
-- Date: 2026-12-07
-- Description: An origin records each stream cut whose removed events have no digest, with the version the cut reached,
--              so its integrity answers can announce it and a consumer that still holds that history leaves it out of
--              what it compares (#2927).
--
--              Since 460 a cut carries the digest of what it removes, so a consumer that kept the history still
--              compares equal. A cut made before 460 (a truncate or an archive) subtracted what it removed from the
--              stream's bucket and refolded its epochs: the origin's store describes only the survivors, and nothing
--              anywhere holds the digest of what went. A consumer that kept the whole stream read as a permanent
--              surplus there, and no window that contained the stream could seal. The removed events cannot be digested
--              again, so the origin says instead where its history of the stream now starts.
--
--              1. wh_integrity_uncarried_cuts (new): one row per stream whose cut carried nothing, with the stream
--                 version the cut reached (through_version, inclusive). Only the backfill below writes it: every cut
--                 since 460 carries its digest.
--              2. wh_integrity_record_uncarried_cuts (new): the backfill. A stream is an uncarried cut when the stream
--                 lifecycle ledger records a cut (a truncation floor, an archive, or archive manifest rows) and no digest
--                 bucket of the stream was ever carried (carried_at, set by every cut since 460 and kept when the carried
--                 detail rolls off, is NULL on all of them). Its floor is the furthest version a cut reached: the
--                 truncation floor, the last archived version in wh_archive_manifest, and the stream's last version when
--                 it is archived whole. A cut whose floor none of these records cannot be announced and is counted.
--                 Idempotent (a floor only rises). Answers the streams recorded and the cuts whose floor is unknown.
--              3. The one-time run of (2), gated by the wh_settings marker integrity_uncarried_cuts_backfill_version,
--                 which also records the number of cuts whose floor is unknown
--                 (integrity_uncarried_cuts_floor_unknown).
--              4. wh_integrity_uncarried_cut_floors (new): the floors an answer announces: of p_stream_ids (NULL: every
--                 stream), up to p_limit, each only while the lifecycle ledger still records its cut (a restored stream
--                 holds its history again and is not announced).
--
-- Reversal: reversible (the down file drops the functions, the table and the two settings)
-- Dependencies: 260 (wh_stream_lifecycle), 268 (wh_archive_manifest), 460 (wh_stream_digests.carried_at,
--               wh_stream_lifecycle.truncated_through_version), 028 (wh_settings)
-- Objects: wh_integrity_uncarried_cuts, wh_integrity_record_uncarried_cuts, wh_integrity_uncarried_cut_floors
-- Constants: the double-underscore tokens in this file (for example __EMPTY_UUID__) are substituted from
--            Migrations/constants.txt at apply time (README rule 12).

CREATE TABLE IF NOT EXISTS __SCHEMA__.wh_integrity_uncarried_cuts (
  stream_id       UUID        NOT NULL PRIMARY KEY,
  through_version BIGINT      NOT NULL,
  recorded_at     TIMESTAMPTZ NOT NULL DEFAULT NOW(),
  CONSTRAINT ck_integrity_uncarried_cuts_floor CHECK (through_version > 0)
);

COMMENT ON TABLE __SCHEMA__.wh_integrity_uncarried_cuts IS
'1033 (#2927): the streams this service cut before cuts carried their digest (460): their removed events have no digest anywhere, so an integrity answer announces through_version (inclusive) and a consumer leaves its own events of the stream at or below it out of what it compares. Written only by wh_integrity_record_uncarried_cuts.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_record_uncarried_cuts');

-- Records every stream whose cut carried nothing (the lifecycle ledger records a cut and no digest bucket of the stream
-- was ever carried) with the furthest version a cut reached; answers the streams recorded and the cuts whose floor no
-- record holds. A floor only rises. Reads the lifecycle rows that record a cut, and per such stream its digest buckets and
-- archive manifest rows by their keys.
-- <docs>resilience/stream-integrity#a-cut-that-carried-nothing-is-announced</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:Record_ACutThatCarriedNothing_IsRecordedWithItsFloor_AndACarriedOneIsNotAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityUncarriedCutSqlTests.cs:Record_ACutWhoseFloorNoRecordHolds_IsCountedNotRecordedAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/TwoServiceSurplusAfterOriginCutTests.cs:AStreamTheOriginCutButTheConsumerHoldsWhole_DoesNotHoldTheSealForeverAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_record_uncarried_cuts()
RETURNS TABLE (recorded INTEGER, floor_unknown INTEGER)
LANGUAGE plpgsql
AS $$
BEGIN
  RETURN QUERY
  WITH cand AS MATERIALIZED (
    SELECT sl.stream_id,
           NULLIF(GREATEST(COALESCE(sl.truncated_through_version, 0),
                           COALESCE(m.last_version, 0),
                           CASE WHEN sl.state = 'Archived' THEN sl.last_version ELSE 0 END), 0) AS through_version
    FROM __SCHEMA__.wh_stream_lifecycle sl
    LEFT JOIN LATERAL (
      SELECT max(am.last_version) AS last_version
      FROM __SCHEMA__.wh_archive_manifest am WHERE am.stream_id = sl.stream_id
    ) m ON true
    WHERE (sl.truncated_through_version IS NOT NULL OR sl.state = 'Archived' OR m.last_version IS NOT NULL)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_stream_digests d WHERE d.stream_id = sl.stream_id AND d.carried_at IS NOT NULL)
  ),
  ins AS (
    INSERT INTO __SCHEMA__.wh_integrity_uncarried_cuts (stream_id, through_version)
    SELECT c.stream_id, c.through_version FROM cand c WHERE c.through_version IS NOT NULL
    ON CONFLICT (stream_id) DO UPDATE
      SET through_version = GREATEST(__SCHEMA__.wh_integrity_uncarried_cuts.through_version, EXCLUDED.through_version),
          recorded_at = NOW()
    RETURNING 1
  )
  SELECT (SELECT count(*) FROM ins)::int, (SELECT count(*) FROM cand c WHERE c.through_version IS NULL)::int;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_record_uncarried_cuts() IS
'1033 (#2927): records every stream whose cut carried nothing (a cut in the lifecycle ledger, no digest bucket ever carried) with the furthest version a cut reached, in wh_integrity_uncarried_cuts; answers the streams recorded and the cuts whose floor no record holds. Idempotent; a floor only rises.';

-- ────────────────────────────────────────────────────────────────────────────────────────────────────────────
-- The one-time backfill, gated by its marker (README rule 6).
DO $$
DECLARE
  v_recorded INTEGER;
  v_unknown  INTEGER;
BEGIN
  IF COALESCE((SELECT setting_value::INTEGER FROM __SCHEMA__.wh_settings
               WHERE setting_key = 'integrity_uncarried_cuts_backfill_version'), 0) >= 1 THEN
    RETURN;
  END IF;
  SELECT r.recorded, r.floor_unknown INTO v_recorded, v_unknown FROM __SCHEMA__.wh_integrity_record_uncarried_cuts() r;
  IF v_unknown > 0 THEN
    RAISE NOTICE '1033: % stream cut(s) carried nothing and no record holds the version they reached; they are not announced', v_unknown;
  END IF;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('integrity_uncarried_cuts_floor_unknown', v_unknown::text, 'integer',
          'Stream cuts made before cuts carried their digest whose floor no record holds (#2927): not announced, so a consumer that kept their history still reads it as a surplus.',
          NOW(), 'migration:1033_AnOriginAnnouncesTheCutsItCouldNotCarry')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
  INSERT INTO __SCHEMA__.wh_settings (setting_key, setting_value, value_type, description, updated_at, updated_by)
  VALUES ('integrity_uncarried_cuts_backfill_version', '1', 'integer',
          'Gates the one-time record of stream cuts that carried no digest (migration 1033, #2927).',
          NOW(), 'migration:1033_AnOriginAnnouncesTheCutsItCouldNotCarry')
  ON CONFLICT (setting_key) DO UPDATE SET setting_value = EXCLUDED.setting_value, updated_at = NOW(),
    updated_by = EXCLUDED.updated_by;
END;
$$;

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
