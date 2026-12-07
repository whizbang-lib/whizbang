-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 986_AWritersAnswerIsReadFromItsFlagName.sql
-- Date: 2026-12-06
-- Description: A store reads EventFlags.AnsweredByWriter (1 << 9, #2867) from its name, as it reads every other flag.
--
--              A host whose JSON options write enums as names stores an event's flags as a name list, which
--              _wh_event_flags_from_names reads back into bits. A name EventFlags does not define is refused, so a
--              redelivery child marked AnsweredByWriter would be refused by such a store. This file redefines the
--              function, copied whole from 663 with the one name added.
--
--              Number 986: reserved for this change (983 to 955).
--
-- Reversal: reversible (the function goes back to its definition in 663)
-- Dependencies: 663 (_wh_event_flags_from_names, copied with the delta above)
-- Objects: _wh_event_flags_from_names
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- ── _wh_event_flags_from_names: last word 663, copied whole; 986 adds AnsweredByWriter (1 << 9) ──
-- <docs>fundamentals/messaging/collective-events</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreOutbox_FlagsWrittenAsNames_KeepsEveryBitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/SupersedingEventReaperSqlTests.cs:Emit_FlagsWrittenAsNames_StampTheKeyOfASupersedingEventAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreInbox_FlagsWrittenAsNames_KeepsEveryBitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreOutbox_FlagsNamedUnderANamingPolicy_KeepsEveryBitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreOutbox_FlagsWrittenAsNamesAndANumber_KeepsEveryBitAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StringEventFlagsStoreTests.cs:StoreOutbox_FlagsNameNoEventFlagsValueHas_RaisesAndStoresNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_event_flags_from_names(p_names TEXT)
RETURNS INTEGER AS $$
DECLARE
  v_token TEXT;
  v_name TEXT;
  v_bits INTEGER;
  v_flags INTEGER := 0;
BEGIN
  FOREACH v_token IN ARRAY string_to_array(p_names, ',') LOOP
    -- One spelling per name under every naming policy: atMostOnce, at_most_once, AT_MOST_ONCE, at-most-once.
    v_name := lower(regexp_replace(v_token, '[[:space:]_-]', '', 'g'));
    v_bits := CASE
      WHEN v_name ~ '^[0-9]+$' THEN v_name::INTEGER
      WHEN v_name = 'none' THEN 0             -- EventFlags.None
      WHEN v_name = 'collective' THEN 1       -- EventFlags.Collective (1 << 0)
      WHEN v_name = 'composite' THEN 2        -- EventFlags.Composite (1 << 1)
      WHEN v_name = 'norebroadcast' THEN 4    -- EventFlags.NoRebroadcast (1 << 2)
      WHEN v_name = 'ephemeral' THEN 8        -- EventFlags.Ephemeral (1 << 3)
      WHEN v_name = 'compacted' THEN 16       -- EventFlags.Compacted (1 << 4)
      WHEN v_name = 'atmostonce' THEN 32      -- EventFlags.AtMostOnce (1 << 5)
      WHEN v_name = 'terminal' THEN 64        -- EventFlags.Terminal (1 << 6), 266
      WHEN v_name = 'superseding' THEN 128    -- EventFlags.Superseding (1 << 7), 295
      WHEN v_name = 'integrityexcluded' THEN 256  -- EventFlags.IntegrityExcluded (1 << 8), 663
      WHEN v_name = 'answeredbywriter' THEN 512   -- EventFlags.AnsweredByWriter (1 << 9), 986
    END;
    IF v_bits IS NULL THEN
      RAISE EXCEPTION USING
        ERRCODE = 'invalid_text_representation',
        MESSAGE = format('Event flags %L name %L, which no EventFlags value has, so the event''s kind cannot be read '
          'and it is not stored (#1612).', p_names, btrim(v_token));
    END IF;
    v_flags := v_flags | v_bits;
  END LOOP;
  RETURN v_flags;
END;
$$ LANGUAGE plpgsql IMMUTABLE PARALLEL SAFE;

COMMENT ON FUNCTION __SCHEMA__._wh_event_flags_from_names(TEXT) IS
  'The bits of EventFlags written as a comma-separated name list (JsonStringEnumConverter''s form), matched without '
  'regard to case, spaces, underscores or hyphens; a number among the names is read as its bits. Raises 22P02 on a '
  'name EventFlags does not define. Read by store_outbox_messages and store_inbox_messages for a value that is not a '
  'number (232, #1612). 266: and Terminal (#1733). 295: and Superseding (#1729). 663: and IntegrityExcluded (#2588). 986: and AnsweredByWriter (#2867).';
