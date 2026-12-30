# #3002, #3003, #3004, #3108, #3325: one lock order per work table, and claims that lease a stream only as a prefix

Migrations 1710 to 1714 and 1800 to 1803. Follows the outbox's (172, 1340, 1690 to 1692; `plans/2845-outbox-claim-one-lock-pass.md`).
Reuses the design of an earlier, unmerged change for #3002 and #3003, rebuilt on each function's latest definition.

## The orders

| Table | Order | Why this key |
|---|---|---|
| `wh_outbox` | `(stream_id, created_at, message_id)` | a stream's run is one contiguous range (172) |
| `wh_inbox_state` | `message_id` | the primary key; `commit_handler_batch`, the hottest completion path, already sorted by it |
| `wh_perspective_events` | `(stream_id, perspective_name, event_id)` | the unique key: a pair's completion locks one range |
| `wh_active_streams` | `stream_id` | 172 |

A cycle over one table's rows needs a transaction that waits for a row sorting before one it holds. Tables are taken in the
order above; a pair's perspective work rows before its cursor.

## What changed

| Migration | Functions |
|---|---|
| 1710 | the waiting writers of the inbox state and the perspective work: failures, completions, renewals, releases, the exhausted-row drop and reap, the perspective reads that lease |
| 1711 | `claim_orphaned_inbox`, `claim_work` (its lapsed-lease renewal is locked in the acquisition's pass) |
| 1712 | `claim_orphaned_perspective_events`, with and without its stream-order indexes |
| 1713 | the intake rewrite of a flip, the partition recompute, the stream purge |
| 1714 | `wh_release_lapsed_leases` |

## The prefix rule for the inbox

The lanes (priority, commands first, fresh and re-taken shares) choose which streams move and how many rows of each. Each
chosen stream is walked from its first pending row in `(received_at, message_id)` order, its commands and its events apart
(#721, #1607), and leases only the walk's prefix. What ends it, and what is passed over, is 1690 to 1692's rule: a live
lease elsewhere, a held row and a deferred retry end it; a row in flight here, one scheduled for later and never failed, and
one parked for good (Failed, `infinity`) do not.

- **A stream that cannot move must not be counted.** The command lanes take their budget before the events. With one stream's
  first command waiting for a retry, its hundreds of later commands filled that budget and every event starved. The first row
  is probed before the budgets are counted, and the event lanes' own predecessor probe also stops at a row that cannot be
  taken.
- **A row pulls the rows before it forward.** The batch is cut by the best place any row from that one on won, so a bound
  cuts a prefix even when a stream's rows sit in two bands.
- **A held row is not replaced within the call**, unlike the outbox's (1340's tokens). In map mode only a partition's owner
  claims it, so there is no peer to lose a row to; the next poll takes what was skipped.

## Seeing what waits (1715)

The owner decided in #1630 that a row waiting behind its stream's head shows a state of its own. The store pass wrote it
(`failure_reason` 30) on a row the claim had leased; 1711 leases no such row, so nothing marked it, and a row an earlier
holder let lapse kept "process terminated mid-dispatch". Marking it from the claim would be a write on the claim path.
`wh_report_inbox_rows_awaiting_head` derives the wait when it is read, by the claim's own rule, for commands and events, and
says what holds the head: `leased` (by whom, until when), `retry` (when, with its last error), or `unleased`.

- When a wait began is not recorded: neither the time the head was leased nor of its first failure is stored. The report gives
  the time the row was received, which is when the wait can have begun, and is named `row_received_at`.
- A lock another session holds on the head cannot be told from no lock without taking one, so both read `unleased`. That state
  lasts only while the lock does.
- State 30 still arises: an event an instance leases, whose head is then taken elsewhere, is held back and marked by the
  store pass of its drain, or of the claim that renews its lease.

Shared buffers of one report (the default scan is 1,000 rows a priority), two priorities in the queue:

| Backlog | Scan 100 | Scan 1,000 |
|---|---|---|
| 100,000 rows, 50,000 streams, nothing blocked | 904 | 8,187 |
| 1,000,000 rows, 50,000 streams, nothing blocked | 883 | 8,166 |
| 100,000 rows, 2,000 streams, every head in retry | 271 | 532 |
| 100,000 rows, 20 streams, every head in retry | 300 | 586 |

## The perspective claim

Its ordering probes already held back an event behind a leased or scheduled one. Only a row another session held locked
slipped past them. The cut is a prefix of each pair's takeable rows already, so the gate is on the locked ids alone.

A perspective row merely scheduled for later still holds its stream (`SequencingByEventCategoryTests` locks it): a replay
scheduled at a stream's head is meant to go first. Only Failed with `infinity` is passed over.

## Bounded batches

A flip rewrites one batch inside its transaction, with `SKIP LOCKED`, because it runs after the release has taken every work
table and the ledger. `wh_partition_flips.rewrite_pending` records what is left; `wh_finish_intake_rewrites` does a batch a
call, driven by `IntakeRewrite` in both drivers and the assigner's store, and by the safety sweep after a crash or for an
older build. Meanwhile the unreached rows are claimed by nobody, for the milliseconds the batches take; a stream's order
holds because a claim walks the stream whatever intake owner its rows name.

The recompute walks each table in stream order from where the last batch stopped, so batches do not re-read what is done.

## Cost (one claim, shared buffers, PostgreSQL 17, custom plan, concurrent indexes built)

| Backlog | Bound | Inbox before | after | Perspective before | after |
|---|---|---|---|---|---|
| 100,000 rows, 50,000 streams, 10% commands | 25 | 2,602 | 2,567 | 5,815 | 5,814 |
| | 1,000 | 52,901 | 45,615 | 14,964 | 15,010 |
| 100,000 rows, 20 streams | 25 | 3,444 | 2,450 | 108,964 | 108,982 |
| | 1,000 | 28,869 | 28,520 | 2,192,052 | 2,192,224 |
| 100,000 rows, 2,000 streams, 60% commands | 25 | 2,620 | 2,580 | 149,224 | 149,212 |
| | 1,000 | 46,939 | 45,477 | 233,391 | 233,379 |
| 600,000 rows, 20 streams | 25 | 15,790 | 8,671 | 619,926 | 619,927 |
| | 1,000 | 41,219 | 38,818 | 10,350,088 | 10,350,035 |

The inbox claim reads less in every case: the walk replaces 411's probe for predecessors, which ran on four batches of
candidates. The perspective claim is level. No write is added. A completion reads two more primary-key entries per row (the
ordered lock pass), and its row budget in `PerspectiveWorkQueueBacklogCostSqlTests` goes from 16 to 18.

### Planner traps

- **The lock step names its rows by an index condition, `= ANY(ARRAY(SELECT ...))`, and joins nothing.** Unnested and joined
  to the queue, the ids were hashed against a sequential scan of a small table on some runs and not others. Joined together
  with the CTE that held them as an array, they were copied beside every locked row (`FOR UPDATE` keeps a whole-row copy of
  each other relation): 1.4 GB of sort for 5,000 rows.
- **Before a queue has statistics, a CTE joined to a CTE is a nested loop.** 5,400 lapsed leases claimed in one call ran past
  a 30-second timeout. The claim finds each row's place by grouping the two sets on the id, and tests membership with `IN
  (SELECT ...)` as a value, which is hashed, never as a join.

## Done since (#3346)

- **The inbox drain's fetch has the outbox's gate (1691).** 1800: `fetch_inbox_batch_with_derivation_scheme`, which both
  drivers' drain reads through `fetch_inbox_batch_stored`, returns a stream's commands, and its events, only up to the first
  pending one of that kind the instance does not hold under a live lease. The rule is 1711's: a failed row waiting for its
  retry ends the kind; one parked for good, or merely scheduled for later, does not. The rows behind a gate keep their
  leases, are charged nothing, and go out when the retry is claimed or the head is completed or dead-lettered: `claim_work`
  offers a stream whose rows the instance holds on every poll, so no lease has to lapse.
- **The claim does not offer the drain a stream whose rows all wait.** 1802: the gate alone starved other streams. The
  re-offer goes most urgent band first, commands before events, and the outstanding budget can narrow it to one stream; a
  waiting urgent stream then took that place on every poll until its retry. Each step of the inbox walk now asks whether the
  rows it landed on wait, by the fetch's rule, and passes over the stream, at most 1,000 a lane and class. Waiting rows still
  count against the budget, being leased: rows that fill it leave each claim one stream and one new row, never none. The
  outbox has the same gap since 1691 (a claim narrowed to one stream offers a waiting urgent one), not changed here.
- **The report lists leased rows that wait.** 1803: `wh_report_inbox_rows_awaiting_head` also reads the rows under a live
  lease and reports one when a row its holder does not have stands before it.
- **The store pass (`_wh_emit_received_events`) writes in `message_id` order.** 1801, without a lock pass: `FOR UPDATE` marks
  each row, which is a write, and this is a hot path. Each of its three writes reads its ids and hands them to a function that
  writes by `message_id = ANY(ids)`, read through the primary key in its order; the function rules out the two scans that
  would read in another. The same rows are written, once each.

One fetch, claim and store pass, before and after (PostgreSQL 17, custom plan; 1,040,000, 605,000 and 300,000 pending rows):

| | Buffers before | after | Time before | after |
|---|---|---|---|---|
| Fetch, 1 stream, 20 rows | 143 | 181 | 1.6 ms | 2.4 ms |
| Fetch, 25 streams, 500 rows | 2,415 | 3,125 | 241 ms | 252 ms |
| Fetch, 1,000 streams, 20,000 rows | 80,748 | 108,803 | 338 ms | 384 ms |
| Fetch, 25 streams, every head in retry | 2,215 | 2,450 | 204 ms | 10 ms |
| Claim, 1,000 streams held, none waiting, batch 100, acquiring 100 | 28,575 | 28,401 | 229 ms | 229 ms |
| Claim, 1,000 streams held, none waiting, batch 1,000, acquiring none | 9,524 | 18,587 | 33 ms | 42 ms |
| Claim, 900 of 1,000 held waiting, batch 1, acquiring none | 408 | 14,069 | 17 ms | 35 ms |
| Store pass, 1,000 events stored | 91,074 | 95,224 | 461 ms | 482 ms |
| Store pass, 1,000 events held back | 62,230 | 77,601 | 246 ms | 258 ms |

None adds a write: the fetch and the claim's walk write nothing, and the store pass's WAL has no record more per row it writes.

**Planner trap.** Joined to the gates, a generic plan expected one row of each and compared every row with every gate. The
rows behind a gate are found by one window over the rows and the gates together, skipped when there is no gate.

## Not changed

- **A row already in the dispatch worker's memory.** The gate is on the fetch. When one fetch handed out several rows of a
  stream and the first then fails in its handler, the ones queued behind it in this process are still dispatched.
- **The perspective worker's read** leases whatever is claimable on the streams it is handed, without a prefix gate. This
  stays, by design: the cursor's rewind repairs it
  (`TheWorkersRead_ALaterEventLeasedWhileTheEarlierIsHeld_IsRepairedByARewindAsync`), so it costs work, not correctness.
- **`fetch_inbox_batch_in_stream_order` and `fetch_inbox_batch`**, which only builds older than 740 call, have no gate.
- Repairs, rewinds, archive, resequence, retirement and maintenance write perspective rows in plan order.
