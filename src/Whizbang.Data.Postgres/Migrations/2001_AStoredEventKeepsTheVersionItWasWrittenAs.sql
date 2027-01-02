-- Copyright (c) whizbang-lib contributors.
-- SPDX-License-Identifier: MIT

-- Migration: 2001_AStoredEventKeepsTheVersionItWasWrittenAs.sql
-- Date: 2027-01-01
-- Description: An event that goes through the outbox or the inbox keeps the version its payload was written as (#3372).
--
--              An envelope says which version of which message its payload was written as (cv), for a message past its first
--              version or named by another key than its type. The event store's own appends keep it in the stored metadata.
--              Both emit chains build that metadata from the envelope's id and hops, and left it out, so an event was read
--              back as one whose version isn't known, and a converter was told the first.
--
--                _emit_event_store_chain     (last word 1143) copies cv from the envelope into the metadata it stores
--                _wh_emit_received_events    (last word 1801) the same
--
--              Cost: one key read from a document already in hand, per event. An envelope without cv stores what it did.
--
--              Rolling deploys: both functions are replaced in place. Until they are, a stored event says no version.
--
-- Reversal: reversible (the down file restores both functions whole)
-- Dependencies: 1143 (_emit_event_store_chain), 1801 (_wh_emit_received_events)
-- Objects: _emit_event_store_chain, _wh_emit_received_events
-- Constants: the double-underscore tokens in this file (for example __SCHEMA__) are substituted at apply time (README rule 12).

-- _emit_event_store_chain: last word 1143, copied whole; 2001: the stored metadata keeps the envelope's contract version.
-- <docs>fundamentals/events/superseding-events#each-lane-counts-its-own-copy</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MixedOriginSlotSqlTests.cs:ANewCopyAfterACutCarriedItsKey_IsNotCountedAgain_AndLaterCutsOfItMoveNothingAsync</tests>
-- <docs>fundamentals/security/subject-data-protection#how-it-works</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedEventsEndToEndTests.cs:AProtectedEvent_IsStoredAndSentAsCiphertext_TaggedWithItsSubjects_AndAPerspectiveAppliesPlaintextAsync</tests>
-- <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DataProtection/DapperProtectedEventsTests.cs:AnOutboxCopy_IsStoredTaggedWithTheSubjectsItsMetadataCarriesAsync</tests>
-- <docs>fundamentals/work-coordinator/partition-assignment#the-intake-owner</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IntakeOwnerQueuesSqlTests.cs:TheOutboxChain_InMapMode_QueuesPerspectiveWorkNamingThePartitionsOwner_EvenWhenAnotherInstanceWroteItAsync</tests>
-- <docs>fundamentals/events/message-contract-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredContractVersionSqlTests.cs:TheOutboxChain_KeepsTheVersionAPayloadWasWrittenAsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._emit_event_store_chain(
  p_outbox_message_ids UUID[],
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;  -- NOSONAR S1192: the field name recurs per function; PL/pgSQL has no file-level constants
  c_field_hops CONSTANT TEXT := 'Hops';
  c_field_contract CONSTANT TEXT := 'cv';  -- 2001: MessageContractStamp.NAME
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_streams UUID[];                        -- 266: the batch's streams, in lock order
  v_ends_a_stream BOOLEAN;                 -- 266: the batch carries a terminal event
  v_any_sealed BOOLEAN;                    -- 271: a stream of the batch is sealed
  v_any_archived BOOLEAN;                  -- 271: a stream of the batch is archived (and not sealed)
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 927 (#2832): the events this call would copy, so a copy that stored fewer is known without a read.
  v_candidate_count INTEGER;
BEGIN
  IF p_outbox_message_ids IS NULL OR cardinality(p_outbox_message_ids) = 0 THEN
    RETURN 0;
  END IF;

  -- Per-stream advisory locks. Without these, two concurrent transactions can both
  -- read MAX(version)=N from wh_event_store and both attempt INSERT at version=N+1,
  -- violating idx_event_store_stream UNIQUE(stream_id, version) (PG error 23505). The
  -- legacy process_work_batch ran serially through one ProcessWorkBatchAsync call so
  -- the race didn't exist; the new path lets parallel handlers / strategy flushes
  -- target the same stream concurrently.
  --
  -- Lock order is the stream id, sorted ascending, which keeps the nesting deadlock-free between
  -- any pair of transactions touching overlapping stream sets.
  -- pg_advisory_xact_lock auto-releases at commit/rollback.
  -- 266 (#1733): the read that finds the batch's streams also notes whether the batch ends one, so the sealing check
  -- below costs no second read of the batch.
  SELECT array_agg(b.sid ORDER BY b.sid), COALESCE(bool_or(b.ends_stream), false)
    INTO v_streams, v_ends_a_stream
  FROM (
    SELECT o.stream_id AS sid,
           bool_or(COALESCE(o.flags, 0) & c_flag_terminal <> 0
                   AND COALESCE(o.flags, 0) & c_flags_off_the_ledger = 0) AS ends_stream
    FROM __SCHEMA__.wh_outbox o
    WHERE o.message_id = ANY(p_outbox_message_ids)
      AND o.is_event = true
      AND o.stream_id IS NOT NULL
    GROUP BY o.stream_id
  ) AS b;

  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || streams_to_lock.sid::text))
  FROM (
    SELECT u.sid FROM unnest(v_streams) AS u(sid) ORDER BY u.sid
  ) AS streams_to_lock;

  -- 266 (#1733): a sealed stream refuses every append. The refused event alone is dead-lettered, with the refusal as
  -- its error text, and the copy below stores the rest of the batch; a raise here would fail every stream in the batch
  -- for one sealed stream. Under the locks taken above, so a seal cannot land between this check and the copy.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal (a sealed stream's
  -- refusal is the seal's). One probe per stream of idx_stream_lifecycle_closed, which holds only the sealed and the
  -- archived streams, answers both, so the common case (none of either, no terminal event) costs what 266's probe cost.
  SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
         COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
    INTO v_any_sealed, v_any_archived
  FROM __SCHEMA__.wh_stream_lifecycle l
  WHERE l.stream_id = ANY(v_streams)
    AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
  IF v_ends_a_stream OR v_any_sealed THEN
    PERFORM __SCHEMA__._wh_refuse_sealed_stream_outbox_events(p_outbox_message_ids, p_instance_id, p_now);
  END IF;
  IF v_any_archived THEN
    PERFORM __SCHEMA__._wh_refuse_archived_stream_outbox_events(p_outbox_message_ids, p_instance_id, p_now);
    -- 296 (#1734): the archived streams the refusal left alone start their new generation.
    PERFORM __SCHEMA__._wh_start_new_generations(v_streams);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Phase 4.5A-equivalent: store outbox events into wh_event_store with sequential versioning.
  -- 573 (#2551): a stream's events are numbered in the order the batch lists them, which is the order the producer
  -- emitted them (store_outbox_messages hands them over in that order), never by id. An id is time-ordered and says
  -- nothing about stream position: a derived id sorts at its cause, so an effect derived from a cause can sort before
  -- it. An id listed twice keeps its first position.
  -- Phase H step 10 slice 3: version is computed via a correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, if a future refactor weakens or bypasses the lock, the
  -- per-row MAX read still picks up any concurrent commits.
  -- Migration 061: o.flags carried into wh_event_store.flags (was dropped here previously).
  WITH outbox_events AS (
    SELECT
      o.message_id,
      o.stream_id,
      o.message_type,
      o.event_data,
      o.metadata,
      o.scope,
      o.flags,
      o.created_at,
      ROW_NUMBER() OVER (PARTITION BY o.stream_id ORDER BY batch.position) AS row_num,
      -- 840 (#2659): the stream version the event's unit of work read, when its append names one.
      expected.version AS expected_version
    FROM (
      SELECT listed.message_id, min(listed.position) AS position
      FROM unnest(p_outbox_message_ids) WITH ORDINALITY AS listed(message_id, position)
      GROUP BY listed.message_id
    ) AS batch
    JOIN __SCHEMA__.wh_outbox o ON o.message_id = batch.message_id
    -- 840 (#2659): the versions store_outbox_messages names for this call, in a transaction-local setting it sets only
    -- when a write names one and clears after the call. Read once per statement; unset or empty, nothing is joined.
    LEFT JOIN jsonb_to_recordset(NULLIF(current_setting('whizbang.expected_stream_versions', true), '')::jsonb)
      AS expected(event_id UUID, version BIGINT)
      ON expected.event_id = o.message_id
    WHERE o.message_id = ANY(p_outbox_message_ids)
      AND o.is_event = true
      AND o.stream_id IS NOT NULL
  ),
  -- Migration 072: materialize the extracted payload + built metadata ONCE, so the pointer INSERT
  -- and the ephemeral body offload read identical values without recomputing the JSON extraction.
  computed_full AS (
    SELECT
      oe.message_id,
      oe.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(oe.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(oe.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (oe.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(oe.event_data::jsonb -> 'p', oe.event_data::jsonb -> 'Payload', oe.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(oe.event_data::jsonb -> 'p', oe.event_data::jsonb -> 'Payload', oe.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(oe.event_data::jsonb -> 'h', oe.event_data::jsonb -> c_field_hops, oe.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(oe.event_data::jsonb -> 'id', oe.event_data::jsonb -> c_field_message_id, oe.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(oe.event_data::jsonb -> 'h', oe.event_data::jsonb -> c_field_hops, oe.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN oe.metadata IS NOT NULL
             AND jsonb_typeof(oe.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((oe.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END || CASE
        -- 2001 (#3372): which version of which message the payload was written as, when the envelope says.
        WHEN jsonb_typeof(oe.event_data::jsonb -> c_field_contract) = 'object'
        THEN jsonb_build_object(c_field_contract, oe.event_data::jsonb -> c_field_contract)
        ELSE '{}'::jsonb
      END AS full_meta,
      oe.scope,
      oe.row_num,
      oe.expected_version,
      oe.flags,
      -- 927 (#2832): the fingerprint of the inputs the event's id was derived from, from the envelope (wire 'dfp'); NULL
      -- for a minted id and from a producer built before it.
      (oe.event_data::jsonb ->> 'dfp')::INTEGER AS derivation_fingerprint,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(oe.flags, 0) & c_flag_superseding <> 0 THEN oe.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and its superseding group, beside the key, on a flagged row only.
      CASE WHEN COALESCE(oe.flags, 0) & c_flag_superseding <> 0 THEN oe.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- 932 (#2850): the subjects a protected event's values belong to, stamped in its metadata ('ds') at dispatch.
      __SCHEMA__._wh_subject_ids(oe.metadata::jsonb) AS subject_ids
    FROM outbox_events oe
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(oe.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, supersede_key, supersede_group, derivation_fingerprint, subject_ids
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 840 (#2659): an event whose append names the version its unit of work read is checked against the head this
      -- statement numbers from, under the per-stream locks taken above, in this same statement: no other read, no write.
      -- The check raises SQLSTATE WHV01 and the whole call rolls back when the stream moved since the read.
      CASE
        WHEN c.expected_version IS NULL THEN head.version + c.row_num
        -- The check either passes or raises; the event is numbered from the append's own head either way.
        WHEN __SCHEMA__._wh_checked_stream_version(c.stream_id, c.message_id, c.expected_version, head.hot_version, c.row_num)
          THEN head.version + c.row_num
      END,
      p_now,
      c.flags,
      c.supersede_key,
      c.supersede_group,
      -- 927 (#2832): written by the insert that writes the row.
      c.derivation_fingerprint,
      -- 932 (#2850): and the subjects, by the same insert.
      c.subject_ids
    FROM computed c
    -- 296 (#1734): a stream with nothing hot in a batch that held an archived stream may be a new generation, which
    -- continues from its ledger row's last version; any other batch reads nothing more. 840: read once per row as before,
    -- as a lateral so the check above compares against the same head the version is numbered from.
    -- The highest stored version is kept apart (hot_version) for the check, which reads wh_stream_head only when it is null.
    CROSS JOIN LATERAL (
      SELECT hot.version AS hot_version,
             COALESCE(hot.version,
                      CASE WHEN v_any_archived THEN
                        (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
                      END,
                      0) AS version
      FROM (SELECT MAX(es.version) AS version FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id) AS hot
    ) AS head
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key
  ),
  -- Migration 077 (full split): offload EVERY body. Joined to stored_events so only events actually
  -- stored this call get a body row; ON CONFLICT keeps re-store idempotent.
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(__EMPTY_UUID__::uuid), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key
                   -- 987: in this service's own lane; a received copy of the key is counted in its origin's lane.
                   AND o.origin_service_id IS NULL)
               -- 989: nor a key a cut carried for this lane, which stands for its oldest copy.
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
                 WHERE cs.lane = __EMPTY_UUID__::uuid AND cs.stream_id = c.stream_id
                   AND cs.slot_group = COALESCE(c.supersede_group, c.event_type) AND cs.slot_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement, so the event and the seal commit
  -- together; every other append writes state, sealed_at and sealed_reason back unchanged, which keeps it heap-only.
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  -- 927 (#2832): and how many events the copy was given, counted over the rows already computed (no read).
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         (SELECT count(*) FROM computed)
    INTO v_stored_event_ids, v_superseding_ids, v_candidate_count
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 927 (#2832): an event the copy skipped was already stored (ON CONFLICT DO NOTHING), or lost a version race. Only then
  -- is the store read again, to tell a retry (the same fingerprint, a silent no-op as before) from another emission
  -- that derived the same id (refused: dead-lettered, and raised to an awaiting caller by store_outbox_messages). An
  -- ordinary batch stores every event and reads nothing more.
  IF v_count < v_candidate_count THEN
    PERFORM __SCHEMA__._wh_refuse_outbox_derived_id_collisions(p_outbox_message_ids, v_stored_event_ids, p_instance_id);
  END IF;

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Phase 4.6-equivalent: auto-create perspective events for matching event types.
  -- Phase H step 6 slice 2: populate partition_number via compute_partition(stream_id, p_partition_count)
  -- so claim_orphaned_perspective_events can apply partition-modulo load balancing symmetric
  -- with the outbox / inbox claim paths.
  -- Slice 26.14: route the lease through wh_active_streams. When a live owner is pinned for
  -- the stream, lease to that owner regardless of which instance ran the commit, eliminates
  -- the cross-instance saga race (different instances commit to the same stream, each
  -- selfishly leasing to themselves, drainer races) that produced the residual ~1000 cursor
  -- inversions in a production run. When no live owner is pinned yet (new stream OR stale owner),
  -- fall back to the commit instance so sync paths (UI waiting on a perspective checkpoint)
  -- don't pay claim_orphaned-polling-interval latency on first-event-per-stream.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_outbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- Migration 061: collective-event routing. A collective event carries no perspective
  -- association, route it to the single fixed __collective__ sink so the perspective worker
  -- dispatches it via ICollectiveDispatcher exactly once (the dispatcher fans out to every
  -- matching model handler internally). One sink row per collective event, driven by the
  -- flag bit, independent of associations. Same partition / owner-lease / dedupe semantics as
  -- the association branch above.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    c_collective_sink,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_outbox src ON src.message_id = es.event_id
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND (es.flags & c_flag_collective) = c_flag_collective
    -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
    AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = c_collective_sink
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- Slice 26.4: wake the commit-order stamper. PG buffers NOTIFY until COMMIT and
  -- dedups (channel, payload) within the transaction, so a tx storing 10k events
  -- delivers exactly one wh_committed notification to each LISTEN-er. The stamper
  -- is the only listener; on wake it runs stamp_pending_commit_sequences within ~1ms
  -- instead of waiting for its polling tick.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._emit_event_store_chain(UUID[], UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER) IS
  'Copies the given outbox events into the event store and queues their perspective work (the outbox emit chain). '
  '1143 (#2958): each work row records the owner of its partition as its intake owner in map mode. '
  '2001 (#3372): the stored metadata keeps the version the payload was written as (cv).';

-- _wh_emit_received_events: last word 1801, copied whole; 2001: the stored metadata keeps the envelope's contract version.
-- <docs>fundamentals/messaging/collective-events#a-history-change-decides-again</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ReconcileRewindDeclarationSqlTests.cs:AReceivedEventStoredBehindItsCursor_RecordsWhereTheHistoryChanged_TheEarliestWhileTheFlagIsSetAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/DigestEligibilityGuardTests.cs:NoDigestFunction_WritesTheEligibilityRuleByHandAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#every-place-that-decides-a-position</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.ConfirmedByTheOrder.cs:TheVerdict_IsTheScreensFlagConfirmedByTheReplay_UnderEachRule_WhateverTheMarksAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.ConfirmedByTheOrder.cs:UnderRuleTwo_AnEventAfterTheAppliedVersion_WithALowerSequence_IsNoStraggler_OnAnIncompleteCursorAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.ConfirmedByTheOrder.cs:AnUnflaggedReceipt_ReadsWhatItReadBeforeTheConfirmation_AndAFlaggedOneReadsTheStreamOnceAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Migrations/StreamOrderOneImplementationGuardTests.cs:TheReceiveChain_ConfirmsEveryFlaggedStraggler_ThroughTheOneOrderAsync</tests>
-- <docs>fundamentals/event-store/origin-version-order#composite-children</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:CompositeChildrenReceivedAfterTheAppliedCreatingEvent_AreNoStragglers_WhateverTheirIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:CompositeChildrenReceivedTogetherWithTheCreatingEvent_AreStoredAfterIt_WhateverTheirIdsAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositeChildren.cs:ACompositeChildWhoseCompositeSortsBelowAnAppliedEvent_IsDeclared_ThoughItsOwnIdSortsAboveAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositePlace.cs:ANestedCompositesChildrenReceivedAfterTheAppliedCreatingEvent_AreNoStragglers_WhateverTheCompositesIdAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CursorOriginMarksSqlTests.CompositePlace.cs:APositionedNewcomer_BelowAnAppliedChildsPlace_IsDeclared_ThoughTheChildsOwnIdSortsBelowItAsync</tests>
-- <docs>fundamentals/work-coordinator/claim-loop</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorePassLockOrderSqlTests.cs:TheStampOfEventsItStores_TakesItsRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorePassLockOrderSqlTests.cs:TheStampOfEventsAlreadyStored_TakesItsRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorePassLockOrderSqlTests.cs:TheRefundOfHeldBackEvents_TakesItsRowsInMessageIdOrderAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorePassLockOrderSqlTests.cs:TheWrites_ReadThroughThePrimaryKeyIndex_AndLockNoRowBeforeTheyWriteItAsync</tests>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StorePassLockOrderSqlTests.cs:TheWrites_ChangeNothingTheCallerNoLongerHoldsAsync</tests>
-- <docs>fundamentals/events/message-contract-versions</docs>
-- <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StoredContractVersionSqlTests.cs:TheReceiveChain_KeepsTheVersionAPayloadWasWrittenAsAsync</tests>
CREATE OR REPLACE FUNCTION __SCHEMA__._wh_emit_received_events(
  p_instance_id UUID,
  p_lease_expiry TIMESTAMPTZ,
  p_now TIMESTAMPTZ,
  p_partition_count INTEGER DEFAULT 10000,
  -- 1142 (#2958): the streams to store; NULL stores every stream the instance holds, as the claim's pass does.
  p_stream_ids UUID[] DEFAULT NULL
) RETURNS INTEGER AS $$
DECLARE
  v_stored_event_ids UUID[];
  v_count INTEGER;
  v_local_service_id UUID;
  c_field_message_id CONSTANT TEXT := __ENVELOPE_FIELD_MESSAGE_ID__;
  c_field_hops CONSTANT TEXT := 'Hops';
  c_field_contract CONSTANT TEXT := 'cv';  -- 2001: MessageContractStamp.NAME
  c_source_perspective CONSTANT TEXT := __CATEGORY_PERSPECTIVE__;
  -- Migration 061: collective routing sink + flag bit (EventFlags.Collective = 1 << 0).
  c_collective_sink CONSTANT TEXT := '__collective__';
  c_flag_collective CONSTANT INTEGER := 1;
  c_flag_at_most_once CONSTANT INTEGER := 32;  -- EventFlags.AtMostOnce (1 << 5), 214
  -- 260: EventFlags.Ephemeral (1 << 3) | EventFlags.Compacted (1 << 4), the events the lifecycle ledger does not count.
  c_flags_off_the_ledger CONSTANT INTEGER := 24;
  -- 228 (#1546): the rows this pass would copy, for the refusal before the copy.
  v_candidate_ids UUID[];
  v_candidate_streams UUID[];
  v_candidate_flags INTEGER[];
  v_candidate_types TEXT[];
  c_flag_terminal CONSTANT INTEGER := 64;  -- 266: EventFlags.Terminal (1 << 6)
  c_flag_superseding CONSTANT INTEGER := 128;  -- 295: EventFlags.Superseding (1 << 7)
  v_superseding_ids UUID[];                -- 295: the stored events that carry a superseding key
  v_sealed_refused UUID[];                 -- 266: the rows a sealed stream refused
  v_any_sealed BOOLEAN;                    -- 271: a candidate's stream is sealed
  v_any_archived BOOLEAN;                  -- 271: a candidate's stream is archived (and not sealed)
  v_archived_refused UUID[];               -- 271: the rows an archived stream refused
  v_write_form TEXT;                       -- 285: Full, Slim or Linked
  v_full_for TEXT[];                       -- 285: the type names and namespaces kept full
  v_trim BOOLEAN;                          -- 537: the trim gate is open (wh_settings metadata_trim_row_values)
  v_pack BOOLEAN;                          -- 720: the packing gate is open (the packed-vectors conversion is journaled)
  v_keep_all BOOLEAN;                      -- 285: debug mode or the Full form keeps every row full
  v_any_collective BOOLEAN;                -- 367: an event this pass stored carries the collective flag
  -- 853 (#1627): the rows this pass held back for their predecessor (AwaitingPredecessor).
  v_gap_waiting UUID[];
  -- 566 (#2554, #2555): the service's switch, read once: on, the partition ownership table alone decides.
  v_map BOOLEAN := __SCHEMA__.wh_partition_ownership_by_map();
  -- 928 (#2832): rows a stamp marked finished; more than this pass stored means some event was already in the store.
  v_stamped INTEGER;
  -- 1801 (#3346): the rows a write below is to take, read before it, so it takes them in message_id order.
  v_write_ids UUID[];
  -- 1201 (#2994): stream order rule 2 is in force (wh_settings stream_order_rule), read once, after the pass knows it
  -- has events to store.
  v_version_first BOOLEAN;
BEGIN
  -- Migration 087: resolve the LOCAL service id once. store_inbox_messages (062) COALESCEs a
  -- missing envelope SourceServiceId to the local id, so a wh_inbox row attributed to SELF (or
  -- zero) is a locally-originated event (loopback), its origin_service_id must stay NULL,
  -- matching the 046 contract ("NULL for locally-originated events").
  SELECT service_id INTO v_local_service_id FROM __SCHEMA__.wh_service_config LIMIT 1;

  -- Phase H step 10 slice 2: per-stream advisory locks. Mirrors _emit_event_store_chain (lines
  -- 311-329). Without these, two concurrent claim_work calls (e.g., NOTIFY-driven wake racing
  -- a heartbeat-driven poll) can both read MAX(version)=N from wh_event_store for the same
  -- stream and both attempt INSERT at version=N+1, violating idx_event_store_stream
  -- UNIQUE(stream_id, version) (PG error 23505). Reproduced in production on a consumer's
  -- service during job creation. Lock order is hashtext(stream_id::text), sorted ASC,
  -- ensures deadlock-free nesting between any pair of transactions touching overlapping stream
  -- sets. pg_advisory_xact_lock auto-releases at commit/rollback.
  PERFORM pg_advisory_xact_lock(hashtext('wh_event_store:' || sid::text))
  FROM (
    -- 162: every column this pass reads is on wh_inbox_state, so the lock pass never touches the
    -- wide message row at all. chain_emitted_at moved here precisely so this predicate stays on one
    -- table and one partial index can cover it; see idx_inbox_state_chain_pending.
    SELECT DISTINCT ist.stream_id AS sid
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      -- 158: only rows this chain has never read (idx_inbox_state_chain_pending); every held row was
      -- read against the event store on every poll before, twice.
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
    ORDER BY ist.stream_id
  ) AS streams_to_lock;

  -- 367: no candidate, nothing to copy. The lock pass selects by the same predicate as every later read of this pass
  -- (the refusals' candidates, the copy's inbox_events), so when it locks nothing they find nothing, and only the stamp
  -- below has work: rows whose event is already stored. Each statement skipped is one not planned, and this function
  -- inherits claim_work's force_custom_plan. A row a concurrent claim commits after this read is not lost: it is still
  -- unstamped, so the next claim's guard runs this pass for it, as it would have after any pass that missed it.
  IF NOT FOUND THEN
    -- 1801 (#3346): the rows are read, then written in message_id order (_wh_stamp_received_events_stored).
    SELECT array_agg(ist.message_id) INTO v_write_ids
    FROM __SCHEMA__.wh_inbox_state ist
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      );
    -- 928 (#2832): every row stamped here found its id already stored; each is compared with the stored event.
    v_stamped := __SCHEMA__._wh_stamp_received_events_stored(p_instance_id, v_write_ids, p_now);
    IF v_stamped > 0 THEN
      PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, ARRAY[]::UUID[]);
    END IF;
    RETURN 0;
  END IF;

  -- 228 (#1546): a received event that would make its stream hold both ephemeral and Sourced events is refused
  -- before the copy. Nobody awaits a claim, so every refusal here is dead-lettered: recorded in wh_dead_letters and
  -- its lease row completed in place, so the copy below no longer sees it and the claim never offers it again. The
  -- message row is not touched here: this runs inside claim_work after the stream ledger, and wh_inbox comes first
  -- in the canonical lock order. The rows are the ones the copy reads, by the same predicate, under the locks taken
  -- above.
  --
  -- 574 (#2551): the candidates are listed in RECEIVE ORDER, the order this pass versions each stream in and the order
  -- the refusals judge "first" and "after" by (their position in these arrays). Never by id: an id is time-ordered,
  -- never stream position. Receive order is the order a replay folds the stream in (ReplayEventOrder, #2257), so what
  -- is stored and what a replay folds agree:
  --   * each origin's events in the origin's order: its commit sequence (the origin position the event carries);
  --   * an origin's event that carries no position (0: a fan-out child, or a redelivery that lost it) goes before the
  --     first of its origin's positioned events, in origin order, whose id sorts after its own, and after them all when
  --     none does. This is the replay's rule for it (#2379) and the one fallback to an id: nothing positional exists;
  --   * between origins, the arrival order: each origin's events are dealt, in the origin's order, into the arrival
  --     slots that origin holds (received_at, then origin, then the origin's own order breaking a tie).
  -- A received event of this service, or one with no origin, is one origin (the empty id), as the copy files it.
  --
  -- 1201 (#2994): under stream order rule 2 an origin's events that carry an origin stream version are the backbone, in
  -- version order (the id breaking a tie), whatever their commit sequences say: sequences stamped before migration 197
  -- can be inverted within a stream. An event without a version keeps, among the others without one, the order above,
  -- and goes before the first backbone event it precedes: by the commit sequences when both carry one, by id otherwise,
  -- and after the backbone when it precedes none. Under rule 1 no event is backbone and the order is the one above,
  -- unchanged. This is ReplayEventOrder's rule for each version, so what is stored and what a replay folds agree.
  v_version_first := __SCHEMA__._wh_stream_order_version_first();
  WITH cand AS (
    SELECT ist.message_id, ist.stream_id, i.flags, i.message_type, ist.received_at,
           CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                     OR i.source_service_id = v_local_service_id
                THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS origin,
           NULLIF(i.source_commit_sequence, 0) AS origin_seq,
           -- 913 (#2800): the origin stream version, the position of an event published before its stamp.
           i.source_stream_version AS origin_ver,
           -- 1201 (#2994): a backbone event of rule 2: it carries an origin stream version.
           (v_version_first AND i.source_stream_version IS NOT NULL) AS backbone,
           -- 1491 (#3216): the id the event is placed by where nothing positional places it: its composite's, for a
           -- composite's derived child that arrived without a position (its first hop names the composite, read from the
           -- stored envelope only for such an event; _wh_composite_child_of); its own otherwise.
           CASE WHEN NULLIF(i.source_commit_sequence, 0) IS NOT NULL OR i.source_stream_version IS NOT NULL THEN ist.message_id
                -- 1512: at the top of its composite's ordinal (_wh_composite_place, 1511).
                ELSE COALESCE(__SCHEMA__._wh_composite_place(__SCHEMA__._wh_composite_child_of(ist.message_id,
                       __SCHEMA__._wh_try_uuid(COALESCE(i.event_data::jsonb #>> '{h,0,ca}', i.event_data::jsonb #>> '{Hops,0,ca}',
                                                        i.event_data::jsonb #>> '{Hops,0,CausationId}', i.event_data::jsonb #>> '{hops,0,ca}')),
                       __SCHEMA__.normalize_event_type(i.message_type))), ist.message_id)
           END AS place_message_id
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- The origin-order key: a positioned event's own (position, id); for an unpositioned event, the (position, id) of the
  -- positioned event it goes just before (#2379), and none when it goes after them all. 913 (#2800): it goes before a
  -- positioned event by their origin stream versions when both carry one, and by id only otherwise.
  keyed AS (
    SELECT k.*,
           COALESCE(k.origin_seq, nx.origin_seq) AS origin_key,
           CASE WHEN k.origin_seq IS NOT NULL THEN k.message_id ELSE nx.message_id END AS origin_key_id
    FROM cand k
    LEFT JOIN LATERAL (
      SELECT p.origin_seq, p.message_id FROM cand p
      WHERE p.stream_id = k.stream_id AND p.origin = k.origin AND p.origin_seq IS NOT NULL
        -- 1201 (#2994): the events without a version are ordered among themselves; the backbone places them below.
        AND NOT p.backbone
        AND CASE WHEN k.origin_ver IS NOT NULL AND p.origin_ver IS NOT NULL THEN p.origin_ver > k.origin_ver
                 -- 1491 (#3216): a composite's child is compared by its composite's id, never its own.
                 ELSE p.message_id > k.place_message_id END
      ORDER BY p.origin_seq, p.message_id
      LIMIT 1
    ) AS nx ON k.origin_seq IS NULL AND NOT k.backbone
  ),
  -- The event's rank in its origin's order: by the key, an unpositioned event just before the positioned one whose key it
  -- took, the id breaking what is left (the replay's tie-break). 913 (#2800): unpositioned events of one key go those
  -- without an origin version first, then by version, then by id (ReplayEventOrder).
  -- 1201 (#2994): that rank is the event's place among the events that are not backbone: every event under rule 1.
  others AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY r.backbone, r.origin_key NULLS LAST, r.origin_key_id, (r.origin_seq IS NOT NULL),
                                       (r.origin_ver IS NOT NULL), r.origin_ver, r.place_message_id,
                                       r.message_id)
             AS other_rank
    FROM keyed r
  ),
  -- 1201 (#2994): rule 2's backbone, each origin's versioned events in version order, the id breaking a tie.
  backbone AS (
    SELECT b.message_id, b.stream_id, b.origin, b.origin_seq,
           row_number() OVER (PARTITION BY b.stream_id, b.origin ORDER BY b.origin_ver, b.message_id) AS backbone_rank
    FROM cand b
    WHERE b.backbone
  ),
  -- 1201 (#2994): a backbone event takes its backbone rank; an event without a version goes just before the first
  -- backbone event it precedes (by the commit sequences when both carry one, by id otherwise) and after the backbone when
  -- it precedes none; events placed before the same one keep the order they have among themselves. Under rule 1 there is
  -- no backbone, the lateral is never run, and the rank is the one above.
  ranked AS (
    SELECT r.*,
           row_number() OVER (PARTITION BY r.stream_id, r.origin
                              ORDER BY COALESCE(own.backbone_rank, nb.backbone_rank) NULLS LAST, r.backbone, r.other_rank)
             AS origin_rank
    FROM others r
    LEFT JOIN backbone own ON r.backbone AND own.message_id = r.message_id
    LEFT JOIN LATERAL (
      SELECT p.backbone_rank FROM backbone p
      WHERE p.stream_id = r.stream_id AND p.origin = r.origin
        AND CASE WHEN r.origin_ver IS NULL AND r.origin_seq IS NOT NULL AND p.origin_seq IS NOT NULL
                 THEN p.origin_seq > r.origin_seq
                 ELSE p.message_id > r.place_message_id END
      ORDER BY p.backbone_rank
      LIMIT 1
    ) AS nb ON v_version_first AND NOT r.backbone
  ),
  -- The arrival slots, and each slot's rank among its origin's slots.
  slotted AS (
    SELECT s.*,
           row_number() OVER (PARTITION BY s.stream_id ORDER BY s.received_at, s.origin, s.origin_rank) AS slot
    FROM ranked s
  ),
  -- The event of origin rank n takes its origin's n-th slot. Each side is numbered over the whole batch in (stream,
  -- origin, rank) order, so the n-th event and the n-th slot of an origin share one number and the two meet on a single
  -- key: a join on (stream, origin) with the rank as a filter compared every pair of an origin's rows.
  events AS (
    SELECT e.message_id, e.stream_id, e.flags, e.message_type,
           row_number() OVER (ORDER BY e.stream_id, e.origin, e.origin_rank) AS pair
    FROM slotted e
  ),
  slots AS (
    SELECT p.slot, row_number() OVER (ORDER BY p.stream_id, p.origin, p.slot) AS pair
    FROM slotted p
  )
  SELECT array_agg(e.message_id ORDER BY e.stream_id, place.slot), array_agg(e.stream_id ORDER BY e.stream_id, place.slot),
         array_agg(e.flags ORDER BY e.stream_id, place.slot), array_agg(e.message_type ORDER BY e.stream_id, place.slot)
    INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
  FROM events e
  JOIN slots place ON place.pair = e.pair;
  -- 266 (#1733): a sealed stream refuses every append, so its rows are dead-lettered and completed in place first, as
  -- the mixed-stream refusal does, and leave the candidates.
  -- 271 (#1738): so does an archived stream, by its type's AppendToArchived policy, after the seal. One probe per stream
  -- of idx_stream_lifecycle_closed, which holds only the sealed and the archived streams, answers both, so the common
  -- case (none of either, no terminal event) costs what 266's probe cost.
  IF v_candidate_ids IS NOT NULL THEN
    SELECT COALESCE(bool_or(l.sealed_at IS NOT NULL), false),
           COALESCE(bool_or(l.sealed_at IS NULL AND l.state = 'Archived'), false)
      INTO v_any_sealed, v_any_archived
    FROM __SCHEMA__.wh_stream_lifecycle l
    WHERE l.stream_id = ANY(v_candidate_streams)
      AND (l.sealed_at IS NOT NULL OR l.state = 'Archived');
    IF v_any_sealed OR EXISTS (
         SELECT 1 FROM unnest(v_candidate_flags) AS f(bits)
         WHERE COALESCE(f.bits, 0) & c_flag_terminal <> 0
           AND COALESCE(f.bits, 0) & c_flags_off_the_ledger = 0) THEN
      v_sealed_refused := __SCHEMA__._wh_refuse_sealed_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
      IF cardinality(v_sealed_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_sealed_refused);
      END IF;
    END IF;
    IF v_any_archived AND v_candidate_ids IS NOT NULL THEN
      v_archived_refused := __SCHEMA__._wh_refuse_archived_stream_inbox_events(
        v_candidate_ids, v_candidate_streams, p_instance_id, p_now);
      IF cardinality(v_archived_refused) > 0 THEN
        SELECT array_agg(k.id ORDER BY k.ord), array_agg(k.sid ORDER BY k.ord), array_agg(k.bits ORDER BY k.ord),
               array_agg(k.type_name ORDER BY k.ord)
          INTO v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types
        FROM unnest(v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types)
               WITH ORDINALITY AS k(id, sid, bits, type_name, ord)
        WHERE k.id <> ALL(v_archived_refused);
      END IF;
      -- 296 (#1734): the archived streams the refusal left alone start their new generation.
      IF v_candidate_ids IS NOT NULL THEN
        PERFORM __SCHEMA__._wh_start_new_generations(v_candidate_streams);
      END IF;
    END IF;
  END IF;
  IF v_candidate_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_refuse_mixed_stream_inbox_events(
      v_candidate_ids, v_candidate_streams, v_candidate_flags, v_candidate_types, p_instance_id, p_now);
  END IF;

  -- 285 (#1725): the stored-metadata settings, read once for the whole batch.
  SELECT s.write_form, s.full_for, s.keep_all INTO v_write_form, v_full_for, v_keep_all
  FROM __SCHEMA__._wh_metadata_write_settings() s;
  -- 537 (#2323): the trim gate, read once for the whole batch, beside the settings.
  v_trim := __SCHEMA__._wh_metadata_trim_on();
  -- 720 (#2625): the packing gate, read once for the whole batch, beside the trim gate.
  v_pack := __SCHEMA__._wh_vector_packing_on();

  -- Auto-create event_store rows for inbox rows owned by this instance that:
  --   - are events (is_event = true)
  --   - have a stream_id
  --   - aren't yet in wh_event_store (idempotent, ON CONFLICT swallows duplicates)
  -- Bounded by lease ownership so we don't scan the whole inbox every tick.
  -- 574 (#2551): versions follow the candidates' receive order (their position in v_candidate_ids), never the id.
  -- Migration 061: i.flags carried into wh_event_store.flags (was dropped here previously).
  WITH inbox_events AS (
    SELECT
      i.message_id,
      ist.stream_id,
      i.message_type,
      i.event_data,
      i.metadata,
      i.scope,
      i.flags,
      i.source_service_id,
      i.source_commit_sequence,
      -- 913 (#2800): the origin stream version, stored with the event and a tie-break of the receive-order key.
      i.source_stream_version,
      -- 928 (#2832): the fingerprint of the inputs the event's id was derived from, from the stored envelope.
      (i.event_data::jsonb ->> 'dfp')::INTEGER AS derivation_fingerprint,
      -- 853 (#1627): what an order-critical event waits for (852); NULL for every other row.
      i.source_predecessor_sequence,
      i.predecessor_wait_ms,
      ist.received_at,
      -- 574 (#2551): the event's place in receive order, and its receive-order key (arrival, origin, origin position;
      -- an unpositioned event sorts after its origin's positioned events of the same arrival, then by id, the one
      -- fallback where nothing positional exists), which the hold-back below compares with a row this pass does not hold.
      cand.position AS receive_position,
      CASE WHEN i.source_service_id IS NULL OR i.source_service_id = __EMPTY_UUID__::uuid
                OR i.source_service_id = v_local_service_id
           THEN __EMPTY_UUID__::uuid ELSE i.source_service_id END AS receive_origin,
      COALESCE(NULLIF(i.source_commit_sequence, 0), 9223372036854775807) AS receive_seq,
      COALESCE(i.source_stream_version, 9223372036854775807) AS receive_ver
    -- 162: this pass needs the message body, so both tables. The LEASE table drives the join, so
    -- selection happens on the narrow table and the wide row is fetched only for the rows that
    -- survive it, which is the opposite of scanning the wide row to apply the same predicate.
    -- 574: a row the candidates do not list (committed by a concurrent claim after they were read) is left for the
    -- next pass, unstamped, as a row that pass would have missed.
    FROM __SCHEMA__.wh_inbox_state ist
    JOIN __SCHEMA__.wh_inbox i ON i.message_id = ist.message_id
    JOIN unnest(v_candidate_ids) WITH ORDINALITY AS cand(message_id, position) ON cand.message_id = ist.message_id
    WHERE ist.instance_id = p_instance_id
      -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
      AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
      AND ist.lease_expiry > p_now
      AND ist.processed_at IS NULL
      AND ist.is_event = true
      AND ist.stream_id IS NOT NULL
      AND ist.chain_emitted_at IS NULL  -- 158: see the lock pass above
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
      )
  ),
  -- 230 (#1607): a received stream is stored in its receive order, however many claims carry it. A claim numbers
  -- the rows it holds after the stream's tail, so a claim that holds a stream's later events and reaches this pass
  -- first would number them ahead of the head another claim leased earlier and has not stored yet. The head is visible
  -- here as a pending event of the stream that this pass does not hold: not yet in the event store, and not leased to
  -- this instance under a live lease (a peer's lease, an expired one, none, or a lease a concurrent claim has not
  -- committed). A row of this batch waits when such an event comes before it, and so does every row after it in the
  -- batch's receive order: it is not stored and not stamped, so the next claim re-reads it, and fetch_inbox_batch does
  -- not hand it to the dispatcher before it is stored. Rows before it are stored now, so the head never waits.
  --
  -- 574 (#2551): "comes before" is the receive-order key (arrival, origin, origin position, then the id for an
  -- unpositioned event), never the id alone. The key is a strict total order, so two claims of one stream can never
  -- each wait for the other. An event of another origin that arrived after this row is never its head: between origins
  -- the arrival order stands.
  --
  -- One probe per stream, over idx_inbox_state_stream_order (stream_id, received_at, message_id), bounded by the
  -- batch: only rows received no later than the batch's newest row can hold it back. In a stream's FIFO backlog that
  -- range is the batch and the rows before it, never the rows queued behind it, and the lease test is answered from the
  -- index, so only a row this pass does not hold reads the heap (and its message row, for the origin). No index is
  -- added: wh_inbox_state's index count is a gated design property (InboxStateWriteCostScenarioTests).
  batch_streams AS (
    SELECT ie.stream_id, MAX(ie.received_at) AS newest_received_at
    FROM inbox_events ie
    GROUP BY ie.stream_id
  ),
  held_back_from AS (
    SELECT s.stream_id, h.received_at, h.origin, h.seq, h.ver, h.message_id
    FROM batch_streams s
    CROSS JOIN LATERAL (
      SELECT b.received_at,
             CASE WHEN bi.source_service_id IS NULL OR bi.source_service_id = __EMPTY_UUID__::uuid
                       OR bi.source_service_id = v_local_service_id
                  THEN __EMPTY_UUID__::uuid ELSE bi.source_service_id END AS origin,
             COALESCE(NULLIF(bi.source_commit_sequence, 0), 9223372036854775807) AS seq,
             -- 913 (#2800): then the origin version, read from the message row this probe already joins.
             COALESCE(bi.source_stream_version, 9223372036854775807) AS ver,
             b.message_id
      FROM __SCHEMA__.wh_inbox_state b
      JOIN __SCHEMA__.wh_inbox bi ON bi.message_id = b.message_id
      WHERE b.stream_id = s.stream_id
        AND b.processed_at IS NULL
        AND b.received_at <= s.newest_received_at
        AND NOT COALESCE(b.instance_id = p_instance_id AND b.lease_expiry > p_now, false)
        AND b.is_event = true
        AND b.chain_emitted_at IS NULL
        AND NOT EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = b.message_id
        )
      ORDER BY b.received_at, 2, 3, 4, b.message_id
      LIMIT 1
    ) AS h
  ),
  -- 853 (#1627): an order-critical event whose predecessor (an event of its origin, at the position the producer named,
  -- of a type this service consumes) is not stored yet waits for it, until its wait runs out (received_at plus
  -- predecessor_wait_ms, against this claim's clock). The predecessor ends the wait once it is stored, or when this pass
  -- stores it ahead of the event (an earlier row of the same origin and stream at that position: the batch is ranked in
  -- origin order, so it comes first). A row of another origin at the same number is not it: positions number one
  -- origin's commits. Only a row that recorded a predecessor is tested at all, so the normal flow reads nothing new; for
  -- such a row, one probe of idx_event_store_origin_lane (origin_service_id, origin_commit_sequence). At the bound the
  -- event is stored, and when the predecessor arrives later the rewind declared below corrects the read model, so a lost,
  -- at-most-once or filtered predecessor never stalls the stream. A received event of this service (the empty origin)
  -- never waits.
  gap_waiting AS (
    SELECT ie.stream_id, ie.receive_position, ie.message_id
    FROM inbox_events ie
    WHERE ie.source_predecessor_sequence IS NOT NULL
      AND ie.predecessor_wait_ms IS NOT NULL
      AND ie.receive_origin <> __EMPTY_UUID__::uuid
      AND ie.received_at + ie.predecessor_wait_ms * INTERVAL '1 millisecond' > p_now
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_event_store pe
        WHERE pe.origin_service_id = ie.receive_origin
          AND pe.origin_commit_sequence = ie.source_predecessor_sequence
      )
      AND NOT EXISTS (
        SELECT 1 FROM inbox_events pb
        WHERE pb.stream_id = ie.stream_id
          AND pb.receive_origin = ie.receive_origin
          AND pb.receive_seq = ie.source_predecessor_sequence
          AND pb.receive_position < ie.receive_position
      )
  ),
  -- Per stream, the first row (in receive order) that the unheld head comes before, or (853) that waits for its
  -- predecessor; it and every row after it wait.
  first_waiting AS (
    SELECT w.stream_id, MIN(w.position) AS position
    FROM (
      SELECT ie.stream_id, ie.receive_position AS position
      FROM inbox_events ie
      JOIN held_back_from h ON h.stream_id = ie.stream_id
      WHERE (h.received_at, h.origin, h.seq, h.ver, h.message_id)
            < (ie.received_at, ie.receive_origin, ie.receive_seq, ie.receive_ver, ie.message_id)
      UNION ALL
      SELECT g.stream_id, g.receive_position
      FROM gap_waiting g
    ) w
    GROUP BY w.stream_id
  ),
  storable_events AS (
    SELECT ie.*,
           ROW_NUMBER() OVER (PARTITION BY ie.stream_id ORDER BY ie.receive_position) AS row_num
    FROM inbox_events ie
    LEFT JOIN first_waiting w ON w.stream_id = ie.stream_id
    WHERE w.position IS NULL OR ie.receive_position < w.position
  ),
  -- Phase H step 10 slice 3: version computed via correlated subquery rather than a
  -- pre-materialized CTE. Inside the per-stream advisory lock the values are equivalent, but
  -- the per-row form is defensive, see _emit_event_store_chain above for the rationale.
  -- Migration 072: materialize the extracted payload + built metadata ONCE (see outbox fn above).
  computed_full AS (
    SELECT
      ie.message_id,
      ie.stream_id,
      SPLIT_PART(__SCHEMA__.normalize_event_type(ie.message_type), ',', 1) AS aggregate_type,
      __SCHEMA__.normalize_event_type(ie.message_type) AS event_type,
      -- 720 (#2625): once the packing gate is open, the stored body holds the vectors of a type with registered paths
      -- packed binary32. The wire form (ie.event_data) is unchanged. An event of a type with no paths runs nothing new.
      CASE WHEN vp.paths IS NULL THEN COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload')
           ELSE __SCHEMA__._wh_pack_vectors(COALESCE(ie.event_data::jsonb -> 'p', ie.event_data::jsonb -> 'Payload', ie.event_data::jsonb -> 'payload'), vp.paths)
      END AS body_data,
      COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb) AS hops,
      jsonb_build_object(
        c_field_message_id, COALESCE(ie.event_data::jsonb -> 'id', ie.event_data::jsonb -> c_field_message_id, ie.event_data::jsonb -> 'messageId'),
        c_field_hops, COALESCE(ie.event_data::jsonb -> 'h', ie.event_data::jsonb -> c_field_hops, ie.event_data::jsonb -> 'hops', '[]'::jsonb)
      ) || CASE
        WHEN ie.metadata IS NOT NULL
             AND jsonb_typeof(ie.metadata::jsonb -> 'ett') = 'number'
        THEN jsonb_build_object('ephemeral_expires_at',
               p_now + ((ie.metadata::jsonb ->> 'ett')::int * INTERVAL '1 second'))
        ELSE '{}'::jsonb
      END || CASE
        -- 2001 (#3372): which version of which message the payload was written as, when the envelope says.
        WHEN jsonb_typeof(ie.event_data::jsonb -> c_field_contract) = 'object'
        THEN jsonb_build_object(c_field_contract, ie.event_data::jsonb -> c_field_contract)
        ELSE '{}'::jsonb
      END AS full_meta,
      ie.scope,
      ie.row_num,
      ie.flags,
      -- 295 (#1729): a superseding event's key, from the metadata the dispatch or receive path stamped it in. Only
      -- a row carrying the flag gets one, so a stray 'sk' on another event is never read.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sk' END AS supersede_key,
      -- 352 (#2124): and the superseding group the receive path stamped beside the key, on a flagged row only.
      CASE WHEN COALESCE(ie.flags, 0) & c_flag_superseding <> 0 THEN ie.metadata::jsonb ->> 'sg' END AS supersede_group,
      -- Migration 087: normalize the received origin, self/zero means locally-originated (NULL).
      CASE
        WHEN ie.source_service_id IS NULL
             OR ie.source_service_id = __EMPTY_UUID__::uuid
             OR ie.source_service_id = v_local_service_id
        THEN NULL
        ELSE ie.source_service_id
      END AS origin_service_id,
      NULLIF(ie.source_commit_sequence, 0) AS origin_commit_sequence,
      ie.source_stream_version AS origin_stream_version,
      ie.derivation_fingerprint,
      -- 932 (#2850): the subjects a protected event's values belong to, stamped in its metadata ('ds') on receipt.
      __SCHEMA__._wh_subject_ids(ie.metadata::jsonb) AS subject_ids
    FROM storable_events ie
    -- 720 (#2625): the type's vector paths, read only while the gate is open (a one-time filter: closed, no scan).
    LEFT JOIN LATERAL (
      SELECT p.paths FROM __SCHEMA__.wh_event_vector_paths p
      WHERE v_pack AND p.event_type = __SCHEMA__.normalize_event_type(ie.message_type)
    ) vp ON true
  ),
  -- 285 (#1725): each event's route id, and the metadata its row keeps: the full form (plus the route id) under debug
  -- mode, under the Full form or for a listed type, otherwise the slim form. Pure CPU on values already in hand.
  -- Materialized, so each event's route id is computed once however many times the next step reads it.
  computed_routes AS MATERIALIZED (
    SELECT cf.*, __SCHEMA__._wh_route_id(split_part(cf.event_type, ',', 1), cf.hops) AS route_id
    FROM computed_full cf
  ),
  computed AS (
    SELECT cr.*,
      CASE
        WHEN v_keep_all OR __SCHEMA__._wh_metadata_kept_full(split_part(cr.event_type, ',', 1), v_full_for)
        THEN cr.full_meta || jsonb_build_object('rid', cr.route_id)
        -- 537 (#2323): once the trim gate is open, less what the row holds in its own columns, its event id and scope.
        WHEN v_trim THEN __SCHEMA__._wh_trim_row_values(
               __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id), cr.message_id, cr.scope::jsonb)
        ELSE __SCHEMA__._wh_slim_event_metadata(cr.full_meta, cr.route_id)
      END AS body_meta
    FROM computed_routes cr
  ),
  stored_events AS (
    INSERT INTO __SCHEMA__.wh_event_store (
      event_id, stream_id, aggregate_id, aggregate_type, event_type,
      scope, version, created_at, flags, origin_service_id, origin_commit_sequence, supersede_key, supersede_group,
      origin_stream_version, derivation_fingerprint, subject_ids
    )
    SELECT
      c.message_id,
      c.stream_id,
      c.stream_id,
      c.aggregate_type,
      c.event_type,
      c.scope,
      -- 296 (#1734): see _emit_event_store_chain.
      COALESCE((SELECT MAX(es.version) FROM __SCHEMA__.wh_event_store es WHERE es.stream_id = c.stream_id),
               CASE WHEN v_any_archived THEN
                 (SELECT l.last_version FROM __SCHEMA__.wh_stream_lifecycle l WHERE l.stream_id = c.stream_id)
               END,
               0) + c.row_num,
      p_now,
      c.flags,
      -- Migration 087: stamp the origin identity the transport delivered (046 columns were never
      -- populated by the emit chain before this, consumer-side origin-keyed verification needs them).
      c.origin_service_id,
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_commit_sequence END,
      c.supersede_key,
      c.supersede_group,
      -- 913 (#2800): the origin's version of a received event; a local one keeps none (its own version is the origin's).
      CASE WHEN c.origin_service_id IS NULL THEN NULL ELSE c.origin_stream_version END,
      -- 928 (#2832): written by the insert that writes the row.
      c.derivation_fingerprint,
      -- 932 (#2850): and the subjects, by the same insert.
      c.subject_ids
    FROM computed c
    -- Phase H step 10 slice 4: DO NOTHING with NO constraint specifier so PG handles BOTH the
    -- event_id PK conflict (idempotent re-store) AND the idx_event_store_stream (stream_id, version)
    -- UNIQUE conflict gracefully. Conflicting rows are silently skipped; the next claim_work cycle
    -- re-attempts them with a fresh MAX(version) snapshot.
    ON CONFLICT DO NOTHING
    RETURNING event_id, stream_id, version, supersede_key, flags
  ),
  -- Migration 077 (full split): offload EVERY body (see outbox fn above).
  stored_bodies AS (
    INSERT INTO __SCHEMA__.wh_event_body (event_id, event_data, metadata)
    SELECT c.message_id, c.body_data, c.body_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    -- Constraint-LESS form (event_id PK is wh_event_body's only constraint, so semantics are
    -- identical), keeps the emit-chain source free of constraint-specific ON CONFLICT forms,
    -- which the version-ordering regression lock forbids (a specific-constraint form on
    -- wh_event_store once let idx_event_store_stream conflicts bubble up as PG 23505).
    ON CONFLICT DO NOTHING
    RETURNING event_id
  ),
  -- 285 (#1725): under the Linked form, the full form is appended to the staging table for maintenance to distill into
  -- routes and traces. Append-only: the key is new for every stored event, so there is nothing to check.
  staged_metadata AS (
    INSERT INTO __SCHEMA__.wh_event_metadata_staging (event_id, recorded_at, route_id, event_type, metadata)
    SELECT c.message_id, p_now, c.route_id, split_part(c.event_type, ',', 1), c.full_meta
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE v_write_form = 'Linked'
  ),
  -- Migration 087 (A1c): incrementally fold the just-stored events into wh_stream_digests.
  -- Bucket + predicates mirror ComputeStreamDigestsAsync (the full-sweep recompute) exactly:
  -- ephemeral (flags & 8) and at-most-once occurrences are excluded; XOR is self-inverse, so
  -- ON CONFLICT folds new hashes in by XOR. Joined to stored_events so an idempotent re-store
  -- (ON CONFLICT DO NOTHING above) never double-folds. Bucket conflicts across concurrent
  -- transactions are impossible here: the bucket key contains stream_id and the per-stream
  -- advisory locks serialize same-stream emits; ORDER BY is belt-and-suspenders lock ordering.
  -- The zero-uuid origin bucket = locally-originated events; a non-zero origin = events
  -- received FROM that origin (inbox flavor only).
  digest_folds AS (
    -- 336 (#2106): every lane, through the one fold helper. Referenced by the statement's final SELECT, so it
    -- always runs (a CTE that writes nothing runs only when read).
    SELECT __SCHEMA__._wh_fold_stream_digests(
      array_agg(COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid)), array_agg(COALESCE(c.scope::jsonb ->> 't', '')), array_agg(c.event_type),
      array_agg(c.stream_id),
      -- 461 (#2364): a superseding copy counts as its key's slot, once: only when the store holds no copy of its key yet,
      -- and only the first such copy of this batch. The slot is passed already: the rows this statement stores are not
      -- visible to it, so the helper could not read them back.
      array_agg(CASE WHEN c.supersede_key IS NULL THEN c.message_id
                     ELSE __SCHEMA__._wh_slot_id(c.stream_id, COALESCE(c.supersede_group, c.event_type), c.supersede_key) END),
      'fold', p_now, TRUE) AS folded
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE __DIGEST_ELIGIBLE_V2__(c)
      AND (c.supersede_key IS NULL
           OR (NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = c.stream_id
                   AND COALESCE(o.supersede_group, o.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND o.supersede_key = c.supersede_key
                   -- 987: in the copy's own lane; a copy of another lane is counted in that lane.
                   AND o.origin_service_id IS NOT DISTINCT FROM c.origin_service_id)
               -- 989: nor a key a cut carried for this lane, which stands for its oldest copy.
               AND NOT EXISTS (
                 SELECT 1 FROM __SCHEMA__.wh_carried_slots cs
                 WHERE cs.lane = COALESCE(c.origin_service_id, __EMPTY_UUID__::uuid) AND cs.stream_id = c.stream_id
                   AND cs.slot_group = COALESCE(c.supersede_group, c.event_type) AND cs.slot_key = c.supersede_key)
               AND NOT EXISTS (
                 SELECT 1 FROM computed c2
                 JOIN stored_events se2 ON se2.event_id = c2.message_id
                 WHERE c2.stream_id = c.stream_id
                   AND COALESCE(c2.supersede_group, c2.event_type) = COALESCE(c.supersede_group, c.event_type)
                   AND c2.supersede_key = c.supersede_key
                   AND c2.origin_service_id IS NOT DISTINCT FROM c.origin_service_id
                   AND se2.version < se.version)))
  ),
  -- 260 (#1732): the stream lifecycle ledger. One row per stream this call stored a Sourced event on, in the same
  -- statement as the copy: one set-based upsert per batch, grouped by stream (never a write per event), in stream id
  -- order under the per-stream advisory locks taken above, so it can wait only on a batch that holds the same stream.
  -- An event that is ephemeral or a compaction origin (flags & 24) does not count, and neither does a stream-less event:
  -- an ephemeral stream is reaped by its time to live and never reaches end of life. The update touches no indexed
  -- column (last_version, approx_bytes, and a bucket that changes only when the UTC hour does), so it stays heap-only.
  -- 266 (#1733): a terminal event among them seals the stream in this statement (see _emit_event_store_chain).
  lifecycle_upsert AS (
    INSERT INTO __SCHEMA__.wh_stream_lifecycle AS l
      (stream_id, stream_type, tenant, first_appended_at, last_appended_bucket, last_version, approx_bytes,
       state, sealed_at, sealed_reason)
    SELECT
      se.stream_id,
      (array_agg(c.aggregate_type ORDER BY se.version))[1],
      (array_agg(c.scope::jsonb ->> 't' ORDER BY se.version))[1],
      p_now,
      date_trunc('hour', p_now, 'UTC'),
      MAX(se.version),
      SUM(COALESCE(pg_column_size(c.body_data), 0) + COALESCE(pg_column_size(c.body_meta), 0)),
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN 'Sealed' ELSE 'Active' END,
      CASE WHEN bool_or(COALESCE(c.flags, 0) & c_flag_terminal <> 0) THEN p_now END,
      (array_agg(__SCHEMA__._wh_terminal_seal_reason(c.aggregate_type, c.message_id) ORDER BY se.version)
         FILTER (WHERE COALESCE(c.flags, 0) & c_flag_terminal <> 0))[1]
    FROM computed c
    JOIN stored_events se ON se.event_id = c.message_id
    WHERE COALESCE(c.flags, 0) & c_flags_off_the_ledger = 0
      AND se.stream_id <> __EMPTY_UUID__::uuid
    GROUP BY se.stream_id
    ORDER BY se.stream_id
    ON CONFLICT (stream_id) DO UPDATE SET
      last_version = GREATEST(l.last_version, EXCLUDED.last_version),
      approx_bytes = l.approx_bytes + EXCLUDED.approx_bytes,
      last_appended_bucket = GREATEST(l.last_appended_bucket, EXCLUDED.last_appended_bucket),
      state = CASE WHEN EXCLUDED.sealed_at IS NOT NULL AND l.sealed_at IS NULL AND l.state = 'Active'
                   THEN 'Sealed' ELSE l.state END,
      sealed_reason = CASE WHEN l.sealed_at IS NULL THEN EXCLUDED.sealed_reason ELSE l.sealed_reason END,
      sealed_at = COALESCE(l.sealed_at, EXCLUDED.sealed_at)
  )
  SELECT array_agg(event_id), array_agg(event_id) FILTER (WHERE supersede_key IS NOT NULL),
         -- 367: whether the collective routing below has anything to route, from the rows this statement stored.
         COALESCE(bool_or((COALESCE(flags, 0) & c_flag_collective) = c_flag_collective), false),
         -- 853 (#1627): the rows held back for their predecessor, for the state the refund below records.
         (SELECT array_agg(g.message_id) FROM gap_waiting g)
    INTO v_stored_event_ids, v_superseding_ids, v_any_collective, v_gap_waiting
  FROM stored_events CROSS JOIN digest_folds;
  v_stored_event_ids := COALESCE(v_stored_event_ids, '{}');
  v_count := cardinality(v_stored_event_ids);

  -- 295 (#1729): a stored superseding event queues the older events of its stream, type and key for the reaper. A
  -- separate statement, so it sees every event this batch stored as well as the ones before it. Skipped outright when
  -- the batch stored none, so an ordinary batch pays nothing; otherwise one probe of idx_event_store_superseding per
  -- superseding event.
  IF v_superseding_ids IS NOT NULL THEN
    PERFORM __SCHEMA__._wh_queue_superseded_events(v_superseding_ids, p_now);
  END IF;

  -- 158: stamp the held rows the chain is finished with, so the next poll reads none of them.
  -- "Finished" is the row's event being in the event store: either this pass inserted it, or it was
  -- already there and the pass above excluded the row for exactly that reason. A row whose insert hit
  -- ON CONFLICT DO NOTHING has no event-store row, so it stays unstamped and the next poll re-attempts
  -- it with a fresh version snapshot, which is the contract that conflict clause states. The stamp runs
  -- before the nothing-was-stored return below, because that return is the steady state of a busy
  -- instance (every held event already chained) and the case the stamp exists for. The stamp and the
  -- inserts share this transaction, so a failure leaves both undone.
  -- 162: the stamp is the write this migration helps most. It used to rewrite a row carrying the
  -- whole message body across twenty-four indexes to set one timestamp, measured at about 41 blocks
  -- per row stamped with only 30 of those spent finding the rows. It now writes the narrow table,
  -- and the predicate that finds them is local to it.
  -- 1801 (#3346): the rows are read, then written in message_id order (_wh_stamp_received_events_stored).
  SELECT array_agg(ist.message_id) INTO v_write_ids
  FROM __SCHEMA__.wh_inbox_state ist
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    AND ist.lease_expiry > p_now
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );
  -- 928 (#2832): a row stamped beyond those this pass stored found its event already in the store: the copy above left it
  -- out for that reason. Only then is it compared with the stored event: the same fingerprint (a redelivery the
  -- deduplication no longer remembered) stays the silent duplicate it was; a different one is another emission that
  -- derived the same id, dead-lettered (reason 34) and completed in place, never dispatched as if it were stored.
  v_stamped := __SCHEMA__._wh_stamp_received_events_stored(p_instance_id, v_write_ids, p_now);
  IF v_stamped > v_count THEN
    PERFORM __SCHEMA__._wh_refuse_inbox_derived_id_collisions(p_instance_id, p_now, v_stored_event_ids);
  END IF;

  -- 411 (#2120): a row this claim leased (its lease is the one this claim set) that the pass above held back keeps the
  -- attempt the claim counted for it. The claim charges an attempt to every row it acquires (claim_orphaned_inbox), but
  -- a held-back row is not stored, so the re-offer never hands it to the drain (349) and the attempt bought nothing:
  -- waiting behind an earlier event its stream needs first is not failing. Only rows this claim acquired are refunded; a
  -- row held back since an earlier claim was refunded by that claim's pass.
  -- What each of them then shows is _wh_hold_back_received_events'. 1801 (#3346): the rows are read, then written in
  -- message_id order.
  SELECT array_agg(ist.message_id) INTO v_write_ids
  FROM __SCHEMA__.wh_inbox_state ist
  WHERE ist.instance_id = p_instance_id
    -- 1142 (#2958): the drain's pass stores only the streams it is fetching; the claim's names none.
    AND (p_stream_ids IS NULL OR ist.stream_id = ANY(p_stream_ids))
    -- 1144 (#2958): the claim's pass, the rows its own lease names; the drain's, every row of its streams this instance
    -- holds under a live lease, whichever claim or renewal set it.
    AND CASE WHEN p_stream_ids IS NULL THEN ist.lease_expiry = p_lease_expiry ELSE ist.lease_expiry > p_now END
    AND ist.processed_at IS NULL
    AND ist.is_event = true
    AND ist.stream_id IS NOT NULL
    AND ist.chain_emitted_at IS NULL
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_event_store es WHERE es.event_id = ist.message_id
    );
  PERFORM __SCHEMA__._wh_hold_back_received_events(p_instance_id, v_write_ids, v_gap_waiting, p_now);

  IF v_count = 0 THEN
    RETURN 0;
  END IF;

  -- Auto-create perspective_events for the newly-stored events.
  -- Phase H step 6 slice 2: populate partition_number for symmetric load balancing.
  -- Slice 26.14: route the lease through wh_active_streams (live owner wins; fall back to
  -- commit instance when no live owner). Mirror of the outbox-side change in
  -- _emit_event_store_chain.
  INSERT INTO __SCHEMA__.wh_perspective_events (
    event_work_id, stream_id, perspective_name, event_id,
    partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
  )
  SELECT DISTINCT
    gen_random_uuid(),
    es.stream_id,
    ma.target_name,
    es.event_id,
    __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
    1,                  -- Stored flag
    0,
    p_now,
    -- Slice 26.14: when caller is actively leasing (p_lease_expiry IS NOT NULL),
    -- route through wh_active_streams to the stream's pinned owner. When caller passed
    -- NULL p_lease_expiry / NULL p_instance_id (strategy-flush path, "leave unleased so
    -- claim_orphaned picks it up"), preserve that contract; otherwise we'd land in
    -- instance_id-set-but-lease-NULL purgatory that claim_orphaned's filter excludes.
    -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
    -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
    CASE WHEN p_lease_expiry IS NULL THEN NULL
         WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
         ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
    CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
    COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
    es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
    -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
    CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
  FROM __SCHEMA__.wh_event_store es
  LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
  INNER JOIN __SCHEMA__.wh_message_associations ma
    ON es.event_type = ma.normalized_message_type
    AND ma.association_type = c_source_perspective
  LEFT JOIN LATERAL (
    SELECT ast.assigned_instance_id
    FROM __SCHEMA__.wh_active_streams ast
    WHERE ast.stream_id = es.stream_id
      AND ast.assigned_instance_id IS NOT NULL
      AND EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_service_instances si
        WHERE si.instance_id = ast.assigned_instance_id
      )
      -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
      AND NOT v_map
  ) owner ON TRUE
  WHERE es.event_id = ANY(v_stored_event_ids)
    AND NOT EXISTS (
      SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
      WHERE pe_check.stream_id = es.stream_id
        AND pe_check.perspective_name = ma.target_name
        AND pe_check.event_id = es.event_id
    )
  ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;

  -- 100: reconcile self-declares the rewind. Any of THIS invocation's fresh work items that
  -- slots BELOW its cursor's last-applied event is a straggler by construction: its fresh local
  -- commit_sequence sits above the cursor and hides it from the runtime inversion detector forever.
  -- Flag the cursor RewindRequired with the earliest straggler as trigger (min-merge with any
  -- existing trigger); the worker's existing rewind routing replays the stream through the
  -- corrected order.
  -- 574 (#2551): "below the cursor" is the replay's order, never the id. A stored event is appended after everything
  -- the cursor applied, and a replay moves it only within its own origin's slots (#2257), so it is a straggler exactly
  -- when its origin had already delivered a later event the cursor applied: the origin's latest event at or below the
  -- cursor's version comes after it in the origin's order (origin sequence). 901 (#2788): when either carries none, the
  -- replay's rule for an unpositioned event (#2379), applied to every event of the origin at or below the cursor: one
  -- of them comes after it. A local event, or another origin's, keeps its place and is never one. The earliest straggler, and the earlier of it and an existing trigger, are by stream version; the worker judges
  -- the replay floor from the trigger in the replay's order (ReplayFloor).
  UPDATE __SCHEMA__.wh_perspective_cursors pc
  SET status = pc.status | 32,  -- RewindRequired flag (1 << 5)
      rewind_trigger_event_id = CASE
        WHEN pc.rewind_trigger_event_id IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.rewind_trigger_event_id),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.rewind_trigger_event_id
      END,
      -- 1352 (#3028 I3): a late event changes the history the rewind replays, at the earliest straggler by version. A
      -- change point left by a flag since cleared means nothing, and is replaced.
      history_changed_at = CASE
        -- not the digest rule: the cursor's RewindRequired flag (1 << 5); a change point a cleared flag left is replaced
        WHEN (pc.status & 32) = 0 OR pc.history_changed_at IS NULL THEN s.straggler_event_id
        WHEN s.straggler_version < COALESCE(
               (SELECT t.version FROM __SCHEMA__.wh_event_store t WHERE t.event_id = pc.history_changed_at),
               9223372036854775807)
          THEN s.straggler_event_id
        ELSE pc.history_changed_at
      END,
      rewind_flagged_at = p_now,
      rewind_first_flagged_at = COALESCE(pc.rewind_first_flagged_at, p_now)
  FROM (
    SELECT pe.stream_id, pe.perspective_name,
           (array_agg(pe.event_id ORDER BY se.version))[1] AS straggler_event_id,
           MIN(se.version) AS straggler_version
    FROM __SCHEMA__.wh_perspective_events pe
    JOIN __SCHEMA__.wh_perspective_cursors c
      ON c.stream_id = pe.stream_id AND c.perspective_name = pe.perspective_name
    JOIN __SCHEMA__.wh_event_store se ON se.event_id = pe.event_id
    -- 1491 (#3216): the lowest id the newcomer can be placed by: its own, and its composite's when it is a composite's
    -- derived child without a position (the order places it by the composite's id). The filter compares an applied id with
    -- it, so it flags whatever either id would; the confirmation below decides by the one order. The body row is read only
    -- for a newcomer without a position.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN se.origin_commit_sequence IS NOT NULL OR se.origin_stream_version IS NOT NULL THEN se.event_id
                  ELSE LEAST(se.event_id, COALESCE(__SCHEMA__._wh_composite_place(__SCHEMA__._wh_composite_child_of(se.event_id, (
                         SELECT __SCHEMA__._wh_try_uuid(COALESCE(hb.metadata #>> '{Hops,0,ca}', hb.metadata #>> '{Hops,0,CausationId}',
                                                                 hb.metadata #>> '{hops,0,ca}'))
                         FROM __SCHEMA__.wh_event_body hb WHERE hb.event_id = se.event_id), se.event_type)), se.event_id))
             END AS low_event_id
    ) AS sp
    -- 1512 (#3216): the floors of the newcomer's 80-bit prefix and of its low id's, which the filter compares an applied
    -- event without a position against (see below). Arithmetic only.
    CROSS JOIN LATERAL (
      SELECT __SCHEMA__._wh_prefix_floor(se.event_id) AS floor_event_id,
             __SCHEMA__._wh_prefix_floor(sp.low_event_id) AS low_floor_event_id
    ) AS spf
    -- The cursor's position: the stream version of its last applied event (a bound on the stream, never a judgment of
    -- which copy of a superseding key is newer, which _wh_supersedes alone decides).
    -- 903 (#2788): read only for a cursor whose origin marks are not complete (901's walk); one with complete marks
    -- decides from its own row.
    LEFT JOIN LATERAL (
      SELECT ce.version AS through_version FROM __SCHEMA__.wh_event_store ce
      WHERE ce.event_id = c.last_event_id AND NOT COALESCE(c.marks_complete, FALSE)
    ) AS cursor_at ON TRUE
    LEFT JOIN LATERAL (
      -- The origin's latest event at or below the cursor's version: one backward probe of idx_event_store_stream.
      SELECT a.event_id, a.origin_commit_sequence, a.origin_stream_version
      FROM __SCHEMA__.wh_event_store a
      WHERE a.stream_id = se.stream_id
        AND a.origin_service_id = se.origin_service_id
        AND a.version <= cursor_at.through_version
      ORDER BY a.version DESC
      LIMIT 1
    ) AS applied ON TRUE
    -- 903 (#2788): the newcomer's origin's marks, from the cursor row: its fixed columns, or its entry in the map.
    CROSS JOIN LATERAL (
      SELECT CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_position
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'p')::BIGINT END AS pos,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'i')::UUID END AS id,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_unpositioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'u')::UUID END AS uid,
             CASE WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS pid,
             -- 913 (#2800): the highest applied origin version, and the highest applied positioned id without a version,
             -- kept in the map for every origin.
             (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'w')::BIGINT AS ver,
             -- No version mark yet: every applied positioned event of the origin has no version, so the positioned mark is it.
             CASE WHEN (c.mark_other_origins -> (se.origin_service_id::TEXT)) ? 'w'
                  THEN (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'r')::UUID
                  WHEN c.mark_origin = se.origin_service_id THEN c.mark_positioned_id
                  ELSE (c.mark_other_origins -> (se.origin_service_id::TEXT) ->> 'q')::UUID END AS rid
    ) AS mk
    WHERE pe.event_id = ANY(v_stored_event_ids)
      AND pe.processed_at IS NULL
      AND c.last_event_id IS NOT NULL
      AND se.origin_service_id IS NOT NULL
      -- 1431 (#3165): the test below is a filter. On complete marks it misses no straggler, and it flags some the replay would
      -- not move (an origin whose commit sequences run against its versions); each event it flags is confirmed against the one order
      -- (wh_received_stream_order) below, and only an event the order puts before one its perspective applied is one. The
      -- CASE makes the filter run first: an unflagged event reads nothing more than it did.
      -- 1512 (#3216), the filter's reverse edge: an applied event without a position may be a composite's child, placed by its
      -- composite (anywhere up to the top of its own 80-bit prefix, which every id derived beside it shares), not by its own
      -- id. Wherever the filter compares an applied unpositioned id (or the highest applied id, for a newcomer without a
      -- position) with the newcomer's, it compares it as the whole of its prefix: it flags a newcomer at or above the floor
      -- of that prefix (_wh_prefix_floor, spf). That flags whatever the place would, and more only within one prefix; the
      -- confirmation by the one order below decides, and no mark, read or write is added.
      AND CASE WHEN COALESCE(CASE
               -- 903 (#2788): complete marks decide by the replay's rule from the cursor row. A positioned newcomer is a
               -- straggler when an applied position is after its own, or when an applied unpositioned event's id sorts
               -- above both its own and every applied positioned id (the replay then places that event after it); an
               -- unpositioned one, when any applied id of its origin sorts above its own.
               -- 913 (#2800): a newcomer with an origin version is placed by it among the origin's versioned events and by
               -- its id among the positioned ones without a version: a straggler when an applied position or an applied
               -- origin version is after its own, or an applied positioned id without a version is above its id (that
               -- event, or one placed before it, then follows it). A newcomer without one keeps 903's rule, and is also
               -- judged late once any versioned event of its origin was applied, which the id cannot place.
               -- 1053 (#2945): a newcomer with a position and a version is also a straggler when an applied event of its
               -- origin carries neither and sorts above it: the replay places that event by id, after it. The marks keep
               -- only the highest applied unpositioned id, versioned or not, so the walk confirms one without a version,
               -- and runs only when that mark is above the newcomer's id.
               -- 1201 (#2994): under stream order rule 2 two versioned events are ordered by their versions alone. When
               -- every applied event of the newcomer's origin carries a version (a version mark, no applied positioned
               -- event without one, no applied unpositioned event), a versioned newcomer is a straggler exactly when an
               -- applied version is after its own, whatever the commit sequences say. Otherwise the test below stands: it
               -- is rule 2's too wherever an applied event has no version (it declares when the sequence or the version
               -- places an applied event after the newcomer), and an applied event with neither a position nor a version
               -- that sorts above a versioned newcomer is confirmed by the walk whether or not the newcomer is stamped.
               WHEN COALESCE(c.marks_complete, FALSE) THEN
                 CASE WHEN se.origin_stream_version IS NOT NULL AND v_version_first
                           AND mk.ver IS NOT NULL AND mk.rid IS NULL AND mk.uid IS NULL
                      THEN mk.ver > se.origin_stream_version
                      WHEN se.origin_stream_version IS NOT NULL
                      THEN COALESCE(mk.pos > se.origin_commit_sequence, FALSE) OR COALESCE(mk.ver > se.origin_stream_version, FALSE)
                        OR COALESCE(mk.rid > se.event_id, FALSE)
                        OR ((se.origin_commit_sequence IS NOT NULL OR v_version_first)
                            AND COALESCE(mk.uid >= spf.floor_event_id, FALSE) AND EXISTS (
                              SELECT 1
                              FROM __SCHEMA__.wh_event_store o
                              WHERE o.stream_id = se.stream_id
                                AND o.origin_service_id = se.origin_service_id
                                AND o.origin_commit_sequence IS NULL
                                AND o.origin_stream_version IS NULL
                                AND o.event_id >= spf.floor_event_id
                                AND o.version <= (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = c.last_event_id)))
                      WHEN se.origin_commit_sequence IS NOT NULL
                      THEN mk.pos > se.origin_commit_sequence
                        OR (mk.uid >= spf.floor_event_id
                            AND (mk.uid >= __SCHEMA__._wh_prefix_floor(mk.pid) OR mk.pid IS NULL OR mk.ver IS NOT NULL))
                      ELSE mk.id >= spf.low_floor_event_id OR mk.ver IS NOT NULL
                 END
               WHEN applied.event_id IS NULL THEN FALSE
               -- 913 (#2800): both versioned, by the origin's own order of them, the last applied event's.
               WHEN se.origin_stream_version IS NOT NULL AND applied.origin_stream_version IS NOT NULL
               THEN se.origin_stream_version < applied.origin_stream_version
                 OR COALESCE(se.origin_commit_sequence < applied.origin_commit_sequence, FALSE)
               WHEN se.origin_commit_sequence IS NOT NULL AND applied.origin_commit_sequence IS NOT NULL
               THEN se.origin_commit_sequence < applied.origin_commit_sequence
               -- 901 (#2788): when either side has no position, the replay merges the unpositioned events among all of
               -- the origin's events by id (#2379), so the late event is compared with every event of its origin at or
               -- below the cursor, never with the last one alone: it is a straggler when any of them comes after it in
               -- the replay (a later position, both positioned; else a higher id). The walk stops at the first.
               ELSE EXISTS (
                 SELECT 1
                 FROM __SCHEMA__.wh_event_store o
                 WHERE o.stream_id = se.stream_id
                   AND o.origin_service_id = se.origin_service_id
                   AND o.version <= cursor_at.through_version
                   AND CASE -- 1201 (#2994): rule 2 orders two versioned events by their versions before anything else.
                            WHEN v_version_first AND se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                            THEN o.origin_stream_version > se.origin_stream_version
                            WHEN se.origin_commit_sequence IS NOT NULL AND o.origin_commit_sequence IS NOT NULL
                            THEN o.origin_commit_sequence > se.origin_commit_sequence
                            -- 913 (#2800): by the origin versions when both carry one; a versioned event of the origin
                            -- is after a newcomer that carries none.
                            WHEN se.origin_stream_version IS NOT NULL AND o.origin_stream_version IS NOT NULL
                            THEN o.origin_stream_version > se.origin_stream_version
                            WHEN o.origin_stream_version IS NOT NULL THEN se.origin_stream_version IS NULL
                            -- 1512: an event without a position, compared as the whole of its prefix.
                            WHEN o.origin_commit_sequence IS NULL AND o.origin_stream_version IS NULL
                            THEN o.event_id >= spf.low_floor_event_id
                            ELSE o.event_id > sp.low_event_id
                       END
               )
          END, FALSE)
          -- 1431 (#3165): the confirmation, for a flagged event only. The stream's received events of the types this
          -- perspective reads, in the one order a replay of it folds them in (each origin dealt into its own versions): the
          -- event is a straggler when an event of its origin at or below the cursor's version (one its perspective applied)
          -- is placed after it. Reads the stream's received events once (the order's own index probe), and the origin of
          -- each by its key.
          THEN COALESCE((
            SELECT MAX(o.ordered_version) FILTER (WHERE oe.origin_service_id = se.origin_service_id
                                                    AND o.stored_version <= COALESCE(cursor_at.through_version,
                                                      (SELECT ce.version FROM __SCHEMA__.wh_event_store ce WHERE ce.event_id = c.last_event_id)))
                   > MAX(o.ordered_version) FILTER (WHERE o.event_id = pe.event_id)
            FROM __SCHEMA__.wh_received_stream_order(se.stream_id, v_version_first, ARRAY(
                   SELECT ra.normalized_message_type FROM __SCHEMA__.wh_message_associations ra
                   WHERE ra.target_name = pe.perspective_name AND ra.association_type = c_source_perspective)) o
            JOIN __SCHEMA__.wh_event_store oe ON oe.event_id = o.event_id
          ), FALSE)
          ELSE FALSE
        END
    GROUP BY pe.stream_id, pe.perspective_name
  ) s
  WHERE pc.stream_id = s.stream_id AND pc.perspective_name = s.perspective_name;

  -- 367: only when an event this pass stored is collective; v_any_collective is read from the stored rows themselves.
  IF v_any_collective THEN
    -- Migration 061: collective-event routing (inbox path). See _emit_event_store_chain above.
    INSERT INTO __SCHEMA__.wh_perspective_events (
      event_work_id, stream_id, perspective_name, event_id,
      partition_number, status, attempts, created_at, instance_id, lease_expiry, priority, stream_version, intake_owner
    )
    SELECT DISTINCT
      gen_random_uuid(),
      es.stream_id,
      c_collective_sink,
      es.event_id,
      __SCHEMA__.compute_partition(es.stream_id, p_partition_count),
      1,                  -- Stored flag
      0,
      p_now,
      -- 567 (#2555): in map mode the row is leased to the committing instance only when it owns the stream's
      -- partition; otherwise it is left unleased for the partition's owner to claim. Never to a stored owner.
      CASE WHEN p_lease_expiry IS NULL THEN NULL
           WHEN v_map THEN CASE WHEN __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN p_instance_id END
           ELSE COALESCE(owner.assigned_instance_id, p_instance_id) END,
      CASE WHEN v_map AND NOT __SCHEMA__.wh_i_own(__SCHEMA__.compute_partition(es.stream_id, p_partition_count), p_instance_id) IS NOT NULL THEN NULL ELSE p_lease_expiry END,
      COALESCE(src.priority, 150),  -- 149: the projection is scheduled with the source row's number
      es.version,                   -- 922 (#2800): the claim orders and blocks the stream's work by it
      -- 1143 (#2958): the owner of the event's partition, the intake owner a claimer's window reads; NULL in legacy mode.
      CASE WHEN v_map THEN (SELECT po.owner_instance_id FROM __SCHEMA__.wh_partition_ownership po WHERE po.partition_number = __SCHEMA__.compute_partition(es.stream_id, p_partition_count) % 10000) END
    FROM __SCHEMA__.wh_event_store es
    LEFT JOIN __SCHEMA__.wh_inbox src ON src.message_id = es.event_id
    LEFT JOIN LATERAL (
      SELECT ast.assigned_instance_id
      FROM __SCHEMA__.wh_active_streams ast
      WHERE ast.stream_id = es.stream_id
        AND ast.assigned_instance_id IS NOT NULL
        AND EXISTS (
          SELECT 1 FROM __SCHEMA__.wh_service_instances si
          WHERE si.instance_id = ast.assigned_instance_id
        )
        -- 567: the stored owner decides nothing in map mode, so the ledger is not read.
        AND NOT v_map
    ) owner ON TRUE
    WHERE es.event_id = ANY(v_stored_event_ids)
      AND (es.flags & c_flag_collective) = c_flag_collective
      -- 391 (#2145): only a type a handler on this service applies, once every service registered here gates.
      AND __SCHEMA__._wh_collective_row_wanted(es.event_type)
      AND NOT EXISTS (
        SELECT 1 FROM __SCHEMA__.wh_perspective_events pe_check
        WHERE pe_check.stream_id = es.stream_id
          AND pe_check.perspective_name = c_collective_sink
          AND pe_check.event_id = es.event_id
      )
    ON CONFLICT ON CONSTRAINT uq_perspective_event DO NOTHING;
  END IF;

  -- Slice 26.4: wake the commit-order stamper. See _emit_event_store_chain above for
  -- the rationale and dedup semantics. Inbox backfill is generally a smaller fan-in
  -- than outbox-emit, but the NOTIFY is just as cheap and keeps the stamper hot path
  -- responsive whether events arrive locally or via transport.
  PERFORM __SCHEMA__._queue_doorbell('wh_committed', '');

  RETURN v_count;
END;
$$ LANGUAGE plpgsql;

COMMENT ON FUNCTION __SCHEMA__._wh_emit_received_events(UUID, TIMESTAMPTZ, TIMESTAMPTZ, INTEGER, UUID[]) IS
  'Copies the received events an instance holds into the event store in receive order and queues their perspective '
  'work (the store pass); 1142 (#2958): only the named streams when given. 1143 (#2958): each work row records the '
  'owner of its partition as its intake owner in map mode. 1144 (#2958): either pass refunds a held-back row only as it '
  'goes into the waiting state (30 or 32), never again. 1201 (#2994): under stream order rule 2 (wh_settings '
  'stream_order_rule) an origin''s events that both carry an origin stream version are stored, and judged late, by that '
  'version; the commit sequence decides only when either lacks one. 1352 (#3028 I3): a received event stored behind its '
  'cursor records where the history changed (history_changed_at), the earliest while the flag is set. 1431 (#3165): the '
  'straggler test is a filter, and each event it flags is a straggler only when the one order (wh_received_stream_order) '
  'places an event of its origin that its perspective applied after it. 1491 (#3216): a composite''s derived child received '
  'without a position is placed by its composite''s id, never its own, in the receive order and in the straggler test. '
  '1512: by its composite''s id at the top of its ordinal (_wh_composite_place), and the straggler filter compares an applied '
  'event without a position as the whole of its 80-bit prefix (_wh_prefix_floor), so an applied child whose place sorts above '
  'a newcomer flags it though its own id sorts below. 1801 (#3346): every wh_inbox_state row it writes is written in message_id order (_wh_stamp_received_events_stored, _wh_hold_back_received_events). '
  '2001 (#3372): the stored metadata keeps the version the payload was written as (cv).';
