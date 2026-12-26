# Round 20 e: docs-site and CHANGELOG notes

## Docs site

### fundamentals/messaging/collective-events

**New section, after "Replay compiles each collective once": `## Replays hold one copy of each collective`**

> A rebuild or rewind folds each row's collectives back into it, so it reads them from the event store, and holds what it
> read until the row is written: a rebuild for the rows of one batch, the workers for each rewind they run at once. The
> replays of one process share what they hold. Each collective's payload and hops are held once per model, however many
> replays hold it, and are collected when the last replay lets them go.
>
> **What a replay reads.** The positions of the tenant's collectives and the row's stamps are read first. A collective
> stamped by every handler of the model folds only through a stamp, so its payload is read only when one of the row's
> stamps names it. A collective applied before stamping is read by every replay until the settling pass records its
> decisions. Collective streams archived whole are read by every replay.
>
> **A rebuild reads them once for a batch.** The rows of one rebuild batch (`Whizbang:Perspectives:Rebuild:StreamReadBatchSize`
> streams) fold the collectives the batch's first row read, as they fold their own events from one read. Each row still asks
> the store where the tenant's collectives stand, and a stream listed otherwise than when it was read is read again. A
> rebuild also keeps the compiled spec of every collective its rows fold, so each is compiled once.
>
> **What is not shared.** A payload whose handler sets a value a row could change in place (a list, a class, a record) is
> read for each replay, so no row holds another row's list. Its hops are still shared. The counter below shows it. Carry
> values of immutable types on a collective, or settle the collectives applied before stamping, when a tenant has many.
>
> | Setting (`Whizbang:Collectives:`) | Default | What it bounds |
> |---|---|---|
> | `MaxConcurrentReplayCollectiveReads` | 4 | How many replays of a process read collectives at a time. The rest wait for their turn, holding no read of their own. Zero or less: no bound. |
> | `ReplayCollectiveReadBatchSize` | 1000 | How many collective streams one read takes. At least 1. |
> | `MaxReplayCollectivesKept` | 25000 | How many collectives, and compiled specs, a rebuild keeps while it folds one batch of rows (about 2 KB and 5.5 KB each). Past it, each row reads and compiles the rest. Zero or less keeps none. |
>
> `whizbang.perspective.collective_replay.events{result}` counts the collectives read: `shared` took the payload another
> replay holds, `own` holds one of its own. `own` keeping pace with the replays means the model's collectives set values
> that cannot be shared.

Frontmatter/code references: `src/Whizbang.Data.Postgres/Collective/CollectiveReplayEvents.cs`,
`src/Whizbang.Data.Postgres/Collective/CollectiveReplayApplier.Reads.cs`, `src/Whizbang.Data.Postgres/Collective/CollectiveReplayKept.cs`, tests `CollectiveReplayEventsTests`,
`CollectiveStampedReplayTests`, `CollectiveReplayAgreementTests`.

### fundamentals/perspectives/rebuild, section "Batched writes"

> A rebuild in place writes a batch's rows together. Each folded row holds its stream's events and the collectives folded
> among them until it is written, so once the rows folded so far hold `Whizbang:Perspectives:Rebuild:MaxFoldedEventsHeld`
> events (default 20,000) they are written, and the batch goes on with the rest. Zero or less writes every batch's rows
> together. The rows, cursors and counts are the same either way.

### fundamentals/messaging/collective-events, section "Replay compiles each collective once"

`ReplaySpecCacheCapacity` bounds a rewind's cache. A rebuild raises its own to what its rows fold, up to
`MaxReplayCollectivesKept`; a capacity of zero still keeps none.

### operations/configuration (the `Whizbang:Collectives` table) and the metrics reference

Add the three collective settings, the rebuild setting and the counter above.

## CHANGELOG (`[Unreleased]`, Fixed, Perspectives)

- **Rebuilds and rewinds no longer hold a copy of every collective for every row.** A replay read every collective its
  tenant had applied to the model, payload and hops, and kept them until its row was written, so a rebuild batch or many
  rewinds at once held the same collectives once per row and could exhaust an instance's memory. The replays of a process
  now hold one copy of each collective between them, a replay reads only the collectives it can fold, and at most four
  replays read collectives at a time (`Whizbang:Collectives:MaxConcurrentReplayCollectiveReads`), 1000 streams a read
  (`Whizbang:Collectives:ReplayCollectiveReadBatchSize`). The order and the result of a replay are unchanged.
  The rows of a rebuild batch fold their tenant's collectives from one read and compile each once, up to 25,000
  (`Whizbang:Collectives:MaxReplayCollectivesKept`); past 4,096 collectives every fold used to compile again.
  A rebuild also writes the rows it has folded once they hold 20,000 events
  (`Whizbang:Perspectives:Rebuild:MaxFoldedEventsHeld`) instead of holding a whole batch's.
  `whizbang.perspective.collective_replay.events` counts what is shared.
  **Upgrade:** nothing to change.

## #3030, #3031, #3032

No docs or CHANGELOG change: the behavior shipped with collective stamping. Round 20 adds the repros as locking tests
(`CollectiveReplayAgreementTests`).
