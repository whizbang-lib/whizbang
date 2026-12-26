# Dapper Postgres tests: parallel by default, copied from a template

`tests/Whizbang.Data.Dapper.Postgres.Tests` follows the EF Core project's rules
([efcore-test-parallelism.md](efcore-test-parallelism.md), rules 1 to 8 and "How TUnit schedules the three kinds"),
since #2725. This file records what is specific to the Dapper project: its template, its classification, its guards and
what the change measured.

## What was wrong

Two things, both growing with every pull request:

1. **Every derived class serialized on one key.** `PostgresTestBase` carried `[NotInParallel("PostgreSQL")]`, so its
   134 derived classes ran one at a time, and 34 more classes held the same key directly. That is what the EF
   Core project did before #2069.
2. **Every test migrated an empty database from scratch.** `[Before(Test)]` created a database and applied the
   infrastructure schema and every file under `src/Whizbang.Data.Postgres/Migrations` (603 by December 2026), one
   transaction per file: about two seconds per test. Hook time is not in a TRX test's duration, so it showed up as
   gaps between tests.

The CI leg went from 6 minutes (November 1) to 23 to 38 minutes (December 1): the unconstrained tests finished in about
six minutes, then about 800 tests ran one at a time with a steady two-second gap before each.

## The schema template

`DapperSchemaTemplate` builds the base class's schema once per process as a PostgreSQL template database; every
`PostgresTestBase` test gets `CREATE DATABASE ... TEMPLATE` of it through
`PerTestDatabaseFactory.CreateFromTemplateAsync`, which retries the 55006 contention. The mechanics are the EF Core
template's (`EFCoreSchemaTemplate`, #2167):

- **What is applied, and how.** Exactly what the harness applied before, the same way: the schema builder's
  infrastructure schema, the retired-table bootstrap both drivers run before the migrations (#2345), then every
  migration file in ordinal order after the runtime provider's substitutions (`__SCHEMA__`, the migration constants),
  each in a transaction of its own and segmented by `MigrationBatchRegions`. The harness has to apply migrations the
  way the runner does: a migration taking an explicit `LOCK TABLE` fails outside a transaction block (25P01), and a
  file sent whole pushes an unsubstituted size token at the server.
- **Name.** `dptmpl_<hash>`, the hash a SHA-256 over every step's name, kind and text, in order, plus a format version.
  Unlike the EF Core template, nothing is applied that the hash does not see, so a finished template under the name is
  current and there is no probe. Worktrees with different migrations sharing one container keep separate templates.
- **Concurrency.** One build per process (`TemplateGate`, which does not remember a failure). Across processes, a
  session advisory lock keyed by the template's name, on a connection without pooling. The schema is applied in a
  scratch database (`dptmplbuild_...`) and renamed to the template's name only when complete; a database under the
  name that is not a template (a build stopped between its rename and being marked) is dropped and built again. The
  template refuses connections (`ALLOW_CONNECTIONS false`).
- **Per-database values.** A copy shares every row the template has, so the two values a migration seeds per database
  are renewed in each copy: `wh_service_config.service_id` and the `archive_database_id` row of `wh_settings`.
  `TwoMigrationsFromScratch_DifferOnlyInWhatACopyRenewsAsync` migrates two empty databases and compares every column,
  date and time columns left out; what differs must be exactly the renewed columns. A new migration that seeds a
  random value fails it until the template renews that value too.
- **Leftovers.** A failed build drops its scratch database. Every use stamps the template's database comment with the
  database clock; the run's other `dptmpl_` templates unused for a day are dropped.
- **Relation OIDs repeat.** Every copy of the template has the same relation OIDs, so a read of `pg_locks` by `relation`
  alone matches a sibling's lock on its own copy of the table. Rule 8 (name the database) is not optional here.

Fixtures that test the schema initializer itself still migrate an empty database through `PostgresSchemaInitializer`;
that is what they test, and each says so on `SchemaTemplateGuardTests`' list. A fixture that only needs the migrated
schema derives from `PostgresTestBase`: #3174 was `ClrTypeNameNormalizerParityTests` migrating an empty database in its
own setup hook on Npgsql's default timeouts, which failed a test before its body ran (TUnit reports a failed
`[Before(Test)]` as 0 ms) on a busy build server. It and four more fixtures that only read the migrated schema moved to
the base class, and every fixture's teardown drops its database through `PerTestDatabaseFactory.DropAsync`.

## Classification (#2725)

Every file of the project was scanned mechanically (grep over the sources, every hit read) for: `[NotInParallel]`,
process-wide registries and their `Register`/`Clear`/swap calls, static properties assigned by tests, `AppContext`
switches, environment variables, Dapper `SqlMapper` global state, meter and activity listeners, cluster-wide SQL
(`pg_stat_activity`, `pg_locks`, roles, `ALTER SYSTEM`, `ALTER DATABASE`), raw `CREATE DATABASE`, ports, files and
wall-clock assertions. Classes that create their own databases or none at all were included.

| Outcome | Classes | Why |
|---|---|---|
| Parallel, no key | all others | own database; nothing process-wide another test can disturb |
| `PerEventApplyHooks.Registry` | 2 | `DapperPostgresPerspectiveStoreTests`, `DapperPerspectiveStoreBranchCoverageTests` swap the process-wide apply-hook registry; a racing swapper's restore would leave the other's hook installed |
| `SplitPhysicalFieldRegistry.VectorModel` | 1 | `DapperSplitPhysicalFieldReloadTests`: its tests register different split maps for one test-local model |
| Runs alone (one test each) | 5 tests | lowers the static `PostgresSchemaInitializer.MaxBatchPasses` every initializer reads; clears the stream group registry every maintenance cycle reads; registers a payload in the add-only `PerspectiveRegistryPayloads` every later host start reconciles (alone and last, so no other test's database gets it); two `PostgresConnectionRetryTests` assert an unscaled one-second wall-clock budget |
| Kept on the blanket key | 0 | |

Keys dropped as sharing nothing but the container: `PostgreSQL` (34 classes directly, three of which now hold the
named keys above, and 134 through the base),
`DapperTableMaintenance`, `DapperSchemaInitialization`, and the self-named keys on `DapperDiscardPendingMessagesTests`
and `DapperStreamsWithPendingMessagesTests`. `PerspectiveRegistryPayloads` on `DapperPerspectiveTableRenameTests` went
too: it passes its payloads explicitly and never reads the static registry.

Not hazards, checked: every meter listener filters by its own instrument, meter, factory or `AsyncLocal` flow; the
activity listener filters by database; `ProcessingModeAccessor`, `RebuildArchivedDataAccessor`, `ScopeContextAccessor`
and `Activity.Current` are `AsyncLocal`; the physical-field and member-default registrations are for test-local models
(nested types), registered the same way every time; created roles carry a random suffix; `pg_stat_activity` reads
filter by `datname` or `pid`; advisory locks are per database; `NpgsqlConnection.ClearAllPools` only closes idle
pooled connections; the unreachable endpoints are port 1.

Nineteen fixtures issued their own `CREATE DATABASE`; they create through `PerTestDatabaseFactory`. One exception stays,
on the guard's reasoned list: `SharedPostgresContainerIntegrationTests` creates the database the container's per-test
connection string names, which is the API under test.

## Capacity

`PostgresContainerLimit` is 8, the EF Core budget: 20 connections per running test, two processes per container and 100
spare, 8 x 20 x 2 + 100 = 420 of the container's 500. It was 15 (700, more than the container has), with a comment
from when every test started a container of its own. On a build server a Dapper run can share the container with an EF
Core shard, and the sum still fits.

The budget is held, not assumed: `PostgresTestBase` caps each test's pool at `PostgresContainerLimit.CONNECTIONS_PER_TEST`
(#3175). A test with more concurrent calls than that waits for a connection of its own; before, one test of a hundred
concurrent calls opened a hundred connections at once. Npgsql bounds that wait by the connection string's `Timeout`
(15 seconds by default), so a test whose calls outnumber its connections sets `Timeout = 0` and lets its own timeout
name a hang.

## Enforcement

| Guard | Fails when |
|---|---|
| `TestIsolation/ParallelismPolicyGuardTests` | the base class serializes; any test holds the retired `PostgreSQL` key; a `[NotInParallel]` line has no reason; a class that serializes has a member that serializes too (TUnit ignores the member's keys); the assembly limit is missing; the live container's `max_connections` cannot hold the limit |
| `TestIsolation/SchemaTemplateGuardTests` | the base class stops copying the template, applies the schema or migrations itself, or creates an empty database; a fixture creates an empty database and runs the schema initializer on it without being on the reasoned list of fixtures that test the initializer's pass (#3174), or the list names a fixture that no longer does |
| `TestIsolation/BaseClassDatabaseOriginTests` | a base-class test's database lacks the current template's marker |
| `TestIsolation/ScratchDatabaseLifecycleGuardTests` | a fixture issues its own `CREATE DATABASE` or `DROP DATABASE` without being on the reasoned list (which only shrinks); drops go through `PerTestDatabaseFactory.DropAsync` (#3174) |
| `Containers/DapperSchemaTemplateTests` | the template's steps, fingerprint, build, reuse, race, failure cleanup, sweep or per-copy values regress |

## Measured

The whole project, `dotnet run -c Release` from the first test to the summary, December 2026. Before: develop at
`3a21bbab5`, 1,796 tests. After: this change, 1,823 tests (the 27 new ones are the template's and the guards'), five
runs, all passing.

| Host | Before | After |
|---|---|---|
| Mac mini (M2, one slot) | 29 min 02 s | 3 min 55 s, 3 min 43 s |
| Build server slot (6 CPUs, beside another slot's work) | not run | 7 min 46 s, 8 min 44 s, 9 min 02 s |

A test's setup, measured on the Mac mini with nothing else running: a copy of the template took 31 to 64 ms (and its
drop 6 ms), where migrating an empty database from scratch took about 2 s (two, with every column read back, in 4.46 s).
The template itself is built once per process, those same 2 s, and reused by later runs while the migrations are
unchanged.

Sharding the Dapper project was deliberately not part of #2725: re-measure the CI leg and shard through
`scripts/Measure-TestShards.ps1` only if it is still the slowest suite.
