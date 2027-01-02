# The perspective coverage audit: why it may skip what it has read

Read this before changing the coverage half of `IntegrityAuditWorker`, `PerspectiveCoverageVerifier`, migrations 1980 to
1984, or any function that removes a row of `wh_perspective_cursors` or `wh_perspective_events`, lifts a purge marker, or
writes an event below the last commit sequence. User-facing page: docs site, `resilience/stream-integrity`, "Phase L".

The rules behind it, and what was rejected: [quiet-when-idle.md](quiet-when-idle.md), rules 5 and 6.

## The invariant

A coverage gap is a (stream, perspective) pair: the perspective folds a type of the stream, has no cursor on it, and no
work is pending for those events. The audit keeps a mark on the local commit sequence (#3496):

> Every event at or below the mark was judged, and every pair of it with no cursor was put on the open list in the
> transaction that moved the mark.

So an audit reads the events above the mark and the open list, and nothing else of the store. What makes that safe:

| A pair below the mark is not on the list because | It can change only by | Which is seen by |
|---|---|---|
| it has a cursor | the cursor's removal | trigger on `wh_perspective_cursors` (1982) |
| no perspective folds its types | a registration, or a rename of stored types | triggers that ask for a full pass (1983, 1984) |
| its events are not there | a restore or a refile | triggers on `wh_event_archive` and `wh_event_store.stream_id` (1984, 1983) |
| it is purged for the perspective | the marker being lifted | trigger on `wh_stream_purge_markers` (1984) |
| it was judged, and owed nothing | one of the above, or a new event | the same, or the mark |

A pair with **pending work and no cursor** is not in that table on purpose: it stays on the open list as waiting. That is why
no removal of a work row needs a mark, and why the completion path pays nothing.

## Every removal of a cursor or a work row

Derived by machine from the latest definition of every SQL function (scan the migrations in order, keep the last body of
each function, then look for the writes), plus the C# sources, over migrations 000 to 1967. `PerspectiveCoverageOpeningsGuardTests`
repeats the scan against the migrated database and the sources, and fails on a place that is not listed with its reason.

| What removes it | Cursor | Work row | Why it is safe |
|---|---|---|---|
| `_wh_evict_perspective_row_companions` | yes | | listed by the trigger; the eviction record covers it at the next audit. 1955 records the highest sequence folded, and the audit corrects an earlier record before it lists the pair as a gap (1956). 1985 judges what was folded in replay order; a record 1955 left too low is not raised, and heals with one rebuild |
| `_wh_remove_purged_row_companions` | yes | | listed by the trigger; the purge marker covers it |
| `wh_archive_stream` | yes, parked | processed only | listed by the trigger; no event is left. A restore lists what the parked cursors do not cover |
| `wh_purge_streams` | yes | yes | listed by the trigger; no event is left, and a marker stays |
| `wh_refile_events` | yes, of the stream left | yes, of the moved events | the stream left is listed by the cursor trigger, the target by the `stream_id` trigger |
| `wh_remove_unregistered_perspective_cursors` | yes | yes | not listed: no association names the perspective. If it returns, its associations ask for a full pass |
| a direct `DELETE` | yes | | listed by the trigger |
| a `TRUNCATE` | yes | | asks for a full pass |
| a delete with triggers off | yes | | the full pass finds it |
| `complete_perspective_events`, `process_perspective_event_completions`, `complete_perspective_cursor_work` | | yes, or marked finished | hot path, no mark: a pair with no cursor is on the list while its work is pending |
| `move_to_dead_letters` | | yes | the same: the pair is on the list, and is a gap at the next audit |
| `register_message_associations` | | pending, of a removed association | the perspective no longer folds the type |
| `reap_exhausted_orphaned_perspective_rows`, the orphan reap in `wh_perform_maintenance` | | yes | the event is gone, so nothing is owed |
| the completed-row purge in `wh_perform_maintenance` | | processed only | a processed row is not pending; the pair is covered or on the list already |
| `wh_retire_event_types`, `wh_remove_rewind_lifecycle_events_batch`, `wh_truncate_stream_prefix` | | yes | their events go with them |
| `_wh_repair_unreplayable_rewinds`, `_wh_repair_rewinds_from_unread_events` | | yes | only pairs with a flagged cursor, which stays |

Resetting a cursor (a rewind, a rebuild hold, a hand-on) updates the row. A pair with a cursor row is never a gap.

## Traps

- **A commit sequence can become visible below a higher one.** A stamp draws its value before it commits, so the mark moves
  only to a position whose drawers have ended. `nextval` holds `RowExclusiveLock` on the sequence until its transaction
  ends, and `pg_locks` names the holders (`_wh_fence_perspective_coverage`). Note the position first and the holders second.
- **A sequence with a cache breaks that.** With `CACHE 100` a pooled session kept a block and stamped below others long after
  them. 1980 sets the cache to one. Altering the sequence also drops the blocks other sessions hold, which
  `TheUpgrade_DropsTheBlocksSessionsStillHoldAsync` proves, because the PostgreSQL manual says otherwise.
- **The mark of a listed pair is never reused.** A judgement deletes a pair only under the mark it read. A pair deleted and
  listed again must not look like the one judged, so the marks come from a sequence, not a counter on the row.
- **A stream read in two parts was not judged by either.** The list walk never removes the pairs of a stream it resumed in.
- **One query says what a gap is.** The full pass, the open list and the bulk catch-up all run `PerspectiveCoverageGapSql`.
  Never write a second definition for a cheaper path.
- **Listing waits for the first audit.** With no state row nothing is listed, so a driver or a host that runs no audit does not
  collect rows. The shared advisory lock is what makes the first audit see every removal made before it.
