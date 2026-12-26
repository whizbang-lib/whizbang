# Round 20 d: docs and CHANGELOG notes (#2995, #3001)

## Docs site

### `fundamentals/work-coordinator/claim-loop`

**Front matter**, add to `codeReferences`:
`src/Whizbang.Data.Postgres/Migrations/1690_AClaimLeasesAStreamOnlyFromItsFirstRow.sql`; to `testReferences`:
`tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxStreamPrefixClaimSqlTests.cs`.

**New section after the outbox acquisition, `## A stream moves from its first row {#a-stream-moves-from-its-first-row}`**:

> A claim reads the oldest claimable outbox rows to choose which streams move. What it then leases of each stream is a
> prefix: the stream's pending rows in emission order, starting at the first one this instance does not already have in
> flight and ending at the first one it cannot take. A row is never leased because it is old; it is leased because
> everything before it in its stream is published, in flight here, or leased by the same claim.
>
> So a stream waits while its first pending row is in someone else's hands: locked by another session, still leased by
> another instance, or waiting for its retry after a failure. A row merely scheduled for later is not part of its stream's
> order until it comes due, and holds nothing back. Rows with no stream are independent, and each is claimed on its own.
>
> An instance that stops beating keeps its leases until they lapse or are released. Until then the streams whose first
> pending row it holds wait, and the claim passes over them to the next streams that can move.
>
> The reason is order across instances: if one instance could lease a stream's third row while another still held the
> second, the two would publish them in whichever order they got there.

### `fundamentals/work-coordinator/per-stream-drain`

**Front matter**, add to `codeReferences`:
`src/Whizbang.Data.Postgres/Migrations/1691_TheDrainPublishesAStreamOnlyAsAPrefix.sql`; to `testReferences`:
`tests/Whizbang.Data.EFCore.Postgres.Tests/OutboxDrainPrefixSqlTests.cs`.

**New section `## A stream is published only as a prefix {#a-stream-is-published-only-as-a-prefix}`**:

> The drain's fetch returns a stream's leased rows only up to the stream's first pending row this instance does not hold
> under a live lease. A claim can lease rows behind ones the instance is still publishing. If one of those fails, it is
> released for its retry while the rows behind it stay leased; the fetch then returns nothing of the stream until the
> failed row is back in this instance's hands. The rows held back stay leased, and go out after the retry, in order.
>
> The continuation follows the same rule.
>
> A row that will never be retried holds back nothing: an at-most-once occurrence whose publish failed is parked for good,
> and the claim, the fetch and the continuation all move past it. A row that keeps failing does hold its stream, until it
> is published or its attempts run out and it is dead-lettered (`MaxOutboxAttempts`, by default 10, with waits that grow
> to five minutes). A message sent to a topic that does not exist is the usual cause, so its stream stops visibly rather
> than going out with a hole in it.

### `fundamentals/work-coordinator/configuration-reference`

`OutboxRunLength`: add "At any value a claim leases only a prefix of a stream. With 1, a stream moves by as many rows as it
has among the claim's oldest rows, and usually by one."

## CHANGELOG

Under **Fixed**:

> - **A claim no longer leases a stream's later outbox row while an earlier one is in another session's or another
>   instance's hands** (#2995). What a claim leases of a stream is a prefix of its pending rows. Before, a row among the
>   oldest claimable ones was leased whatever stood before it, so two instances could publish a stream out of order.
>   Streams waiting on a row a vanished instance still leases no longer take the place of streams that can move. Migration
>   1690. On a deep backlog of few streams a claim is also several times faster, because it is no longer JIT-compiled.
> - **After a publish failure, the drain no longer publishes a stream's later rows ahead of the failed row's retry**
>   (#3001). The fetch returns a stream only up to its first pending row the instance does not hold. Migration 1691.
> - **A failed at-most-once occurrence no longer holds its stream forever.** It is parked and never retried, but the rows
>   behind it on its stream waited for the retry. The claim, the fetch and the continuation now move past it. Migrations
>   1690, 1691 and 1692.
