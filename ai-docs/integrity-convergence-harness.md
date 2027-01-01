# The integrity convergence harness and the era matrix

Read this before changing anything in stream integrity: the audit, the seal, the ledger, repair and redelivery, the
re-check, the origin-position fill, placement, exclusions, or the digest folds. Since the owner's decision on #3010
(2026-12-09) an integrity change merges only when the convergence harness converges with it and did not without it,
and the era matrix has a row for every era it touches. User-facing page: docs site,
`resilience/integrity-convergence-harness`.

## Why it exists

A seal is a conjunction, so a deployed pair shows only its first blocker. Fixes were found one layer at a time, by
deploying and seeing what still blocked. The harness runs the whole engine to its end state in a test and names every
remaining blocker, so the next layer is found without a deploy.

## Where it lives

`tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/` (Integration; the matrix runs one capability per shard, Shard6 to Shard13, and the rest of the harness on Shard14 and Shard15, because its runs hold per-process gates and run one at a time in a process; it runs in the merge queue, not in PR CI).

| File | What it is |
|---|---|
| `ConvergencePair.cs` | One origin and consumer pair over two real stores (`TwoServiceHarness`), a `ConvergenceClock`, captured engine logs. `FromSnapshotAsync` loads a snapshot. |
| `ConvergenceCycle.cs` | The steps a cycle runs (each mechanism's own entry point) and the receptors the wire delivers to. |
| `ConvergenceRunner.cs` | Runs cycles a day apart until the pair is quiescent or the run is spent; liveness findings; the verdict and the report. |
| `PairState.cs` | Per-table hashes of progress and churn, over the snapshot's tables. |
| `ConvergenceCensus.cs` | The oracle: classifies every event above the seal from the two stores' rows alone (`BlockerKind`), and anything below it. |
| `ConvergenceScenarios.cs`, `ConvergenceScenarioTests.cs` | The scenario set and the gate. |
| `ConvergenceSnapshot*.cs` | Export (the operator's generator, run through Npgsql), load, and the spec guard. |
| `IntegrityMechanism.cs`, `IntegrityEntryPoints.cs` | The mechanisms, and every engine entry point classified (found by reflection). |
| `IntegrityEras.cs`, `IntegrityEraDerivation.cs`, `EraFixtures.cs` | The eras, how each is recognized in data, the schema columns that open them, and their fixtures. |
| `IntegrityEraMatrix.cs` | Mechanism x era: a test link, "cannot occur, because", or a counted gap. |
| `scripts/integrity/` | `convergence-snapshot-tables.json` (the one table list), `convergence-snapshot-export.sql` (the generator), `Export-ConvergenceSnapshot.ps1`. |

## Rules that are easy to get wrong

- **Every scenario asserts `ConvergenceVerdict.Converges`** (sealed to the origin's head, nothing sealed over, liveness
  clean), and is red until its fixes land (owner's decision on #3010). The harness branch merges with the fixes that turn
  it green; keep it mergeable with the fix branches (plain merges, no rebase). Each scenario names the issues it waits for
  and what the harness reports today.
- **Sealed over a difference** includes an event the seal passed that nobody positioned, placed or excluded (#3014):
  on a sealed pair, a blocker the census could not position. A blocker positioned at or above the seal was not passed
  by it (`ConvergenceVerdict.Of`, `ConvergenceVerdictTests`); counting those too read a pair sealed to its sealable head,
  with an open epoch above it, as sealed over.
  **AskedPastTheBound** and **EscalatedMoreThanOnce** (#3015) and **DuplicateAskWithinACycle** (#3016) are liveness
  failures like the rest.
- **A drill-down that names no stream is its own finding** (`DrillDownNamedNoStream`, #3037): a pair that did not seal,
  whose consumer drilled down to stream level in the run's last cycles while no repair, position ask or whole-stream
  ask named anything. The type fold and the stream folds disagree with nothing to show for it (the signature of #3034
  and #3037); the census alone reads it as `Unexplained`. The rule is `ConvergenceRunner.DrillDownTally.NamedNoStream`.
- **The cycle is the whole engine**: the workers, every era-settling maintenance step, archive restore and stream
  disposition on both sides, and the wire through the integrity delivery queue (`IntegrityDeliveryWorker.DrainOnceAsync`).
  A side can archive to an in-memory object store (`ConvergenceObjectStore`) through the real coordinator.
- **Run as a host runs.** The origin's checkpoints go through its real `IntegrityCheckpointWorker` to the consumer's
  `IntegrityCheckpointReceptor` (that is how owned domains reach the misattribution correction); emitted events carry
  a first hop naming the writer on the wire envelope (`event_data.h`, which the emit chain stores; outbox metadata
  hops are dropped); metadata distillation runs so restoration can read routes; the consumer keeps one
  `IntegrityAuditWorker` across cycles so `FullSweepEveryNthAudit` counts. Bypassing any of these produced verdicts a
  deployed pair never reaches.
- **A quiet origin sends nothing** (#3497). An origin's checkpoint worker publishes only when its window counts an event the
  origin wrote, or at the heartbeat, so a scenario must not expect a checkpoint to arrive just because a cycle ran. The
  consumer's delivery drain rechecks its own pending gaps one checkpoint interval after it first saw them
  (`RunDeliveryDrainsAsync` runs the drains with nothing new on the wire), and what the recheck asks for leaves through the
  same wire. `RestartConsumerAsync(forgetGaps: true)` restarts the consumer with the gap tracker a new process has: empty,
  loaded from the store.
- **An empty bundle is still reconciled** (#3052). The inbox worker commits a redelivery bundle that carries no event and
  reconciles it; answers that name what they cannot bring (#2703's types not served, #3052's purged streams) arrive that
  way. The harness's consumer store returned before the reconcile when a bundle had no rows, so such answers never
  reached the ledger.
- **The wire runs one way, except the reverse path** (#3246). `TwoServiceHarness.SendBackToTheOriginAsync` sends events
  the consumer holds back to the origin as a consumer before #2032 answered a repair: one redelivery bundle naming the
  consumer, received through the origin's real `InboxDispatchWorker` and its claim's emit chain. A scenario that uses it
  sets `ConvergencePair.OwnHistoryStaysOwn`, so the census names any of the origin's own events its store ends holding as
  received from the consumer (`OwnEventHeldAsReceived`). Copies an earlier release stored there are an era, written by
  `EraFixtures.ShipCopiesBackToTheOriginAsync`, and that pair leaves the flag off.
- **Era fixtures write what the earlier release wrote, whole** (#3037). `ArchiveBeforeCutsCarriedTheirDigestAsync` once
  only zeroed the carried columns, leaving the events in the bucket and in their epochs' removed rows: a shape no release
  wrote, which double-counted on restore. A pre-460 archive removed the buckets, recorded nothing removed and refolded
  the epochs; the fixture now undoes exactly what the current archive carried. The reachable cousin of that shape (carried
  detail rolled off, `RollOffCarriedDetailAsync`) has scenarios of its own.
- **Count asks kind by kind.** A cycle's asks are each kind's list past that kind's count before the cycle. Skipping a
  combined list by its total recounted earlier requests as new and fabricated the #3016 duplicates.
- **A replayed origin owns the namespaces it wrote.** With owned domains an origin reports only types inside them
  (#2814); renamed snapshot types outside a configured namespace make every answer empty and the consumer seal over
  what it never compared. Domain claims are not exported.
- **Snapshots: only anonymized ones may be committed** (option C). The anonymized export remaps ids and times, recomputes
  stream digests over the remapped ids, and refuses, naming what blocked it, when a value cannot be recomputed under a
  remap (carried folds, buckets folding events not held, sealed epochs, removed-history folds, derived composite-child
  ids, other folds). Those shapes live in synthetic scenarios. A raw export (`-Raw`) is local diagnosis only; a guard
  fails if one is added to the repository.
- **Drive mechanisms through their own entry points**, never by calling SQL in a chosen order. A new mechanism is a new
  `ConvergenceStep` plus its `IntegrityEntryPoints` row; the guard fails on an entry point nobody classified.
- **Churn versus heartbeat.** A column that moves while nothing progresses (attempts, answer counts, ask times, walk
  cursors, and a walk's row rewritten on a lap that asks nothing, which the owner ruled a defect) is churn, listed per table in `convergence-snapshot-tables.json`. A column that changes every cycle by design
  (a checkpoint received, an audit asked) is heartbeat. A new column counts as progress until classified, so an
  unclassified moving column shows as a missing fixed point, never as silence.
- **The audit's scheduled windowed ask is a heartbeat**; every other ask (drill-down, positions, redelivery, narrowing,
  re-check) repeated unchanged at the end of a run is a liveness finding.
- **NOW() is not the injected clock.** Waits the database measures on its own clock cannot be moved; the pair zeroes
  the ones shorter than a cycle (report cooldown, repair back-off), which on a day-long cycle is what the default gives.
- **Model a rewrite by what the engine records** (#3024). A rewrite costs a consumer what its record says it reached: a
  refold of a sealed epoch records the epoch for the types whose bucket changed (`RefoldOriginEpochAsync`), a range rewrite
  its range, a note with a floor only everything above the floor (`RewriteOriginHistoryAsync`). A scenario that means a
  small correction must use the epoch refold; the floor-only note re-verifies the whole history above it by design. A
  rewrite of a type the consumer does not consume goes through the writer's own entry point (`wh_retire_event_types`,
  `reclassify_events_ephemeral`) on streams of that type alone (a mixed stream is refused whole), and the pair is created
  with `consumerKeepsOnlyConsumed`: the harness consumer otherwise keeps everything it receives, which a generated
  consumer registry never does, so it would count a rewrite of a type it does not consume.
- **A short lowering is gone by the census** (#3046). The audit re-verifies from a lowered seal in the same cycle
  (#3024), so a rewrite that lowers a seal by a few positions leaves it back at the head when the census reads it. To
  prove a rewrite lowered nothing, assert the cycle logged no event 61 (the receptor's "history generation changed", the
  guard's own account of a lowering), as `RestoringAnArchivedStreamOfATypeTheConsumerDoesNotConsume_...` does. Archive
  a stream only after the pair has run once: before that its events carry no positions. A stream archived by a release
  before cuts carried (460) is written by hand (`ArchiveAsAnEarlierReleaseDidAsync`), since today's archive carries its
  digest and refuses a stream above the sealed end.
- **A pair run again judges only its own run** (#3292). A test that changes the pair between runs (an operator's
  exclusion, a deploy repair) calls `RunAsync` again, and its cycles are numbered from 1 again. The liveness checks
  read only the lines the run itself logged; reading the pair's whole log counted the first run's warnings, under the
  same cycle numbers, as the second run's.
- **A stream the consumer purged is a cut, as an archive is** (#3289). `wh_purge_streams` carries the digest of what it
  removes, and a received event's purge keeps no position of its own, so the census reads the origin's events of a stream
  with the consumer's whole-stream purge marker (`perspective_name = '*'`) as held as cut, not as never received.
- **Archive with the cut gate on** (#2977). An open epoch's count is folded from the live rows, so an event archived out of
  one is counted by nobody: the origin answers a window over it as quiet, and a consumer that never received it seals over
  it. A host cannot get there, because the cut gate (`integrity_cut_waits_for_seal`) refuses such a cut while sealing runs.
  A scenario that turns the gate off to archive sooner can, and then reads as an engine defect. Have the origin write one
  more published event (an unpublished one has no commit sequence, so it moves no head), close the epochs, and archive
  under the gate, as `ThreeServiceArchivedEdgeCaseTests` does.
- **A cut held for good is a missing fixed point** (#3416). The disposition step retries a refused cut every cycle, so the
  held row's refusals and the stream's due time keep moving and the run ends `NoFixedPoint`, though the pair is sealed.
  It shows only when a stream is due from the first cycle and the cut gate is on (`EraFixtures.EndOnConsumerAsync`): with
  the default seven days of grace the pair goes quiet before the stream falls due, and the run ends converged.
- **No hand-written JSON or type names.** Contracts are real records in `ConvergenceContracts.cs`; names come from
  `TypeNameFormatter`.
- **A scenario's types must sit in the origin's owned domain** (#3236). The harness origin owns the convergence namespace
  (`OriginOwnedDomains`), and an origin with owned domains reports only the types inside them (#2814), so a contract
  declared elsewhere (the SQL tests' `SupersedingProbeEmbedded`) is compared by nothing and its scenario converges
  whatever the engine does. Declare the contract in `ConvergenceContracts.cs`. `ConvergencePair.CreateAsync` refuses a
  consumed type outside the owned domains, naming it (`ConvergencePairOwnershipTests`); the superseding-history era was
  written that way until round 19.
- **A stored sealed fold is read only by a window that covers its epoch whole** (#3236). A window starts one past the seal
  and positions start at 1, so with `MaxAuditWindowSequences` equal to the epoch width no window covers an epoch whole and
  every answer is folded from the rows: a stale stored fold is never seen. A scenario about stored folds uses a window
  several epochs wide, as a deployed window is, and keeps its history out of epoch 0.
- **Replays end every object on its last word.** An era fixture that replays migrations on a store that never ran them
  replays them as the runner would (`MigrationRedefinitionClosure`, as `EraFixtures.DigestRepairUpgrade` does), never a
  hand list: a later migration redefining a replayed function is otherwise left out, and the harness runs a definition
  production does not (`EraFixturesUpgradeReplayTests`).

## Adding things

- **A scenario:** a builder in `ConvergenceScenarios` composed from `EraFixtures`, plus its entry in `All` with the issues
  it waits for and what the harness reports today. Run it once; the failure prints the report.
- **An era:** an `IntegrityEra` value, its `EraDefinition` (boundary, what was written, a recognizer or the census kinds,
  a fixture), its fixture in `IntegrityEraFixtureTests.Fixtures`, and a matrix row. Every era has a fixture and the
  matrix records no gap; an era that needs a declared catalog gets one through `ConvergencePair.CreateAsync`. A new column on a history
  table must name its era in `IntegrityEraDerivation`.
- **A mechanism:** an `IntegrityMechanism` value, its entry points, a step or wire route, and a cell in every matrix row.
- **A table:** classify it in `convergence-snapshot-tables.json` (exported with a scrub kind for every text column, or
  left out with a reason). The spec guard reads the migrated schema.
