# Issue draft

**Title:** fix(perspectives): a rebuild holds every collective of the tenant once for each row of its batch, and can run an instance out of memory

**Labels:** bug

## Problem

On a deployed store with about 19,700 collectives, each alone on its stream (under 30 MB of stored bodies), an instance with
a 6.5 GB limit threw `OutOfMemoryException` repeatedly while it rebuilt pages of 200 streams of a model with collectives
through the public rebuild API. The streams checked had 29 events of their own. The failures were in
`PerspectiveRunnerBase._foldAsync` -> `CollectiveReplayApplier.InterleaveForReplayAsync` -> `_readEachAsync` ->
`EFCoreEventStore.ReadPolymorphicManyAsync`, in JSON deserialization. A few streams of a page were left not rebuilt, and
ordinary perspective work on the same instance failed too, since it shares the heap. Memory read 3.5 to 4.1 GB.

Every replay of a row reads every collective of its tenant for the model, payload and hops, before it asks which of them can
fold into the row, and shares nothing with any other replay. Three things multiply that:

1. **A rebuild batch holds them once per row.** A rebuild in place writes its rows set-based: it folds up to
   `StreamReadBatchSize` (100) rows, and each prepared row keeps every envelope it folded until the whole batch is written.
   A collective applied before stamping folds into every row, so the batch holds up to 100 copies of each. The rows are
   folded one at a time, so this is copies held, not replays running at once.
2. **Every row reads them again.** A page of 200 rows reads and deserializes the whole set 200 times.
3. **Every fold compiles again past 4,096 collectives.** The compiled-spec cache (#3048) is least recently used out, and
   each row folds the collectives in the same order, so with more of them than its capacity no spec is ever reused.

A collective whose applies are all stamped is dropped after the read, so it costs the read, not the hold. The approved bound
"payloads only of referenced applies" (#3028, bounds table, row 4) was not implemented.

A blue-green rebuild writes each row on its own, so it does not hold a batch's folds.

## Measurements

Real store, deserializer and rebuilder on a development machine; collectives with three hops each (417 B of stored metadata
on average), applied before stamping unless said otherwise.

**A page of 200 rows, 29 events each, 17,500 collectives:**

| | Before | After |
|---|---|---|
| One row's replay: live size of what it returns | 33 MB (1.9 KB an envelope) | 36 MB for the first |
| One row's replay: allocated by its read | 188 MB | 264 MB for the first |
| The page's rebuild: memory | process resident size rose to 4.0 GB through the first batch, then fell to 1.4 GB | peak live heap 140 MB |
| The page's rebuild: time | first batch of 100 rows about 20 minutes, with other tests running beside it; no final time recorded | 33 s for all 200 rows |

The two memory figures are not the same measure: the first is the resident size sampled from outside the process, the second
the live heap after forced collections.

**100 rows, 2 events each, 1,000 collectives, both sides measured the same way (live heap after forced collections):**

| | Before | After |
|---|---|---|
| 100 replays held at once | 133 MB | 36 MB |
| Peak of a rebuild of 100 rows in one batch | 158 MB | 14 MB |
| The same rebuild, stamped collectives that do not reach the rows: peak, allocated, time | 3.9 MB, 1,124 MB, 4.7 s | 1.9 MB, 323 MB, 1.3 s |

The "after" figures of this table were taken before the rows of a batch shared one read; that change is in the first table.

The streams' own events are not the cause: a 1,200-event stream holds 1.7 MB (1.4 KB an event), and each stream's events are
held once.

**A failed write reported 9,961 folded events.** That count is the row's own events and the collectives folded among them,
so it fits: a row of a tenant with about 10,000 collectives that fold into it. That stream's own events were not counted, so
this is consistent, not proven.

**Which limit was hit** was not observed. With a container memory limit and no other setting, .NET caps its heap at 75% of
it, about 4.9 GB of 6.5 GB, so `OutOfMemoryException` with the container well below its own limit is expected behavior.
That most of the deployed store's collectives were applied before stamping is inferred from its having about 9,000 apply
records for about 19,700 collectives.

## Fix

- The replays of a process hold one copy of each collective's payload and hops between them, held weakly, so it is collected
  with the last replay that uses it. A payload whose handler sets a value a row could change in place (a list, a class) stays
  each replay's own, as the compiled specs already keep it (#3055); its hops are shared.
- The rows of one rebuild batch fold the collectives from one read, and a rebuild keeps every compiled spec its rows fold,
  both up to `Whizbang:Collectives:MaxReplayCollectivesKept` (25,000). Each row still asks where the collectives stand, and
  a stream listed otherwise than when it was read is read again.
- A replay reads the positions, the reach and the row's stamps first, and reads a stamped collective only when one of the
  row's stamps names it.
- At most `Whizbang:Collectives:MaxConcurrentReplayCollectiveReads` (4) replays read collectives at a time,
  `ReplayCollectiveReadBatchSize` (1000) streams a read. Rewinds take the same call, so they are bounded and share too.
- A rebuild writes the rows it has folded once they hold `Whizbang:Perspectives:Rebuild:MaxFoldedEventsHeld` (20,000)
  events, then goes on with the batch.
- `whizbang.perspective.collective_replay.events{result=own|shared}` shows how much is shared.

Replay order and results are unchanged.

## What is left

- **Settle the collectives applied before stamping on a store with many.** Until then each is folded into every row, and each
  rewind running at once holds about 0.4 KB for each (about 7.5 MB a rewind at 19,700) beside the shared copies.
- Collectives applied before stamping whose handler sets a list or a class are read for every row and held once per
  concurrent rewind. A rebuild's hold stays bounded.
- A rewind's own compiled-spec cache is still 4,096.
- Every replay still lists the positions of all the tenant's collectives, and reads every collective stream archived whole
  (#3028, bounds table, row 11).
- A rebuild batch still reads its rows' own events together, so 100 very long streams are held at once; lower
  `StreamReadBatchSize` for such a model.
