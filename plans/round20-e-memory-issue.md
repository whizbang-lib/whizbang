# Issue draft

**Title:** fix(perspectives): a rebuild holds every collective of the tenant once for each row of its batch, and can run an instance out of memory

**Labels:** bug

## Problem

On a deployed store with about 19,700 collectives, each alone on its stream (under 30 MB of stored bodies), an instance
with a 6.5 GB limit threw `OutOfMemoryException` twice while replaying one stream of a model with collectives. Both times it
was in `PerspectiveRunnerBase._foldAsync` -> `CollectiveReplayApplier.InterleaveForReplayAsync` -> `_readEachAsync` ->
`EFCoreEventStore.ReadPolymorphicManyAsync`, deserializing envelope metadata. The instance survived and carried on at about
3.8 GB.

Every replay of a row reads every collective of its tenant for the model, payload and hops, before it asks which of them can
fold into the row. Nothing is shared between replays. Two things then multiply it:

1. **A rebuild batch holds them once per row.** A rebuild in place writes its rows set-based: it folds up to
   `StreamReadBatchSize` (100) rows, and each prepared row keeps every envelope it folded until the whole batch is written.
   A collective applied before stamping folds into every row, so the batch holds 100 copies of each.
2. **Concurrent rewinds each hold their own.** Up to the drain width of them can read everything at once.

A collective whose applies are all stamped is dropped after the read, so it costs the read, not the hold. The approved bound
"payloads only of referenced applies" (#3028, bounds table, row 4) was not implemented.

## Measurements

Real store and deserializer, 1,000 collectives with three hops each (417 B of stored metadata on average), rows with two
events of their own. "Held" is the live heap after a forced collection.

| | Before | After |
|---|---|---|
| Live size of one deserialized collective envelope | 1.4 to 1.7 KB | first copy 1.9 KB, each further replay 0.38 KB |
| Allocated to read one collective, for each replay | about 11 KB | about 12 KB unstamped; 3 KB when stamped and not reaching the row |
| 100 replays held at once, unstamped collectives | 133 MB | 36 MB |
| Peak live heap of a rebuild of 100 rows in one batch, unstamped | 158 MB | 14 MB |
| Peak live heap of the same rebuild, stamped collectives | 3.9 MB | 1.9 MB |
| Allocated by that rebuild, stamped | 1,124 MB | 323 MB |
| Time of that rebuild, unstamped / stamped | 5.6 s / 4.7 s | 4.7 s / 1.3 s |

The stream's own events are not the cause. A 1,200-event stream holds 1.7 MB (1.4 KB an event), and each stream's events are
held once.

The growth is linear in collectives times rows held. **Extrapolated, not measured at that size:** 19,700 unstamped
collectives over a 100-row batch come to about 3 GB held, plus about 220 MB allocated for each row's read, which is the size
seen on the deployed store. That most of that store's collectives are unstamped is inferred: it has about 9,000 apply records
for about 19,700 collectives.

## Fix

- The replays of a process hold one copy of each collective's payload and hops between them, held weakly, so it is collected
  with the last replay that uses it. A payload whose handler sets a value a row could change in place (a list, a class) stays
  each replay's own, as the compiled specs already keep it (#3055); its hops are shared.
- A replay reads the positions, the reach and the row's stamps first, and reads a stamped collective only when one of the
  row's stamps names it.
- At most `Whizbang:Collectives:MaxConcurrentReplayCollectiveReads` (4) replays read collectives at a time,
  `ReplayCollectiveReadBatchSize` (1000) streams a read.
- A rebuild writes the rows it has folded once they hold `Whizbang:Perspectives:Rebuild:MaxFoldedEventsHeld` (20,000)
  events, then goes on with the batch.
- `whizbang.perspective.collective_replay.events{result=own|shared}` shows how much is shared.

Replay order and results are unchanged.

## What is left

- **Settle the collectives applied before stamping on a store with many.** Until then each is read and folded for every row:
  about 0.38 KB each for every rewind running at once (about 7.5 MB a rewind at 19,700).
- Unstamped collectives whose handler sets a list or a class are held once per concurrent rewind, about 1.4 KB or more each. A
  rebuild is bounded by its own setting.
- Every replay still lists the positions of all the tenant's collectives, and reads every collective stream archived whole
  (#3028, bounds table, row 11).
- A rebuild batch still reads its rows' own events together, so 100 very long streams are held at once; lower
  `StreamReadBatchSize` for such a model.
