# Saga closing the books: finality, cancel, abandonment, refusing a re-drive, and reclaiming progress (#2088, #1615, #1616)

Status: design accepted with rulings (2026-11-30), not started. Release: 1.0, every slice (Release 1.0 Planning board).
Tracking: #2088, #1615 and #1616 (each `question`, `accepted`); slice S1 is bug #2688; every other slice becomes its own
issue.

## Decisions this plan carries out

The owner decided all three issues on 2026-11-21 (ET), as one design:

- **#2088:** "treat it as bookkeeping. Flags or conditions mark a stream complete, and completed sagas clean up their
  progress events."
- **#1615:** "Cancel becomes a first-class saga operation."
- **#1616:** "part of one saga 'closing the books' design ... covering finality, refusing a re-drive, cancel and
  cleanup."

The owner reviewed this plan on 2026-11-30 (ET) and ruled:

1. **The abandon timeframe is required per saga, not a framework default.** Every saga declares how long a run may go
   without an outcome before it is abandoned (closed as abandoned). A saga without it fails the build, through a
   diagnostic with a clear message and a code fix that inserts the declaration with a placeholder the developer must
   set; there is no silent default. A breaking change, accepted pre-v1. (Decisions 13 and 14.)
2. **Cleanup is driven by bookkeeping.** A run is eligible only when its durable closed marker shows it is finalized
   and has been for at least the grace period (configurable, default 7 days). Cleanup never acts on a run whose
   bookkeeping does not prove that, and it re-verifies the state in the same statement that deletes. Default
   disposition `Delete`; `Archive` and `Keep` remain per-saga options. (Decision 15.)
3. **Release: every slice is 1.0.**

Everything else the issues left open (how the run is marked complete, what cancel returns, what refusing looks like,
how cleanup stays safe for recovery) is decided below with its reason. No open question remains.

## The problem in plain terms

A saga run writes two kinds of events. **Lifecycle facts** say what the run was and how it ended: initiated with these
items, completed, committed or rolled back. **Progress events** say how each item moved: item started, item completed,
item failed. Progress events exist so the run can count its way to the end and so recovery can repair a count that a
lost update got wrong. Once the run has ended, nobody reads them again.

Nothing ever removes them. A single service store held **roughly half a million saga item events** in October 2026
(#2088 cites the figure), every one of them kept forever at the full cost of an event row, a body, index entries and
vacuum work.

Four gaps sit next to that one:

1. **A run has no "closed" state.** The run's status on its projection says how it ended, but nothing durable says
   "this run's books are final: accept nothing more, and its progress may go." The claims that make completion and the
   outcome exactly-once are pruned: the completion claim after `SagaOptions.ClaimRetention` (7 days), and the outcome
   claim, which no retained prefix covers, by the general claim prune about a day after it is taken
   (`SagaClaimPruneStep.OwnedClaimPrefixes` lists `saga-completed:`, `saga-continuation:`, `saga-watchdog-sweep:` and
   `saga-abandoned:`, not `saga-outcome:`). #1616 calls the outcome claim permanent; today it is not (bug #2688).
2. **Cancel is not an operation (#1615).** `RollbackSagaAsync` signals a rollback under the outcome claim, but it
   stops no dispatch and records no status. The run stays `Running`, a completion already in flight still publishes
   `CompletedEvent` (it uses a different claim), and items keep starting after the compensators have run.
3. **A rolled-back run can be revived (#1616).** `ReDriveAbandonedSagaAsync` re-arms a run whose abandonment already
   signaled a rollback. If it then completes, no commit is published (the outcome claim is taken), but the run reads as
   completed after its effects were compensated. Within a day the outcome claim is pruned and the same re-drive would
   publish a commit for staging the rollback already discarded.
4. **Nothing ends a run that never ends.** Today "abandoned" means only that the watchdog stopped waiting after its
   stall limit. A saga that does not signal its outcome then stays parked forever, re-drivable, with its progress kept.
   No saga states how long a run is allowed to take.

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

(The published `whizbang-sagas` page still describes per-item streams for generated sagas; S8 corrects it.)

## The lifecycle of a run

```mermaid
stateDiagram-v2
    [*] --> Pending: InitiateSagaAsync (deadline armed)
    Pending --> Running: first item started
    Running --> Completed: every item terminal, none failed
    Running --> CompletedWithFailures: every item terminal, some failed
    Running --> Failed: fail fast
    Running --> Stalled: watchdog stall limit
    Stalled --> Running: ReDriveStalledSagaAsync (before the deadline)
    Pending --> Canceled: CancelSagaAsync
    Running --> Canceled: CancelSagaAsync
    Stalled --> Canceled: CancelSagaAsync
    Pending --> Abandoned: AbandonAfter elapsed with no outcome
    Running --> Abandoned: AbandonAfter elapsed with no outcome
    Stalled --> Abandoned: AbandonAfter elapsed with no outcome
    Completed --> Closed
    CompletedWithFailures --> Closed
    Failed --> Closed
    Canceled --> Closed: in-flight items quiet
    Abandoned --> Closed: in-flight items quiet
    Closed --> Reclaimed: bookkeeping proves closed for the grace
    Reclaimed --> [*]
```

Words used precisely from here on:

- **Final.** The run's ending is decided, by exactly one of: completion (every item terminal), fail fast, cancel, or
  abandonment (its declared `AbandonAfter` elapsed with no outcome). Decided once, under one claim (decision 3). From
  this moment the run refuses new work (decision 5).
- **Stalled.** The watchdog's stall limit was reached: nothing moved across `MaxConsecutiveStalls` checks and stranded
  items could not be resolved. Not final. The run waits for an operator, who may re-drive it, until its deadline makes
  it abandoned. (This is what "abandoned" meant before; decision 14.)
- **Rolled back.** An outcome, not a status. `SagaOutcomePolicy` maps `Failed`, `Canceled` and `Abandoned` to
  rollback, and `CompletedWithFailures` to whatever the saga declared. A run is rolled back when the
  `SagaRolledBackEvent` is published under its outcome claim.
- **Closed (the books are closed).** Final, every follow-up done (continuations requested, outcome signaled, in-flight
  items quiet), and the closing event published. The closing event is the run's record of what happened; nothing about
  the run changes after it.
- **Reclaimed.** A closed run whose bookkeeping proves it has been closed for the grace, and whose progress has been
  removed (decisions 7 and 15). The closing event and the run's projection row remain.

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
the emission committed), so the claim's `claimed_at` is the moment the books closed. `saga-closed:` joins
`SagaClaimPruneStep`'s never-pruned prefixes, and nothing in the framework releases it: one small row per run, against
hundreds of progress events per run. This marker is the bookkeeping that gates cleanup (decision 15). The run's
projection mirrors it in a new `BaseSagaModel.ClosedAt` (through `SagaApplyHelper.TrackClosed`), which recovery reads
first because it already loads the projection; the claim is the authority when the projection has not caught up or no
loader is wired.

**Who reads it.** `_tryRecoverAsync` checks closure after its in-memory fast path and before `LoadProjectionAsync`'s
counts and the reconciler, returning `AlreadyComplete`; the tick then ends its chain. The stranded-saga sweep adds the
closed keys to the `FindClaimedAsync` call it already makes for stall claims (one read, two key sets). The in-memory
tracker records closure so the per-item recovery receptors short-circuit on this instance. So the reconciler and the
terminal reader run only for an open run, whose progress is never reclaimed: reaping is safe by ordering, and the
consumer's terminal reader keeps reading the Completed event with no change.

**Rejected.** A new framework table (`wh_saga_runs`): a cleaner query surface, but a second store of the same fact and
a driver dependency on saga types (no driver references `Whizbang.Sagas` today) for what one retained claim row
answers. The consumer projection alone: optional, consumer-written and eventually consistent, so it cannot be the
authority. `[TerminalEvent]` sealing of the saga stream: see decision 9.

**Locks.** `ClosedRun_ItemProgressReclaimed_TickEndsTheChainWithoutReadingAnItemStreamAsync`
(Whizbang.Sagas.Tests, `Services/TryRecoverViaWatchdogTickAsyncTests.cs`; the fake terminal reader throws if called).
`Sweep_ClosedRun_IsNotArmedAndIsReadInTheSameClaimCallAsTheStallClaimAsync` (`Services/StrandedSagaSweepTests.cs`).
`ClosedClaims_AreNeverPrunedAsync` (`Services/SagaClaimPruneStepTests.cs`).

### 3. One claim decides how a run ends; completion, cancel and abandonment compete for it

**The claim.** The existing completion claim, `saga-completed:{sagaName}:{sagaId}`, becomes the run's **finality
claim**. Completion takes it by publishing `CompletedEvent` (as today); fail fast takes it with
`CompletedEvent(Failed)` (as today); cancel takes it by publishing the new `SagaCanceledEvent`; abandonment takes it by
publishing the new `SagaAbandonedEvent` (decision 13). The winner does its decision's follow-up; a loser does nothing
for the run. `CompleteSagaAsync` moves its continuation requests and outcome signal behind a won (or
already-held-by-completion) finality claim, so a canceled or abandoned run never requests a continuation it did not
opt into and never publishes a commit.

**Why the existing key.** During a rolling deploy an instance on the previous release still completes runs under
`saga-completed:`; a new key would let it and a new instance both publish `CompletedEvent` for one run. Keeping the key
makes an older instance lose to a cancel or an abandonment exactly as a newer one does.

**Repairing a crashed winner.** A winner that dies between the finality claim and the closing event leaves a final,
unclosed run. The next watchdog tick (the chain is still armed) reads the finality claim's holder
(`claimed_by_event_id`, stored since migration 060 and never read until now) through a new
`IClaimedEmissionStore.GetClaimedByAsync(key)` and the holder event's type, then runs that decision's follow-up
idempotently. A store that cannot read holders returns `null` and the tick logs and leaves the run for an operator,
rather than guess between commit and rollback.

**Rejected.** A separate "canceling" claim checked by completion: check-then-claim across two keys lets completion and
cancel both win (completion checks, cancel claims, cancel checks, completion claims). Two claims in one transaction:
needs a new all-or-nothing claim primitive, where one shared key already gives the atomic decision.

**Locks.** `CancelAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync` and
`AbandonmentAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync` (Whizbang.Sagas.Tests,
`SagaFinalityTests.cs`, both orders forced by holding each path at a named point, no delays).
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
`ResetItemAsync`, `ItemsDispatchedAsync`, `ReDriveStalledSagaAsync` and `CancelSagaAsync`'s command form (see cancel)
throw `SagaRunClosedException`. It derives from `CommandRefusedException` (#2653) with code `saga-run-closed` and
carries `SagaName`, `SagaId` and `IsClosed` (false while final but not yet closed).

**Why a refusal.** Every one of these calls is normally made inside a receptor: an item handler starting or finishing
an item, an operator command asking for a re-drive. A refusal is a business outcome there: the command completes with
no retry and no dead letter, anything the receptor queued before refusing is dropped, and the sender gets
`CommandRefused` with the code to branch on. That is exactly right for an item that starts after a cancel or an
abandonment (it does no work, nobody retries it) and for an item that finishes after one (its queued effects never land
after the compensators ran). A local caller gets the exception. A plain `InvalidOperationException` would retry and
dead-letter every late item.

**The gate read.** One batched primary-key read of the finality and closed keys on the claims table per call. A final
or closed answer is cached in process for good (a bounded LRU; finality never reverts). An open answer is cached for
`SagaOptions.RunStateCacheTtl` (default 2 seconds), so a run of 10,000 items processed at 1,000 items a second costs
each instance about one read every 2 seconds per run, not one per item. No write is added.

**Rejected.** Refusal by return value: callers in receptors would have to remember to check it (gravity). Sealing the
saga stream so the store refuses writes: decision 9.

**Locks.** `ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync` and
`ItemCompleted_AfterFinality_DropsTheItemsQueuedWorkAsync` (Whizbang.Sagas.Component.Tests, `SagaRefusalTests.cs`,
through a real dispatcher and inbox). `SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync`
(Whizbang.Sagas.Tests). `GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync` (Whizbang.Sagas.Tests).

### 6. Re-driving a final or closed run is refused; starting over is a new run

#1616 option 1. A run that is final can only be closed; one that is closed can only be reclaimed. Detailed in
"Re-drive" below.

**Rejected.** Option 2 (release the outcome claim on re-drive): the compensators already discarded the staging a later
commit would apply. Option 3 (document it): the run reads as completed after its effects were undone, and, with the
outcome claim pruned after a day, it would publish a commit.

**Locks.** `ReDrive_StalledRunBeforeItsDeadline_IsAllowedAsync`, `ReDrive_AbandonedRun_IsRefusedAsync` and
`ReDrive_DoesNotMoveTheDeadlineAsync` (Whizbang.Sagas.Tests, `Services/StrandedSagaSweepTests.cs`).
`StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync` and `StartOver_OpenRun_IsRefusedAsync` (Whizbang.Sagas.Tests,
`SagaStartOverTests.cs`).

### 7. A closed run's progress is reclaimed after a grace, through the stream end-of-life primitives

Detailed in "Cleanup" below. Topology A: the item streams are purged whole. Both topologies: the saga stream's prefix
before the closing event is truncated, so the closing event is what remains. Default disposition `Delete`, per saga
overridable to `Archive` or `Keep`; grace `SagaOptions.ClosedRunReclaimGrace`, default 7 days, configurable globally and
per saga. Eligibility is decided only by the bookkeeping, inside the deleting statement (decision 15).

**Rejected.** #2088 option 2 unchanged (stream end-of-life policies by idle time): an idle-TTL policy cannot tell a
closed run from a stalled one, and acts on time rather than on the run's own end. It stays the recipe for runs that
finished before this release (see the consumer migration).

**Locks.** `Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync` and
`Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync` (new Whizbang.Sagas.Integration.Tests, both
engines). The gate locks are decision 15's.

### 8. The closing event is the run's books

`SagaClosedEvent` (framework type in `Whizbang.Sagas`, `[PinnedId]`, on the saga stream) carries everything of record:
final status, outcome (or none for a completed saga that does not signal), reason, initiated and closed times, the
declared `AbandonAfter`, total, completed, failed and not-started counts, and the failed items' identifiers and
messages up to `SagaOptions.ClosingSummaryFailureLimit` (default 1,000) with a count of any left out. Error details
(stack traces) are not carried; a saga that needs them sets its disposition to `Archive`.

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

### 10. Outcome claims are pruned with the saga's spent claims, not by the general prune (bug #2688)

The latent bug in "the problem", gap 1. `saga-outcome:` joins `SpentClaimPrefixes`, so it lives out
`ClaimRetention` like the completion claim and is kept out of the general one-day prune. After this design, finality
and closure are what refuse a second outcome; the fix still matters during the quiet period and for any run whose
closing is delayed, and it ships first because it stands alone.

**Lock.** `OutcomeClaims_AreRetainedPastTheGeneralPrune_AndPrunedAfterClaimRetentionAsync` (Whizbang.Sagas.Tests,
`SagaServiceCollectionExtensionsTests.cs` and `Services/SagaClaimPruneStepTests.cs`).

### 11. A canceled or abandoned run starts no continuation by default

`SagaContinuationTriggers` gains `Canceled = 8` and `Abandoned = 16`, both outside the `RanToTheEnd` default;
`SagaOutcomePolicy.OutcomeFor` maps `SagaStatus.Canceled` (new value 7) and `SagaStatus.Abandoned` to `Rollback`. A run
that was stopped, by a caller or by its deadline, left a half-written set, which is what the triggers already avoid for
`Failed`. A saga that wants compensating follow-on work names the flag.

**Lock.** `Continuation_CanceledParent_StartsOnlyWhenTheTriggerNamesCanceledAsync`,
`Continuation_AbandonedParent_StartsOnlyWhenTheTriggerNamesAbandonedAsync` (Whizbang.Sagas.Tests,
`SagaContinuationTests.cs`) and `OutcomeFor_CanceledAndAbandoned_AreRollbackAsync` (`SagaOutcomeTests.cs`).

### 12. `RollbackSagaAsync` is retired in favor of `CancelSagaAsync`

An explicit rollback that leaves the run running and completing is the trap #1615 describes. Pre-v1, so a breaking
change is allowed: `RollbackSagaAsync` becomes `[Obsolete(..., error: true)]` naming `CancelSagaAsync` for one release
and is then removed. `ISagaOutcomeEvent.FinalStatus` keeps meaning "the status the run ended in"; a cancel's rollback
carries `Canceled` instead of `null`.

**Lock.** `RollbackSagaAsync_IsObsoleteAsAnErrorAsync` (Whizbang.Sagas.Tests, compile-time check over the API
surface).

### 13. Every saga declares its abandon timeframe; a saga without one does not build

**Ruling 1.** How long a run may go without an outcome is a property of the domain (an import of a million rows and a
two-step approval have nothing in common), so the framework does not guess it.

**The declaration.** A required named argument on the attribute every saga already carries:

```csharp
[Saga("ImportCatalog", AbandonAfter = "2.00:00:00")]
public partial class ImportCatalogSaga { }

[Saga<AuditedEvent>("ApproveOrder", AbandonAfter = "00:30:00")]
public partial class ApproveOrderSaga { }
```

`AbandonAfter` is a `string` in the invariant `TimeSpan` constant form (`d.hh:mm:ss`), because an attribute argument
cannot be a `TimeSpan` and a duration written as a duration reads better than a count of seconds. The saga generator
parses it at compile time, so nothing is parsed at run time, and emits it into the module-initializer registration it
already emits for the outcome declaration (`SagaAbandonRegistry.Register("ImportCatalog", TimeSpan.FromTicks(...))`):
AOT-safe, no reflection, registered without the host calling anything. `GenerateService = false` does not exempt a saga:
the attribute still carries it.

A saga service written by hand without `[Saga]` declares it where it registers: `AddSagaService<TService>(sagaName,
abandonAfter)` gains a required `TimeSpan abandonAfter` parameter, so the compiler refuses a registration without it,
and the host fails to start (naming the saga) if a participant's saga name has no registered timeframe.

**The diagnostic.** One new error, its id the lowest free `WHIZ` number outside the internal block (WHIZ600-699) in
`diagnostic-ids.txt` at implementation time, with its row added in the same change (WHIZ038 is the lowest free on
develop today, but another change may take it first). Title: "Saga declares no abandon timeframe". Message, for the
three shapes it reports: "Saga '{0}' must declare AbandonAfter: how long a run may go without an outcome before it is
abandoned and rolled back (for example AbandonAfter = \"1.00:00:00\" for one day)"; "... AbandonAfter '{1}' is not a
duration in the form d.hh:mm:ss"; "... AbandonAfter must be greater than zero". Error from the start, no severity
override is documented, and there is no default.

**The code fix.** "Declare how long a run may take" inserts `AbandonAfter = "d.hh:mm:ss"` into the attribute. The
placeholder is the format itself, which does not parse, so the build stays red with the second message until the
developer writes a real duration. Nothing compiles on a value nobody chose.

**Configuration.** `Whizbang:Sagas:Types:<SagaName>:AbandonAfter` may override the declared value per environment (a
test environment may want minutes); it never replaces the declaration, and the build rule does not look at it.

**Locks.** `Generator_SagaWithoutAbandonAfter_ReportsTheErrorAsync`,
`Generator_AbandonAfterNotADuration_ReportsTheErrorAsync`, `Generator_AbandonAfterZeroOrNegative_ReportsTheErrorAsync`,
`Generator_AbandonAfter_IsRegisteredByTheModuleInitializerAsync` (Whizbang.Sagas.Tests, `Generators/`);
`CodeFix_InsertsThePlaceholder_AndTheBuildStaysRedUntilItIsSetAsync` (Whizbang.Sagas.Tests, `Generators/`);
`AddSagaService_ParticipantWithoutAbandonAfter_FailsHostStartAsync` (Whizbang.Sagas.Component.Tests).

### 14. Abandonment is final and rolls back; the watchdog's stall limit only stalls

**What abandoned does.** `InitiateSagaAsync` publishes a scheduled `AbandonSagaRunCommand(SagaName, SagaId, EntityId)`
(framework `ICommand`, `[PinnedId]`) due at `initiatedAt + AbandonAfter`, under a claim `saga-deadline:{name}:{id}` so
it is armed once. The outbox's `scheduled_for` is the timer; nothing scans. When it fires on a run that is still not
final, it does exactly what cancel does, with the framework as the caller: publishes `SagaAbandonedEvent { AbandonAfter,
InitiatedAt }` under the finality claim, signals `SagaRolledBackEvent { FinalStatus = Abandoned }` for every saga
(whether or not it declared `[SignalsOutcome]`), refuses new work, and closes with status `Abandoned` once in-flight
items are quiet. On a run that is already final it does nothing. No continuation starts unless the saga names
`Abandoned` (decision 11).

**Why the same semantics as cancel.** A run that hit its deadline left effects behind exactly as a canceled one does,
and nothing will finish them; compensation is the only safe answer. The one difference considered, not signaling for a
saga that does not declare `[SignalsOutcome]`, was rejected: such a saga has no rollback receptors, so the signal costs
one event and changes nothing for it, while a saga that adds receptors later gets them called without a second rule to
learn.

**Stall versus abandonment.** The watchdog's stall limit keeps its job (resolve stranded items, complete what can be
completed, tell operators) but no longer abandons. A run it gives up on becomes `Stalled` (new `SagaStatus` value 8),
which is not final: the sweep leaves it alone, the deadline still runs, and an operator may re-drive it. Its event is
renamed `SagaCompletionStalledEvent` (the former name recorded in the pinned-type ledger, as #1760 did for
`ScheduledPrefixTruncate`, so stored and in-flight rows still load), `ReDriveAbandonedSagaAsync` becomes
`ReDriveStalledSagaAsync`, and `SagaApplyHelper.TrackAbandoned` becomes `TrackStalled`. The stall claim keeps its key
prefix `saga-abandoned:`, so an older instance in a rolling deploy reads the same claim; only the name in code changes.

**Re-drive until the deadline.** A stalled run may be re-driven any number of times before its deadline. Re-driving
does not move the deadline: the declaration says how long a run may take, not how long since someone last looked. A
run that needs longer is started over (decision 6) or its saga declares a longer `AbandonAfter`.

**Rejected.** Abandonment measured from the last progress (a sliding deadline): a run that trickles one item a day
would never end, which is the case the ruling exists for. Keeping the stall limit as abandonment beside the deadline:
two different meanings of one word, and the stall limit (four stalls, about an hour by default) would end long runs
the saga declared as legitimate.

**Locks.** `Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync`,
`Deadline_RunAlreadyFinal_DoesNothingAsync`, `Deadline_ArmedOnceAcrossRedeliveredInitiationAsync`,
`Abandonment_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync` (Whizbang.Sagas.Tests, `SagaAbandonmentTests.cs`);
`StallLimit_RunIsStalledNotFinalAsync` (`Services/TryRecoverViaWatchdogTickAsyncTests.cs`);
`StalledEvent_StoredUnderTheFormerName_StillLoadsAsync` (Whizbang.Sagas.Tests).

### 15. Bookkeeping is the cleanup gate, verified inside the statement that deletes

**Ruling 2.** A run's progress is removed only when its bookkeeping proves two things: the durable closed marker exists
(the `saga-closed:` claim, decision 2), and its `claimed_at` is at least the grace in the past, measured on the
database clock. A run that is open, final but not yet closed, or closed inside the grace is never touched, whatever
asked for the cleanup.

**No time-of-check, time-of-use gap.** The check is not made by the application before it calls the delete. A new SQL
function, `wh_reclaim_closed_saga_run(p_closed_claim_key, p_grace, p_saga_stream_id, p_through_version,
p_item_stream_ids, p_disposition)`, called as one statement in its own transaction, first locks the closed claim row
(`SELECT ... FOR SHARE` where `claim_key = p_closed_claim_key AND claimed_at <= now() - p_grace`) and returns
`not_eligible` with nothing changed when no row qualifies; otherwise it runs the existing purge and prefix-truncate
bodies (`wh_purge_streams`, `wh_truncate_stream_prefix`) in that same transaction, so the row it verified cannot be
released or deleted before the delete commits. Every guard those functions already apply (consumption gate, cursor
re-anchoring, holds) still applies. The `Archive` disposition goes through the same function, which seals instead of
purging.

**What the scheduled command is, then.** `ReclaimSagaRunCommand` (decision 7) only says when to try. It carries no
authority: a command that fires early, twice, for the wrong run, or after someone tampered with the schedule finds
`not_eligible` and is rescheduled for the moment the bookkeeping says the grace ends.

**Rejected.** Checking the claim from the application and then calling purge and truncate: the gap between the read
and the delete is exactly what the ruling forbids. Trusting the schedule: the outbox row is a trigger, not a record.

**Locks.** `Reclaim_RunNotFinalized_IsNeverCleanedAsync`, `Reclaim_FinalButNotClosed_IsNeverCleanedAsync`,
`Reclaim_ClosedInsideTheGrace_IsNeverCleanedAsync` (calling the function directly, so no application check can hide a
gap), `Reclaim_GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync`,
`Reclaim_ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync` (a concurrent session holding at a named
point, no delay), `Reclaim_EarlyCommand_IsNotEligibleAndRescheduledAsync` (new Whizbang.Sagas.Integration.Tests, EF Core
and Dapper).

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

Abandonment (decision 14) runs steps 1 to 5 with `SagaAbandonedEvent` and status `Abandoned`.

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
  `AlreadyFinal` (the run committed, failed, completed or was abandoned first) throws `SagaRunClosedException`, so the
  sender receives `CommandRefused` with code `saga-run-closed`. A command naming a saga this service does not host is
  refused with code `saga-unknown`.

### Cross-service behavior

A saga run belongs to the service that registers it: its claims, outbox and projection live in that service's store.
Another service cancels by sending `CancelSagaCommand`, routed like any command to the owning service; it learns the
answer from the response or the refusal, and the run's end from `SagaRolledBackEvent` and `SagaClosedEvent`, which are
ordinary published events. Item handlers in another service report progress through the owning service's saga
operations (the command or event round-trip they use today), so the gate applies at the owner, where the claims are.
The framework does not reach into another service's store.

## Re-drive of a final or closed run

- **Refused.** `ReDriveStalledSagaAsync` on a final or closed run (canceled, abandoned, completed, failed) throws
  `SagaRunClosedException` (`saga-run-closed`). On a stalled run before its deadline it works as the abandoned re-drive
  does today, without moving the deadline. `ResetItemAsync` on a final or closed run is refused too: resetting an item
  of a finished run never worked (the completion claim blocked a second completion for 7 days), and now it says so.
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
  `InitiatedEvent` (a new nullable property on `ISagaInitiatedEvent`, default `null`). The new run gets a fresh deadline
  from its own initiation. The operator chooses the items, typically the failed identifiers from the predecessor's
  closing event. The two runs' projections link both ways.

## Cleanup: making progress reclaimable

### Bookkeeping is the gate

Decision 15 is the whole rule: the closed marker, closed for at least the grace, checked inside the deleting statement.
Everything below is how the attempt is triggered and what it removes once the gate passes.

### When it is attempted

Closing publishes, in the same flush as `SagaClosedEvent`, a scheduled `ReclaimSagaRunCommand(SagaName, SagaId,
ClosingEventId)` (framework `ICommand`, `[PinnedId]`) due at `closedAt + grace`, where the grace is
`SagaOptions.ClosedRunReclaimGrace` (default 7 days) or the saga's own `Whizbang:Sagas:Types:<SagaName>:ReclaimGrace`.
The outbox's `scheduled_for` is the trigger: no table, no index, no scan, the same durable mechanism the first watchdog
tick relies on. A generated receptor (or the router, for hand-written sagas) handles it.

### What it removes

1. **Gather.** Topology A: the repository's item rows give the identifiers and the host's `ISagaItemStreamIdDeriver`
   gives the stream ids. Both topologies: the saga stream id and the closing event's version.
2. **Remove, through the gate.** One call of `wh_reclaim_closed_saga_run` per batch of item streams (the last batch also
   carries the saga stream), each its own transaction:
   - `Delete`: the item streams are purged whole (events, bodies, the item projection rows, cursors and work, each
     marked purged so a late event on it is skipped instead of recreating a row), and the saga stream's prefix through
     `closingVersion - 1` is truncated. What remains is the closing event and anything appended after it.
   - `Archive`: the item streams are sealed and the saga stream's prefix is archived; the existing scheduled disposition
     archives the sealed item streams after its own grace, readable through read-through on load, rewind and rebuild.
3. **Deferred or not eligible.** `not_eligible` (the bookkeeping does not prove closed for the grace) and a deferral
   from the purge or truncate guards (pending perspective work, a destruction hold) both reschedule the command; the
   former to the moment the grace ends, the latter after `DestructionRetryBackoffSeconds`. Purge and truncate are
   idempotent, so a redelivered command is harmless and no "reclaimed" marker is needed.

`Keep` (per saga: `[Saga("Name", AbandonAfter = "...", Progress = SagaProgressDisposition.Keep)]`, or configuration
`Whizbang:Sagas:Types:<SagaName>:ProgressDisposition`, configuration winning) schedules nothing.

### Ephemeral versus end-of-life on item streams

End-of-life, for the reasons in decision 1: ephemeral reaping is driven by consumption, which is the wrong clock for
recovery and the wrong rule for mixed streams; end-of-life is driven by the run's own bookkeeping, after which nothing
reads the progress.

### Recovery after reclaim

Covered by decision 2: every recovery path checks closure before it would read progress, so a reclaimed run's missing
item events are never consulted. A consumer who calls `SagaItemCompletionReconciler` directly (it is public) gets a new
`BaseSagaService.GetRunStateAsync(ctx, ct)` (Open, Stalled, Final or Closed) to check first; the docs page says so.

### Hot paths

No hot path gains a write. Each new write is per run, on the start or terminal path:

| Path | Today | Added |
|---|---|---|
| Initiation (per run) | initiated event, first watchdog tick | the deadline claim and its scheduled command, in the same flush |
| Item started / completed / failed (per item) | one publish | no write; the gate read, cached (decision 5) |
| Completion (per run) | completion claim + event, continuation claims, outcome claim + event | closed claim + closing event, and the scheduled reclaim command in the same flush |
| Cancel or abandonment (per run) | (none) | finality claim + event, outcome claim + event, one tick |
| Watchdog tick | projection read, aggregate read | none on an open run; the closure read replaces the rest on a closed one |
| Sweep | `FindClaimedAsync` of stall keys | the closed keys join the same call |
| Reclaim (per closed run, background) | (none) | one guarded function call per batch, wrapping the existing purge and truncate |

S7 measures the gate read and a reclaim on a copied store (`EXPLAIN ANALYZE` on copied tables, per the SQL experiment
practice) and records the numbers on the docs page.

## Rolling deploy and runs already in flight

- **One migration.** `wh_reclaim_closed_saga_run` (decision 15) is a new function in a new migration, numbered at
  implementation above develop and every open pull request at the time; no existing migration is edited. Because the
  release carries a migration, the standby handshake (`operations/startup/rolling-upgrades`) stands every older
  instance by before it commits, so no older instance meets the new framework message types (`SagaCanceledEvent`,
  `SagaAbandonedEvent`, `SagaClosedEvent`, `SagaCancelAccepted`, `CancelSagaCommand`, `AbandonSagaRunCommand`,
  `ReclaimSagaRunCommand`). Each carries `[PinnedId]` and is registered in `SagasJsonContext`. S2 still adds the
  mixed-fleet test for an instance that overrides the stand-down.
- **Finality across releases.** The finality key is the old completion key (decision 3), so an instance that overrides
  the stand-down can never publish a second `CompletedEvent` beside a newer one, and it loses to a cancel or an
  abandonment. A run completed by such an instance is closed by the next tick a newer instance handles (the
  `AlreadyComplete` branch closes it, as it re-signals the outcome today).
- **Retained prefixes.** The general claim prune on an older instance does not know `saga-closed:` is retained, but it
  deletes only claims whose expiry passed a day ago; the handshake makes that window empty in practice.
- **Runs open at deploy** have no deadline command. The first watchdog tick or sweep that reaches one on the new build
  arms it idempotently through the `saga-deadline:` claim, from the run's initiation time when the projection loader
  gives it and from the arming time otherwise. A run already past its declared timeframe is then abandoned and rolled
  back; the consumer migration below says so, because it is the first effect a consumer sees.
- **Runs the stall limit already parked** (status `Abandoned` under the old meaning) are treated as stalled: re-drivable
  until their deadline, then abandoned and closed. Their stall claim keeps its key, so the sweep still leaves them
  alone.
- **Runs that finished before the release** have no closed marker, so the bookkeeping gate never reclaims them, by
  design. The documented recipe is the shipped policy-driven end-of-life (`Whizbang:StreamLifecycle:Types:<StreamType>`
  with `IdleTtl` and `Action` `Archive` or `Purge`), with an idle threshold longer than the longest declared
  `AbandonAfter`, so it cannot catch a run that may still finish. S8 locks the recipe with a test.
- **Rollback of the release.** The rollback gate (#2022) stands an older build down at Assess once the migration has
  committed. An older build that overrides it ignores the closed claims and closing events and behaves as today on open
  runs; reclaimed runs stay reclaimed.

## Consumer migration

What a consuming application changes when it adopts this release. Pre-v1 breaking changes, each one reported by the
compiler or by host start except where noted.

1. **Declare `AbandonAfter` on every `[Saga]` and `[Saga<TBase>]`.** The build fails on each saga without it. The code
   fix inserts `AbandonAfter = "d.hh:mm:ss"`; replace it with the longest time a run of that saga may legitimately
   take before it should be rolled back. Choose it from real run durations, not a guess: a run open past it at deploy
   time is abandoned and rolled back shortly after the deploy.
2. **Pass `abandonAfter` to `AddSagaService<TService>(...)`** for every hand-written saga service; the host refuses to
   start otherwise.
3. **Replace `RollbackSagaAsync` with `CancelSagaAsync`** (an obsolete-as-error build failure). Code that stopped its
   own dispatch loop on cancel can drop that: item starts are refused.
4. **Rename the stall surface:** `ReDriveAbandonedSagaAsync` to `ReDriveStalledSagaAsync`; receptors on
   `SagaCompletionAbandonedEvent` / `ISagaCompletionAbandonedEvent` to `SagaCompletionStalledEvent` /
   `ISagaCompletionStalledEvent`; `SagaApplyHelper.TrackAbandoned` to `TrackStalled`; code that read
   `SagaStatus.Abandoned` as "the watchdog gave up" to `SagaStatus.Stalled`. A receptor that should react to a run
   truly ending by its deadline handles `SagaAbandonedEvent`.
5. **Apply the new lifecycle events in each saga projection** (a perspective over a `BaseSagaModel`):
   `SagaCanceledEvent`, `SagaAbandonedEvent` and `SagaClosedEvent`, through `SagaApplyHelper.TrackCanceled`,
   `TrackAbandoned` (new meaning) and `TrackClosed`. The analyzer in S8 warns until they are applied.
6. **Continuations:** a continuation that must start after a canceled or abandoned run names `Canceled` or `Abandoned`
   in its triggers; otherwise nothing changes.
7. **Choose a progress disposition** only if `Delete` after 7 days is wrong for a saga: `Archive` or `Keep`, and the
   grace, per saga in the attribute or configuration.
8. **Reclaim history** from before the release, if wanted, with the end-of-life recipe above.
9. **Code that calls `SagaItemCompletionReconciler` directly** checks `GetRunStateAsync` first. Code that implements
   `ISagaItemTerminalReader` changes nothing.
10. **Tests** that expected a late item update, a reset of a finished run or a re-drive of a rolled-back run to succeed
    or to retry now see `SagaRunClosedException` (a refusal: no retry, no dead letter).

## Gravity: the correct path is the default

- **The abandon timeframe cannot be forgotten.** The build fails without it, the code fix cannot produce a value nobody
  chose, and a hand-written service cannot be registered without it.
- **Closing needs nothing from the developer.** It happens inside `CompleteSagaAsync`, the cancel, the deadline, and the
  watchdog, for generated and hand-written services alike.
- **Refusal sits in calls every saga already makes** (`UpdateItemAsync`, `FailItemAsync`, `ResetItemAsync`), so an
  item handler written before this design refuses late work with no change.
- **Reclaim is on by default** (`Delete` after 7 days), and it cannot act on a run the bookkeeping does not prove
  closed: the gate is in the statement, not in a check a caller could skip.
- **Cancel's and the deadline's receptors are generated** for every `[Saga]`; a hand-written service gets them through
  the participant registration `AddSagaService` already requires.
- **The projection cannot silently miss closure.** A new analyzer (its id also from `diagnostic-ids.txt` at
  implementation time) warns when a perspective whose model derives `BaseSagaModel` does not apply `SagaClosedEvent`,
  `SagaCanceledEvent` and `SagaAbandonedEvent`. Correctness never depends on it (the claim is the authority); the
  warning keeps the consumer's UI and a rebuild after reclaim correct.

## Open questions for the maintainer

None remain. Recorded as decided on review (2026-11-30, ET):

1. ~~Should a parked abandoned run of a saga that does not signal its outcome ever close on its own?~~ Superseded by
   ruling 1: every saga declares `AbandonAfter`, every run is abandoned (rolled back and closed) when it elapses with no
   outcome, and the watchdog's stall limit only stalls (decisions 13 and 14).
2. ~~Default disposition of a closed run's progress?~~ `Delete`; `Archive` and `Keep` per saga (ruling 2, decision 7),
   gated by the bookkeeping (decision 15).
3. ~~Release board?~~ 1.0, every slice (ruling 3).

Decided in this plan rather than asked: the closed marker's form (decision 2), refusal by exception (5), cancel and
abandonment signaling at once (4, 14), not sealing (9), retiring `RollbackSagaAsync` (12), the failure-summary cap (8),
the grace default (7 days, matching `FinalizeGrace` and `ClaimRetention`), the `AbandonAfter` shape and its fixed
(not sliding) deadline (13, 14), renaming the watchdog's abandonment to a stall (14), and cross-service cancel as a
command in the same release.

## Open risks

- **Non-transactional effects of an item that started just before a cancel or deadline** can land after the
  compensators ran. The gate narrows the window to the item's own duration; the metric and log make it visible; the
  docs tell compensators to be idempotent per item. A per-item start claim would close it at the cost of a write per
  item, which the hot-path rule forbids.
- **A declared `AbandonAfter` that is too short** rolls back runs that would have finished. The closing event records
  the declared value beside the run's age, and `whizbang.saga.runs_abandoned` (tagged by saga name) makes a bad value
  visible; the docs page tells developers to size it from measured run durations.
- **Purge markers.** A purged item stream leaves one `wh_stream_purge_markers` row (perspective `*`), so reclaim
  trades two or more event rows, their bodies and a projection row for one small marker per item. S7 measures the net.
- **Rebuild after reclaim folds only the closing event.** A consumer perspective that projects item detail cannot
  rebuild a reclaimed run's detail rows; `Archive` keeps them rebuildable through read-through. The docs say which to
  choose.
- **The run-state cache's 2-second open TTL** lets an instance start an item up to 2 seconds after a cancel elsewhere.
  That item's terminal update is refused, which is the same case as an item in flight at cancel time.

## Slices

All slices are 1.0. Each slice is one issue and one pull request into develop, red before green
(`ai-docs/tdd-strict.md`), 100% line and branch coverage of new code, no reflection, `<docs>` and `<tests>` tags on
every public member, the docs page change in the docs repo in the same wave, and signal-based tests (every race forced
by holding a path at a named point, never a delay).

### S1. Outcome claims retained (decision 10): bug #2688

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
  `Sweep_ClosedRun_IsNotArmedAndIsReadInTheSameClaimCallAsTheStallClaimAsync`; `ClosedClaims_AreNeverPrunedAsync`;
  `FinalUnclosedRun_TickReadsTheHolderAndFinishesThatDecisionAsync`;
  `FinalUnclosedRun_StoreCannotReadHolders_TickLogsAndLeavesItAsync`;
  `ProjectionRebuiltFromTheClosingEventAlone_EqualsTheLiveClosedRowAsync`;
  `ClosingEvent_MoreFailuresThanTheLimit_CarriesTheLimitAndTheRestCountAsync`;
  `ClosedRun_LateWatchdogTick_IsAbsorbedWithoutADeadLetterAsync`; `GetClaimedBy_ReturnsTheWinningEventIdAsync` (EF Core
  and Dapper driver tests); `OlderInstance_MeetsAClosedEventRow_DoesNotCompleteItSilentlyAsync`.
- **Docs.** New `fundamentals/sagas/closing-the-books.md` (lifecycle, diagram, markers);
  `completion-orchestration.md`.

### S3. Refusal and starting over (decisions 5, 6)

- **Changes.** `SagaRunClosedException : CommandRefusedException`; the gate in `InitiateSagaAsync`, `UpdateItemAsync`,
  `FailItemAsync`, `ResetItemAsync`, `ItemsDispatchedAsync`, the re-drive; the run-state cache and
  `SagaOptions.RunStateCacheTtl` (bound, with default, in `SagaOptionsConfigurationBindingTests`); `StartOverAsync`;
  `ISagaInitiatedEvent.PredecessorSagaId` and the generator change for it.
- **RED.** `ItemStart_AfterFinality_IsRefusedWithoutRetryOrDeadLetterAsync`;
  `ItemCompleted_AfterFinality_DropsTheItemsQueuedWorkAsync`;
  `SagaRunClosedException_IsACommandRefusalWithTheSagaCodeAsync`;
  `GateRead_OpenRun_IsCachedForTheTtl_FinalRunForGoodAsync`; `ResetItem_ClosedRun_IsRefusedAsync`;
  `Initiate_ExistingClosedId_IsRefusedAsync`; `StartOver_ClosedRun_InitiatesANewRunLinkedToItAsync`;
  `StartOver_OpenRun_IsRefusedAsync`; `Generator_InitiatedEvent_CarriesPredecessorSagaIdAsync`.
- **Docs.** `closing-the-books.md#refusing-new-work`, `#starting-over`; `operations/diagnostics/error-reference.md`
  (refusal codes `saga-run-closed`, `saga-run-open`).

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
  `Continuation_CanceledParent_StartsOnlyWhenTheTriggerNamesCanceledAsync`;
  `RollbackSagaAsync_IsObsoleteAsAnErrorAsync`; `LateItem_AfterCancel_IsCountedAndLoggedAsync`.
- **Docs.** `closing-the-books.md#canceling-a-run`; `commit-rollback.md` (cancel replaces explicit rollback);
  `continuations.md`; the metric on the observability page.

### S5. Required abandon timeframe; stall versus abandonment (decisions 13, 14, 11)

- **Changes.** `SagaAttribute.AbandonAfter` and `SagaAttribute<TEventBase>.AbandonAfter`; the generator's compile-time
  parse and module-initializer registration (`SagaAbandonRegistry`); the new error and its code fix (in the sagas
  generator assembly's analyzer and code-fix providers), its row in `diagnostic-ids.txt`; the required `abandonAfter`
  on `AddSagaService` and the host-start check; `AbandonSagaRunCommand` armed at initiation under `saga-deadline:`, and
  armed lazily for runs open at deploy; `SagaAbandonedEvent`; abandonment through the finality claim and the cancel
  path; `SagaStatus.Stalled`, `SagaCompletionStalledEvent` (former name in the pinned-type ledger),
  `ReDriveStalledSagaAsync`, `TrackStalled`; `SagaContinuationTriggers.Abandoned`; the
  `whizbang.saga.runs_abandoned` counter; configuration override per saga; every sample and test saga in the repository
  given a declaration.
- **RED.** `Generator_SagaWithoutAbandonAfter_ReportsTheErrorAsync`;
  `Generator_AbandonAfterNotADuration_ReportsTheErrorAsync`; `Generator_AbandonAfterZeroOrNegative_ReportsTheErrorAsync`;
  `Generator_AbandonAfter_IsRegisteredByTheModuleInitializerAsync`;
  `CodeFix_InsertsThePlaceholder_AndTheBuildStaysRedUntilItIsSetAsync`;
  `AddSagaService_ParticipantWithoutAbandonAfter_FailsHostStartAsync`;
  `Deadline_RunWithNoOutcome_IsAbandonedRolledBackAndClosedAsync`; `Deadline_RunAlreadyFinal_DoesNothingAsync`;
  `Deadline_ArmedOnceAcrossRedeliveredInitiationAsync`; `Deadline_RunOpenAtDeploy_IsArmedByTheFirstTickAsync`;
  `AbandonmentAndCompletionRace_ExactlyOneWins_AndALoserPublishesNothingAsync`;
  `Abandonment_SagaWithoutSignalsOutcome_StillSignalsRollbackAsync`; `StallLimit_RunIsStalledNotFinalAsync`;
  `ReDrive_StalledRunBeforeItsDeadline_IsAllowedAsync`; `ReDrive_AbandonedRun_IsRefusedAsync`;
  `ReDrive_DoesNotMoveTheDeadlineAsync`; `StalledEvent_StoredUnderTheFormerName_StillLoadsAsync`;
  `Continuation_AbandonedParent_StartsOnlyWhenTheTriggerNamesAbandonedAsync`;
  `OutcomeFor_CanceledAndAbandoned_AreRollbackAsync`; `ConfiguredAbandonAfter_OverridesTheDeclarationAsync`.
- **Docs.** `closing-the-books.md#abandon-timeframe`, `#stalled-runs`; `completion-orchestration.md` (stall replaces
  abandon); a diagnostics page for the new id and its row in `error-reference.md`; the configuration reference; the
  consumer-migration list on the release notes.

### S6. Cross-service cancel (decision 4, command form)

- **Changes.** `CancelSagaCommand`, `SagaCancelAccepted`; the generated `SagaCancelHandler` per `[Saga]`;
  `ISagaWatchdogParticipant.CancelAsync` and the router for hand-written sagas; runtime subscription for the command.
- **RED.** `Generator_EmitsTheCancelHandlerFilteredBySagaNameAsync` (generator snapshot);
  `CancelCommand_AcceptedRun_RespondsAcceptedAsync`; `CancelCommand_FinalRun_IsRefusedWithSagaRunClosedAsync`;
  `CancelCommand_UnknownSaga_IsRefusedWithSagaUnknownAsync`;
  `CancelCommand_HandWrittenSaga_RoutesThroughTheParticipantAsync` (Whizbang.Sagas.Component.Tests, through a real
  dispatcher).
- **Docs.** `closing-the-books.md#canceling-from-another-service`.

### S7. Reclaim behind the bookkeeping gate (decisions 7, 15)

- **Changes.** The migration with `wh_reclaim_closed_saga_run` (header, `COMMENT ON`, `__SCHEMA__`-qualified, `debug_mode`
  guard on the destructive work, `<docs>`/`<tests>` tags, lint baseline, per the migrations README); the driver calls
  on EF Core and Dapper; `ReclaimSagaRunCommand` scheduled at close and its generated receptor and router path;
  `ClosedRunReclaimGrace` and the per-saga grace; `ProgressDisposition` (attribute and configuration, configuration
  wins); a new test project `tests/Whizbang.Sagas.Integration.Tests` running both engines against Postgres; the
  measurement.
- **RED.** `Reclaim_RunNotFinalized_IsNeverCleanedAsync`; `Reclaim_FinalButNotClosed_IsNeverCleanedAsync`;
  `Reclaim_ClosedInsideTheGrace_IsNeverCleanedAsync`; `Reclaim_GraceMeasuredOnTheDatabaseClock_NotTheHostsAsync`;
  `Reclaim_ClaimRowLockedByTheCheck_CannotBeRemovedBeforeTheDeleteCommitsAsync`;
  `Reclaim_EarlyCommand_IsNotEligibleAndRescheduledAsync`;
  `Reclaim_PerItemStreams_PurgesEveryItemStreamAndKeepsTheClosingEventAsync`;
  `Reclaim_GeneratedSaga_TruncatesTheSagaStreamToTheClosingEventAsync`;
  `Reclaim_PendingPerspectiveWork_DefersAndRetriesAsync`; `Reclaim_DestructionHold_DefersAsync`;
  `Reclaim_Redelivered_IsANoOpAsync`; `Reclaim_Archive_SealsTheItemStreamsAndArchivesThePrefixAsync`;
  `Reclaim_Keep_SchedulesNothingAsync`; `Reclaim_LateItemEventOnAPurgedStream_IsSkippedNotRecreatedAsync`; each on EF
  Core and Dapper.
- **Measurement.** The gate read, the guarded function, and one reclaim of a 10,000-item run on a copied store: rows and
  bytes before and after, and the purge-marker overhead, recorded on the docs page.
- **Docs.** `closing-the-books.md#reclaiming-progress` (bookkeeping is the gate); the configuration reference;
  `stream-end-of-life.md` (sagas as a user of the primitives).

### S8. Gravity analyzer, backfill recipe and design-choice locks

- **Changes.** The analyzer for `BaseSagaModel` perspectives missing the closing, canceled and abandoned `Apply`; the
  docs fix for topology B on `whizbang-sagas.md`; a sample saga in the samples tree showing the declaration, cancel,
  abandonment, closure and start over.
- **RED.** The analyzer's positive and negative cases (Whizbang.Generators.Tests or Whizbang.Sagas.Tests `Generators/`);
  `Generator_ItemEvents_AreNotEphemeralAsync`;
  `IdleTtlPolicy_ReclaimsARunFinishedBeforeTheRelease_AndLeavesAnOpenRunAsync` (integration); every lock named in the
  decisions above, each proven by a compiling mutant of the code it guards.
- **Docs.** A design-choices anchor per decision on `closing-the-books.md`, each linking its lock test and this plan's
  decision; a diagnostics page for the analyzer's id and its row in `error-reference.md`.

## Docs pages (docs repo, `src/assets/docs/v1.0.0/`)

- `fundamentals/sagas/closing-the-books.md` (new): lifecycle, markers, abandon timeframe, cancel, refusal, start over,
  reclaim behind the bookkeeping gate, consumer migration, design choices
- `fundamentals/sagas/commit-rollback.md`: cancel replaces explicit rollback; `Canceled` and `Abandoned` map to rollback
- `fundamentals/sagas/completion-orchestration.md`: closure in recovery, claim retention, the quiet period, stalled runs
- `fundamentals/sagas/continuations.md`: the `Canceled` and `Abandoned` triggers
- `fundamentals/sagas/whizbang-sagas.md`: the two topologies, the required `AbandonAfter`
- `fundamentals/events/stream-end-of-life.md`: sagas as a user of purge and truncate
- `operations/diagnostics/error-reference.md`, the two new diagnostics' pages, the configuration reference
