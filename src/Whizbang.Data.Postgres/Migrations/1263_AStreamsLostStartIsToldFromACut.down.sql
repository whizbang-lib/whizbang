-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Down migration for 1263_AStreamsLostStartIsToldFromACut.sql (#3044): drops the stream start functions, the start records
-- and the classification's two settings. Floors already recorded stay on the lifecycle rows, as any cut's do. A release
-- that asks about starts calls the functions, logs the failure and asks nothing, so the starts stay as they are.
-- Objects: wh_stream_starts, wh_settle_stream_start, wh_classify_stream_starts, wh_integrity_stream_starts,
--          wh_integrity_claim_stream_start_questions, wh_integrity_settle_stream_starts, wh_unsettled_stream_starts

SELECT __SCHEMA__.drop_all_overloads('wh_unsettled_stream_starts');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_settle_stream_starts');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_claim_stream_start_questions');
SELECT __SCHEMA__.drop_all_overloads('wh_integrity_stream_starts');
SELECT __SCHEMA__.drop_all_overloads('wh_classify_stream_starts');
SELECT __SCHEMA__.drop_all_overloads('wh_settle_stream_start');
DROP TABLE IF EXISTS __SCHEMA__.wh_stream_starts;
DELETE FROM __SCHEMA__.wh_settings
WHERE setting_key IN ('integrity_stream_starts_classified_version', 'integrity_stream_starts_unknown_at_upgrade');
