-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 909_ACompletionRecordsAnEventSentWithoutItsPosition.sql
-- Date: 2026-12-04
-- Description: wh_event_store.published_with_sequence records what the outbox drain actually sent (#2825).
--
--              The commit-order stamper marks an event "published with its sequence" (850) when its outbox row is still
--              waiting to be published. The drain reads the commit sequence when it fetches the row, publishes, and the
--              completion flush removes the row later; a stamp landing between the fetch and the completion marked an
--              event that left without its position, so a consumer holds no position for an event its origin calls
--              positioned, and the stamp of the stream's next event continues the published chain from it.
--
--              The drain now says, with each completion, whether the message left without its commit sequence, and the
--              completion statement records it: the events named in p_sent_without_position that the stamp marked are
--              unmarked, in the same statement that removes (or, in debug mode, marks) the outbox rows.
--
--                wh_complete_outbox_published_as_sent(UUID[], BOOLEAN, BIGINT[], UUID[])
--                    new: 570's fence and 241's complete_outbox_published in one function, with the delta folded into
--                    both modes' statement. A function of its own rather than an overload: a framework function keeps
--                    one signature (the initializer sweeps duplicate overloads), and 029 and 172 comment on
--                    complete_outbox_published by bare name. complete_outbox_published and
--                    wh_complete_outbox_published_fenced are left as they are, for an instance of the previous release.
--
--              Cost: no new statement and no new round trip. The delta is one more data-modifying CTE in the statement
--              the completion already runs: a primary-key probe of wh_event_store per event sent without a position, and
--              a write only where the stamp marked one in the window (a race; an event published before its stamp is
--              normally stamped after its row is gone and never marked). With no such event the array is empty and the
--              probe reads nothing. Events sent with their position (nearly every event once stamps keep up) are not
--              named, so they are never read.
--
-- Reversal: reversible (the down file drops the new function; nothing else changed)
-- Dependencies: 241 (complete_outbox_published), 570 (wh_complete_outbox_published_fenced, _wh_fence_outbox_ids),
--               850 (wh_event_store.published_with_sequence)
-- Objects: wh_complete_outbox_published_as_sent

-- ---------------------------------------------------------------------------------------------
-- wh_complete_outbox_published_as_sent: 570's wh_complete_outbox_published_fenced and 241's complete_outbox_published
-- in one function, with the 909 delta.
-- ---------------------------------------------------------------------------------------------
-- <docs>fundamentals/messaging/sequence-integrity#released-by-the-stamp</docs>
-- <docs>fundamentals/work-coordinator/partition-assignment#fencing</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_AnEventTheStampMarkedAfterTheDrainFetchedIt_IsRecordedAsSentWithoutItsPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_AnEventSentWithoutItsPosition_ThatNoStampMarked_IsNotWrittenAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Complete_ThatMarksNoRow_StillRecordsWhatWasSentWithoutItsPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PublishedWithSequenceRecordsWhatWasSentSqlTests.cs:Coordinator_CompletesTheRows_AndRecordsTheEventsSentWithoutTheirPositionAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreFlusherMethodsTests.cs:CompleteOutboxPublishedAsync_DeletesRowsInProductionModeAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CoordinatorOwnershipNoticesTests.cs:AFencedWrite_IsCountedByKind_AndLoggedAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__.wh_complete_outbox_published_as_sent(
  p_ids UUID[],
  p_debug_mode BOOLEAN,
  -- The partition epoch each id was claimed under, by position; NULL names none.
  p_epochs BIGINT[],
  -- 909 (#2825): the published events whose envelope carried no commit sequence; NULL or empty names none.
  p_sent_without_position UUID[]
) RETURNS INTEGER AS $$
DECLARE
  v_affected INTEGER;
  v_recovered UUID[];         -- 241: the dead letters the completed rows were recovered from
  v_dead_letter_id UUID;
BEGIN
  -- 570 (#2556): in map mode an id whose epoch is no longer its partition's is not marked; it is reported fenced.
  IF p_epochs IS NOT NULL AND p_ids IS NOT NULL AND array_length(p_ids, 1) IS NOT NULL
     AND __SCHEMA__.wh_partition_ownership_by_map() THEN
    p_ids := __SCHEMA__._wh_fence_outbox_ids(p_ids, p_epochs);
  END IF;

  IF p_ids IS NULL OR array_length(p_ids, 1) IS NULL THEN
    -- 909 (#2825): what was sent is recorded even when no row is left to mark (fenced, or completed earlier).
    UPDATE __SCHEMA__.wh_event_store es
    SET published_with_sequence = FALSE
    WHERE es.event_id = ANY(p_sent_without_position)
      AND es.published_with_sequence;
    RETURN 0;
  END IF;

  IF p_debug_mode THEN
    -- Debug mode: retain the row for forensics; stamp published_at + processed_at
    -- and set the Published bit. eligible_outbox filters published_at IS NULL so
    -- claim_work treats the row as if deleted on subsequent polls.
    -- 241: counted and collected from the statement's own rows, so the settle below reads nothing again.
    WITH completed AS (
      UPDATE __SCHEMA__.wh_outbox o
      SET processed_at = NOW(),
          published_at = NOW(),
          status = o.status | 4,         -- Published flag
          instance_id = NULL,
          lease_expiry = NULL
      FROM (
        -- 172: locked in (stream_id, created_at, message_id) order; see the production branch.
        SELECT l.message_id
        FROM __SCHEMA__.wh_outbox l
        WHERE l.message_id = ANY(p_ids)
          AND l.processed_at IS NULL
        ORDER BY l.stream_id, l.created_at, l.message_id
        FOR UPDATE OF l
      ) locked
      WHERE o.message_id = locked.message_id
        AND o.processed_at IS NULL
      RETURNING o.recovered_from_dead_letter_id
    ),
    -- 909 (#2825): an event that left without its position is not recorded as published with it, whatever the stamp
    -- saw while its row waited. Written only where the stamp marked it.
    sent_without_position AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET published_with_sequence = FALSE
      WHERE es.event_id = ANY(p_sent_without_position)
        AND es.published_with_sequence
    )
    SELECT count(*), array_agg(c.recovered_from_dead_letter_id) FILTER (WHERE c.recovered_from_dead_letter_id IS NOT NULL)
    INTO v_affected, v_recovered
    FROM completed c;
  ELSE
    -- Production mode: row exits the table on success, structurally immune to
    -- claim_work re-issuing it on the next poll cycle.
    --
    -- 172: the rows are locked in (stream_id, created_at, message_id) order before they are deleted.
    -- The bare DELETE locked them in primary-key order, which is not the order any other writer of
    -- the outbox uses; a completion flush that also reports failures holds these rows while
    -- process_outbox_failures takes more, so the two passes must run the same way. Primary-key
    -- lookups, then a sort of the batch: priced by the batch.
    WITH completed AS (
      DELETE FROM __SCHEMA__.wh_outbox o
      USING (
        SELECT l.message_id
        FROM __SCHEMA__.wh_outbox l
        WHERE l.message_id = ANY(p_ids)
          AND l.processed_at IS NULL
        ORDER BY l.stream_id, l.created_at, l.message_id
        FOR UPDATE OF l
      ) locked
      WHERE o.message_id = locked.message_id
        AND o.processed_at IS NULL
      RETURNING o.recovered_from_dead_letter_id
    ),
    -- 909 (#2825): as in debug mode.
    sent_without_position AS (
      UPDATE __SCHEMA__.wh_event_store es
      SET published_with_sequence = FALSE
      WHERE es.event_id = ANY(p_sent_without_position)
        AND es.published_with_sequence
    )
    SELECT count(*), array_agg(c.recovered_from_dead_letter_id) FILTER (WHERE c.recovered_from_dead_letter_id IS NOT NULL)
    INTO v_affected, v_recovered
    FROM completed c;
  END IF;

  -- 241 (#1722): a recovered message that has been published settles the dead letter it re-entered from (Recovered).
  -- After the outbox rows, so the outbox keeps its place first in the lock order.
  IF v_recovered IS NOT NULL THEN
    FOREACH v_dead_letter_id IN ARRAY v_recovered LOOP
      PERFORM __SCHEMA__._wh_settle_recovered_dead_letter(v_dead_letter_id, TRUE, NOW());
    END LOOP;
  END IF;

  RETURN v_affected;
END;
$$ LANGUAGE plpgsql;
COMMENT ON FUNCTION __SCHEMA__.wh_complete_outbox_published_as_sent(UUID[], BOOLEAN, BIGINT[], UUID[]) IS
'909 (#2825): completes outbox rows after a successful publish, as wh_complete_outbox_published_fenced (570) and complete_outbox_published (241) do: in map mode an id whose epoch is no longer its partition''s is not marked and is reported fenced; production deletes the rows, debug mode marks them published. Each event in p_sent_without_position left without its commit sequence and is unmarked where the stamper marked it published_with_sequence, in the statement that completes the rows, and also when no row is left to mark. Returns the rows affected.';
