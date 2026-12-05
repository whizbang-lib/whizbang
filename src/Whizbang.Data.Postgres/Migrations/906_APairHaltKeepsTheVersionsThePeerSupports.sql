-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 906_APairHaltKeepsTheVersionsThePeerSupports.sql
-- Date: 2026-12-04
-- Description: A pair's halt keeps the rule versions the peer supports (#2615).
--
--              Since #2615 two services compare integrity under the highest rule version both support, and a pair
--              halts for its versions only when the two share none (a pause: one of them must upgrade). The halt then
--              says which side must upgrade only if it keeps the range of versions the peer advertised, not only the
--              one version its message was stamped under. wh_integrity_pair_halts gains four nullable columns, the
--              peer's oldest and newest semantics and eligibility SQL versions, written by a recorder of its own,
--              wh_integrity_pair_halt_record_with_range: a new name, not a second arity of 535's recorder, so no
--              unqualified reference is ever ambiguous. A peer on a release before #2615 advertises no range and is
--              kept with its stamped version as both bounds; a peer that sent no fingerprint keeps them null.
--
--              Cost: the same one write when a pair's state changes, never per message; four integers on a table
--              bounded by peers and sides plus its PairHistory retention. Rolling deploys: 535's
--              wh_integrity_pair_halt_record is kept unchanged, so an older instance of this service records halts as before (its rows leave the new
--              columns null); adding nullable columns rewrites nothing.
--
--              Number 906: above develop's 904, leaving 905 to a pull request in flight.
--
-- Dependencies: 535 (wh_integrity_pair_halts, wh_integrity_pair_halt_record)
-- Objects: wh_integrity_pair_halts (peer_min_semantics_version, peer_max_semantics_version,
--          peer_min_eligibility_sql_version, peer_max_eligibility_sql_version), wh_integrity_pair_halt_record_with_range
-- Reversal: reversible (the down file drops the recorder and the columns; they hold only what a halt reported)
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

ALTER TABLE __SCHEMA__.wh_integrity_pair_halts
  ADD COLUMN IF NOT EXISTS peer_min_semantics_version       INTEGER NULL,
  ADD COLUMN IF NOT EXISTS peer_max_semantics_version       INTEGER NULL,
  ADD COLUMN IF NOT EXISTS peer_min_eligibility_sql_version INTEGER NULL,
  ADD COLUMN IF NOT EXISTS peer_max_eligibility_sql_version INTEGER NULL;

COMMENT ON COLUMN __SCHEMA__.wh_integrity_pair_halts.peer_min_semantics_version IS
'Issue #2615: the oldest rule-semantics version the peer supports, as its last message said; null when it sent no fingerprint.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_pair_halts.peer_max_semantics_version IS
'Issue #2615: the newest rule-semantics version the peer supports; null when it sent no fingerprint.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_pair_halts.peer_min_eligibility_sql_version IS
'Issue #2615: the oldest SQL eligibility rule version the peer supports; null when it sent no fingerprint.';
COMMENT ON COLUMN __SCHEMA__.wh_integrity_pair_halts.peer_max_eligibility_sql_version IS
'Issue #2615: the newest SQL eligibility rule version the peer supports; null when it sent no fingerprint.';

-- Keeps a pair's open halt (one per peer and side) with the versions the peer supports, updating what it says and
-- keeping the earliest halted-at. Returns the open halt as kept.
-- <docs>resilience/stream-integrity#rule-version-negotiation</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs:AHalt_KeepsTheVersionsThePeerSupports_AndIsLoadedWithThemAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntegrityPairHaltSqlTests.cs:AHaltWithNoPeerFingerprint_IsLoadedWithThePeerFieldsEmptyAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_integrity_pair_halt_record_with_range(
  p_peer                             TEXT,
  p_side                             SMALLINT,
  p_reason                           SMALLINT,
  p_differing_types                  TEXT[],
  p_local_semantics_version          INTEGER,
  p_local_eligibility_sql_version    INTEGER,
  p_local_fingerprint                TEXT,
  p_peer_semantics_version           INTEGER,
  p_peer_eligibility_sql_version     INTEGER,
  p_peer_fingerprint                 TEXT,
  p_at                               TIMESTAMPTZ,
  p_peer_min_semantics_version       INTEGER,
  p_peer_max_semantics_version       INTEGER,
  p_peer_min_eligibility_sql_version INTEGER,
  p_peer_max_eligibility_sql_version INTEGER
) RETURNS TABLE (halted_at TIMESTAMPTZ, alerted_at TIMESTAMPTZ)
LANGUAGE sql
AS $$
  INSERT INTO __SCHEMA__.wh_integrity_pair_halts AS h (
    peer, side, reason, differing_types, local_semantics_version, local_eligibility_sql_version, local_fingerprint,
    peer_semantics_version, peer_eligibility_sql_version, peer_fingerprint, halted_at,
    peer_min_semantics_version, peer_max_semantics_version, peer_min_eligibility_sql_version, peer_max_eligibility_sql_version)
  VALUES (p_peer, p_side, p_reason, COALESCE(p_differing_types, '{}'), p_local_semantics_version,
    p_local_eligibility_sql_version, p_local_fingerprint, p_peer_semantics_version, p_peer_eligibility_sql_version,
    p_peer_fingerprint, p_at, p_peer_min_semantics_version, p_peer_max_semantics_version,
    p_peer_min_eligibility_sql_version, p_peer_max_eligibility_sql_version)
  ON CONFLICT (peer, side) WHERE resumed_at IS NULL DO UPDATE SET
    reason                           = EXCLUDED.reason,
    differing_types                  = EXCLUDED.differing_types,
    local_semantics_version          = EXCLUDED.local_semantics_version,
    local_eligibility_sql_version    = EXCLUDED.local_eligibility_sql_version,
    local_fingerprint                = EXCLUDED.local_fingerprint,
    peer_semantics_version           = EXCLUDED.peer_semantics_version,
    peer_eligibility_sql_version     = EXCLUDED.peer_eligibility_sql_version,
    peer_fingerprint                 = EXCLUDED.peer_fingerprint,
    peer_min_semantics_version       = EXCLUDED.peer_min_semantics_version,
    peer_max_semantics_version       = EXCLUDED.peer_max_semantics_version,
    peer_min_eligibility_sql_version = EXCLUDED.peer_min_eligibility_sql_version,
    peer_max_eligibility_sql_version = EXCLUDED.peer_max_eligibility_sql_version,
    halted_at                        = LEAST(h.halted_at, EXCLUDED.halted_at)
  RETURNING h.halted_at, h.alerted_at;
$$;

COMMENT ON FUNCTION __SCHEMA__.wh_integrity_pair_halt_record_with_range(TEXT, SMALLINT, SMALLINT, TEXT[], INTEGER, INTEGER, TEXT, INTEGER, INTEGER, TEXT, TIMESTAMPTZ, INTEGER, INTEGER, INTEGER, INTEGER) IS
'Issue #2615: keeps a pair''s open halt (one per peer and side) with the versions the peer supports, keeping the earliest halted-at.';
