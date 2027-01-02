-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2005_AnInstanceSaysWhichMessageContractsItHas.sql
-- Date: 2027-01-01
-- Description: An instance keeps serving beside one of a newer application version that has the same message contracts (#3375).
--
--              During a deploy, an instance that starts while a newer version serves stands down. Most deploys change no message,
--              and the two could serve side by side until the older one is replaced. Each instance therefore records what its
--              messages are, as one hash, and an older one compares.
--
--                wh_service_instances.message_contracts  new: the hash, NULL when the instance can't tell (a message without a
--                                 lock) or is of an earlier release. Against NULL the version decides, as it always has.
--                wh_record_message_contracts  new: sets it on the instance's own row, and says whether there was one.
--
--              Cost: one update of its own row at each start. No heartbeat writes it.
--
--              Rolling deploys: an instance on an earlier release neither writes nor reads the column.
--
-- Reversal: reversible (the down file drops the column and the function: each start records it again)
-- Dependencies: 316 (the instance row's versions)
-- Objects: wh_service_instances.message_contracts, wh_record_message_contracts
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- @whizbang:bootstrap-begin
-- Bootstrap: the column, as a fresh database registers its first instance before the main pass.
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_attribute
      WHERE attrelid = to_regclass('__SCHEMA__.wh_service_instances') AND attname = 'message_contracts' AND NOT attisdropped) THEN
    ALTER TABLE __SCHEMA__.wh_service_instances ADD COLUMN IF NOT EXISTS message_contracts TEXT;

    COMMENT ON COLUMN __SCHEMA__.wh_service_instances.message_contracts IS
      '2005 (#3375): one hash of every message contract the instance has, recorded at its start. NULL when it is not known.';
  END IF;
END $$;
-- @whizbang:bootstrap-end

SELECT __SCHEMA__.drop_all_overloads('wh_record_message_contracts');

-- wh_record_message_contracts: new in 2005 (#3375).
-- <docs>operations/startup/rolling-upgrades#the-same-message-contracts</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/UpgradeStandDownE2ETests.cs</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_record_message_contracts(
  p_instance_id UUID,
  p_message_contracts TEXT
) RETURNS BOOLEAN AS $$
BEGIN
  UPDATE __SCHEMA__.wh_service_instances
  SET message_contracts = p_message_contracts
  WHERE instance_id = p_instance_id;
  RETURN FOUND;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__.wh_record_message_contracts(UUID, TEXT) IS
  'Records which message contracts an instance has, as one hash (2005, #3375), NULL when it is not known. Returns whether the '
  'instance has a row. Called once per start, before the instance serves.';
