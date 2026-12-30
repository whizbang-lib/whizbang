# The messaging data plane is one implementation on both Postgres drivers

**Read when** touching `claim_work`'s call or the reading of its answer, the Dapper or EF Core work coordinator's
claim, fetch, completion, failure or lease-renewal members, or a hosted test of a Dapper-registered service.

A service registered with the Dapper driver alone is as turnkey as an EF Core one (#3399): its registration calls
`AddWhizbangPostgresNotifications` (the temporal engine among it), and its coordinator's claim returns outbox, inbox
and perspective streams. Before that the Dapper claim threw whenever a claim returned outbox or inbox work, so nothing
sent or received was delivered on a Dapper host, and a schedule never fired there.

## One claim call

`Whizbang.Data.Postgres.ClaimWorkCall.ExecuteAsync` is the claim: the statement, its parameters, the notices it
listens for, and the reading of its rows into a `WorkBatch`. Both coordinators acquire their connection and schema
prefix their own way and call it. Nothing about the claim is written per driver, so a parameter added to `claim_work`
is added once and both drivers send it.

- A claim returns identity only: stream ids, the inbox fold, tenures, and the outstanding counts as a second result
  set when asked. Bodies come from the fetch calls the drain workers make.
- It is the claim loop's hot path: one command, one round trip, no write of its own. Keep it that way.
- The helpers it uses live beside it, not in a driver project: `StreamIdCoalescer`, `ClaimedInboxStreamFolder`,
  `OutboxClaimNotices`, `ClaimedWorkRow`.

Every other member the outbox drain, inbox drain and dispatch, completion flush, failure flush and lease renewal call
was already implemented on the Dapper coordinator. `WorkCoordinatorDriverParityTests` holds that: a default-bodied
interface member is implemented on Dapper or allow-listed with a reason, and the allow-list is stream integrity only.

## What locks it

- `DapperClaimOutboxAndInboxTests`: the Dapper claim's batch (streams, bound and run, notices, fold, outstanding).
- `MessagingDataPlaneScenarios`: seven scenarios through a coordinator as the workers call it. Shared source, linked
  into both test projects. `DapperMessagingDataPlaneTests` runs them on Dapper; `DriverDataPlaneParityTests` runs each
  on both coordinators and compares the transcripts line by line.
- `DapperHostedScheduleOccurrenceTests` and `DapperHostedMessagingDataPlaneTests`: real hosts registered with the
  driver alone.
- `DriverCoordinationParityTests`: the Dapper registration registers every piece of the Postgres notifications.

## Writing a hosted data-plane test

- Wait on the transition's own signal. A test coordinator that derives from `DapperWorkCoordinator` and re-lists
  `IWorkCoordinator` can re-implement one member explicitly (`ReportFailuresAsync`, `CompleteOutboxPublishedAsync`,
  the handler commits) to signal after the driver's call returns; every other member stays the driver's.
  Re-implement the overload the worker calls, not an earlier one: the driver implements every overload itself, so an
  earlier overload's re-implementation is never reached and the test waits on a signal that never comes. The
  completion flush calls the `CompleteOutboxPublishedAsync` overload that carries the occurrence outcomes (#3406).
- A retry's backoff is written by SQL (30 seconds doubling, capped at five minutes). Do not wait it out and do not
  poll: make the row due on the database's clock (`scheduled_for`) after the failure's report has returned, and do it
  again for each failure recorded, because a failed row can be re-drained in process before its failure is flushed.
- Counts of publishes are not deterministic for a failing row, for the same reason. Assert the outcome.

## Facts the hosted tests rest on

- A schedule occurrence is delivered by the outbox drain at `PreOutboxInline`; that is its only delivery. With no
  destination its publish is a no-op that succeeds, so nothing of it reaches the wire or the inbox.
- A framework message (a type in a `Whizbang.Core` namespace) addressed to another service, or a service's own echo,
  is discarded on receipt with no inbox row. To exercise the inbox on one host, publish an unaddressed envelope on the
  shared in-memory wire, as a peer service's broker delivery.
- An at-most-once occurrence that fails is parked (`scheduled_for = 'infinity'`), which makes its row a stable thing
  to assert on.
