-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT
-- Experiment: claim_orphaned_inbox's one statement run through EXECUTE (no cached plan source), to price what a backend
-- saves against what each call pays to parse and analyze the statement again.
CREATE OR REPLACE FUNCTION public.wh_exp_execute_last_return_query(p_fn regprocedure, p_vars text[], p_exprs text[])
RETURNS void AS $X$
DECLARE
  d text; s int; e int; stmt text; using_list text := ''; k int;
BEGIN
  d := pg_get_functiondef(p_fn);
  s := length(d) - strpos(reverse(d), reverse('RETURN QUERY')) - length('RETURN QUERY') + 2;
  e := length(d) - strpos(reverse(d), reverse('END;')) - length('END;') + 2;
  stmt := substr(d, s + length('RETURN QUERY'), e - (s + length('RETURN QUERY')));
  stmt := regexp_replace(stmt, ';\s*$', '');
  FOR k IN 1..cardinality(p_vars) LOOP
    stmt := regexp_replace(stmt, '\m' || p_vars[k] || '\M', '$' || k, 'g');
    using_list := using_list || CASE WHEN k > 1 THEN ', ' ELSE '' END || p_exprs[k];
  END LOOP;
  d := substr(d, 1, s - 1) || 'RETURN QUERY EXECUTE $exq$' || stmt || '$exq$ USING ' || using_list || E';\n' || substr(d, e);
  EXECUTE d;
END $X$ LANGUAGE plpgsql;

SELECT public.wh_exp_execute_last_return_query(
  'public.claim_orphaned_inbox(uuid,integer,integer,timestamptz,timestamptz,integer,timestamptz,integer,boolean,integer,boolean,smallint[],smallint)'::regprocedure,
  ARRAY['p_instance_id','p_instance_rank','p_active_instance_count','p_lease_expiry','p_now','p_partition_count','p_stale_cutoff',
        'p_max_rows','p_allow_steal','p_idle_max_rows','p_ledger_deferred','p_partition_owners','p_derivation_scheme',
        'c_interactive_band_end','c_standard_band_end','c_background_wait_target_seconds','c_background_floor_share','v_map'],
  ARRAY['p_instance_id','p_instance_rank','p_active_instance_count','p_lease_expiry','p_now','p_partition_count','p_stale_cutoff',
        'p_max_rows','p_allow_steal','p_idle_max_rows','p_ledger_deferred','p_partition_owners','p_derivation_scheme',
        'c_interactive_band_end','c_standard_band_end','c_background_wait_target_seconds','c_background_floor_share','v_map']);
