-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT
-- Experiment: every public PL/pgSQL function redefined with its line comments removed, to price what comments cost a
-- backend (the source in the catalog cache, the statement text in the compiled function and in each cached plan).
DO $X$
DECLARE
  r record; d text; s int; e int; body text; skipped int := 0;
BEGIN
  FOR r IN SELECT p.oid FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace JOIN pg_language l ON l.oid = p.prolang
           WHERE n.nspname = 'public' AND l.lanname = 'plpgsql' LOOP
    d := pg_get_functiondef(r.oid);
    s := strpos(d, '$function$');
    e := length(d) - strpos(reverse(d), reverse('$function$')) - length('$function$') + 2;
    IF s = 0 OR e <= s THEN skipped := skipped + 1; CONTINUE; END IF;
    body := substr(d, s + 10, e - s - 10);
    body := regexp_replace(body, '--[^\n]*', '', 'g');
    BEGIN
      EXECUTE substr(d, 1, s + 9) || body || substr(d, e);
    EXCEPTION WHEN others THEN skipped := skipped + 1;
    END;
  END LOOP;
  RAISE NOTICE 'skipped %', skipped;
END $X$;
