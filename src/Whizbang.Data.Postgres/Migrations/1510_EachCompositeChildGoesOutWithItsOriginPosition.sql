-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 1510_EachCompositeChildGoesOutWithItsOriginPosition.sql
-- Date: 2026-12-19
-- Description: An ordinary composite goes out with each child's origin position (#3216).
--
--              An ordinary composite has no row in its origin's event store, so it went out with no origin position and
--              its children were received with none, and a receiver could only place them by their derived ids. The
--              publishing service's own fan-out did store each child, under the id every receiver derives from the
--              composite, the child's ordinal and its type, with a stream version from its append and a commit sequence
--              from the stamper. The drain now reads those back by id and sends them on the composite's envelope, by
--              ordinal, so a receiver stores each child at its origin's position, as it stores a directly delivered event.
--              This extends #1628's decision (identity-preserving bundles carry InnerCommitSequences) to ordinary
--              composites.
--
--                wh_composite_child_positions (new) for each asked id this service wrote and holds in its event store,
--                                 its commit sequence (0 until stamped) and the version it was appended at. A received
--                                 event (another service's) and an id it does not hold answer nothing.
--
--              Cost: one statement per composite the drain sends, a primary-key probe per child. Nothing else reads it; no
--              claim, inbox, receive or commit statement changes.
--
--              Rolling deploys: new object only. An older instance never calls it and sends composites as before; a newer
--              receiver reads a composite without the positions exactly as an older one did, and an older receiver skips
--              the envelope members it does not know.
--
--              Number 1510: reserved for this change (1510 to 1514).
--
-- Reversal: reversible (the down file drops wh_composite_child_positions)
-- Dependencies: 001 (wh_event_store)
-- Objects: wh_composite_child_positions

SELECT __SCHEMA__.drop_all_overloads('wh_composite_child_positions');
-- <docs>fundamentals/messaging/composite-events#each-child-carries-its-origin-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CompositeChildPositionsSqlTests.cs:PositionsOf_AnswersEachEventThisServiceWrote_AndNothingElseAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveRewindLoopTests.CompositeChildren.cs:NestedCompositeChildren_SentWithTheirOriginPositions_AreKept_LiveThroughARewindAndThroughARebuildAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_composite_child_positions(p_event_ids UUID[])
RETURNS TABLE(event_id UUID, commit_sequence BIGINT, stream_version BIGINT) AS $$
  SELECT es.event_id, COALESCE(es.commit_sequence, 0)::BIGINT, es.version::BIGINT
  FROM __SCHEMA__.wh_event_store es
  WHERE es.event_id = ANY(p_event_ids)
    AND es.origin_service_id IS NULL;
$$ LANGUAGE sql STABLE;

COMMENT ON FUNCTION __SCHEMA__.wh_composite_child_positions(UUID[]) IS
'#3216: for each asked id this service wrote and holds in its event store (origin_service_id NULL), its commit sequence (0 until stamped) and the version it was appended at: the positions the drain sends an ordinary composite''s children with, by ordinal. A received event and an id not held answer nothing. Read-only; a primary-key probe per id.';
