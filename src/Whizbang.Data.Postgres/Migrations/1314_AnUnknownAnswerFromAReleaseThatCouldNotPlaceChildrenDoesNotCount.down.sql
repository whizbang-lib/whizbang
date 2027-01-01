-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1314_AnUnknownAnswerFromAReleaseThatCouldNotPlaceChildrenDoesNotCount.sql (#3076): unable answers fold
-- back into answers, as the earlier release counted them; the column and the function go, and 1305's
-- wh_record_origin_answers_ids comes back.
-- Objects: wh_origin_position_unknown.unable_answers, wh_origin_position_record_unable_answers, wh_record_origin_answers_ids
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- Only where 1314 added the column: a store that never ran it has nothing to fold back.
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM pg_attribute a
             WHERE a.attrelid = '__SCHEMA__.wh_origin_position_unknown'::regclass AND a.attname = 'unable_answers'
               AND NOT a.attisdropped) THEN
    UPDATE __SCHEMA__.wh_origin_position_unknown SET answers = answers + unable_answers WHERE unable_answers > 0;
  END IF;
END $$;
SELECT __SCHEMA__.drop_all_overloads('wh_origin_position_record_unable_answers');
-- RECLAIM: not required: wh_origin_position_unknown holds one small row per held event an origin answered unknown, and
--          the dropped integer column is four bytes of each.
ALTER TABLE __SCHEMA__.wh_origin_position_unknown DROP COLUMN IF EXISTS unable_answers;
DELETE FROM __SCHEMA__.wh_settings WHERE setting_key = 'origin_position_unable_answers_backfilled';

SELECT __SCHEMA__.drop_all_overloads('wh_record_origin_answers_ids');
-- <docs>resilience/stream-integrity#a-placed-child-folds-under-the-origins-id</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PlacedChildReaskSqlTests.cs:Fill_AnAnswerAtTheLevelThatNamesIds_RecordsItsOriginOnce_AndOnlyThenAreItsChildrenAskedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_origin_answers_ids(p_origin UUID, p_now TIMESTAMPTZ, p_answered UUID[])
RETURNS VOID AS $$
  INSERT INTO __SCHEMA__.wh_origin_answers_ids (origin_service_id, recorded_at)
  VALUES (p_origin, p_now)
  ON CONFLICT (origin_service_id) DO NOTHING;
  -- A placed child such an origin answered is not asked again: it named the id when it could place the child, and a
  -- child it could not place is not placed by asking again. Only one whose answer was lost is asked again.
  UPDATE __SCHEMA__.wh_placed_child_reasks r
  SET next_ask_at = 'infinity'
  WHERE r.event_id = ANY(p_answered) AND r.origin_service_id = p_origin;
$$ LANGUAGE sql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_origin_answers_ids(UUID, TIMESTAMPTZ, UUID[]) IS
'1305 (#3010): records, once, an origin that answered a positions ask as a release that names its ids does (with stream versions), and stops asking it again about the placed children it answered.';
