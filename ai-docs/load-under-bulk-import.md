# Database load under a bulk import: what costs, and the rules that keep it bounded

Measured on a consumer's shared 8-vCPU Postgres server carrying fourteen service databases, during
two 350-job bulk imports, after every stored form had been converted and every document index built.
Document indexes were present and used; stored-form reads had zero failures. The server still ran at
94 to 99 percent CPU for the length of each import and at a third of its capacity with every queue
empty. This file records where the time went, in measured order, and the rule each finding turned
into. `plans/archive/db-load-under-bulk-import.md` carries the stage table.

## How to measure this, and how not to

- **Snapshot and diff, never read cumulative counters.** `pg_stat_statements` and
  `pg_stat_user_tables` are cumulative since a reset that may be weeks old. Snapshot both before and
  after the window (join `pg_stat_statements` on user, database, query id and the top-level flag) and
  report the deltas. A per-statement mean read from the cumulative table is dominated by history.
- **The statement cache thrashes under a polling workload.** On that server it held 4,810 of 5,000
  entries with 3.2 million deallocations, so a statement absent from a diff proves nothing. Sample
  `pg_stat_activity` every half second for the window as well; occupancy by statement and wait
  event is the ground truth the cache cannot lose.
- **A statement still running at the end of the window is not in the diff at all.** The epoch
  closure and the maintenance sweep each ran for minutes and appeared nowhere in the statement
  deltas; the session samples showed them occupying two to three backends continuously.
- **Sequential scans of a hot table are the tell.** `seq_scan` and `seq_tup_read` deltas on the
  queue tables and the event store name the statement class before any plan is read.

## Finding 1: the claim poll cost in proportion to the backlog

In a 561-second window `claim_work` consumed 1,594 s on the producer's database (1,660 calls at
960 ms, 49,000 shared blocks each) and 892 s on the largest consumer's (565 calls at 1.58 s). Three
databases spent 2,837 s inside the poll in 561 s: five of eight cores. The outbox was scanned whole
8,344 times for 105 million tuples, the perspective-event table 3,320 times, the inbox 3,621 times.

Every instance polls several times a second, so a backlog saturates the server and grows itself;
scaling the producer out made the run slower. Two causes, both reproduced with `auto_explain` on the
test container (nested statements on, so the plans inside the function are logged):

- **Two of the three acquisitions were bounded by the backlog.** The inbox acquisition had been
  bounded by 138, 145 and 150. `claim_orphaned_outbox` orders its candidates by `created_at` and
  stops at the row bound, but no index carried that order over the pending rows, so the planner
  scanned every pending row, sorted them all, and kept a batch. `claim_orphaned_perspective_events`
  chose its most urgent streams by aggregating every claimable event. Migration 157 adds
  `idx_outbox_pending_arrival` (arrival order, covering, partial on pending singles) and
  `idx_perspective_event_urgency` (priority order, covering, partial on pending), and 150's
  perspective acquisition now takes its candidate streams from a bounded window of the most urgent
  events (`LIMIT GREATEST(p_max_streams, 1) * 8` walked from that index) while a `selected_streams`
  join still captures a chosen stream in full, so per-stream ordering is unchanged.
- **Plans made for empty tables outlived the empty tables.** The queue tables are empty between
  loads. plpgsql caches a generic plan after a few executions, and a session that polled while the
  tables were empty kept plans made for empty tables, which scanned them whole, nested, once they
  filled: the same poll that takes well under a second on fresh plans did not finish inside the
  command timeout. `claim_work` now carries `SET plan_cache_mode = force_custom_plan`, which applies
  to everything it calls, so every poll plans for the tables as they are. (A `SET` clause alone does
  not re-apply a migration; the prosrc comparison needs a body change, so 150 carries a comment.)

**Rule:** the poll's cost is bounded by the batch it returns, never by the backlog it polls over,
and no plan the poll runs may be one made for a table of a different size. `ClaimWorkPlanShapeTests`
reproduces both shapes (poll empty, fill with wide rows, poll again on the same session; once with
the rows leased elsewhere, once unowned) and asserts the tuples one poll reads stay within a few
batches per table.

## Finding 1, round two: with acquisition bounded, the poll still cost what the instance held

Acquisition was only half of a poll. The other half is the re-offer: a busy instance holds as many
leased rows as its budget allows, has already handed most of them to a drain, and polls several
times a second to re-offer the streams it holds so the drain keeps its work list current. Every part
of that re-offer priced itself by the holdings. Measured again over a 339 to 346 second window with
157 in place, `claim_work` was still the top statement on every database by an order of magnitude:
1,278 calls at 401 ms and about 7,450 shared blocks each on the producer's database for 29 rows a
call, and 659 calls at 780 ms and about 19,000 blocks each on the largest consumer's for 128 rows a
call. Blocks to return a row, not blocks to find one.

Reproduced on a container with `auto_explain` (`log_nested_statements` on, so the plans inside the
function are logged) and per-table `pg_statio` / `pg_stat_user_indexes` deltas around one poll. Five
causes, each priced by the holdings and none by the batch:

- **The orphan guards.** Each of the three read `WHERE processed_at IS NULL AND (instance_id IS NULL
  OR lease_expiry < now)`. A disjunction has no index order, so proving that nothing is orphaned
  examined every pending row: on a busy instance, its whole holdings, three times a poll. They now
  probe twice: unowned rows under `instance_id IS NULL` through the outstanding-by-instance indexes
  (123), and expired leases at the head of a lease-expiry index per queue table (158). An instance
  whose leases are all live proves it at the first entry of each.
- **The outbox re-offer** ranked every held row per stream with a window function whose result the
  query never read, then sorted them all and kept a batch. It now walks
  `idx_outbox_held_arrival` (holder, arrival, id, covering, partial on pending singles) and stops
  at the batch.
- **The inbox re-offer** ranked every held row with three window functions and, because it selected
  `i.*`, fetched every held row's heap page to do it. With payloads wide enough that rows are not
  updated in place, that is one page per held row per poll.
- **The perspective re-offer** aggregated every held event to put streams with a hundred or fewer
  pending events ahead of larger ones. That tier guarded a batch of *rows* against one large stream;
  the drain has been per stream with an unbounded channel since Phase H, so a large stream no longer
  displaces small ones, and the tier is gone with the reason for it.
- **The inbox event-store chain**, which is how an inbox event leased at store time gets its
  event-store row and its perspective work, re-checked every held event against the event store on
  every poll, twice (a lock pass and an insert pass), when all but the newest had been chained long
  ago.

Both re-offers now enumerate the streams an instance holds through a lane index, one index-only
probe per stream, lane by lane in the order the batch is ordered (bucket, and for the inbox kind and
fresh-or-retried class as well), each lane's walk starting at a stream id drawn per poll, wrapping
once, and stopping at the batch. A recursive CTE with a `LIMIT 1` lateral per step is what makes
that one probe per stream rather than a scan; the upper bound of each step has to be written as a
`CASE` and not an `OR`, or it degrades from an index condition to a filter and the walk reads past
its stopping point. A held stream is re-offered as its oldest row in each lane it appears in instead
of as every row it holds there. The drain consumes stream ids and pulls a stream's rows on demand,
and the batch hooks fold a stream's returned rows to one number and one arrival, so the further rows
inside one lane carried nothing a caller read and ranking them was the whole cost. The chain now
reads only rows without `wh_inbox.chain_emitted_at` and stamps the ones whose event it finds in the
event store; a row whose insert hit `ON CONFLICT DO NOTHING` stays unstamped, because that clause's
contract is that the next poll re-attempts it.

One steady-state poll, returning 300 rows out of a batch of 100 per category, summed over the
outbox, inbox, perspective-event and event-store tables and their indexes:

| Held rows per table | Blocks before | Tuples before | Blocks after | Tuples after |
|---|---|---|---|---|
| 5,000 | 5,425 | 35,012 | 700 | 305 |
| 10,000 | 10,705 | 70,012 | 912 | 305 |
| 40,000 | 42,388 | 280,012 | 925 | 304 |

Eight times the holdings cost eight times as much before and 1.3 times as much after, and the
tuples a poll examines no longer depend on the holdings at all. Per row returned: 18, 36 and 141
blocks before against 2.3, 3.0 and 3.1 after.

**Rule:** a poll is priced by the batch it returns. Every part of it, the guards that decide
whether to call an acquisition, the re-offers and the bookkeeping at the end, has to reach its
answer through an index whose key order is the answer's order, with the `LIMIT` before any join or
sort, and must never read a row of a stream it is not going to return. Two ceilings hold it, and
neither is enough alone: blocks per call catches the heap fetches, and tuples examined per row
returned catches an index-only pass over the whole holdings, which is cheap in blocks and still
grows with the backlog. `ClaimWorkPlanShapeTests` asserts both, per table, once at a full budget of
holdings and again at double it.

**Two things deliberately left alone.** `count_outstanding_work` rides the claim's round trip and is
index-only: 159 blocks at 40,000 held rows per table, 11 percent of the fixed poll and about 1
percent of the broken one. It examines every held row in tuples, but migration 123 records why it
cannot be truncated or estimated (the budget would be reading its own output), so it stays exact
and the measurement is recorded here instead. And the block counters in `pg_statio_user_tables` are
cluster-wide, not per backend: autovacuum's reads of the pages a fill just wrote land inside a
measured window and read as poll cost. Vacuum the fill before measuring, or the number is not the
poll's. Tuple counters do not have this problem.

## Finding 1, round three: the outbox acquisition walked a live peer's backlog

The inbox acquisition got its window in 159; the outbox acquisition did not. It chose its heads by
walking every pending outbox row in arrival order and testing each for ownership until it had a
batch. Under a load the oldest pending rows are the unleased tails of streams a live peer owns (the
peer leases a run at a time, 171), so every other instance's poll walked all of them and found
nothing. Two calls captured with `EXPLAIN` on a deployed database visited 79,590,235 and 79,583,173
shared buffers to return 13 and 29 rows, almost all cache hits: the same pages, every poll.

Migration 194 gives it the inbox's shape: two lanes (unowned rows by arrival, expired leases by
expiry), each stopped at eight times the heads the call chooses, with ownership tested against sets
built once per call. `OutboxAcquisitionWindowSqlTests` gates the call at 750 shared buffers over a
40,000-row peer backlog (2,664 before), and `OutboxAcquisitionCostScenarioTests` measures 105 outbox
blocks a poll at both depths (726 and 2,673 before).

The trade is the inbox's and is pinned by a test: a takeable stream whose head arrived behind more
of a live peer's rows than the window holds is not reached until those rows drain.

A long claim also held the instance's own registration row whenever the heartbeat had gone stale:
`claim_work`'s self-heal writes `last_heartbeat_at` inside the claim's transaction, so
`record_heartbeat` for that instance waited for the whole claim (measured: 5.6 s behind a claim
held open for 6 s, against 0.2 s with a fresh registration). A slow claim made the heartbeat late,
and a late heartbeat made the next claim hold the row. Migration 196 removed the coupling (#1226):
the claim reads the row and never writes it, ranks the caller as live for its own claim, and raises
`whizbang.instance_registration_stale=true` when the row is missing or stale. `ClaimWorker` then
registers through `record_heartbeat`, in a statement of its own on its pinned connection, so
registration runs at startup and when needed, never inside a claim. `ClaimWorkRegistrationSqlTests`
holds a claim's transaction open and requires a heartbeat and a registration to complete under a
250 ms lock timeout; both failed before 196. A test that drives `claim_work` for several instances
has to register them, as `ClaimWorker` does: unregistered, each ranks itself alone and sees no live
peer.

**Rule:** the same as round two, for every acquisition: the bound is on rows examined, not on rows
found.

## Finding 1, round four: the plans were bounded, the statistics were not (#1349)

Every bound above is a plan property, and a planner chooses a plan from statistics. The queue tables
are empty between loads, which is when autovacuum analyzes them, and under a load its next analyze
may never come: autovacuum runs one worker per table, and that worker's vacuum needs a cleanup lock
on each btree leaf page, which it cannot get while claim scans keep the page pinned. A deployed
service sat for over an hour like this: the perspective-event table's statistics said one page and
no rows (`reltuples` 0), it held tens of thousands of pending rows on over a thousand pages, and its
vacuum had waited on
`BufferPin` the whole time.

With one page and no rows the planner computes a density of zero, so every scan is estimated to
return nothing and every candidate index looks free. It captured each selected stream by walking the
whole pending set in event-id order (`ix_perspective_events_event_id_unprocessed`, which had read
billions of entries, by far the most of any index on the table) and filtering on the stream, once per stream. `claim_work` ran past the
caller's command timeout, was canceled, claimed nothing, and the next call met the same backlog. The
service drained nothing for hours, and the scans that never stopped were what kept the vacuum stuck.

Reproduced by `ClaimWorkStaleStatisticsTests` on a container: 180,000 pending rows, one claim, 6,512
tuples and 19 ms on fresh statistics, more than eight minutes (canceled) on statistics taken at one
page and no rows. Statistics from a table that never had a page do not reproduce it: with no pages
the planner sizes the table from its current pages and stays roughly right. A fixture has to put the
table at one page and no rows, then fill it.

No SQL shape fixes this. Once the planner believes a table is empty, a plan that reads every matching
row before it sorts looks as cheap as one that walks an index and stops, for every query. Migration
207 keeps the statistics true instead: before it acquires, `claim_work` calls
`wh_refresh_stale_queue_statistics`, which analyzes any queue table that has changed by more than
1,000 rows and four times what the planner believes it holds since its last analyze. Autovacuum
analyzes at 50 rows plus a tenth of the table, so on a healthy database it always gets there first and
the check costs a catalog read per table. A stale table is analyzed by one claimant at a time (a
transaction-scoped advisory lock per table; a claimant that waited reads the counters again, which are
cached for its transaction, and analyzes nothing a peer already did). ANALYZE needs no cleanup lock,
and Postgres cancels an autovacuum that is not preventing wraparound once another session has waited
on it for `deadlock_timeout`, so the stuck worker is ended rather than waited out. All of it runs under
a five second lock timeout; a claimant that cannot get there logs a warning and claims as before.

**Rule:** a cost bound that a plan provides holds only on statistics that describe the table. A
queue table's statistics are part of the claim's correctness, and the claim keeps them true when
autovacuum cannot. Any test that asserts a plan bound states which statistics it ran on; the fixtures
above analyze after every fill on purpose, and that is why none of them could see this.

### The refresh must never wait (#2611)

A lock timeout bounded each wait, but nothing bounded how many claims waited. The turn was a blocking advisory
lock, so while one claimant sat in ANALYZE behind a lock, every other claimant queued behind the turn and then
waited out its own five seconds. Measured on a deployed service: a maintenance `REINDEX INDEX CONCURRENTLY`
waited three hours on an idle application transaction while holding `ShareUpdateExclusiveLock` on
`wh_inbox_state`; the table stayed stale, and `claim_work` averaged 8.2 s, nearly all of it in the refresh and its
advisory lock, against 20 to 40 ms for every other service on the server.

Migration 661 makes the refresh free when it cannot run: the turn is `pg_try_advisory_xact_lock` (a claimant that
finds it taken moves on), the analyze is `ANALYZE (SKIP_LOCKED)` (a conflicting lock skips it; `pg_locks` says
whether it ran), and an analyze, a skip or a failure backs the table off for 60 seconds in
`wh_queue_statistics_backoff`, read by key and written only by the turn's holder. The analyze backs off too because,
with the lock gone, the same service's inbox state table (a few dozen live rows, thousands of changes a minute) read
as stale again right after every analyze: the refresh ran ANALYZE about 90 times a minute and was most of each
claim's time (387 ms a claim). The staleness rule compares changes since the last analyze to the live rows, which a
churning queue always fails; the interval, not the rule, is what bounds the cost. The one wait kept is the one that ends a stuck autovacuum: when only
autovacuum workers hold a conflicting lock, the turn's holder runs the plain ANALYZE under a lock timeout of
`deadlock_timeout` plus one second. The healthy path is unchanged; the stale path adds a key probe per stale table.

**Rule:** a statement on the claim path may wait only for something it ends, and work the claim path repeats is
bounded per interval across the fleet, never per claim. Waiting for a peer, or for a lock
whose holder is itself waiting on someone else, turns one stuck session into a stuck fleet.

## Finding 1, round five: the drain's calls read the queue and the history, not their batch (#2286)

A fan-out to 100,000 new streams applied at about 80 rows a second against 389 at 10,000, and the time per 1,000
streams claimed grew from 2.6 s to 11.9 s with the backlog, in both perspective write modes. With every row still
under the lease it was stored with, the claim's re-offer was not the cause (2,002 index entries for 1,000 held streams
at 10,000 and at 40,000 pending rows). The calls around it were. Two things grow during a fan-out: the backlog still
pending, and the history already applied (a cursor and an applied-ledger row per stream). A fan-out that outlasts the
lease its rows were stored under (five minutes) also leaves most of them orphaned, so the claim acquires them again.
`PerspectiveWorkQueueBacklogCostSqlTests` measures each call in rows read over 10,000 pending and 10,000 applied
streams and over four times both, for a batch of 1,000 streams with lapsed leases, each planned for its arguments:

| Call (batch of 1,000 streams) | Before, at 10,000 | at 40,000 | What read the backlog |
|---|---|---|---|
| `claim_orphaned_perspective_events` | 61,011 | 212,011 | the window's two ledger EXISTS, hashed over the whole ledger; its earlier-event NOT EXISTS, an anti join over every pending row; the lease UPDATE ... FROM the locked rows, a pass over the queue |
| `wh_lease_claimed_streams` | 20,005 | 41,005 | the claimed streams joined to the whole ledger, twice |
| `get_stream_events` | 26,022 | 87,022 | the event store scanned whole and hashed against the batch, and the lease tested as a range over a lease index (every row the instance holds, or every lapsed row) |
| `complete_perspective` | 65,016 | 89,017 | the doorbell's search for unowned streams, a hash of the whole ledger; the rewind-flag settle, a pass over every cursor (no index answers `status & 32`) |
| `cleanup_completed_streams` | 10,004 | 39,004 | the eviction's perspective NOT EXISTS, a hash of every pending row |

Nothing in the SQL told the planner to do that, and nothing stopped it: a batch that is a few percent of a table
makes a full scan and a hash look as cheap as a probe per key, so a join, an anti join, an EXISTS or an
`UPDATE ... FROM` written over a batch is a plan choice that grows with the table. The generic plan a long-lived
connection may settle on probed some of them instead, so which ran depended on the connection's history. Migration 536
takes the choice away, with three constructions:

- a `LATERAL` subquery with `LIMIT 1`, which the planner cannot flatten into a join, so it runs as one index probe per
  row of the batch;
- a scalar subquery with `LIMIT 1` in a `WHERE` (never turned into a join, and never hashed: only `EXISTS` and `IN`
  sublinks get a hashed alternative, and a `LIMIT 1` inside `EXISTS` is simply removed);
- the batch as an index condition, `key = ANY(ARRAY(SELECT ... FROM <cte>))`, which the planner estimates at a handful
  of keys whatever the batch holds, for the rows an `UPDATE` or a lock must reach.

A test on a lease that must not drive the plan is written `(...) IS TRUE`, which keeps it out of every index
condition. After, at 10,000 and at 40,000: 21,001 and 22,001 rows to acquire (the window is eight rows per stream by design), 1,000 and 1,000 for the ledger write, 8,000 and 8,000 to fetch, 47,012 and 10,013 to complete (see the crossover below), 2,001 and 2,001 to evict.

Left as found, and why:

- `process_perspective_event_completions` deletes the completed work rows `USING` the batch's ids, which a JSON array
  gives the planner as 100 rows whatever the batch; on a table of 10,000 rows a scan is the cheaper plan and from
  somewhere under 40,000 rows the primary key is. `update_perspective_cursors` behaves the same over the cursor table
  (two passes over 10,000 cursors at the smaller depth, its key at the larger). Neither grows past the crossover.
  `update_perspective_cursors` is also redefined by another change in flight (migration 531), so it is left to that
  change rather than copied here.
- The claim's re-offer walk (`claim_work`) read `idx_perspective_lease_expiry` instead of `idx_perspective_held_lanes`
  when the statistics said every lease had lapsed, which a fan-out that outlasted its leases leaves behind: right after
  re-acquiring 1,000 streams, one claim read 1,001,001 index entries, a scan of the instance's holdings per step of the
  walk, bounded by the batch squared. The inbox walk took `idx_inbox_state_lease_order` the same way (1,003,000).
  Migration 545 (#2474) writes both walks' lease test `(lease_expiry > v_now) IS TRUE`, a filter on the held-lanes
  entry that carries the lease: 63,011 and 1,002,011 rows read for a claim re-offering 250 and 1,000 held perspective
  streams before, a few per stream after (`ClaimReofferWalkCostSqlTests`).
- `commit_handler_result`, the store, slowed sharply with the backlog on one long-lived session (seeding 40,000 streams
  500 at a time took minutes on the default plan cache and 11 s with custom plans forced): another plan that outlived
  the table it was made for. Not a work-queue call; a follow-up.

**Rule:** a statement given a batch of keys reaches every other table through a construction the planner cannot turn
into a scan of that table, and a test measures it at a backlog and at four times it, with the history grown alongside,
planned both for its arguments and generically. `PerspectiveWorkQueueBacklogCostSqlTests` does that for the five calls.

**Measure rows read, not buffers (#2462).** A comparison or ceiling over shared buffers moves with the server: a cache
another session invalidated is reloaded from the catalogs, a btree metapage is read again after a relation cache reset,
and a rolled-back statement leaves dead rows the next one walks. `PartitionAssignmentClaimCostScenarioTests` failed
under load and passed alone for exactly that. `Performance/RowsRead` counts index entries and sequentially scanned rows
the backend read from the test's own schema (`pg_stat_get_xact_tuples_returned`, before and after, inside the
statement's transaction); vacuum before each measurement that follows a rolled-back one.

## Finding 2: maintenance ran at the peak

`close_digest_epochs` occupied about two backends on the consumer and one on the producer for a
whole ten-minute sample; `perform_maintenance` about two on the producer. Two causes:

- The digest closure probes each foreign lane with
  `origin_service_id = X AND origin_commit_sequence BETWEEN`, and no index covered those columns:
  EXPLAIN showed a parallel sequential scan of the 4.9-million-row event store per probe, about
  twenty per tick. Migration 155 adds `idx_event_store_origin_lane`, partial on rows that have a
  lane; `DigestEpochLaneIndexTests` proves the probe shape is served by it.
- `HousekeepingCoordinator`'s busy verdict read `ServiceBacklog.UnprocessedInboxRows` and
  `ActiveLeasedRows` only. A producer's load sits in its outbox and a draining consumer's in its
  perspective events, so both read as idle. `ServiceBacklog` now carries bounded counts of both,
  `IsSettled` needs all four measures at zero, and a deferred sweep is logged at Information with
  every count.

**Rule:** settledness is measured on every work table, and the sweep says why it waited.

The closure still read the whole event store on every call to learn which lanes exist (`SELECT
DISTINCT COALESCE(origin_service_id, zero)`, no index on the expression): 138,603 buffers and 622 ms
per call on a 4,000,000-event store with nothing left to close. Migration 193 reads the lanes from
what already records them (the frontier rows, the digest buckets, the integrity ledger and the lane
index), one index entry per lane: 107 buffers. A local lane none of whose events has a digest bucket
is not found until one is folded; `DigestEpochLaneDiscoverySqlTests` pins both the cost and that
decision.

### Finding 2, round two: the live-lease count read every row the inbox state table retains (#2129)

`ServiceBacklog.ActiveLeasedRows` was counted with `instance_id IS NOT NULL AND lease_expiry > now()` and no
`processed_at IS NULL`. Every index on `wh_inbox_state` is partial on unprocessed rows, so none could answer it, and
the count was a parallel sequential scan of the whole table: on a service retaining 1.6 million processed rows,
126 ms and 33,400 buffers per call, about 1.3 calls a second (the integrity checkpoint asks on every checkpoint), which
cost that service more each five minutes than its claim poll did. The predicate now reads unprocessed rows only, which
is also the correct question: a processed row is finished whatever lease it still carries (the store pass completes a
refused event where it stands, lease and all). Same copy of the table, the whole count: 27 ms to 1 ms; the live-lease
part 31,000 buffers to 1. `CountServiceBacklogSqlTests` pins the plan (no read of the table without an index, however
many processed rows it retains) and the semantics.

**Rule:** a count over a work table carries the predicate of the partial index that is meant to answer it, and the
test seeds the rows the predicate excludes, because an empty table hides the scan.

## Finding 3: the stamper sorted every unstamped row on every wake

`stamp_pending_commit_sequences` and its eligibility CTE ran 1,090 times in nine minutes at 118 to
198 ms each: 344 s on the consumer, 235 s on the producer. The CTE orders every unstamped row by
transaction id before taking a batch, and it ran whether or not anything was unstamped. The leader
now asks the partial index whether any row is unstamped first and runs the stamp only when the answer
is yes; a wake that finds nothing raises `OnStampSkipped`.

A backlog still cost every call a sort of the whole unstamped set, because transaction id order
cannot be indexed (#1062). Migration 197 orders the stamp by `insert_order`, an indexed insert-time
value, and keeps `xmin < horizon` only as the visibility fence (#1225's decision): the walk reads
unstamped rows in insertion order and stops at the batch, and each stream it reaches is stamped from
its lowest unstamped version, stopping at the first that is not yet eligible. Measured with the same
100-row stamp: 3,289 buffers behind 10,000 unstamped rows and 5,666 behind 160,000 before; 3,728 and
3,809 after (`CommitSequenceStreamOrderSqlTests`). The same change fixed what transaction id order
did to a stream: a transaction's id is assigned at its first write, not when it takes the stream's
lock, so a later version could be numbered below an earlier one, across two calls or within one
transaction. **Rule:** within a stream, `commit_sequence` follows the versions; a stamp's cost follows
its batch.

197's walk still filtered each row on `xmin < horizon`, and `xmin` cannot be indexed, so the walk
could not skip a row that was not yet eligible: it read it to find out. Under an import that is every
row. The import's oldest open transaction holds the horizon while the rest of it commits behind, the
walk never reaches its batch, and each call reads every row behind the horizon and stamps none. The
leader retries on `FencedRetryInterval` (250 ms) while rows are pending, under the role fence, so the
holder's renewal vote queued behind it: measured on a deployed environment under bulk imports, votes
waited a median of 14.5 s and up to 30 s behind fenced stamps that ran, unblocked, for up to 47 s
(#1217). Migration 205 records the inserting transaction's id at insert (`insert_xid`, in the 32-bit
form `xmin` and `backend_xid` carry) and indexes it for unstamped rows; the walk range-scans
`insert_xid < horizon`. Behind an open transaction a stamp read 20,001 index entries to stamp nothing
before and 2 after (`CommitSequenceStreamOrderSqlTests`); the harness
(`RoleVoteBehindAHeldBackStampScenarioTests`) gates it at one batch. **Rule:** a stamp reads only rows
it may stamp. When more are eligible than one batch holds, the earlier transaction's rows go first; a
batch is numbered in insertion order and a stream in version order, as before.

**A batch is bounded by time, not only by rows (#1327).** After 205 a draining stamper still grew its
batch by doubling while calls filled, whatever a call cost. On a store where a few thousand rows took
longer than the role lease (15 s by default), a single-instance service lost the stamper role to its own
lapse four times in two minutes: the holder renews only between calls, and nobody else could take the
role, so each lapse cost a cool-down and nothing more. A full call that runs past the call budget (half
the renewal interval, 2.5 s by default) now halves the next one and caps growth until the backlog drains;
one past half the budget holds its size. The timeout backoff stays as the last resort. **Rule:** no
single fenced call may outlast a renewal interval; it holds the role row for its whole duration.

**A backoff must check that shrinking helps, and a stamp must not join its batch with itself (#1786).** An
upgrade from below 046 left a whole store unstamped, with statistics that predate the columns the stamp plans on.
205's stamp was one statement of chained CTEs; on estimates that small, and on the generic plan a long-lived
connection settles on after five calls, the planner joined the batch's own sets by nested loop: a 1,000-row call
removed about 999,000 rows by join filter, twice, and took 0.4 to 1.2 s on a test backlog of about 200,000 rows sharing one
insert_xid. Separately, each call also paid a cost its size did not change (migration I/O on the same server), and
#1327's rule halved every slow call down to one row while its cap held growth there. 247 splits the stamp into four
statements that each have one plan (the walk with sort off; the lock matched to the prefixes by GROUP BY, not a
join; ranks paired with version order by array position; the update by key with hash and merge joins off), 0.03 to
0.2 s per 1,000 rows on the same backlog. `CommitOrderStampSizer` stops halving when a halved call cost at least
three quarters of the larger one, and grows again on any call well inside the budget. **Rules:** never join two
CTEs or unnests of a batch to each other in a hot statement (their estimates are guesses: group, sort or pair by
position instead); never switch off a node type a statement has no alternative to, because the plan then carries
`disable_cost` (1e10 on Postgres 17), crosses `jit_above_cost`, and pays about 0.9 s of JIT compilation per call
(seen with `enable_nestloop = off` around a LATERAL); and before shrinking a batch again, check the last shrink
made the call cheaper. To see a function's nested plans with row counts, use `auto_explain` on the calling
connection (`log_nested_statements`, `log_analyze`, `log_format = json`, `log_level = notice`) and read the notices;
`Rows Removed by Join Filter` names a quadratic join that index-entry counts do not.

**Measure a function's work inside its own transaction, not from its plan.** `EXPLAIN (ANALYZE,
BUFFERS)` of `SELECT stamp_pending_commit_sequences(…)` did not follow the walk: 910 buffers for a
call that read 1,000 index entries and 530 for one that read 20,000. Index entries read come from
`pg_stat_get_xact_tuples_returned(indexrelid)` summed over the table's indexes, read before and after
the call in the same transaction (the counters hold everything the backend has not flushed, so take
the difference). The count is the same on every machine, which is what a ceiling needs.

## Finding 3, round two: the liveness calls waited on locks, and what held them

Heartbeats, role votes, the lapsed-bridge expiry and due-schedule claims were reported at 8 to 16 s
on average while doing a few dozen blocks a round, so they were waiting. The harness reproduces it:
`LivenessUnderLoadScenarioTests` runs each of them on its own connection beside claims and a fenced
stamper over a backlog, with `log_lock_waits` on and a sampler reading `pg_blocking_pids()`, and
prints every wait with the statement that held it. On the SQL before 197 to 199:

- **The holder's renewal vote** waited behind the stamper's fenced transaction. `wh_assert_role_epoch`
  holds the role row `FOR SHARE` until the fenced stamp commits, and the renewal needs `FOR UPDATE`.
  That is the fence working; what bounds it is the stamp, which 197 made cost what its batch stamps
  and 205 made read nothing an open transaction holds back.
  `RoleFenceWaitSqlTests` pins the wait as a design property.
- **`wh_end_lapsed_bridge`** waited behind the same stamper and behind the holder's vote, because it
  took the vote lock and the row lock before it looked. Every bridged instance that cannot take the
  legacy lock calls it on every vote cycle, and the answer is nearly always "nothing to end". 198
  looks first, without locks: 4,523 lock-wait samples before, none after.
- **A heartbeat that finds a stale peer** reaps it inline, and the reap's lease releases wait for
  rows a claim holds. 199 runs the reap under a 100 ms lock timeout and steps aside; maintenance and
  the next heartbeat reap it.
- Due-schedule claims and retry notifications waited for nothing in the harness. Their reported
  waits are not reproduced; #1217 records what was tried and what a capture would need.

**Rule:** a liveness call never waits for bulk work. Where it shares a row with a fenced duty, the
duty's transaction is bounded by its batch; anything opportunistic inside a liveness call steps aside
instead of waiting.

## Finding 3, round three: the doorbell rings queued behind each other (#1336)

The bulk-import capture for #1217 found the largest single source of blocked sessions was
`ring_doorbells()` waiting on another `ring_doorbells()`: 3,111 waits in 20 minutes across 13 service
databases, median 371 ms, p95 1,028 ms, longest 2.3 s, wait event `Lock/object`. 146 had moved the
NOTIFY lock out of the hot transactions, but every hot call is followed by a ring and every ring that
notifies commits on that one database-wide lock, so the contention moved to the rings and each hot
caller waited for its own. (A 204 s "wait" in the same capture was a session in `Client/ClientRead`,
waiting on its client; filter on `wait_event_type = 'Lock'` before quoting a lock wait.)

206 lets one ringer per schema ring at a time. A ring checks the queue first and returns when it is
empty, then tries a transaction-scoped advisory lock and returns when another ringer has it, then
rings one batch; `DoorbellRinger` calls again while a call rang anything. The order of the first two
steps is what makes it lossless: the holder stops only on a call whose empty check started after its
previous commit, so after any doorbell a busy caller left to it. A ring inside a caller's transaction
that has written never takes the turn, because it would hold it until that caller commits.

**Rule:** a contended lock the caller does not need is not waited for. When any one of many callers
can do the work, one does it and drains, and the rest return; the drainer's stopping condition must
be a check that starts after every handoff it could have missed.

## Finding 4: DDL at startup under load deadlocks

An autoscaler-started instance applied the bootstrap closure while the maintenance sweep and the
work-available poll sources ran, and all three deadlocked (four `40P01` in two seconds). The closure
is idempotent DDL, and `CREATE INDEX IF NOT EXISTS` on an existing index still takes a share lock
before it discovers there is nothing to do. The bootstrap now records a hash of the closure it
applied in `wh_bootstrap_closure` (created by the closure itself, in migration 000) and an instance
whose closure is recorded applies nothing: no statement, no lock. See
`schema-initialization-connections.md`, trap 4.

The hash is a function of the statements and nothing else. The first rollout of the record found
every instance of one release computing a different hash, because the infrastructure schema script
began with a comment stamping the current time, so no instance ever skipped. The rule that came out
of it: a schema builder must not write anything per call into the SQL it returns (no clock, no host,
no process), and `SchemaBootstrapPhase.ClosureHash` drops comment-only lines and normalizes line
endings before hashing, so a header or a note added later cannot split one release into two
closures. Script names and order still take part, because a region moved or renamed is a different
closure.

The same rollout showed a second reason DDL ran on every start, this one inside the initializer's
own transaction: the phase summary read `PerspectiveTables=(completed)` beside `skipped (hash match)`
for every other phase. The per-perspective hash rows (`perspective:<name>` in
`wh_schema_migrations`) were keyed by the model's simple type name, and a service that nests its
models under feature holders has many models with one simple name (`Order.Model`, `Invoice.Model`,
several `SagaModel`s). Those models shared one row: whichever wrote last owned it, the one compared
first read as changed on every start, the fast path was refused, and the perspective pass re-applied
`CREATE TABLE` and `CREATE INDEX ... IF NOT EXISTS` for the colliding tables under the schema lock.
`IF NOT EXISTS` still takes a relation lock before finding nothing to do, and that lock is what an
instance starting under load deadlocked on. The entries are keyed by table name now, the one name
unique to a perspective within its schema. The rule: any key that gates a startup phase must be
unique for what it gates; a simple type name is not a key.

A third finding from the same start: a server that refuses `CREATE EXTENSION pg_trgm` (a managed
server that does not allow-list it answers `0A000`; a role without the privilege `42501`; a build
without it `58P01`) failed the whole perspective pass, because every substring index emitted its
own extension statement as ordinary DDL inside the initializer's transaction. Every start paid a
failed attempt and the trigram indexes were never built. The generator now emits the extension once
per table script inside an optional-extension block (`-- @whizbang:optional-extension pg_trgm` to
`-- @whizbang:optional-extension-end`), and `OptionalExtensionBlocks.ApplyAsync` creates the
extension under a savepoint, skips the block with one warning naming the extension and the indexes
when the server refuses, and applies everything else. The generator writes the perspective schema
twice, once per table for the hash-tracked pass and once as a single script for the fallback the
pass takes when it cannot read the tracking tables, and the block has to be in both: a trigram index
emitted outside the block that creates the extension reaches a server with no `gin_trgm_ops`
operator class as an ordinary statement and fails the pass with nothing to skip, which is a worse
outcome than the defect it replaced. `NoTrigramIndexIsEmittedOutsideABlockAsync` reads every script
the generator writes rather than one of them, for that reason. The rule: an index family a server
may refuse is optional by construction; a declaration must never be the reason a service fails to
start.

## Finding 5: the idle cost is polling and connection churn

With every queue empty the two busiest databases committed 122 and 182 transactions a second. The
work-available and due-schedule pull sources now back off after three empty ticks, doubling per empty
tick to a one-minute ceiling, and return to their base cadence on the first hit or on a gate flip
(`PollIdleBackoff`, `BasePollSignalSource`). What remains is connection churn: each probe opens and
closes a pooled connection and the driver's reset (`DISCARD ALL`) is a transaction of its own,
several hundred a second per database. That is a consumer connection-string decision
(`No Reset On Close`) and is documented on the claim-loop page, not something the framework can
decide for a consumer.

## Finding 6: one deadlock in a worker loop stopped the host

An instance added to a fleet under load started up and ran schema DDL under the lock (Finding 4).
The already-running instance's perspective consumer loop deadlocked against it inside the drain
fetch, the loop logged and rethrew, the exception left `ExecuteAsync`, and
`HostOptions.BackgroundServiceExceptionBehavior` (the default, `StopHost`) shut the process down.
The orchestrator restarted it: an instance gone for the length of a restart plus a schema
initialization, in the middle of the import, over a failure that would have passed on the next
attempt. The same rethrow made every perspective apply failure a potential host stop, because the
per-group catch reports, parks the row, and then rethrows into the same loop.

The rule: **no failure inside one batch or one tick may end a worker loop.** Two types carry it:

- `TransientDatabaseFailure.TryClassify` says what a caught exception is — deadlock, serialization
  failure, statement canceled, lock timeout, connection lost, insufficient resources, a command
  timeout the provider wrapped, or the provider's own transient flag. It reads `DbException.SqlState`
  and `DbException.IsTransient` only, so Core references no provider, and it walks
  `InnerException` and `AggregateException` the way `StoredFormUnreadable` does. A timeout or a lost
  socket counts only beneath a database exception: a wait that elapsed in application code is not the
  database failing.
- `WorkerLoopRecovery` is the one place a loop decides what to do with it. `Report` picks between the
  caller's two `LoggerMessage` methods — each worker keeps its own event ids and wording — and
  `RecoverAsync` adds a bounded backoff on the caller's `TimeProvider` (250 ms doubling to 30 s,
  snapped back by `Recovered()` on the next good iteration) for a loop that has no cadence of its own.

The perspective consumer loop and its drain pass now report each failed batch once at Error with the
reason, the SQLSTATE and the batch's stream ids, release those streams' unstarted rows through
`ReleaseUnstartedLeasesAsync` so a sibling takes them instead of waiting out the lease, back off, and
continue; the drain pass is guarded separately so a failed fetch does not cost the claimed per-event
work sharing its batch. A failure that is not the database's is reported as a defect under its own
event id and the loop still continues, because a stopped host reports nothing at all.
`BackgroundServiceExceptionBehavior` stays at its default on purpose: the loops are correct on their
own, and a worker that genuinely cannot run (a missing dependency at startup) should still stop the
host.

Audit of every `BackgroundService` in `Whizbang.Core` and `Whizbang.Data.Postgres` at the time of the
fix. Two let a failure out of `ExecuteAsync`:

- the perspective worker's consumer loop (logged, then `throw;`), now guarded;
- the outbox drain worker's batch body, which had a `finally` and no `catch` — the per-stream path
  isolates its own failures and the batched fetch degrades to per-stream fetches, but the batch
  envelope around them did not: the identity lookup, the security-context establishment, and the
  publish flush that ships the remainder from that same `finally`. It now has the guard its mirror,
  `InboxDrainWorker`, always had.

Everything else already caught per iteration and continued: the claim, dispatch, inbox drain, publish,
maintenance, heartbeat, dead-letter, integrity, schedule, stamper, durable-signal and flush workers;
the poll sources hand a failed tick to `OnTickError` and keep their timer; the batch flushers retry
inside `BatchFlusher` and drop with a line. Three residual notes worth a later pass: a
`when (ex is not OperationCanceledException)` filter used as a loop's *only* general handler still
lets a non-shutdown cancellation out (a statement the server canceled arrives as one) — the two
statistics collectors have that shape, and the perspective loop's own arms were rewritten to name
shutdown explicitly instead; `BacklogAgeWorker` *returns* on a cancellation rather than retrying; and
`InboxDispatchWorker`'s per-item catch itself writes to a channel, which can throw once the flusher
is disposed.

## Finding 7: a few long outbox streams drained one row per stream per claim cycle

The opposite shape from Finding 1: the database and the broker were idle and the backlog still took
minutes. A job produced tens of thousands of events onto a few dozen streams of several hundred
rows each, and the outbox
drained at about one row per stream per two-second claim cycle, 7 to 14 minutes in all. The drain
rate tracked how many streams still had rows, never the backlog or the claim settings. Three causes:
the claim handed the outbox acquisition its adaptive STREAM window (floor 25, grown only on inbox
evidence) as a ROW cap, so the oldest rows it leased were one row on each of the oldest streams; a
stream then waited for the next claim cycle for its next row; and a claim that took new rows on the
same streams read as a re-offer, so the loop napped before claiming again.

Migration 171 and the loop around it: a claim leases a run of each chosen stream's consecutive rows
under its own outbox row bound (`MaxOutboxRowsPerBatch`, `OutboxRunLength`); the drain continues a
stream from the lease it holds (`wh_continue_outbox_streams`) instead of waiting a cycle; a failed row
stops its stream and `process_outbox_failures` releases the rest of the run behind the retry; and a
claim whose outbox acquisition filled its bound (`whizbang.outbox_acquisition_full=true`) is followed
at once by another, bounded by `MaxOutstandingOutboxRows`. `OutboxStreamRunDrainMeasurementTests`
measures 880 claim cycles before and 2 after for 44 x 500 rows at a window of 25.

**Rule:** a stream count is never a row bound. A drain rate that scales with the number of streams
that have work, rather than with the work, means something is moving one row per stream per cycle.
Every run walk is priced by the run (`idx_outbox_stream_run`, keyed in the run's order), never by the
stream's backlog.

### Finding 7, round two: runs made the claim and the continuation deadlock

With runs in place, a service of several instances ran the first job of its kind after the upgrade:
a few hundred one-row streams plus their saga and completion events. The job's own work finished
in about 25 s, and the outbox tail, including the completion event a UI waits on, arrived about 45 s
later: one drain batch had failed with `40P01` and its streams waited for the claim loop. Nothing
was lost.

Reproduced by `OutboxStreamRunDeadlockSqlTests` with four instances, each running its claim, its
drain fetch, its continuation and its completion flush (with failure releases) concurrently over
overlapping streams, `log_lock_waits` on and a short `deadlock_timeout` in the test database. The
server log named the pair: `claim_orphaned_outbox` (inside `claim_work`) refreshing
`wh_active_streams` for the streams it had just leased, and `wh_continue_outbox_streams`, on the
SAME instance's drain session, renewing `last_activity_at` on the ledger rows of the streams it
continued. Each was one `UPDATE ... FROM` over several ledger rows, and each locked them in the
order its join produced: the claim in arrival order, the continuation in the order it was asked.
The same log showed a second, lesser cost: completions of rows the continuation had just leased
waiting for the whole `claim_work`, because the claim's run lock tested only a message id and so
locked rows that had changed hands since its snapshot, which it then never wrote.

Migration 172 and the worker around it: the continuation's ledger renewal skips a locked row, so
the continuation waits on nothing; the claim's refresh, the completion, the failure release and the
lease renewal take their rows in the one order below; the run locks re-assert takeability; and the
drain retries a continuation that lost a deadlock at once, from the same cursors, instead of leaving
its streams to the claim loop (`OutboxDrainWorker.CONTINUATION_TRANSIENT_ATTEMPTS`).

**Rule (lock order).** Every statement that locks more than one outbox or ledger row follows one
order, and a statement that need not wait does not:

1. Tables: `wh_outbox`, then `wh_active_streams` (the canonical order 162 set for the work tables:
   `wh_outbox`, `wh_inbox`, `wh_inbox_state`, `wh_perspective_events`, `wh_active_streams`).
2. Rows: `wh_outbox` by `(stream_id, created_at, message_id)`, which is `idx_outbox_stream_run`'s key
   and a stream's publish order; `wh_active_streams` by `stream_id`. Write it as a locking subquery,
   `SELECT ... ORDER BY <order> FOR UPDATE OF <alias>`, joined into the `UPDATE`/`DELETE`; a bare
   multi-row `UPDATE ... WHERE id = ANY(...)` or `UPDATE ... FROM` locks in whatever order the plan
   chooses, which is primary-key order, heap order or join order depending on the day.
   `wh_inbox_state` by `message_id` (#3002) and `wh_perspective_events` by `(stream_id,
   perspective_name, event_id)` (#3003), the primary key and the unique key, since 1710 to 1712; a
   pair's work rows come before its cursor. A row loop sorts its input. Where the statement names its
   rows, lock them in a materialized CTE and write them by key (`= ANY(ARRAY(SELECT ... FROM locked))`),
   with the other tests written `(...) IS TRUE`: joined to the queue, or read through a lease index, the
   write was planned over every leased row. A bulk writer (1713, #3004) does the same in batches, each a
   transaction of its own, and one that runs with later tables' rows already held (a flip's intake
   rewrite) skips what is locked and finishes afterwards rather than wait. A release over several holders
   goes table by table, never holder by holder (1714, #3108). `WorkTableLockOrder` in the EF Core
   Postgres tests asserts the order, from the executed plan or from the rows a waiting writer holds.
3. A write that is not load-bearing (an activity timestamp, a run that can stop early) locks with
   `SKIP LOCKED` and treats a locked row as absent. Only a write that must happen waits, and then
   only in the order above. **`SKIP LOCKED` is not a promise never to wait, so a skipping statement
   follows the order too.** In PostgreSQL 17, when a row's updater commits between the lock's
   visibility check and its conditional wait, `heap_lock_updated_tuple_rec` follows the update chain
   and waits on the newer version's locker unconditionally (#2845). The window is a few instructions
   wide and cannot be forced from SQL, but it closed a cycle about once in 600 stress rounds: the
   claim locked its heads in arrival order and then its runs in plan order, so it held a head while it
   waited on an earlier row a completion held. Migration 1340 makes every outbox lock of the claim and of
   both continuations one canonical sequence: the streams driven in `(stream_id, created_at, message_id)`
   order, each stream's first row locked, and the rest of it, sorted the same way, only once the first is
   held. A wait the engine imposes is then on a row that sorts after everything the statement holds, which
   cannot close a cycle; and a stream whose first row another session holds is skipped whole, so no row
   of it is left locked to commit without being leased. Claimers whose windows overlap settle a stream
   first by a transaction-scoped advisory try-lock on it (a token: never waited on, nothing written),
   oldest candidate first over an overfetch of the heads (`OutboxHeadOverfetch`, default 3), so one that
   finds a stream taken moves on to the next instead of coming back short. Map mode takes no token (only
   a partition's owner claims it, and a thousand-head claim would fill the lock table). Two traps met on
   the way: a volatile filter in a subquery is pushed below its `ORDER BY` and evaluated for every row
   unless the subquery has `OFFSET 0`; and PostgreSQL 17 carries a materialized CTE's sort to its readers,
   so a driver's own `ORDER BY` can vanish from the plan while its order holds.
   `OutboxStreamRunDeadlockSqlTests.OnePass` reads the executed plans (auto_explain, nested statements):
   every lock step over `wh_outbox` is fed by a sort on that order, or locks one row by its key inside a
   loop driven in that order; the race itself cannot be forced, so the order is what is asserted.
   What the claim leases of a stream is a prefix of its pending rows, whichever of them were heads
   (1690, #2995), and the drain's fetch returns a stream only up to its first pending row the instance
   does not hold (1691, #3001). A head is a reading that chooses a stream; leased on its own, it went out
   ahead of an earlier row in someone else's hands. Any new way to lease or fetch outbox rows keeps the
   prefix. The inbox and perspective claims keep it too (1711, 1712, #3325): the inbox's lanes choose the
   streams, and the stream is then walked from its first pending row, commands and events apart. A
   stream whose first row cannot be taken must also be left out of the lanes' budgets, or streams that
   wait for a retry fill every batch and starve the ones behind them. Two planner traps came with it: a `LIMIT` the planner cannot read (a subquery) is taken for a
   tenth of the stream, which on a deep backlog priced the claim into JIT compilation (576 ms against 32),
   so the walk carries an outer bound it can read as well; and an `unnest` of an array parameter is taken
   for ten rows on a generic plan, which joined every fetched row to every stream's gate by a loop.
   Two more came with the inbox and perspective claims. Name the rows of a lock step by an index condition,
   `= ANY(ARRAY(SELECT ...))`, and join nothing to it: the ids unnested and joined to the queue were hashed
   against a sequential scan, and a CTE that holds the batch as an array, joined in, is copied beside every
   row `FOR UPDATE` locks (1.4 GB of sort for 5,000 rows). And two CTEs joined to each other before the
   queue has statistics are a nested loop, the batch squared: match them by `GROUP BY` or a hashed `IN`.
4. A lock re-asserts the predicate that chose the row. The rows a CTE read are the snapshot's; a
   lock whose `WHERE` tests only the id also locks a row that has since changed hands, and holds it
   to the end of the transaction without writing it.

5. A statement whose rows of one table are written along several paths takes them in ONE pass. Each
   path in order is not enough: two ascending runs are not one order. The outbox acquisition refreshed
   the ledger rows of streams it owned and then pinned the rest, each run sorted, and two claims that
   each refreshed a stream the other pinned deadlocked (#1238). It shows only when claims see no live
   peer and pin each other's streams, which a fleet whose heartbeats all go stale at once does.
   Migration 200 locks every existing ledger row of the claimed streams in one `stream_id` pass,
   whoever owns it, then refreshes and takes over rows it already holds, and inserts new streams after
   the pass, in the same order, `ON CONFLICT DO NOTHING`. `ConcurrentClaims_WithNoInstanceEverRegistered_NeverDeadlockAsync`
   keeps the four instances unregistered for the whole run; an actor that registers after its first
   stale claim, as `ClaimWorker` does, hides the shape from the second round on.

   The rule is per TRANSACTION, not per statement. The inbox and perspective acquisitions had the same
   two-run shape, with an unsorted refresh, and one `claim_work` ran three acquisitions that each wrote
   their own streams' ledger rows: three passes, each sorted, are still three runs (#1256; 9 deadlocks
   in 44 rounds on an inbox, 88 in 64 with outbox and inbox work on the same streams). Migration 202
   gives every acquisition 200's shape and a `p_ledger_deferred` parameter; `claim_work` defers all
   three, collects the streams they leased, and writes the ledger once through
   `wh_lease_claimed_streams` after its last queue row. That also puts the ledger last in the claim,
   as rule 1's table order asks. `ClaimLedgerLockOrderSqlTests` pins both orders and reproduces both
   deadlocks; `ClaimLedgerWriteCostScenarioTests` measures the inbox and `claim_work` writes.

`OutboxStreamRunDeadlockSqlTests` pins each waiting statement's order the same way: another session
holds the first row in the order, the statement is started, and once `pg_stat_activity` reports it
waiting on a lock the test reads with `SKIP LOCKED` which of the later rows it already holds. In
order, it holds none. Each lock subquery is driven by the keys the statement was given, so its cost
is a sort of the batch, never of the table.

## Finding 8: every claimer guessed its peers, and the guesses overlapped

The rank and count each claim used came from the heartbeat rows it could see. When every heartbeat
went stale at once (a database pause) or a pooler hid the application names, every instance ranked
alone and claimed every partition: wasted acquisitions, and the trigger for #1238 and #1256.
Migration 203 (#1254) elects a partition assigner through the role election. It judges liveness once
for everyone (a direct instance by its alive-lock, a pooled one by its heartbeat, as each registered)
and publishes the assignment, fenced by the role epoch where it is written and where `claim_work`
reads it, and leased by the assigner's own liveness.

**Rule:** a claim never reads more to use the assignment. Claimers cache it and refresh it with one
keyed read after the publish NOTIFY or a stale notice; the claim's fence reads the one-row table
instead of ranking the registrations, not as well as ranking them. A primary-key probe cost one buffer
more than the ranking it replaced; reading the table's one page without its index made the two equal.
`PartitionAssignmentClaimCostScenarioTests` gates it: the assigned claim costs no more than the
self-ranked one, at 20 and at 400 registered instances.

## Finding 9: a drain batch waited on its slowest pair, and a catch-up flooded it with rewinds (#3008)

After a bulk import a consumer's perspective backlog looped: thousands of rows with attempts 5 to 9 and failures 0, each
re-claim reading its streams whole. The batches were slow, not stuck, and four mechanisms compounded:

- **The origin-position fill's catch-up created the work.** Each fill that reorders a stream flags a full-replay rewind
  for every perspective on it; at the catch-up pace a large unpositioned history flagged about 40,000 in a few hours. The
  fill runs on the idle-gated integrity drain, but its rewinds land on the perspective drain, which was not throttled
  against it. **Rule:** a producer of perspective work budgets itself against the backlog it creates
  (`OriginPositionFill:CatchUpMaxPendingRewinds`, one bounded read of `idx_perspective_cursors_rewind_required`).
- **A lap ran its rewinds inline**, so the batch's apply, and every pair's lease and affinity gate, waited for the
  slowest replay. **Rule:** nothing slow runs while a batch holds other pairs; rewinds run after the batch.
- **A pair held its gate and its completions until its batch ended**, and completions were handed over only at the
  consumer's next batch, so finished rows outlived their lease. **Rule:** a pair releases its gate and hands its
  completions over as it ends.
- **A re-take of the instance's own lapsed row charged an attempt**, and a lease-expiry failure named `Guid.Empty`,
  which matched no row. **Rule:** a lapse is the holder's, not the row's (migration 1231); a failure names the rows it
  is about (their work ids).

The `held its affinity gate for N s in phase report` warning named the wrong pair: a pair in `report` had finished and
was waiting on its batch. Read it as "this batch's slowest pair is elsewhere".

## Sequence integrity: the hold adds no read to the drain (#2542)

Migration 558 lets the outbox hold an event until the commit-order stamper has given it a commit
sequence. The hold had to be decided inside `fetch_outbox_batch` and `wh_continue_outbox_streams`,
the two statements the drain runs per offered stream, so it was built to read nothing they did not
already read:

- The test is `sequence_hold_until > NOW() AND es.commit_sequence IS NULL`. The row's own column, and
  the event store row both functions already join by primary key to put the commit sequence on the
  wire. No index was added to the outbox, and no new join or scan.
- The cut is one more window (`bool_or ... ROWS UNBOUNDED PRECEDING`) over the rows the fetch already
  ranks and sorts, partitioned by stream; it costs the batch, never the backlog.
- The stamper's outbox ring probes `idx_outbox_stream_run` once per stamped stream, with the index's
  own key as the `ORDER BY` (the 161 rule), and only rings when the stream has a pending row.
- The held-age reading walks one instance's pending rows through `idx_outbox_held_arrival` and stops
  at 1,000 rows, every 15 seconds.

**What to watch:** held streams stay leased and are re-offered by every claim poll until their stamp
lands, so under a stamp backlog with `UntilStamped` events, each poll re-fetches them and finds
nothing to publish. The cost per poll is still bounded by the re-offer batch, but it is spent on
streams that cannot move. `whizbang.outbox.sequence_hold.oldest_age_seconds` rising is the sign. A
re-offer that skips a stream whose head is held (as 349 does for the inbox) is the next step if it
shows up in a measurement.

## Two consumer-side findings, recorded because the framework cannot detect them

- A consumer-owned trigger cast a document key's text to `timestamptz`, which fails on the canonical
  number: the rewrite's update of that table failed, and every later write would have. The rule and
  the SQL shape for reading either form are in `perspective-stored-forms.md`.
- Azure Query Store in `all` capture mode showed as `LWLock/pg_qs_hash` on eight of nineteen active
  sessions at peak. A server setting, not a framework one; worth `top` or `none` during load testing.
