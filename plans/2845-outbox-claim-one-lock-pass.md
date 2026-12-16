# #2845 and #3104: the outbox claim and continuation lock in one canonical sequence, and competing claimers move on

Branch `fix/3104-outbox-deadlock`, from `fix/integrity-round-11` at 329ea5936; merges back into round 11. #3104 is the
same defect as #2845 (a deadlock inside `complete_outbox_published` whose other side is `claim_work`).

## Progress

| Step | State |
|---|---|
| Design note (this file) | done |
| First cut (option A): heads by a read, heads and runs in one sorted lock pass | done, superseded below |
| Measured: a contended head was no longer replaced; four overlapping claimers drained at one claimer's rate | done |
| Owner's option 2: skip and move on, no orphan run locks; coordinator chose stream tokens (advisory try-lock) | done |
| RED: replacement, orphan-lock (claim and both continuations), map mode, canonical-sequence plan tests, option plumbing | done |
| GREEN: migration 1340 (claim, both continuations, claim_work), `ClaimWorkerOptions.OutboxHeadOverfetch` | done |
| Benchmark head to head; stress runs; shards | done |
| ai-docs rule 3 corrected; changelog; docs-site changes listed for the parent | done |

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
a cycle. The continuations lock their run rows the same unordered way.

#947 decision 1 (and rule 3 of the lock order in `ai-docs/load-under-bulk-import.md`) rested on "a statement that waits
for nothing cannot be part of a cycle". The premise is false in that race, so the rule becomes: a skipping statement
takes its rows in the same one order as a waiting one.

## Options and the choice

From #2845: A (one canonical pass) was chosen; B (accept and retry a rare 40P01) and C (change the test so a published
row is never released) were rejected: B weakens the never-deadlock contract to "rarely", C hides the contention the
production paths still reach on lease expiry and release.

A's first cut chose the heads by a read and locked heads and runs in one sorted pass. Measured, a head another claim
held was dropped and not replaced, so four overlapping claimers drained at about one claimer's rate. The owner chose
option 2: keep the canonical order and skip and move on, with no orphan locks. Two ways to move on were weighed:

- **Gap replacement** (no tokens): walk the N oldest heads in canonical order and, when one is lost, try the next
  candidates whose stream id falls between it and the next head. Keeps oldest-first and writes nothing more, but a
  replacement can only come from its own gap (about 2 per gap at overfetch 3).
- **Stream tokens (chosen, the coordinator's proposal):** read 3N candidate heads oldest first, and take each candidate's
  stream with `pg_try_advisory_xact_lock` until N are won. It never waits and writes no WAL; a lost token means a
  concurrent claim holds the stream, so the loser moves on at once. Then lock only the won streams' rows, in one
  canonical sequence. Oldest-first, no stream-id bias, and the full candidate set to move on to.

Checked for the token design:
1. **Pooling:** a transaction-scoped advisory lock is released at the transaction's end; under pgbouncer transaction
   pooling the claim's transaction keeps its server connection, so it is safe (a session lock would not be).
2. **Keys:** there is no shared advisory-key helper; framework keys are namespaced by a text prefix (`'wh_event_store:'`,
   `'wh_partition:'`, `'wh_instance_alive:'`). The token is `hashtextextended('wh_outbox_claim:' || <schema> || ':' ||
   stream_id, 0)`, a 64-bit key, the schema unquoted so both drivers agree (README rule 14). A collision only makes a
   claimer skip a stream it could have taken; the only blocking users of single-key advisory locks are the event-store
   stream locks, in a 32-bit range a 64-bit key lands in with odds of 2^-32.
3. **Other writers:** completions, failure releases, renewals, releases and continuations take no token; they take
   rows in the one order, and the claim's row locks are in the one order, so no cycle forms. Tokens are only tried, never
   waited on, so they are in no cycle.
4. **A won stream whose head another session holds:** the row-lock sequence locks each stream's first head (its gate)
   and only then the rest; a gate held elsewhere skips the stream whole, so none of its rows is left locked. This is why
   the row locks are a sequence of steps (gate, then rest) rather than one sorted step: one sorted step cannot hold back
   a stream's run when its head is skipped.
5. **Lock table:** a token is a lock-table entry until commit, one per stream taken; a claim can take up to a thousand
   heads. In map mode (the default) only a partition's owner claims its rows, so windows never overlap and no token is
   taken. Outside map mode the cost is one entry per stream taken.

## Lock order of every participant on `wh_outbox` (after 1340)

Rows are always `(stream_id, created_at, message_id)` ascending (`NULL` stream ids last); tables `wh_outbox`, then the
inbox and perspective tables, then `wh_active_streams` last.

| Participant | Function (latest) | Outbox rows | Waits? |
|---|---|---|---|
| Claim | `claim_work` -> `claim_orphaned_outbox` (1340) | stream tokens tried oldest first (legacy mode); then ONE sequence driven in the one order: each stream's gate, then its rest sorted, only if the gate is held; the `UPDATE` writes only rows the sequence locked | Only in the engine race, then in order |
| Continuation | `wh_continue_outbox_streams_in_emission_order`, `wh_continue_outbox_streams` (1340) | the same sequence over its run rows (no token); ledger `SKIP LOCKED` after | Only in the engine race, then in order |
| Completion | `complete_outbox_published` (241), `wh_complete_outbox_published_as_sent` (909) | one sorted `FOR UPDATE` pass, then `DELETE`/`UPDATE`; dead letters after | Yes, in order |
| Failure release | `process_outbox_failures` (930), `flush_completions` (610) | one sorted pass over failed rows and their runs | Yes, in order |
| Lease renewal | `renew_leases` (172) | one sorted pass; ledger after | Yes, in order |
| Lease expiry and release | `wh_release_holder_leases` (1140) via the reap, deregistration, handover acknowledgement, deadline sweep | one sorted pass per call | Yes, in order |
| Lapsed-lease safety sweep | `wh_release_lapsed_leases` (1140) | one sorted pass PER HOLDER, holders in id order, in one transaction | See follow-up |

The claim's ledger writes are unchanged: `claim_work` defers them and writes every claimed stream's row once, in
`stream_id` order, after its last queue row (202).

**Follow-up found while listing (not fixed here):** `wh_release_lapsed_leases` loops holders in one transaction and
calls `wh_release_holder_leases` for each, so it takes holder A's outbox rows (sorted), then A's inbox and perspective
rows, then holder B's outbox rows (sorted): several runs, and tables out of order across holders. A waiting completion of
a lapsed-lease row it holds can cross it. It runs once per maintenance interval in map mode only.

## Two planner traps met on the way

- A volatile filter in a subquery is pushed below the subquery's `ORDER BY` and evaluated for every row, so the claim
  tried every candidate's token and held streams it never took. `OFFSET 0` keeps the filter above the sort, under the
  `LIMIT`, so it stops at the last head taken.
- PostgreSQL 17 carries a materialized CTE's sort order to its readers, so a driver's own `ORDER BY` can vanish from the
  plan (the continuation's) while its order holds. The plan test reads a CTE scan's order from the CTE's plan.

## Cost on the hot path

No write added (the same `UPDATE` of the same rows, the same ledger write; tokens write nothing). Statement count
unchanged (the acquisition is still one statement, each continuation two). The row locks are what the call may lease,
as before, and a stream lost to another session leaves none. The read grows by the overfetch, inside the 8x window the
acquisition already reads, and only outside map mode.

## Measured

`OutboxClaimLockPassCostScenarioTests`: 400 streams x 8 unowned rows; `claim_work` with 25 heads, runs of 3, 60 rows.

Absolute numbers swing two- to three-fold with the build servers' load (they are shared), so every comparison below is
head to head: the base build (no 1340) and the final build run alternately in one job on one server, from copies of the
two test outputs. Medians of the pairs; each cell lists the runs.

**First cut of A (one sorted pass, no tokens), two runs each, same server:** one claim 22.6 / 20.9 ms mean against the
base's 25.3 / 27.6; one claimer 2,048 / 2,502 rows/s against 1,864 / 1,653; four overlapping claimers 1,870 / 2,847 rows/s
against 6,126 / 5,763. That last row is why option 2 was asked for.

**Final (tokens, one canonical lock sequence, candidates read from the window), set 1, five pairs, one server:**

| | Base | 1340 |
|---|---|---|
| One claim, mean ms (300 calls, rolled back) | 30.4, 25.0, 22.0, 30.4, 31.0 (median 30.4) | 31.8, 28.9, 32.6, 32.6, 27.1 (median 31.8) |
| One registered claimer, rows/s | 1,646, 2,143, 2,589, 1,849, 1,602 (median 1,849) | 1,508, 1,630, 1,584, 1,453, 1,454 (median 1,508) |
| Four claimers with no live peer, rows/s | 4,425, 8,450, 7,816, 5,899, 5,010 (median 5,899) | 4,669, 5,109, 4,182, 4,355, 3,764 (median 4,355) |
| Claims to drain, four claimers | 63 to 64 | 81 to 87 |

**Set 2, four pairs, pinned to one server (the fifth was cut off by a dropped connection):**

| | Base | 1340 |
|---|---|---|
| One claim, mean ms | 23.5, 35.0, 28.9, 32.3 (median 30.6) | 29.9, 28.4, 28.5, 32.2 (median 29.2) |
| One registered claimer, rows/s | 2,222, 1,281, 1,442, 943 (median 1,362) | 1,477, 1,437, 1,692, 1,175 (median 1,457) |
| Four claimers with no live peer, rows/s | 8,858, 3,192, 4,162, 2,819 (median 3,677) | 4,186, 3,348, 3,600, 2,846 (median 3,474) |
| Four claimers, overfetch 8, rows/s | (not in the base) | 3,914, 2,734, 2,604, 2,678 |

Read together: one claim and one claimer are level within the noise (set 1 has the new build behind, set 2 ahead). Four
overlapping claimers recover from about a third of the base's rate (the first cut) to between three quarters and
nineteen twentieths of it by median. They take a third more claims to drain the same rows, and an overfetch of 8 does
not close the gap, so what remains is not a shortage of candidates: it is the round trips of claims that come back
short near the end of a drain, while the streams they would take are held by peers' tokens in flight. Their windows only
overlap where no claimer sees a live peer outside map mode.

## Tests

- Plan, deterministic (`OutboxStreamRunDeadlockSqlTests.OnePass.cs`): auto_explain's executed plans of one call; every
  lock step over `wh_outbox` is fed by a sort on `(stream_id, created_at, message_id)`, or locks one row by its key inside
  a loop whose driver is sorted on it. On the code before 1340 the claim's heads were sorted by arrival and its runs not
  at all, and each continuation's run not at all.
- Behavior: a stream a concurrent claim holds is replaced by the next stream within the call, and a claim holds one token
  per stream it took; a stream whose first row another transaction holds leaves none of its rows locked (NOWAIT probe),
  in the claim and in both continuations; in map mode a claim takes no token.
- Option: `ClaimWorkerOptions.OutboxHeadOverfetch` reaches the request (below 1 is 1) and, through the EF Core
  coordinator, the store (with 1 the claim reads only the held stream; with 3 it takes the next).
- Stress: the three concurrent tests of `OutboxStreamRunDeadlockSqlTests`, run many times.

## Stress runs

`OutboxStreamRunDeadlockSqlTests/Concurrent*` (the registered rounds, the unregistered rounds and
`ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync`, each up to 600 rounds), on the build servers:

| Code | Runs of the three | Deadlocks |
|---|---|---|
| Final (6cf4a427e: tokens, one canonical sequence, candidates from the window) | 100 (15 + 85, a run cut off by the pool and resumed) = 300 test runs | 0 |
| Tokens and sequence before the candidate-read change (b43bfc7e7) | 100 = 300 test runs | 0 |
| First cut of A, one sorted pass (d469b65b1 and before) | 160 = 480 test runs | 0 |
| Base (e58256dfe, no 1340) | 60 = 180 test runs | 0 |

The base did not deadlock in 60 runs either: the engine race is rare (#2845 saw 1 in 12 runs once, and none in 80
instrumented runs), so the stress test is the safety net and the plan-reading tests are the proof of the order.
