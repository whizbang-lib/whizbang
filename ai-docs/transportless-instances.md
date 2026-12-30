# An instance with no transport

**Read when** touching the outbox drain's no-transport path, `ClaimWorkRequest.HasTransport`, `p_has_transport`
in `claim_orphaned_outbox` / `claim_work` / `fetch_outbox_batch_in_stream_order` /
`wh_continue_outbox_streams_in_emission_order`, or anything that decides what a host does with an outbox row it
cannot send (#3398, #3408, #3426).

## The one rule

A host with no transport package gets `NullMessagePublishStrategy` (`IsConfigured` false). For that host a row is
decided by **one fact, its destination**:

| Row | What the host does |
| --- | --- |
| No destination, a schedule occurrence | Delivered by the outbox drain to the service's receptors (its only delivery). |
| No destination, anything else (an event stored for the event store only, a locally routed message) | Completed with nothing sent and no receptor run, exactly as `TransportPublishStrategy` completes it. |
| Has a destination | Never leased, never charged an attempt, never sent, never completed. It holds back nothing behind it on its stream. |

`NULL` and `''` are both "no destination" everywhere: `string.IsNullOrEmpty` in C#, `destination IS NULL OR
destination = ''` in SQL.

## What a host WITH a transport does with a destinationless row that is not an occurrence

Established from the code before the no-transport host was made to match it. In `OutboxDrainWorker`:

1. The attempt ladder runs first (a control-plane row past its attempts is dropped and completed; any other is
   dead-lettered when a dead-letter store is configured).
2. `_gateOccurrenceAsync` proceeds without reading the metadata (not an occurrence).
3. `OutboxLifecycleReach.Reaches` is false, so no security context is established, no `IReceptorInvoker` is
   resolved, and **neither the PreOutbox nor the PostOutbox stage pair fires**. The row's receptors ran when it
   was dispatched.
4. The publish strategy is handed the row and answers success with nothing sent (`LogSkippingEventStoreOnly`).
5. `OnOutboxMessagePublished` fires with the row's (empty) destination, the completion is enqueued, and the
   stream's cursor moves past the row.

The no-transport host takes the same path; only step 4 differs (`_sendAsync` answers for the absent strategy,
which is never asked, not even whether it is ready). The parity is locked by a test that runs the same rows
through both hosts.

## Where the fact travels

- **Drain**: `_leftForATransport(row)` is `_noTransport && row has a destination`. It is a safety net now: the
  PostgreSQL claim does not lease such a row, so one reaches the drain only when the instance leased it before
  losing its transport, or through a store that ignores the fact.
- **Claim**: `ClaimWorker` takes the host's `IMessagePublishStrategy` and sets `ClaimWorkRequest.HasTransport`;
  `ClaimWorkCall` binds it as `p_has_transport`, the claim's last parameter. No write, statement or round trip is
  added. Under `claim_work`'s `force_custom_plan` a `TRUE` is a constant and every test of it is planned away.
- **Fetch and continuation**: `IWorkCoordinator` has an overload of each that carries the fact, defaulting to the
  call without it. They need it because the fetch's prefix gate stops at the first pending row the instance does
  not hold, and a row the claim deliberately left would otherwise hold back everything behind it for ever. The
  fetch keeps the session's plan mode, so its gate is written in two `CASE` arms: a caller with a transport runs
  the arm that reads the index's own columns, as before.

## What it does not solve (open)

Who may claim a stream is unchanged: a partition belongs to one instance (map mode), or a share of the
partitions and the streams it has pinned (legacy mode). A row that needs a transport on a partition or stream
owned by an instance with none waits, unleased and uncharged, until an instance with a transport owns it. And an
instance with no transport delivers its rows of a stream past the rows of that stream another instance will send,
so order across the two kinds is not kept in a mixed fleet.

An instance with no transport prices its poll by the rows that need a transport standing ahead of what it can
take: each window range and walk reads their destination and passes over them. A partial index over the
deliverable rows would bound that, at the price of an index write for every destinationless row on every host.
