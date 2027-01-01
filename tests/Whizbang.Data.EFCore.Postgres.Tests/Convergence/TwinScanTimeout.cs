// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// #3281: a command timeout, modeled by the work a transaction does rather than by the clock, so a test that needs one is
/// deterministic. The twin probe (<c>_wh_composite_twinned</c>, one primary-key range probe of a composite's prefix and the
/// twin probe per child) is what a consumer pays per unknown row it re-asks when an origin first answers at the level that
/// sets a legacy twin aside. Installed, a transaction that probes more composites than the bound fails as a statement that
/// ran past its command timeout, and rolls back; one that probes at most the bound runs as before. The real probe is kept
/// under <c>_wh_composite_twinned_probed</c>.
/// </summary>
internal static class TwinScanTimeout {
  /// <summary>The probe the timeout model wraps, kept under its own name.</summary>
  public const string REAL_PROBE = "_wh_composite_twinned_probed";

  /// <summary>The message the modeled timeout fails with.</summary>
  public const string MESSAGE = "the twin probe ran past its command timeout";

  /// <summary>The SQL that installs the model on a store whose schema is the connection's search path.</summary>
  /// <param name="probesPerTransaction">The most composites one transaction probes before it times out.</param>
  public static string Install(int probesPerTransaction) => $$"""
    DO $install$
    DECLARE
      v_schema text := current_schema();
    BEGIN
      IF to_regprocedure(format('%I.{{REAL_PROBE}}(uuid, uuid)', v_schema)) IS NULL THEN
        EXECUTE format('ALTER FUNCTION %I._wh_composite_twinned(uuid, uuid) RENAME TO {{REAL_PROBE}}', v_schema);
      END IF;
      EXECUTE format($create$
        CREATE OR REPLACE FUNCTION %1$I._wh_composite_twinned(p_event_id uuid, p_origin uuid) RETURNS boolean AS $probe$
        DECLARE
          v_probes integer := COALESCE(NULLIF(current_setting('whizbang_test.twin_probes', true), ''), '0')::integer + 1;
        BEGIN
          PERFORM set_config('whizbang_test.twin_probes', v_probes::text, true);
          IF v_probes > {{probesPerTransaction}} THEN
            RAISE EXCEPTION '{{MESSAGE}}';
          END IF;
          RETURN %1$I.{{REAL_PROBE}}(p_event_id, p_origin);
        END
        $probe$ LANGUAGE plpgsql
        $create$, v_schema);
    END
    $install$;
    """;
}
