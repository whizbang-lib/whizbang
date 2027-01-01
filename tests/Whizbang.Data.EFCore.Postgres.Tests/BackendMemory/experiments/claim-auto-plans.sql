-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT
-- Experiment: claim_work without its forced custom plans (157), so the poll and what it calls use the plan cache's own
-- choice (custom for the first five calls, then the generic plan when it costs no more).
DO $X$
DECLARE r record;
BEGIN
  FOR r IN SELECT p.oid::regprocedure AS fn FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
           WHERE n.nspname = 'public' AND p.proconfig::text LIKE '%plan_cache_mode%'
             AND p.proname IN ('claim_work', 'claim_orphaned_inbox', 'claim_orphaned_outbox', 'claim_orphaned_perspective_events') LOOP
    EXECUTE format('ALTER FUNCTION %s RESET plan_cache_mode', r.fn);
    RAISE NOTICE 'reset %', r.fn;
  END LOOP;
END $X$;
