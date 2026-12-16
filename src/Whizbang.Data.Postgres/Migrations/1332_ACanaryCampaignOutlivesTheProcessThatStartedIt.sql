-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1332_ACanaryCampaignOutlivesTheProcessThatStartedIt.sql
-- Date: 2026-12-12
-- Description: Every unresolved canary campaign is listed from its table, with its probes, so any recovery worker can
--              evaluate it and give its probes their one attempt, and a campaign of a generation no longer running is
--              closed as abandoned (#3080).
--
--              The failure, two defects. A campaign's probes return to Pending with no recovery attempts
--              (begin_canary_probes, 127), and for a reason whose rule allows none (MaxRecoveryAttempts 0: an archived or
--              sealed stream, a mixed stream, a poison redelivery loop, a receptor denial) the worker's exhaustion check
--              re-held each probe before re-driving it, so the campaign never resolved. And the worker kept the campaigns
--              it evaluated in memory, for its own generation only, so every deploy orphaned the pending ones, which the
--              retention keeps as work: one more row per held cohort per deploy, never evaluated again.
--
--                wh_unresolved_canary_campaigns   every campaign with no verdict (Pending), with its generation and probe
--                                   ids, oldest first. The worker reads it once per scan: its probes are given one
--                                   attempt whatever their reason's rule, and each campaign is evaluated by its own
--                                   generation.
--                wh_abandon_canary_campaign   closes a Pending campaign as Abandoned (verdict 4, verdict_at now), and
--                                   removes the fingerprint's earlier abandoned campaigns, so a cohort held across many
--                                   deploys keeps one. An abandoned campaign spends no generation budget (only a Fail
--                                   does) and is not a Pass, so its rows are neither condemned nor re-driven by it; the
--                                   retention removes it once its cohort is gone, as any finished campaign.
--
--              Cost. A read of wh_dlq_probe_campaigns per recovery scan (a few rows: one per held cohort and generation)
--              and a primary-key update per abandoned campaign; nothing on the claim, inbox or outbox paths.
--
--              Rolling deploys. Nothing changes a signature. An instance before this version keeps evaluating its own
--              generation's campaigns from memory; one that finds its campaign abandoned evaluates it as before
--              (evaluate_canary_campaign never overwrites a verdict), so the two never conflict.
--
--              Number 1332: 1306 to 1329 are taken by the round's other branches, 1330 and 1331 by #3082 and #3085.
--
-- Dependencies: 127 (wh_dlq_probe_campaigns, evaluate_canary_campaign)
-- Objects: wh_unresolved_canary_campaigns, wh_abandon_canary_campaign
-- Reversal: reversible (the down file drops both functions; an abandoned campaign keeps verdict 4, which the retention
--           and every reader before this version treat as finished)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README
--            rule 12).

SELECT __SCHEMA__.drop_all_overloads('wh_unresolved_canary_campaigns');

-- Every canary campaign with no verdict yet (Pending), oldest first: its fingerprint, the generation that started it,
-- and its probe dead-letter ids. Reads only.
-- <docs>operations/dead-letter-queue/canary-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:UnresolvedCampaigns_AreListedWithTheirGenerationAndProbes_AndAResolvedOneIsNotAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_unresolved_canary_campaigns()
RETURNS TABLE(fingerprint VARCHAR(16), generation TEXT, probe_ids UUID[])
LANGUAGE sql STABLE AS $$
  SELECT c.fingerprint, c.generation, c.probe_ids
  FROM __SCHEMA__.wh_dlq_probe_campaigns c
  WHERE c.verdict = 0
  ORDER BY c.started_at, c.fingerprint, c.generation;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_unresolved_canary_campaigns() IS
'1332 (#3080): every Pending canary campaign with its generation and probe ids, oldest first. The recovery worker reads it each scan to give the probes one attempt and to evaluate each campaign by its own generation.';

SELECT __SCHEMA__.drop_all_overloads('wh_abandon_canary_campaign');

-- Closes a Pending campaign as Abandoned (verdict 4, verdict_at now) and removes the earlier abandoned campaigns of its
-- fingerprint, so a cohort keeps at most one. Returns whether the campaign was Pending and is now abandoned.
-- <docs>operations/dead-letter-queue/canary-recovery</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:AbandoningACampaign_ClosesIt_AndKeepsOneAbandonedCampaignPerCohortAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:AbandoningAResolvedCampaign_ChangesNothingAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_abandon_canary_campaign(
  p_fingerprint VARCHAR(16),
  p_generation TEXT
) RETURNS BOOLEAN
LANGUAGE plpgsql AS $$
DECLARE
  v_abandoned INTEGER;
BEGIN
  UPDATE __SCHEMA__.wh_dlq_probe_campaigns c
  SET verdict = 4, verdict_at = NOW()             -- CanaryVerdictKind.Abandoned
  WHERE c.fingerprint = p_fingerprint AND c.generation = p_generation AND c.verdict = 0;
  GET DIAGNOSTICS v_abandoned = ROW_COUNT;
  IF v_abandoned > 0 THEN
    DELETE FROM __SCHEMA__.wh_dlq_probe_campaigns c
    WHERE c.fingerprint = p_fingerprint AND c.generation <> p_generation AND c.verdict = 4;
  END IF;
  RETURN v_abandoned > 0;
END;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_abandon_canary_campaign(VARCHAR, TEXT) IS
'1332 (#3080): closes a Pending canary campaign as Abandoned (verdict 4) and removes its fingerprint''s earlier abandoned campaigns. Abandoned spends no generation budget and is not a Pass.';
