# Round 20 b: docs and CHANGELOG notes (#3321)

## Docs site

### `resilience/integrity-exclusions`

**Front matter**, add to `codeReferences`:
`src/Whizbang.Data.Postgres/Migrations/1670_AnExcludedEventTheOriginStillCountsIsMarkedInItsEpoch.sql`,
`src/Whizbang.Data.Postgres/Migrations/1671_TheExcludedEventsAnEpochStillCountsAreFoundByDigest.sql`; to `testReferences`:
`tests/Whizbang.Data.EFCore.Postgres.Tests/VerifiedPlacementSqlTests.Excluded.cs`,
`tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/ConvergenceHeldSealTests.ExcludedEvents.cs`.

**Section `#where-the-origin-holds-it`**: "one of three states" becomes "one of four states". Replace the `unknown` row and add
one after it:

| State | Meaning | What the comparison does |
| --- | --- | --- |
| unknown (2) | The origin answered that it does not know the event, and nothing shows that it counts it. | Nothing is removed. |
| counted (3) | The origin answered unknown, but a digest proved that its sealed epoch still counts the event. The mark records the epoch, never a position. | Removes the event from every type window that holds the epoch whole, and from the whole history. |

**New section after it, `### An excluded event the origin still counts {#an-excluded-event-the-origin-still-counts}`**:

> An origin answers unknown for two different kinds of event: one it never counted, and one it purged before it kept
> per-event positions. A purge never changes a sealed epoch's digest, so the origin still counts the second kind. Excluding
> it takes it out of this side's fold only, which on its own would leave the epoch short by it.
>
> The two cannot be told apart by the answer, but the origin's digest tells them apart. When the audit compares a sealed
> epoch and finds a bucket short, the
> [held-subset search](/v1.0.0/resilience/stream-integrity#a-held-subset-is-found-by-its-digest-past-the-caps) looks for the
> missing events among those held without a position first, then with the bucket's unknown marks beside them. The marks whose
> count and 128-bit digest are exactly the epoch's difference are proven counted there: they become state 3, the audit log
> gets a `counted` entry, and the epoch matches in the same comparison. The events stay excluded. A mark no digest names
> stays unknown, and nothing is removed for it.
>
> This also corrects marks made before this release. No ids are needed and nothing has to be run: the audit finds them at the
> epoch the seal stands at.
>
> An event already placed by verification when it is excluded is marked counted at once, in the epoch of its placement.
>
> **Bounds.** One or two missing events are found among any number of marks. Three or four read pairs, at most
> `OriginPositionFill:HeldSubsetMaxPairs`; past it, as many marks as the bound allows are searched, those nearest the epoch in
> time. If they hold no match, the seal's stop says so (`excluded_events`) and the `held_subset_search_over_bound` health
> fact counts the epoch: raise the setting. More than four missing events are found only when they are all of the bucket's
> candidates, all but four of them, or one stream's.

**Section `#marking-and-unmarking`**, replace "Unmarking is the exact inverse." with:

> Unmarking is the exact inverse. An event whose mark was counted (state 3) is placed by verification in the epoch the mark
> records, at once, so the epoch stays matched. Any other unpositioned event is held again and resolved from scratch: it is
> asked of its origin again within a lap of the position walk (`OriginPositionFill:LapPause`, 30 minutes), and it becomes a
> candidate for placement only after `UnknownAnswersBeforeResolution` (3) unknown answers, `UnknownRecheckAfter` (one day)
> apart. The next audit (`AuditIntervalMinutes`, one day) then places it. With the defaults that is two to three days, and
> the seal stays below the event until then.

**Section `#the-summary`**: "how many the origin does not know" becomes "how many the origin does not know, how many it still
counts though it cannot name them (`CountedWithoutPosition`)".

**Section `#the-audit-log`**: add "A search that proves excluded events counted at their origin writes a `counted` entry, asked by
`held-subset-search`."

**Section `#metrics`** (`exclusion_marks` gauge, state `held`): "includes the marks counted in a proven epoch".

**Section `#cost`**: add "A comparison of one sealed epoch probes one index per short bucket for an unknown mark. Only a bucket
that has one is searched again."

### `resilience/stream-integrity`

**`#integrity-health-report`**, the table of stop reasons, add:

| `excluded_events` | The sealed epoch the seal stands at is short, and events an operator excluded as unknown to the origin are among what it lacks: digests proved some counted there (now taken out of the origin's answer) while something else keeps the epoch unmatched, or the search over them stopped at `HeldSubsetMaxPairs`. See [an excluded event the origin still counts](integrity-exclusions#an-excluded-event-the-origin-still-counts). |

**`#a-held-subset-is-found-by-its-digest-past-the-caps`**, add: "A bucket still short after its held and carried events is
searched once more with the events an operator excluded that the origin answered unknown
([why](integrity-exclusions#an-excluded-event-the-origin-still-counts))."

## CHANGELOG (Fixed)

- **Excluding an event its origin still counts no longer stops the seal (#3321).** An origin answers unknown for an event it
  purged before it kept per-event positions, though its sealed epoch still counts it. Excluding such an event left the epoch
  short on the consumer for good. The audit now finds, by digest, which excluded events a short epoch still counts at the
  origin, records the epoch on their marks and compares the origin's answer without them. Existing marks are corrected the
  same way with no operator step, and an event the origin never counted is excluded as before. The exclusion summary counts
  the two kinds apart (`CountedWithoutPosition`), and a seal that still stops at such an epoch says so (`excluded_events`).
