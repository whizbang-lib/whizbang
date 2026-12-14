# #2845 and #3104: the outbox claim and continuation take their rows in one ordered pass

Branch `fix/3104-outbox-deadlock`, from `fix/integrity-round-11` at 329ea5936; merges back into round 11. #3104 is the
same defect as #2845 (a deadlock inside `complete_outbox_published` whose other side is `claim_work`).

## Progress

| Step | State |
|---|---|
| Design note (this file) | done |
| RED: structural lock-pass tests (executed plans), contended-head test | done |
| Focused claim bench, measured on the base | done |
| GREEN: migration 1340 | done |
| Bench after; stress runs (the three concurrent tests, 160 runs after, 60 on the base) | done |
| ai-docs rule 3 corrected; docs-site changes listed for the parent | done |

## The defect

`SKIP LOCKED` is not a promise never to wait. In PostgreSQL 17, `heap_lock_tuple` checks a row's updater, and if that
updater commits between the visibility check and the conditional wait, the lock follows the update chain through
`heap_lock_updated_tuple_rec`, which calls `XactLockTableWait` unconditionally: it waits on whoever locked the newer
version, skip or no skip. The window is a few instructions wide, so it cannot be forced from SQL (it needs the
`heap_lock_updated_tuple` injection point, not built in the standard image), but it happens: 1 in 600 stress rounds.

That wait is harmless in a statement that takes its rows in the one order (`stream_id, created_at, message_id`), and
closes a cycle in one that does not. The claim did not: `claim_orphaned_outbox` locked its heads first, in ARRIVAL order
(`ORDER BY e_created_at, e_message_id ... FOR UPDATE SKIP LOCKED`), and then its run rows in a second `FOR UPDATE SKIP
LOCKED` with no `ORDER BY` at all (plan order). So the claim could hold head H (arrival-first, canonical-late) and, in
the race, wait on row R (canonical-early) held by a completion, which takes its rows in canonical order and waits on H:
a cycle. The continuations (`wh_continue_outbox_streams`, `wh_continue_outbox_streams_in_emission_order`) lock their run
rows the same unordered way.

#947 decision 1 (and rule 3 of the lock order in `ai-docs/load-under-bulk-import.md`) rested on "a statement that waits
for nothing cannot be part of a cycle". The premise is false in that race, so the rule becomes: a skipping statement
takes its rows in the same one order, in one pass, as a waiting one.

## Options (from #2845) and the choice

- **A (chosen):** the claim and the continuations acquire outbox rows in ONE canonical `SKIP LOCKED` pass. The heads are
  chosen by a read, the runs are walked by a read, and then heads and run rows are locked together, sorted by
  `(stream_id, created_at, message_id)`. Any wait the engine imposes is then on a row that sorts after everything the
  statement holds, the same as an ordered waiting statement, so it cannot close a cycle with the completion, the failure
  release, the lease renewal or the holder release, which all take the same order.
- **B (rejected):** accept a rare 40P01 between claim and completion and retry it. The completion flush would lose a
  batch's completion to a retry path, and the test that exists to prove this pair never deadlocks would be weakened to
  "rarely".
- **C (rejected):** change the test so a published row is never released. That removes the contention from the test
  while production still reaches it on lease expiry and release.

## Lock order of every participant on `wh_outbox` (after 1340)

Rows are always `(stream_id, created_at, message_id)` ascending (`NULL` stream ids last); tables `wh_outbox`, then the
inbox and perspective tables, then `wh_active_streams` last.

| Participant | Function (latest) | Outbox rows | Waits? |
|---|---|---|---|
| Claim | `claim_work` -> `claim_orphaned_outbox` (1340) | ONE pass: heads and their open runs, sorted, `SKIP LOCKED`; the `UPDATE` writes only rows that pass locked | Only in the engine race, then in order |
| Continuation | `wh_continue_outbox_streams_in_emission_order`, `wh_continue_outbox_streams` (1340) | ONE pass: the run rows, sorted, `SKIP LOCKED`; ledger `SKIP LOCKED` after | Only in the engine race, then in order |
| Completion | `complete_outbox_published` (241), `wh_complete_outbox_published_as_sent` (909) | one sorted `FOR UPDATE` pass, then `DELETE`/`UPDATE`; dead letters after | Yes, in order |
| Failure release | `process_outbox_failures` (930), `flush_completions` (610) | one sorted pass over failed rows and their runs | Yes, in order |
| Lease renewal | `renew_leases` (172) | one sorted pass; ledger after | Yes, in order |
| Lease expiry and release | `wh_release_holder_leases` (1140) via the reap, deregistration, handover acknowledgement, deadline sweep | one sorted pass per call | Yes, in order |
| Lapsed-lease safety sweep | `wh_release_lapsed_leases` (1140) | one sorted pass PER HOLDER, holders in id order, in one transaction | See follow-up |

The claim's ledger writes are unchanged: `claim_work` defers them and writes every claimed stream's row once, in
`stream_id` order, after its last queue row (202). The continuation's ledger renewal stays `SKIP LOCKED` after its
outbox pass.

**Follow-up found while listing (not fixed here):** `wh_release_lapsed_leases` loops holders in one transaction and
calls `wh_release_holder_leases` for each, so it takes holder A's outbox rows (sorted), then A's inbox and perspective
rows, then holder B's outbox rows (sorted): several runs, and tables out of order across holders. A waiting completion of
a lapsed-lease row it holds can cross it. It runs once per maintenance interval in map mode only; reported to the parent
for its own issue rather than widened into this change.

## The cost

- **A contended head is not replaced within that call.** Before, the heads' `LIMIT ... FOR UPDATE SKIP LOCKED` moved on to
  the next row of the window when a head was locked elsewhere. Now the heads are chosen by a read and a head that the
  ordered pass finds locked is dropped, with its stream's run; the call takes fewer streams and the next claim takes
  them. Contention for a head is rare: in map mode claimers read disjoint partitions, and a head is an unleased row, so
  only a concurrent claim (claimers that see no live peer) or a continuation extending the same stream competes for it.
- **Hot path:** no write added (the same one `UPDATE` of the same rows, the same ledger write), the statement count is
  unchanged (the acquisition is still one statement, the continuation still two), and one `LockRows` replaces two. The
  pass adds one primary-key probe per head (the heads were already locked by a probe; the read keeps the window sort and
  the lock re-reads them) and a sort of heads plus run rows (at most the row bound). Measured before and after with
  `OutboxClaimLockPassCostScenarioTests` (below).

## Measured (`OutboxClaimLockPassCostScenarioTests`, two runs each, same build server, shared slots)

400 streams x 8 unowned rows; claim_work with 25 heads, runs of 3, 60 rows.

| | Base (two runs) | 1340 (two runs) |
|---|---|---|
| One claim, p50 / p95 / mean ms (300 calls, rolled back) | 25.1 / 33.4 / 25.3; 29.0 / 36.0 / 27.6 | 20.1 / 35.2 / 22.6; 19.5 / 30.4 / 20.9 |
| One registered claimer drains 3,200 rows | 1,864 rows/s; 1,653 rows/s (60 claims) | 2,048 rows/s; 2,502 rows/s (60 claims) |
| Four claimers that see no live peer drain 3,200 rows together | 6,126 rows/s (65 claims); 5,763 rows/s (64 claims) | 1,870 rows/s (212 claims); 2,847 rows/s (222 claims) |

The claim itself is no slower (one lock pass instead of two). The last row is the cost named above at its worst: four
claimers with the SAME window (none sees a live peer, so each ranks alone and admits every stream) choose the same
heads, one takes each, and the others' calls come back short instead of moving on to the next streams, so together they
drain at about one claimer's rate rather than three times it. In map mode and in a registered legacy fleet the windows
are disjoint (each claimer reads its own partitions), so the case is the degenerate one #1238 describes: every
heartbeat stale at once behind a pooler that hides the application names.

## Tests

- Structural, deterministic (`OutboxStreamRunDeadlockSqlTests.OnePass.cs`): auto_explain's executed plans of one call;
  exactly one executed `LockRows` over `wh_outbox`, fed by a `Sort` on `(stream_id, created_at, message_id)`, in the claim
  and in each continuation. On the base the claim shows two (`e_created_at, e_message_id`, and an unsorted one) and the
  continuation one unsorted.
- Behavior: a head another transaction holds is not replaced within the call, and its stream's run is not taken; the next
  call takes it.
- Stress: `ConcurrentClaimsDrainsContinuationsCompletionsAndFailureReleases_NeverDeadlockAsync` (12 x 600 rounds) and
  `ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync`, run many times.

## Stress runs

`OutboxStreamRunDeadlockSqlTests/Concurrent*` (the registered rounds, the unregistered rounds and
`ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync`, each up to 600 rounds), on the build servers:

| Code | Runs of the three | Deadlocks |
|---|---|---|
| 1340 | 160 (60 + 100, two servers) = 480 test runs | 0 |
| Base (e58256dfe, no 1340) | 60 = 180 test runs | 0 |

The base did not deadlock in 60 runs either: the engine race is rare (#2845 saw 1 in 12 runs once, and none in 80
instrumented runs), so the stress test is the safety net and the plan-reading tests are the proof of the order.

