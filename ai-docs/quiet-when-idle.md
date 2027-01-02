# Quiet when idle, prompt when not: how work is noticed and how integrity stays bounded

Read this before you change any of these:

- when the claim loop polls: `ClaimWorker`, the drain linger, the doorbell hold-back, the pull sources
- when integrity traffic is sent: `IntegrityCheckpointWorker`, `IntegrityCheckpointReceptor`
- what an audit reads: `IntegrityAuditWorker`, `PerspectiveCoverageWalk`, the "verified through" mark

These three parts look separate. They are one system: integrity traffic is messages, messages ring doorbells, and a
doorbell starts polling. A mistake in one shows up as load in another, which is how the defects below stayed hidden.

Each rule here was decided by the project owner or measured on a running fleet, and each names what breaks without it.
If a change seems to need one of them gone, raise it first. Do not work around it.

## The rules

1. **Never trade delivery latency for CPU.** A message that is saved is noticed within about one second, whatever goes
   wrong with the doorbell. A design that is cheaper but can leave a message waiting for several seconds is rejected,
   even when that is rare.
2. **The drain linger is longer than the doorbell hold-back, on purpose.** They overlap so that no held-back doorbell
   can outlive the polling that covers it. Never shorten the linger, make it conditional, or widen the hold-back past it.
3. **If an idle service polls, ask what woke it.** The linger is not the defect. Find the message that started it, and
   ask whether that message needed to be sent.
4. **Receiving is not changing.** A service announces a change only for events it authored. Anything that reacts to "my
   store moved" must leave out what it was sent, or two services keep each other awake for ever.
5. **Verifying costs what changed, not what exists.** A repeated check starts from what was verified before. Work that
   grows with the history belongs in a spread-out background pass, never in the hourly path.
6. **A mark never passes a problem it has not written down.** A seal, a watermark or a "verified through" position moves
   past a gap only after the gap is recorded somewhere durable that is checked again.
7. **When in doubt, fall on the side that does more.** If a state cannot be read, a lock cannot be taken or an answer is
   lost, ring the doorbell, keep polling, or check again.

## How a saved message is noticed

There are three layers. Each covers the failures of the one above it.

| Layer | When it acts | What it covers |
|---|---|---|
| Doorbell | At once, after the commit | The normal case |
| Drain linger | About every 500 ms for 8 s after work is found | Doorbells held back under a flood (at most 7 s) |
| The one-second claim | Within a second of the last claim, while calm and while re-offering held work | A doorbell that was lost |

```text
message saved -> doorbell -> claim -> linger: claim about every 0.5 s for 8 s
                    |                         |
                  lost?                       v
                    |              calm: claim again within one second
                    +------------------------>|
```

**Why doorbells are held back at all.** Every `NOTIFY` commit takes one database-wide lock. Under a flood the rings
themselves became the bottleneck, so the store rings less and the worker, already awake, polls instead (#665, #2958).

**How a doorbell is lost.** The sender can die between its commit and its ring, since the ring runs after the commit
(migration 146). Or the listening connection can drop, which its 30-second keepalive notices late. The work is committed
in both cases. It is late, not lost.

**Why the claim itself runs every second, and not a cheaper question.** A separate "is anything waiting for me?"
query was built and measured first. It cost the same as a claim that finds nothing (about 1 ms, no writes, no row locks),
it had to copy the claim's rules exactly for ever, and it got one wrong in 1,500 random states. In most of the states where
a claim is expensive it could not decide, so it paid for the claim as well. The claim is the authority: it cannot answer
no while work waits.

**What it costs.** About 1 ms a second for an idle instance. A calm instance beside another instance's import pays about
50 ms a second, which made the database about 15% busier in a four-instance test, with no visible change in throughput.
That is the price of rule 1, and it was accepted. To lower it, make the claim cheaper: do not bring back the idle
backoff. (It was 5 s, then 10 s, for exactly this cost, in a time when a claim was priced by the backlog.)

**Failures have their own backoff** (1, 2, 4, 8, then 10 s), so a failing database is not tried every second. **The stall
warning is measured in time**, not in claims, so a faster cadence did not change what it means.

**A find with no doorbell is not an outage by itself.** Work that came due rings nothing. Three finds without a doorbell
make the bus test its wire at once, and only a failed test reports NOTIFY as down.

**Without ownership by map** the guarantee is weaker: behind another instance's deep backlog of unowned outbox rows, a
claim at the loop's smallest window does not reach this instance's row (#3525). It is the fallback mode, and the limit is
older than this design.

**`EnableSafetyNetPoll = false` gives up the one-second guarantee** while NOTIFY is healthy. **A host that sets
`NotifyHealthyPollingIntervalMilliseconds` itself keeps its value**: a deployment that pinned 5000 stays at five seconds
until the setting is removed.

## When a checkpoint goes out

A checkpoint tells consumers which events an origin wrote, so a lost one is noticed quickly. It goes out when the origin
authored an event that a checkpoint counts, and otherwise as a heartbeat every 15 minutes. Some authored events are not
counted and trigger nothing: at-most-once events, audit records, types outside the origin's owned domains, and the
integrity reports themselves.

**What went wrong (#3497).** A received checkpoint is stored as an event, and "something changed" was read from the
highest position in the whole store. Each checkpoint a service received made it send one:

```text
A sends a checkpoint -> B stores it -> "B's store moved" -> B sends a checkpoint -> A stores it -> ...
```

Services with no events of their own sent one every minute, for ever. Each one rang a doorbell and started 8 seconds of
polling, so the whole fleet looked busy while nothing happened. The heartbeat that was meant to prevent this (#2348) never
took effect, and no test failed, because its test used one service.

**What the loop was hiding.** A consumer confirmed a missing event when the origin's next checkpoint arrived. Once
origins really go quiet, that would take up to 15 minutes instead of one. So a consumer now looks at each of its own open
gaps again one checkpoint interval after the last look, whether or not the origin sends anything. That is about 75 seconds
with the defaults, since the look happens on the 15-second drain pass, and it waits while the service is behind. With no
gap open it reads nothing. Fixing the loop without this would have made gap detection slower.

Both ways of confirming a gap, a received checkpoint and the consumer's own look, run one implementation
(`IntegrityCheckpointReceptor.Confirmation.cs`) and share one budget of repairs. Do not add a second path beside it.

**The lesson:** test anything that sends because of what it received with two services that exchange messages and author
nothing. They must go quiet.

## What an audit reads

| Check | Starts from | Grows with |
|---|---|---|
| Comparison with other services | The seal of each origin | New events |
| This service's own read models (coverage) | The "verified through" mark, and the open list of (stream, perspective) pairs | New events |
| Full coverage pass | Where it stopped, spread over 24 hours | The history, slowly |

**What went wrong (#3496).** The coverage audit read the whole store at every audit and forgot the result, even when it
found nothing. A fully verified service paid the same as one that had never been checked. On a shared server it was the
largest query cost by far.

**Why a full pass still exists.** The mark is only as good as our list of the ways a gap can open. The full pass finds
what that list missed. One day is the agreed period: a gap of a kind we know is found at the next audit, and one of a kind
we do not know within about a day.

**Removing a cursor puts its pair back on the open list by itself.** Triggers on the tables do it, in the same
transaction, so nobody has to remember a call (gravity). Pending work needs nothing: a pair with no cursor stays listed
while its work is pending. `PerspectiveCoverageOpeningsGuardTests` finds every statement that removes a cursor or pending
work and fails on one that is neither handled nor listed with a reason. A new kind of table or a new way to move or rename
events needs its own trigger: read [perspective-coverage-audit.md](perspective-coverage-audit.md) first.

**"Within about a day" has a condition.** The full pass is spread over `CoverageFullPassPeriod` and read inside the
audits' time budget. On a store too large for that it takes longer, and says so (`coverage_full_pass_overdue_hours`).

**The mark depends on the order commit sequences are handed out in.** It reads "everything above the last position", so
a sequence drawn later must be higher, whichever session draws it. The sequence had a cache of 100, which gave each
session a private block: after the stamper role moved, a session could stamp below positions already stamped. It now has
a cache of one (migration 1980). Never give `wh_commit_seq` a cache again, and never read "above a position" from a
sequence that has one. The mark also waits for stamps still in flight, because a stamp commits after it draws its number.

## What an eviction records

A row removed by a retention limit leaves a record of how far it had folded, so the audit does not take the missing row
for a gap. "How far" must be judged in the order the replay really uses (`wh_received_stream_order`, the one definition),
never by version alone: a rebuild leaves the cursor on the last event in replay order, and a live fold on the highest
version. Judged by version, rebuilt rows were evicted with a record set too low, reported as gaps, and rebuilt again at
every lap (#3444, then #3524). A record that was written too low is not raised afterward: nothing says where its cursor
stood, so raising it could hide a real gap. It heals with one more rebuild.

## What was considered and rejected

| Idea | Why not |
|---|---|
| A separate cheap question every second, with a claim only on yes or "don't know" | Same idle cost as a claim, a second copy of the claim's rules to keep right, and one wrong no in 1,500 random states. |
| Spacing out the claims that follow a "don't know" (at once, then after 2, then every 4) | Up to 4 s for inbox commands and interactive rows, the most urgent work, to save about one claim a second. |
| One follow-up check after a find instead of the linger | A store that began earlier can have its doorbell held back and commit after that check. The message then waits for the safety net. |
| Linger only when the store reports a flood | The saving was about 1% of a server, and a doorbell lost in calm traffic would have waited 5 to 10 s. Rejected by the owner: delivery is critical. |
| Rely on the 5 to 10 s safety net when calm | The same wait, for the same reason. |
| A shorter linger | It must outlast the hold-back. See rule 2. |
| Extra checkpoints from the origin after its last event | More traffic, and it does not help a consumer that is still behind. The consumer checking its own gaps needs no message. |
| Auditing less often to save CPU | It hides the cost and finds gaps later. Make the audit follow the change instead. |
| Trusting the mark with no full pass | It assumes we know every way a gap can open. |

## How to investigate load like this

- **Measure for long enough.** Audits run in bursts about once an hour. Here a 75-second sample missed the largest cost
  and a 10-minute one showed it at once. Measure at least one whole audit cycle before you say what uses the CPU.
- **Snapshot and diff** `pg_stat_statements`, and add session samples. See
  [load-under-bulk-import.md](load-under-bulk-import.md).
- **Count messages by who authored them.** A service that stores only integrity traffic and still moves its position is
  feeding a loop.
- **Watch one idle service second by second** (claims, doorbells, rows stored). What starts the polling shows up at once.
- **Check the consumer's settings against the defaults.** Here the audit ran 24 times as often as the default.

## Settings

| Setting | Default | Constraint |
|---|---|---|
| `Whizbang:Workers:Claim:NotifyDrainLingerSeconds` | 8 | Must stay above `notify_debounce_seconds` |
| `Whizbang:Workers:Claim:NotifyHealthyPollingIntervalMilliseconds` | 1000 | The longest an instance goes without claiming; at least 250 |
| `Whizbang:Workers:Claim:RepeatStallWarningSeconds` | 75 | How long the same work is re-offered before the stall warning |
| `notify_debounce_seconds` (`wh_settings`) | 7 | Must stay below the linger |
| `Whizbang:StreamIntegrity:CheckpointIntervalSeconds` | 60 | Also how long a consumer waits between two looks at an open gap |
| `Whizbang:StreamIntegrity:CheckpointHeartbeatMinutes` | 15 | How long an idle origin stays silent |
| `Whizbang:StreamIntegrity:AuditIntervalMinutes` | 1440 | |
| `Whizbang:StreamIntegrity:CoverageFullPassPeriod` | 24 hours | The backstop for gaps of a kind nobody listed |

## Related

- Docs site: `fundamentals/work-coordinator/claim-loop`, `fundamentals/work-coordinator/notifications-and-pgbouncer`,
  `fundamentals/workers/idle-footprint`, `resilience/stream-integrity`
- [load-under-bulk-import.md](load-under-bulk-import.md): what a flood costs, the other end of the same design
- [integrity-convergence-harness.md](integrity-convergence-harness.md): how an integrity change is proven
- [perspective-coverage-audit.md](perspective-coverage-audit.md): the mark, the open list and the full pass in detail
- Issues: #665, #2348, #2958, #3294, #3382, #3444, #3495, #3496, #3497, #3524, #3525
