# Saga closing the books: finality, cancel, refusing a re-drive, and reclaiming progress (#2088, #1615, #1616)

Status: design, not started (2026-11-30). Release: 1.0 recommended (see open question 3). Tracking: #2088, #1615 and
#1616 (each `question`, `accepted`); each slice below becomes its own issue when the design is accepted.

## Decision this plan carries out

The owner decided all three issues on 2026-11-21 (ET), as one design:

- **#2088:** "treat it as bookkeeping. Flags or conditions mark a stream complete, and completed sagas clean up their
  progress events."
- **#1615:** "Cancel becomes a first-class saga operation."
- **#1616:** "part of one saga 'closing the books' design ... covering finality, refusing a re-drive, cancel and
  cleanup."

Everything below the issues left open (how the run is marked complete, what cancel returns, what refusing looks like,
how cleanup stays safe for recovery) is decided here with its reason, except the three questions at the end.

## The problem in plain terms

A saga run writes two kinds of events. **Lifecycle facts** say what the run was and how it ended: initiated with these
items, completed, committed or rolled back. **Progress events** say how each item moved: item started, item completed,
item failed. Progress events exist so the run can count its way to the end and so recovery can repair a count that a
lost update got wrong. Once the run has ended, nobody reads them again.

Nothing ever removes them. A single service store held **roughly half a million saga item events** in October 2026
(#2088 cites the figure), every one of them kept forever at the full cost of an event row, a body, index entries and vacuum work.

Three gaps sit next to that one:

1. **A run has no "closed" state.** The run's status on its projection says how it ended, but nothing durable says
   "this run's books are final: accept nothing more, and its progress may go." The claims that make completion and the
   outcome exactly-once are pruned: the completion claim after `SagaOptions.ClaimRetention` (7 days), and the outcome
   claim, which no retained prefix covers, by the general claim prune about a day after it is taken
   (`SagaClaimPruneStep.OwnedClaimPrefixes` lists `saga-completed:`, `saga-continuation:`, `saga-watchdog-sweep:` and
   `saga-abandoned:`, not `saga-outcome:`). #1616 calls the outcome claim permanent; today it is not.
2. **Cancel is not an operation (#1615).** `RollbackSagaAsync` signals a rollback under the outcome claim, but it
   stops no dispatch and records no status. The run stays `Running`, a completion already in flight still publishes
   `CompletedEvent` (it uses a different claim), and items keep starting after the compensators have run.
3. **A rolled-back run can be revived (#1616).** `ReDriveAbandonedSagaAsync` re-arms a run whose abandonment already
   signaled a rollback. If it then completes, no commit is published (the outcome claim is taken), but the run reads as
   completed after its effects were compensated. Within a day the outcome claim is pruned and the same re-drive would
   publish a commit for staging the rollback already discarded.

And the cleanup itself is not safe today. Recovery reads progress events back: the watchdog and the consumer's terminal
reader (an `ISagaItemTerminalReader` adapter over the event store; W! ships the interface, the consumer ships the
adapter) check an item's stream for its terminal event to repair a projection row a cross-pod lost update left at
`Running`. Remove that event and recovery reports "not terminal" forever.

## Two topologies

Where a run's progress events live depends on how the saga was written, and the cleanup has to handle both:

| Topology | Who writes it | Where item events go | Today |
|---|---|---|---|
| **A. Per-item streams** | A hand-written saga service whose item events carry a stream id from `SagaItemStreams.Of(sagaId, item)` / `ISagaItemStreamIdDeriver` | One stream per item; the saga stream holds lifecycle facts | Where most saga item events live in practice |
| **B. One saga stream** | A `[Saga]` declaration (generated events implement `ISagaStreamEvent`, keyed by `SagaId`, since e91a72d3b) | The saga's own stream, beside its lifecycle facts | Every generated saga |

(The published `whizbang-sagas` page still describes per-item streams for generated sagas; S7 corrects it.)

## The lifecycle of a run

```mermaid
stateDiagram-v2
    [*] --> Pending: InitiateSagaAsync
    Pending --> Running: first item started
    Running --> Completed: every item terminal, none failed
    Running --> CompletedWithFailures: every item terminal, some failed
    Running --> Failed: fail fast
    Pending --> Canceled: CancelSagaAsync
    Running --> Canceled: CancelSagaAsync
    Running --> Abandoned: watchdog stall limit
    Abandoned --> Running: ReDriveAbandonedSagaAsync (only while not final)
    Completed --> Closed
    CompletedWithFailures --> Closed
    Failed --> Closed
    Canceled --> Closed: in-flight items quiet
    Abandoned --> Closed: saga signals outcome (rollback), or Q1
    Closed --> Reclaimed: grace elapsed
    Reclaimed --> [*]
```

Words used precisely from here on:

- **Final.** The run's ending is decided, by exactly one of: completion (every item terminal), fail fast, cancel, or the
  watchdog's abandonment of a saga that signals its outcome. Decided once, under one claim (decision 3). From this
  moment the run refuses new work (decision 5).
- **Rolled back.** An outcome, not a status. `SagaOutcomePolicy` maps `Failed`, `Abandoned` and the new `Canceled` to
  rollback, and `CompletedWithFailures` to whatever the saga declared. A run is rolled back when the
  `SagaRolledBackEvent` is published under its outcome claim.
- **Closed (the books are closed).** Final, every follow-up done (continuations requested, outcome signaled, in-flight
  items quiet), and the closing event published. The closing event is the run's record of what happened; nothing about
  the run changes after it.
- **Reclaimed.** A closed run whose grace has passed and whose progress has been removed (decision 7). The closing event
  and the run's projection row remain.

`Abandoned` stays a parked, re-drivable state for a saga that does not signal its outcome: abandoning decided only
that the watchdog stops waiting, not how the run ends. For a saga that signals its outcome, abandonment rolls the run
back, which makes it final. Whether a parked abandoned run should ever close on its own is open question 1.

## Decisions

Each decision names its lock: a test that fails if the choice flips, linked both ways with an anchor on the new docs
page `fundamentals/sagas/closing-the-books` (design-choices section), per the rule that every design choice is
documented with its reason and test-locked. Test projects are under `tests/`.

### 1. Progress events stay Sourced while the run is open; they are not ephemeral

**Reason.** Recovery needs them exactly while the run is open: the reconciler reads an item's terminal event because
the projection row lost an update, and consumption-gated reaping (the ephemeral default, `Destruction.WhenConsumed`)
would delete that event as soon as the projection consumed it, which is the moment the lost update happened. Ephemeral
also breaks the stream rules: an item stream holds `ItemFailedEvent`, which carries error context and must stay
Sourced, so ephemeral `Started`/`Completed` beside it is refused at write time (WHIZ133, `MixedStreamEventException`);
in topology B the saga stream holds Sourced lifecycle facts, the same refusal. A projection applying both modes is
WHIZ130, and ephemeral is viral: a consumer perspective fed by ephemeral item events becomes authoritative state that a
rebuild can never reproduce (WHIZ131).

**Rejected.** #2088 option 1 as literally stated (ephemeral progress, recovery reads a marker): its marker half is kept
(decision 2), its ephemeral half fails on all four rules above. Option 3 (leave as is): the volume.

**Lock.** `Generator_ItemEvents_AreNotEphemeralAsync` (Whizbang.Sagas.Tests, `Generators/`): the generated
`ItemStartedEvent`, `ItemCompletedEvent` and `ItemFailedEvent` carry no `[Ephemeral]` and do not implement
`IEphemeralEvent`, checked on the generated source.

### 2. A closed run has a durable marker, and every recovery path reads it before anything else

**The marker.** A retained claim `saga-closed:{sagaName}:{sagaId}` whose holder is the run's closing event
(`SagaClosedEvent`, decision 8), published together through the existing `PublishOnceAsync` (claim taken if and only if
the emission committed). `saga-closed:` joins `SagaClaimPruneStep`'s never-pruned prefixes beside `saga-abandoned:`:
one small row per run, against hundreds of progress events per run. The run's projection mirrors it in a new
`BaseSagaModel.ClosedAt` (through `SagaApplyHelper.TrackClosed`), which recovery reads first because it already loads
the projection; the claim is the authority when the projection has not caught up or no loader is wired.

**Who reads it.** `_tryRecoverAsync` checks closure after its in-memory fast path and before `LoadProjectionAsync`'s
counts and the reconciler, returning `AlreadyComplete`; the tick then ends its chain. The stranded-saga sweep adds the
closed keys to the `FindClaimedAsync` call it already makes for abandonment claims (one read, two key sets). The
in-memory tracker records closure so the per-item recovery receptors short-circuit on this instance. So the reconciler
and the terminal reader run only for an open run, whose progress is never reclaimed: reaping is safe by ordering, and
the consumer's terminal reader keeps reading the Completed event with no change.

**Rejected.** A new framework table (`wh_saga_runs`): a cleaner query surface, but a migration on both engines and a
driver dependency on saga types (no driver references `Whizbang.Sagas` today) for what one retained claim row answers.
The consumer projection alone: optional, consumer-written and eventually consistent, so it cannot be the authority.
`[TerminalEvent]` sealing of the saga stream: see decision 9.

**Locks.** `ClosedRun_ItemProgressReclaimed_TickEndsTheChainWithoutReadingAnItemStreamAsync`
(Whizbang.Sagas.Tests, `Services/TryRecoverViaWatchdogTickAsyncTests.cs`; the fake terminal reader throws if called).
`Sweep_ClosedRun_IsNotArmedAndIsReadInTheSameClaimCallAsAbandonmentAsync` (`Services/StrandedSagaSweepTests.cs`).
`ClosedClaims_AreNeverPrunedAsync` (`Services/SagaClaimPruneStepTests.cs`).

### 3. One claim decides how a run ends, and cancel competes for it with completion

**The claim.** The existing completion claim, `saga-completed:{sagaName}:{sagaId}`, becomes the run's **finality
claim**. Completion takes it by publishing `CompletedEvent` (as today); cancel takes it by publishing the new
`SagaCanceledEvent`; fail fast takes it with `CompletedEvent(Failed)` (as today); the abandonment of a saga that signals
its outcome takes it with `TryClaim` and the abandonment event's id (no new event). The winner does its decision's
follow-up; a loser does nothing for the run. `CompleteSagaAsync` moves its continuation requests and outcome signal
behind a won (or already-held-by-completion) finality claim, so a canceled run never requests a continuation or
publishes a commit.

**Why the existing key.** During a rolling deploy an instance on the previous release still completes runs under
`saga-completed:`; a new key would let it and a new instance both publish `CompletedEvent` for one run. Keeping the key
makes an older instance lose to a cancel exactly as a newer one does.

**Repairing a crashed winner.** A winner that dies between the finality claim and the closing event leaves a final,
unclosed run. The next watchdog tick (the chain is still armed) reads the finality claim's holder
(`claimed_by_event_id`, stored since migration 060 and never read until now) through a new
`IClaimedEmissionStore.GetClaimedByAsync(key)` and the holder event's type, then runs that decision's follow-up
idempotently. A store that cannot read holders returns `null` and the tick logs and leaves the run for an operator,
rather than guess between commit and rollback.

**Rejected.** A separate "canceling" claim checked by completion: check-then-claim across two keys lets completion and
cancel both win (completion checks, cancel claims, cancel checks, completion claims). Two claims in one transaction:
needs a new all-or-nothing claim primitive and migration, where one shared key already gives the atomic decision.

**Locks.** `CancelAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync` (Whizbang.Sagas.Tests,
`SagaCancelTests.cs`, both orders forced by holding each path at a named point, no delays).
`OlderReleaseCompleter_LosesToACancelOnTheSameKeyAsync` (same file).
`FinalUnclosedRun_TickReadsTheHolderAndFinishesThatDecisionAsync` (`Services/TryRecoverViaWatchdogTickAsyncTests.cs`).

### 4. Cancel rolls the run back at once and closes it when in-flight items go quiet

Detailed in "Cancel as a first-class operation" below. The decision: the rollback is decided and signaled immediately
(the caller learns synchronously that the run will not commit), new work is refused from that moment (decision 5), and
the closing event follows once no item has moved for a quiet period.

**Rejected.** Signal the rollback only after in-flight items finish: compensation would see the final set, but the
decision and the signal would need two claims with a window between them (the race in decision 3), and the caller
could not learn the decision synchronously. The refusal in decision 5 removes most of what a delayed signal would buy:
an in-flight item's terminal update is refused, which drops its queued work.

**Lock.** `Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync` (Whizbang.Sagas.Tests,
`SagaCancelTests.cs`, driven by a fake `TimeProvider` and the tick signal).

### 5. A final or closed run refuses new work with `SagaRunClosedException`, a `CommandRefusedException`

**What refuses.** `InitiateSagaAsync` for an id that is final or closed, `UpdateItemAsync`, `FailItemAsync`,
`ResetItemAsync`, `ItemsDispatchedAsync`, `ReDriveAbandonedSagaAsync` and `CancelSagaAsync`'s command form (see cancel)
throw `SagaRunClosedException`. It derives from `CommandRefusedException` (#2653) with code `saga-run-closed` and
carries `SagaName`, `SagaId` and `IsClosed` (false while final but not yet closed).

**Why a refusal.** Every one of these calls is normally made inside a receptor: an item handler starting or finishing
an item, an operator command asking for a re-drive. A refusal is a business outcome there: the command completes with
no retry and no dead letter, anything the receptor queued before refusing is dropped, and the sender gets
`CommandRefused` with the code to branch on. That is exactly right for an item that starts after a cancel (it does no
work, nobody retries it) and for an item that finishes after one (its queued effects never land after the
compensators ran). A local caller gets the exception. A plain `InvalidOperationException` would retry and dead-letter
every late item.

**The gate read.** One batched primary-key read of the finality and closed keys on the claims table per call. A final
or closed answer is cached in process for good (a bounded LRU; finality never reverts). An open answer is cached for
`SagaOptions.RunStateCacheTtl` (default 2 seconds), so a run of 10,000 items processed at 1,000 items a second costs
each instance about one read every 2 seconds per run, not one per item. No write is added.

**Rejected.** Refusal by return value: callers in receptors would have to remember to check it (gravity). Sealing the
saga stream so the store refuses writes: decision 9.

**Locks.** `ItemStart_AfterCancel_IsRefusedWithoutRetryOrDeadLetterAsync` and
`ItemCompleted_AfterCancel_DropsTheItemsQueuedWorkAsync` (Whizbang.Sagas.Component.Tests, `SagaRefusalTests.cs`,
through a real dispatcher and inbox). `SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync`
(Whizbang.Sagas.Tests). `GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync` (Whizbang.Sagas.Tests).

### 6. Re-driving a rolled-back or closed run is refused; starting over is a new run

#1616 option 1. A run that is final can only be closed; one that is closed can only be reclaimed. Detailed in
"Re-drive" below.

**Rejected.** Option 2 (release the outcome claim on re-drive): the compensators already discarded the staging a later
commit would apply. Option 3 (document it): the run reads as completed after its effects were undone, and, with the
outcome claim pruned after a day, it would publish a commit.

**Locks.** `ReDrive_AbandonedRunOfASagaThatSignalsOutcome_IsRefusedAsync` and
`ReDrive_ParkedAbandonedRunOfASagaThatDoesNotSignal_IsStillAllowedAsync` (Whizbang.Sagas.Tests,
`Services/StrandedSagaSweepTests.cs`). `StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync` and
`StartOver_OpenRun_IsRefusedAsync` (Whizbang.Sagas.Tests, `SagaStartOverTests.cs`).

### 7. A closed run's progress is reclaimed after a grace, through the stream end-of-life primitives

Detailed in "Cleanup" below. Topology A: the item streams are purged whole. Both topologies: the saga stream's prefix
before the closing event is truncated, so the closing event is what remains. Default disposition `Delete`, per saga
overridable to `Archive` or `Keep`; grace `SagaOptions.ClosedRunReclaimGrace`, default 7 days.

**Rejected.** #2088 option 2 unchanged (stream end-of-life policies by idle time): an idle-TTL policy cannot tell a
closed run from a parked one, and acts on time rather than on the run's own end. It stays the recipe for runs that
finished before this release (see migration).

**Locks.** `Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync` and
`Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync` (new Whizbang.Sagas.Integration.Tests, both
engines). `Reclaim_BeforeTheGrace_DoesNothingAsync` (Whizbang.Sagas.Tests).

### 8. The closing event is the run's books

`SagaClosedEvent` (framework type in `Whizbang.Sagas`, `[PinnedId]`, on the saga stream) carries everything of record:
final status, outcome (or none for a saga that does not signal), reason, initiated and closed times, total, completed,
failed and not-started counts, and the failed items' identifiers and messages up to
`SagaOptions.ClosingSummaryFailureLimit` (default 1,000) with a count of any left out. Error details (stack traces) are
not carried; a saga that needs them sets its disposition to `Archive`.

**Reason.** Reclaim truncates the saga stream up to the closing event (decision 7), so a rebuild of the run's projection
sees only this event; it must reconstruct a closed row on its own. A cap keeps one event's body bounded for a run with
mass failures.

**Lock.** `ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync` (Whizbang.Sagas.Tests,
`SagaApplyHelperTests.cs`), and `ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync`.

### 9. Closing does not seal the saga stream

**Reason.** Writes legitimately reach the saga stream after a run is final: an already-scheduled watchdog tick, hook
bookend events (`TryRunHookAsync`), an in-flight item of a generated saga finishing after a cancel. Sealing would turn
each into a `StreamSealed` dead letter held for review, and in topology A it would not reach the item streams at all.
The refusal in decision 5 covers the calls that matter, at the service, where it can be a clean business refusal.

**Lock.** `ClosedRun_LateWatchdogTick_IsAbsorbedWithoutADeadLetterAsync` (Whizbang.Sagas.Component.Tests).

### 10. Outcome claims are pruned with the saga's spent claims, not by the general prune

The latent bug in "the problem", gap 1. `saga-outcome:` joins `SpentClaimPrefixes`, so it lives out
`ClaimRetention` like the completion claim and is kept out of the general one-day prune. After this design, finality
and closure are what refuse a second outcome; the fix still matters during the cancel quiet period and for any run
whose closing is delayed.

**Lock.** `OutcomeClaims_AreRetainedPastTheGeneralPrune_AndPrunedAfterClaimRetentionAsync` (Whizbang.Sagas.Tests,
`SagaServiceCollectionExtensionsTests.cs` and `Services/SagaClaimPruneStepTests.cs`).

### 11. A canceled run starts no continuation by default

`SagaContinuationTriggers` gains `Canceled = 8`, outside the `RanToTheEnd` default; `SagaOutcomePolicy.OutcomeFor`
maps `SagaStatus.Canceled` (new value 7) to `Rollback`. A caller who canceled asked for the work to stop, and
follow-on work over a half-written set is what the triggers already avoid for `Failed`.

**Lock.** `Continuation_CanceledParent_StartsOnlyWhenTheTriggerNamesCanceledAsync` (Whizbang.Sagas.Tests,
`SagaContinuationTests.cs`) and `OutcomeFor_Canceled_IsRollbackAsync` (`SagaOutcomeTests.cs`).

### 12. `RollbackSagaAsync` is retired in favor of `CancelSagaAsync`

An explicit rollback that leaves the run running and completing is the trap #1615 describes. Pre-v1, so a breaking
change is allowed: `RollbackSagaAsync` becomes `[Obsolete(..., error: true)]` naming `CancelSagaAsync` for one release
and is then removed. `ISagaOutcomeEvent.FinalStatus` keeps meaning "the status the run ended in"; a cancel's rollback
carries `Canceled` instead of `null`.

**Lock.** `RollbackSagaAsync_IsObsoleteAsAnErrorAsync` (Whizbang.Sagas.Tests, compile-time check over the API
surface).

## Cancel as a first-class operation

### API

```csharp
// On BaseSagaService<...>; the generated Service inherits it. No reflection: plain virtual dispatch.
public Task<SagaCancelResult> CancelSagaAsync(SagaContext ctx, string reason, CancellationToken cancellationToken);

public sealed record SagaCancelResult(
    SagaCancelStatus Status,      // Canceled | AlreadyCanceled | AlreadyFinal
    SagaStatus? FinalStatus,      // the ending that won, when AlreadyFinal or AlreadyCanceled
    bool IsClosed);

// Cross-service form: a framework command, [PinnedId], registered in SagasJsonContext.
public sealed record CancelSagaCommand(string SagaName, Guid SagaId, Guid EntityId, string Reason) : ICommand;
```

`reason` is required (blank throws `ArgumentException`), as for `RollbackSagaAsync` today.

### What it does

1. **Decides.** Publishes `SagaCanceledEvent { Reason, RequestedAt }` under the finality claim (decision 3). Lost:
   returns `AlreadyCanceled` if the holder is a cancel, otherwise `AlreadyFinal` with the winning status. Nothing else
   happens on a loss.
2. **Signals.** Publishes `SagaRolledBackEvent { FinalStatus = Canceled, Reason }` under the outcome claim, for every
   saga, whether or not it declared `[SignalsOutcome]` (as `RollbackSagaAsync` does today: the caller decided). The
   consumer's rollback receptors run now; compensation order stays domain-specific, as the commit/rollback page says.
3. **Stops new work.** From step 1 on, the gate (decision 5) refuses item starts, item terminal updates, resets and
   dispatch records for the run, cluster-wide within `RunStateCacheTtl`.
4. **Arms a tick** at `now + SagaOptions.CanceledRunQuietPeriod` (default 30 seconds) on the existing watchdog chain.
5. **Closes** when a tick finds no item activity (`ISagaItemRepository.GetLastActivityAsync`, or the projection's
   `UpdatedAt` without a repository) for the quiet period: publishes `SagaClosedEvent` with status `Canceled`. Counts:
   items with a terminal row as recorded, items still `Pending`/`Running` (their terminal update was refused) and items
   with no row are reported as not started. A tick that finds activity re-arms for the quiet period.

### In-flight items and compensation

An item already past its start when the cancel lands either finishes before step 1 (its terminal event is ordinary
history the compensators see) or after it, in which case its terminal update is refused and the refusal drops the
item's queued outbox work. What an item handler did outside its transaction (a call to an external system) is the
consumer's to compensate, as it is today; the docs say so, and a late item is logged at Warning and counted on
`whizbang.saga.items_after_final` so it is visible. The remaining window is an item whose start passed the gate just
before the cancel and whose effects are non-transactional; see open risks.

### Idempotency

The finality claim makes cancel idempotent: a repeated cancel returns `AlreadyCanceled` and changes nothing. The
outcome signal and the closing event are each under their own claim, so a cancel that died after step 1 is finished by
the watchdog's repair (decision 3) and a caller's retry is harmless.

### What the caller gets back

- **In process:** `SagaCancelResult`. `Canceled` means the run will not commit, now; it closes later. A caller that
  needs to wait for closure waits on `SagaClosedEvent`, the public completion signal, never on a delay.
- **Through `CancelSagaCommand`:** a generated receptor (`SagaCancelHandler`, emitted beside the existing recovery
  receptors for each `[Saga]`) or, for a hand-written saga, the framework router (as `SagaWatchdogTickRouter` routes
  ticks through `ISagaWatchdogParticipant`, which gains `CancelAsync`) calls `CancelSagaAsync`. `Canceled` and
  `AlreadyCanceled` complete the command normally and return the ephemeral `SagaCancelAccepted` response.
  `AlreadyFinal` (the run committed, failed or completed first) throws `SagaRunClosedException`, so the sender receives
  `CommandRefused` with code `saga-run-closed`. A command naming a saga this service does not host is refused with code
  `saga-unknown`.

### Cross-service behavior

A saga run belongs to the service that registers it: its claims, outbox and projection live in that service's store.
Another service cancels by sending `CancelSagaCommand`, routed like any command to the owning service; it learns the
answer from the response or the refusal, and the run's end from `SagaRolledBackEvent` and `SagaClosedEvent`, which are
ordinary published events. Item handlers in another service report progress through the owning service's saga
operations (the command or event round-trip they use today), so the gate applies at the owner, where the claims are.
The framework does not reach into another service's store.

## Re-drive of a rolled-back or closed run

- **Refused.** `ReDriveAbandonedSagaAsync` on a final or closed run throws `SagaRunClosedException`
  (`saga-run-closed`). The same call on a parked abandoned run of a saga that does not signal its outcome works as
  today. `ResetItemAsync` on a final or closed run is refused too: resetting an item of a finished run never worked (the
  completion claim blocked a second completion for 7 days), and now it says so.
- **Why the refusal type.** An operator re-drive normally arrives as a command an operator tool sends; a refusal ends it
  without retries or a dead letter and tells the tool why. Called in process, it is an exception the caller cannot miss.
- **Starting over.** The legitimate path is a new run:

  ```csharp
  public Task<SagaContext> StartOverAsync(
      SagaContext closedRun, IReadOnlyList<string> itemIdentifiers, IReadOnlyList<string>? hookNames,
      string reason, CancellationToken cancellationToken);
  ```

  It refuses a run that is not closed (`saga-run-open`, so two runs never overlap), takes a new id with
  `TrackedGuid.New()`, keeps the entity id, and initiates with `PredecessorSagaId` set on the generated
  `InitiatedEvent` (a new nullable property on `ISagaInitiatedEvent`, default `null`). The operator chooses the items,
  typically the failed identifiers from the predecessor's closing event. The two runs' projections link both ways.

## Cleanup: making progress reclaimable

### When

Closing publishes, in the same flush as `SagaClosedEvent`, a scheduled `ReclaimSagaRunCommand(SagaName, SagaId,
ClosingEventId)` (framework `ICommand`, `[PinnedId]`) due at `closedAt + ClosedRunReclaimGrace`. The outbox's
`scheduled_for` is the queue: no table, no index, no scan, the same durable mechanism the first watchdog tick relies
on. A generated receptor (or the router, for hand-written sagas) handles it.

### What

1. **Check.** The closed claim must be held; otherwise the command is dropped and logged (it cannot happen through the
   framework).
2. **Item streams (topology A).** The repository's item rows give the identifiers; the host's `ISagaItemStreamIdDeriver`
   gives the stream ids. Each batch passes the readiness check the stream disposition step already uses (pending
   perspective work or a destruction hold defers the batch) and then:
   - `Delete`: `IStreamPurger.PurgeAsync` with a purge id derived from the run, so a retry resumes where it stopped
     (the purger's own contract). The purge removes the events, bodies, the item projection rows, cursors and work, and
     marks each stream purged, so a late event on it is skipped instead of recreating a row.
   - `Archive`: `IStreamFinalizer.FinalizeAsync` per item stream; the existing scheduled disposition archives them
     after its own grace.
3. **Saga stream (both topologies).** `IStreamPrefixTruncator.TruncateAsync(sagaId, closingVersion - 1, disposition)`,
   with the truncator's existing consumption gate, cursor re-anchoring, snapshot handling and `PreDestruction` hooks.
   What remains is the closing event and anything appended after it.
4. **Deferred.** A deferral from either primitive reschedules the command after `DestructionRetryBackoffSeconds`.
   Purge and truncate are idempotent, so a redelivered command is harmless and no "reclaimed" marker is needed.

`Keep` (per saga: `[Saga("Name", Progress = SagaProgressDisposition.Keep)]`, or configuration
`Whizbang:Sagas:Types:<SagaName>:ProgressDisposition`) schedules nothing.

### Ephemeral versus end-of-life on item streams

End-of-life, for the reasons in decision 1: ephemeral reaping is driven by consumption, which is the wrong clock for
recovery and the wrong rule for mixed streams; end-of-life is driven by the run's own closure, after which nothing
reads the progress. Archive remains available for a saga that must keep detail, readable through the archive's
read-through on load, rewind and rebuild.

### Recovery after reclaim

Covered by decision 2: every recovery path checks closure before it would read progress, so a reclaimed run's missing
item events are never consulted. A consumer who calls `SagaItemCompletionReconciler` directly (it is public) gets a new
`BaseSagaService.GetRunStateAsync(ctx, ct)` (Open, Final or Closed) to check first; the docs page says so.

### Hot paths

No hot path gains a write. Each new write is per run, on the terminal path:

| Path | Today | Added |
|---|---|---|
| Item started / completed / failed (per item) | one publish | no write; the gate read, cached (decision 5) |
| Completion (per run) | completion claim + event, continuation claims, outcome claim + event | closed claim + closing event, and the scheduled reclaim command in the same flush |
| Cancel (per run) | (none) | finality claim + canceled event, outcome claim + event, one tick |
| Watchdog tick | projection read, aggregate read | none on an open run; the closure read replaces the rest on a closed one |
| Sweep | `FindClaimedAsync` of abandonment keys | the closed keys join the same call |
| Reclaim (per closed run, maintainer, background) | (none) | the purge and truncate primitives as they are |

S6 measures the gate read and a reclaim on a copied store (`EXPLAIN ANALYZE` on a copied claims table, per the SQL
experiment practice) and records the numbers on the docs page.

## Rolling deploy and runs already in flight

- **No migration is expected.** Every write uses an existing table and function (claims, outbox, purge, truncate,
  finalize). `GetClaimedByAsync` reads an existing column. If a slice finds it needs SQL, it takes the next free number
  above develop and every open pull request at the time, and never edits an existing migration.
- **New framework message types** (`SagaCanceledEvent`, `SagaClosedEvent`, `SagaCancelAccepted`, `CancelSagaCommand`,
  `ReclaimSagaRunCommand`) carry `[PinnedId]` and are registered in `SagasJsonContext`. An instance on the previous
  release must not lose one silently. S2 adds a mixed-fleet test (an instance without the types meets the inbox row);
  if it shows the row would be completed without its effect, the release that introduces the types also carries a
  migration-ledger entry so the standby handshake (`operations/startup/rolling-upgrades`) stands older instances by.
- **Finality across releases.** The finality key is the old completion key (decision 3), so an older instance can
  never publish a second `CompletedEvent` beside a newer one, and it loses to a cancel. An older instance does not
  refuse late work or close runs; a run that an older instance completes is closed by the next tick a newer instance
  handles (the `AlreadyComplete` branch closes it, as it re-signals the outcome today). Cancel during the deploy window
  is safe for finality but an older instance may still start an item; its terminal update is refused by a newer one.
- **Retained prefixes.** The general claim prune on an older instance does not know `saga-closed:` is retained, but it
  deletes only claims whose expiry passed a day ago, so a fleet that finishes its deploy within a day loses nothing.
  The docs state the bound.
- **Runs open at deploy** continue and close under the new code when they end.
- **Runs that finished before the release** have no closed claim and are not reclaimed automatically: closing them
  would need an enumeration of finished runs the framework does not have (the projection is the consumer's). The
  documented recipe is the shipped policy-driven end-of-life (`Whizbang:StreamLifecycle:Types:<StreamType>:IdleTtl`
  with `Action` `Archive` or `Purge` for the item stream type and the saga stream type), with an idle threshold the
  operator chooses so it cannot catch a parked run. S7 locks the recipe with a test.
- **Rollback of the release.** An older build ignores the closed claims and the closing events (it has no receptor for
  them) and behaves as today on open runs. Reclaimed runs stay reclaimed; the older build never reads their progress
  because their chains ended at close.

## Gravity: the correct path is the default

- **Closing needs nothing from the developer.** It happens inside `CompleteSagaAsync`, the cancel, and the watchdog,
  for generated and hand-written services alike.
- **Refusal sits in calls every saga already makes** (`UpdateItemAsync`, `FailItemAsync`, `ResetItemAsync`), so an
  item handler written before this design refuses late work with no change.
- **Reclaim is on by default** (`Delete` after 7 days); keeping progress is the explicit choice.
- **Cancel's receptor is generated** for every `[Saga]`; a hand-written service gets it through the participant
  registration `AddSagaService` already requires.
- **The projection cannot silently miss closure.** A new analyzer (a WHIZ id taken from the diagnostic registry at
  implementation time, never by grep) warns when a perspective whose model derives `BaseSagaModel` does not apply
  `SagaClosedEvent` and `SagaCanceledEvent`. Correctness never depends on it (the claim is the authority); the warning
  keeps the consumer's UI and a rebuild after reclaim correct.

## Open questions for the maintainer

1. **Should a parked abandoned run of a saga that does not signal its outcome ever close on its own?** Today it waits
   for an operator forever, and its progress is never reclaimed.
   - (a) Never; an operator closes it (`CloseAbandonedRunAsync`) or re-drives it.
   - (b) It closes as `Abandoned` after `SagaOptions.AbandonedRunCloseAfter`, re-drivable until then.
   - **Recommendation: (b), default 30 days.** Abandonment already told operators; a month is long enough to act, and
     without it the progress of every abandoned run stays forever.
2. **Default disposition of a closed run's progress: `Delete` or `Archive`?**
   - **Recommendation: `Delete`.** Your ruling calls progress bookkeeping, and the closing event keeps the record.
     `Archive` costs cold storage for data nobody reads, and stays one setting away.
3. **Release board: is this 1.0?**
   - **Recommendation: 1.0 for all slices.** S1 fixes a correctness bug (an outcome claim pruned after a day), S2 to S4
     close #1615 and #1616, and S5 belongs with the storage-reclamation program, which is 1.0.

Decided here rather than asked: the closed marker's form (decision 2), refusal by exception (5), cancel signaling at
once (4), not sealing (9), retiring `RollbackSagaAsync` (12), the failure-summary cap (8), the grace default (7 days,
matching `FinalizeGrace` and `ClaimRetention`), and cross-service cancel as a command in the same release.

## Open risks

- **Non-transactional effects of an item that started just before a cancel** can land after the compensators ran. The
  gate narrows the window to the item's own duration; the metric and log make it visible; the docs tell compensators
  to be idempotent per item. A per-item start claim would close it at the cost of a write per item, which the hot-path
  rule forbids.
- **Purge markers.** A purged item stream leaves one `wh_stream_purge_markers` row (perspective `*`), so reclaim
  trades two or more event rows, their bodies and a projection row for one small marker per item. S6 measures the net.
- **Rebuild after reclaim folds only the closing event.** A consumer perspective that projects item detail cannot
  rebuild a reclaimed run's detail rows; `Archive` keeps them rebuildable through read-through. The docs say which to
  choose.
- **The run-state cache's 2-second open TTL** lets an instance start an item up to 2 seconds after a cancel elsewhere.
  That item's terminal update is refused, which is the same case as an item in flight at cancel time.

## Slices

Each slice is one issue and one pull request into develop, red before green (`ai-docs/tdd-strict.md`), 100% line and
branch coverage of new code, no reflection, `<docs>` and `<tests>` tags on every public member, the docs page change in
the docs repo in the same wave, and signal-based tests (every race forced by holding a path at a named point, never a
delay).

### S1. Outcome claims retained (decision 10)

- **Changes.** `saga-outcome:` joins `SagaClaimPruneStep.SpentClaimPrefixes`.
- **RED.** `OutcomeClaims_AreRetainedPastTheGeneralPrune_AndPrunedAfterClaimRetentionAsync`;
  `OwnedClaimPrefixes_IncludeTheOutcomePrefixAsync`.
- **Docs.** `fundamentals/sagas/completion-orchestration#claim-retention`.

### S2. Finality and closure (decisions 2, 3, 8, 9)

- **Changes.** `SagaClosedEvent`; the `saga-closed:` retained claim; finality ordering in `CompleteSagaAsync` (follow-ups
  behind the finality claim); closure checked first in `_tryRecoverAsync`, the sweep and the in-memory tracker;
  `BaseSagaModel.ClosedAt`, `SagaApplyHelper.TrackClosed`; `IClaimedEmissionStore.GetClaimedByAsync` on both drivers
  (default `null`); `GetRunStateAsync`; the mixed-fleet test for the new types.
- **RED.** `CompletedRun_IsClosedWithTheBooksOnTheClosingEventAsync`;
  `ClosedRun_ItemProgressReclaimed_TickEndsTheChainWithoutReadingAnItemStreamAsync`;
  `Sweep_ClosedRun_IsNotArmedAndIsReadInTheSameClaimCallAsAbandonmentAsync`; `ClosedClaims_AreNeverPrunedAsync`;
  `FinalUnclosedRun_TickReadsTheHolderAndFinishesThatDecisionAsync`;
  `FinalUnclosedRun_StoreCannotReadHolders_TickLogsAndLeavesItAsync`;
  `ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync`;
  `ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync`;
  `ClosedRun_LateWatchdogTick_IsAbsorbedWithoutADeadLetterAsync`; `GetClaimedBy_ReturnsTheWinningEventId` (EF Core and
  Dapper driver tests); `OlderInstance_MeetsAClosedEventRow_DoesNotCompleteItSilentlyAsync`.
- **Docs.** New `fundamentals/sagas/closing-the-books.md` (lifecycle, diagram, markers);
  `completion-orchestration.md`.

### S3. Refusal and starting over (decisions 5, 6)

- **Changes.** `SagaRunClosedException : CommandRefusedException`; the gate in `InitiateSagaAsync`, `UpdateItemAsync`,
  `FailItemAsync`, `ResetItemAsync`, `ItemsDispatchedAsync`, `ReDriveAbandonedSagaAsync`; the run-state cache and
  `SagaOptions.RunStateCacheTtl` (bound, with default, in `SagaOptionsConfigurationBindingTests`); `StartOverAsync`;
  `ISagaInitiatedEvent.PredecessorSagaId` and the generator change for it.
- **RED.** `ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync`;
  `ItemCompleted_AfterFinality_DropsTheItemsQueuedWorkAsync`;
  `SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync`;
  `GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync`;
  `ReDrive_AbandonedRunOfASagaThatSignalsOutcome_IsRefusedAsync`;
  `ReDrive_ParkedAbandonedRunOfASagaThatDoesNotSignal_IsStillAllowedAsync`;
  `ResetItem_ClosedRun_IsRefusedAsync`; `Initiate_ExistingClosedId_IsRefusedAsync`;
  `StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync`; `StartOver_OpenRun_IsRefusedAsync`;
  `Generator_InitiatedEvent_CarriesPredecessorSagaIdAsync`.
- **Docs.** `closing-the-books.md#refusing-new-work`, `#starting-over`; `operations/diagnostics/error-reference.md`
  (refusal code `saga-run-closed`, `saga-run-open`).

### S4. Cancel (decisions 3, 4, 11, 12)

- **Changes.** `CancelSagaAsync`, `SagaCancelResult`, `SagaCanceledEvent`, `SagaStatus.Canceled`,
  `SagaContinuationTriggers.Canceled`, `SagaOutcomePolicy` mapping, `SagaOptions.CanceledRunQuietPeriod`, quiet-period
  closing in the tick, `SagaApplyHelper.TrackCanceled`, `RollbackSagaAsync` obsolete as an error, the
  `whizbang.saga.items_after_final` counter.
- **RED.** `CancelAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync` (both orders);
  `OlderReleaseCompleter_LosesToACancelOnTheSameKeyAsync`;
  `Cancel_SignalsRollbackImmediately_AndClosesOnlyAfterTheQuietPeriodAsync`; `Cancel_Repeated_IsAlreadyCanceledAsync`;
  `Cancel_CommittedRun_IsAlreadyFinalAsync`; `Cancel_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync`;
  `Cancel_DiedAfterDeciding_TickFinishesTheSignalAndCloseAsync`;
  `Continuation_CanceledParent_StartsOnlyWhenTheTriggerNamesCanceledAsync`; `OutcomeFor_Canceled_IsRollbackAsync`;
  `RollbackSagaAsync_IsObsoleteAsAnErrorAsync`; `LateItem_AfterCancel_IsCountedAndLoggedAsync`.
- **Docs.** `closing-the-books.md#canceling-a-run`; `commit-rollback.md` (cancel replaces explicit rollback);
  `continuations.md`; the metric on the observability page.

### S5. Cross-service cancel (decision 4, command form)

- **Changes.** `CancelSagaCommand`, `SagaCancelAccepted`; the generated `SagaCancelHandler` per `[Saga]`;
  `ISagaWatchdogParticipant.CancelAsync` and the router for hand-written sagas; runtime subscription for the command.
- **RED.** `Generator_EmitsTheCancelHandlerFilteredBySagaNameAsync` (generator snapshot);
  `CancelCommand_AcceptedRun_RespondsAcceptedAsync`; `CancelCommand_FinalRun_IsRefusedWithSagaRunClosedAsync`;
  `CancelCommand_UnknownSaga_IsRefusedWithSagaUnknownAsync`; `CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync`
  (Whizbang.Sagas.Component.Tests, through a real dispatcher).
- **Docs.** `closing-the-books.md#canceling-from-another-service`.

### S6. Reclaim (decision 7)

- **Changes.** `ReclaimSagaRunCommand` scheduled at close; its generated receptor and router path; item stream purge or
  finalize in batches with the readiness check; saga stream prefix truncate; `ClosedRunReclaimGrace`,
  `ProgressDisposition` (attribute and configuration, configuration wins); a new test project
  `tests/Whizbang.Sagas.Integration.Tests` running both engines against Postgres; the measurement.
- **RED.** `Reclaim_BeforeTheGrace_DoesNothingAsync`;
  `Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync`;
  `Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync`;
  `Reclaim_PendingPerspectiveWork_DefersAndRetriesAsync`; `Reclaim_DestructionHold_DefersAsync`;
  `Reclaim_Redelivered_IsANoOpAsync`; `Reclaim_Archive_FinalizesTheItemStreamsAsync`; `Reclaim_Keep_SchedulesNothingAsync`;
  `Reclaim_LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync`; each on EF Core and Dapper.
- **Measurement.** The gate read and one reclaim of a 10,000-item run on a copied store: rows and bytes before and
  after, and the purge-marker overhead, recorded on the docs page.
- **Docs.** `closing-the-books.md#reclaiming-progress`; the configuration reference; `stream-end-of-life.md` (sagas as a
  user of the primitives).

### S7. Gravity analyzer, backfill recipe and design-choice locks

- **Changes.** The analyzer for `BaseSagaModel` perspectives missing the closing and canceled `Apply`; the docs fix for
  topology B on `whizbang-sagas.md`; a sample saga in the samples tree showing cancel, closure and start over.
- **RED.** The analyzer's positive and negative cases (Whizbang.Generators.Tests or Whizbang.Sagas.Tests `Generators/`);
  `Generator_ItemEvents_AreNotEphemeralAsync`; `IdleTtlPolicy_ReclaimsARunFinishedBeforeTheRelease_AndLeavesAnOpenRunAsync`
  (integration); every lock named in the decisions above, each proven by a compiling mutant of the code it guards.
- **Docs.** A design-choices anchor per decision on `closing-the-books.md`, each linking its lock test and this plan's
  decision; a diagnostics page for the new id and its row in `error-reference.md`.

## Docs pages (docs repo, `src/assets/docs/v1.0.0/`)

- `fundamentals/sagas/closing-the-books.md` (new): lifecycle, markers, cancel, refusal, start over, reclaim, design
  choices
- `fundamentals/sagas/commit-rollback.md`: cancel replaces explicit rollback; `Canceled` maps to rollback
- `fundamentals/sagas/completion-orchestration.md`: closure in recovery, claim retention, the quiet period
- `fundamentals/sagas/continuations.md`: the `Canceled` trigger
- `fundamentals/sagas/whizbang-sagas.md`: the two topologies
- `fundamentals/events/stream-end-of-life.md`: sagas as a user of purge and truncate
- `operations/diagnostics/error-reference.md`, the new analyzer's page, the configuration reference
