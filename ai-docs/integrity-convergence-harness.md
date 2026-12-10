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

`tests/Whizbang.Data.EFCore.Postgres.Tests/Convergence/` (Integration, Shard5; it runs in the merge queue, not in PR CI).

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

- **A scenario records the verdict it reaches today.** One whose fix has not landed records the blocker its issue names
  (`ConvergenceVerdict.StopsAt(...)`). The change that fixes it flips the expectation to `ConvergenceVerdict.Converges`
  in the same pull request. Never weaken a verdict to make the suite green; a verdict that moved without a fix is news.
- **Drive mechanisms through their own entry points**, never by calling SQL in a chosen order. A new mechanism is a new
  `ConvergenceStep` plus its `IntegrityEntryPoints` row; the guard fails on an entry point nobody classified.
- **Churn versus heartbeat.** A column that moves while nothing progresses (attempts, answer counts, ask times, walk
  cursors) is churn, listed per table in `convergence-snapshot-tables.json`. A column that changes every cycle by design
  (a checkpoint received, an audit asked) is heartbeat. A new column counts as progress until classified, so an
  unclassified moving column shows as a missing fixed point, never as silence.
- **The audit's scheduled windowed ask is a heartbeat**; every other ask (drill-down, positions, redelivery, narrowing,
  re-check) repeated unchanged at the end of a run is a liveness finding.
- **NOW() is not the injected clock.** Waits the database measures on its own clock cannot be moved; the pair zeroes
  the ones shorter than a cycle (report cooldown, repair back-off), which on a day-long cycle is what the default gives.
- **No hand-written JSON or type names.** Contracts are real records in `ConvergenceContracts.cs`; names come from
  `TypeNameFormatter`.
- **Snapshots of real systems never enter the repository.** They are scrubbed of names and payloads, not of ids.

## Adding things

- **A scenario:** a builder in `ConvergenceScenarios` composed from `EraFixtures`, plus its entry in `All` with the issues
  and the verdict it reaches. Run it once; the failure prints the report; record what the issue describes.
- **An era:** an `IntegrityEra` value, its `EraDefinition` (boundary, what was written, a recognizer or the census kinds,
  a fixture or why none), its fixture in `IntegrityEraFixtureTests.Fixtures`, and a matrix row. A new column on a history
  table must name its era in `IntegrityEraDerivation`.
- **A mechanism:** an `IntegrityMechanism` value, its entry points, a step or wire route, and a cell in every matrix row.
- **A table:** classify it in `convergence-snapshot-tables.json` (exported with a scrub kind for every text column, or
  left out with a reason). The spec guard reads the migrated schema.
