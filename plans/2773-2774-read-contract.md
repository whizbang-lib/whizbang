# #2773 and #2774: the read-model name is the read contract, and tests that see the real layout

Branch `fix/2773-read-contract`, from develop `e7d1c1fb9`.

Status: #2774 and #2773 implemented on this branch (2026-12-03); D2 revised by the owner to option (c), implemented.
Remaining: the parent session's PR, the Sonar pre-flight and CI.

## Progress

| Step | State |
|---|---|
| Investigation: where perspective tables are created, written, read, swapped and maintained | done |
| PostgreSQL 17 probes of view write semantics (scratch database, results below) | done |
| Design memo (this file) | done |
| Owner decisions D1 to D4 | decided: the recommendation on each |
| #2774: `PerspectiveRowForms` (generated runners register the row they write) | done |
| #2774: generated `CreateWhizbangReadModelSchemaAsync` (framework schema as a held start, then the named models' SQL) | done |
| #2774: `ReadModelSeeder` (EF Core driver; store-prepared rows, binary copy) | done |
| #2774: `StorageLayoutMatrix` (`Whizbang.Testing`) and the #2773 reproduction test | done |
| #2774: docs page `operations/testing/read-model-sql` (docs worktree) | done |
| #2773 migration 897: store rename at the schema pass, contract views, keyed-row move, window close, `__read` alias, swap fence | done (tests in `ReadContractSqlTests`) |
| #2773 generators: DDL and every framework statement on the store, names on the contract, `ExcludeFromMigrations`, `__rw` write view | done (tests in `ReadContractGenerationTests`) |
| #2773 runtime: `PerspectiveStoreNames`, Dapper store and collective names, retention and managed-object names, vector table names | done |
| #2773 heartbeat marker `read_contract_level` and the `read-contract-window` maintenance step | done |
| #2773 consumer EF scaffolds leave read models alone (D4) | done (`ReadModelMigrationsTests`) |
| #2773 matrix test flipped: a raw query of the read model reads every row and vector under every layout | done |
| #2773 docs page `fundamentals/perspectives/read-contract`, vector-fields updated, changelog | done |
| Fixes found by the suites: a caller naming the read model writes its store (EF Core writer, Dapper store, collectives, manual-storage setting); column type rewrites drop and redefine the views; the window closes with the owner's rights (data-only role); a hand-dropped declared object forgets the read model's schema hash | done |
| Full suites green: EF Core Postgres 12676, Dapper Postgres 1878, Generators 4704, Testing integration 27, Core unit perspectives 2359, messaging 3886, workers 3656, component 5206, partitioning 114 | done |
| D2 revised (owner, 2026-12-03): option (c), the opening waits for an earlier release's rebuild in flight | done (`ReadContractSqlTests.Open_WaitsForAnEarlierReleasesRebuildInFlight_AndALaterStartCompletesItAsync`) |

## What was verified (PostgreSQL 17, pgvector image)

1. A view that is `SELECT * FROM store` (one FROM item, every column a plain reference) is automatically updatable,
   including `INSERT ... ON CONFLICT (id) DO UPDATE`, `UPDATE` and `DELETE`. Correction (2026-12-03, found by the
   integration tests): `COPY ... FROM` into a view is refused ("cannot copy to view") unless it has an INSTEAD OF INSERT
   trigger. No writer copies into a read model's name (a rebuild's staging load copies into its shadow table), so the
   window still keeps every earlier-release write. The store's own
   triggers (the shared-vector `BEFORE` trigger) fire on the rewritten statement.
2. A view with a row-level `INSTEAD OF INSERT` trigger refuses `INSERT ... ON CONFLICT`
   (`there is no unique or exclusion constraint matching the ON CONFLICT specification`), whatever the trigger does.
   This holds for the plain view too once a trigger is attached.
3. A view with a `LEFT JOIN` (two FROM items) is not automatically updatable: `INSERT`, `UPDATE` and `DELETE` all need
   an `INSTEAD OF` trigger, and by (2) no `ON CONFLICT` write can reach it at all.
4. A statement-level `BEFORE` trigger on an automatically updatable view does not fire; the write succeeds. The only
   way to make a write fail loudly is a row-level `INSTEAD OF` trigger that raises, or a view that is not updatable.
5. On a view: `CREATE INDEX` and `ALTER TABLE ... ADD COLUMN` error, `ANALYZE` warns and skips, `TRUNCATE` errors,
   `CREATE TABLE IF NOT EXISTS <view name>` is a silent no-op, and `ALTER TABLE <view> RENAME TO ...` succeeds.

## Where perspective tables live today

| Concern | Where |
|---|---|
| Name rule | `PerspectiveTableNaming` (generators); `wh_per_<model>` or `[PerspectiveTable]` |
| DDL, EF Core driver | generated `DbContextSchemaExtensionTemplate` steps, one per table, plus `ManagedSchemaPlanner` indexes |
| DDL, Dapper driver | `PerspectiveSchemaGenerator` output run by `PostgresSchemaInitializer` |
| EF Core mapping | `EFCorePerspectiveConfigurationGenerator`: `ToTable(wh_per_<model>)`, or `ToTable(<t>__read)` plus the `Whizbang:PerspectiveTable` annotation when a field is shared (#2629) |
| Framework SQL table lookup (EF Core) | `PerspectiveRowTables.TableOf` (7 callers: version SQL, collective row table, the four stored-form rewrites, shared vector search) |
| Writers | EF Core change tracker (`BaseUpsertStrategy`, `EFCorePostgresPerspectiveStore.FlushAsync`), set-based write sink, Dapper store, collective appliers, rebuild `COPY` into a shadow |
| Rebuild | `PostgresPerspectiveTableSwapper`: `CREATE TABLE shadow (LIKE live INCLUDING ALL)`, then renames |
| SQL functions addressing rows by registry `table_name` | 46 migration files (reap, TTL, caps, eviction, ephemeral, purge, archive, maintenance, statistics, collective heads, shared-vector conversion and sweep) |
| C# SQL naming a perspective table | 29 files outside the generators |
| Shared vectors | migrations 770 to 772: vector table, `c_hash`, sharing trigger, `<t>__read` view with a write-through `INSTEAD OF` trigger, conversion states, reclaim sweep |

## Proposed shape

### Names and the view

- The physical table becomes `wh_per_<model>__store` (through `PostgresIdentifiers.WithinLimit`, so a long manual name
  stays within 63 bytes). Side tables keep their names but are keyed off the store.
- `wh_per_<model>` becomes a view, owned and redefined only by W!:
  - plain model: `SELECT <every store column> FROM <store>`; the planner inlines it, so it costs nothing;
  - shared-vector model: `SELECT ..., COALESCE(s.c, v.vector) AS c, ... FROM <store> s LEFT JOIN <vectors> v ON
    v.vector_hash = s.c_hash` (one join per shared field; no correlated subquery). Reads in a part-converted state find
    the vector in either place, so every state of the matrix reads the same rows.
  - The `whizbang:<md5>` tag scheme from 770 is reused so the view is redefined only when its definition or the store
    under it changes.
- Once the fleet is uniform (see [Rolling deploy](#rolling-deploy)), each contract view gets a row-level
  `INSTEAD OF INSERT OR UPDATE OR DELETE` trigger that raises
  `Whizbang: wh_per_<model> is a read-only view of a Whizbang read model; write through the framework`.
  W! itself never writes a contract view, so the trigger costs W! nothing.
- `<t>__read` becomes `SELECT * FROM wh_per_<model>` with the same raising trigger, and is documented as deprecated
  for at least one release. It is created for every model that had one (shared-vector models), not for plain ones.

### Writers target the store

- Generators emit two names per model: `ContractName` (the view) and `StoreName`. Every framework SQL statement that
  writes, indexes, analyzes, swaps or reads physically (`TableOf`, the Dapper store, the set-based sink, the swapper,
  maintenance, statistics, storage parameters, retention indexes, DDL) uses `StoreName`.
- The registry's `table_name` is set to the store, so the 46 registry-driven SQL functions act on the store with no
  redefinition; a new `contract_name` column records the view. This is the inversion that keeps the SQL blast radius
  small; anything that globs `wh_per_%` from `pg_class` is filtered to `relkind IN ('r','p')` (already true for the two
  catalog scans found) and audited by a test that enumerates every such scan.
- EF Core: plain rows map `ToTable(StoreName)`. Shared-vector rows are the open point (D3): today they map to the
  write-through `__read` view, because EF Core 10 cannot read a JSON complex property of a row mapped to a table and a
  view at once.
- W!'s own vector search keeps addressing the store (plain fields) or the vector table (shared fields), so the vector
  index stays in the plan; a test asserts the plan uses the index.

### Rolling deploy

The decided mechanism (`INSTEAD OF` triggers on the new view routing old pods' writes to the store) does not work for
the main write path: by fact (2), an `INSTEAD OF` trigger makes every old-pod `INSERT ... ON CONFLICT` upsert fail,
and by fact (3) a `LEFT JOIN` view can carry no upsert at all. What does keep every old-pod write is fact (1):

- Window opens (migration): rename `wh_per_<model>` to the store, create `wh_per_<model>` as the plain
  `SELECT * FROM store` view for every model, shared ones included, with no trigger. Old pods' upserts, change-tracker
  writes, deletes and `COPY` pass through to the store untouched, and old shared-vector pods keep writing `<t>__read`,
  which keeps its 770 definition (re-pointed at the store) during the window. Concurrent old and new writers meet on
  the store's primary key, so no row is lost. During the window raw SQL against a shared model still sees the base
  column, as it does today; the fix lands for those models when the window closes.
- Window closes (every live instance reports the new release, using the liveness rule and heartbeat metadata that
  772's state acknowledgement already reads): shared models' views are redefined with the `LEFT JOIN`, `__read`
  becomes the alias, and the raising triggers are attached.

What the window cannot protect without help (data-loss class, D2):

- An old pod's rebuild swap: `LIKE <view>` builds a shadow with no indexes, and `ALTER TABLE <view> RENAME` succeeds
  (fact 5), so the swap renames the contract view away and puts a real table in its place. New pods keep writing the
  store; raw readers and old pods read the orphan. Silent divergence.
- An old pod restarting during the window runs its schema pass (`ALTER TABLE ... ADD COLUMN`, `CREATE INDEX` on the
  view: errors, so it fails to start) and its registry reconcile, which writes `table_name = wh_per_<model>` back over
  the store name.

### Consumers' own EF Core migrations

W! creates perspective tables itself; it does not need EF Core migrations. But a consumer that scaffolds
`dotnet ef migrations add` over a context holding perspective rows (W! supports that: `WhizbangIdMigrationsModelDiffer`)
would see `ToTable(wh_per_<model>)` become `ToTable(wh_per_<model>__store)` and scaffold a `RenameTable`, which run
against a W!-managed database either fails or fights the view. #2629's `ToTable(<t>__read)` already has this problem
for shared models today. See D4.

## Decisions

Decided by the owner on 2026-12-03, the recommendation on each:

- **D1: (a).** Two steps. The migration makes every read model a plain, trigger-free `SELECT * FROM store` view, so
  every old-pod write lands during the deploy; once the fleet is uniform, shared-vector models get the `LEFT JOIN`
  view and every contract view (and the `__read` alias) gets the raising `INSTEAD OF` trigger.
- **D2: (a).** Only the rename step runs under the standby handshake; eviction fences old pods' rebuilds and restarts
  afterwards.
- **D3: (a).** Today's write-through view stays, under an internal name (`<t>__rw`), as the EF Core mapping target of a
  shared-vector row; only W! writes it.
- **D4: (a).** Perspective rows are `ExcludeFromMigrations()`, with a test proving a consumer's scaffold emits no table
  operation for them.

The options as they were put to the owner follow.


**D1. The rolling-deploy mechanism.** The decided `INSTEAD OF` routing cannot carry `ON CONFLICT` upserts.
- (a) Plain pass-through view for every model during the window, `LEFT JOIN` form and raising triggers when the fleet
  is uniform (above). No trigger cost, every old write lands; shared-model raw reads are fixed at window close, not at
  migration.
- (b) Treat the rename as a breaking migration and use the existing standby handshake: old pods drain and stand by,
  the migration commits, there is no window. Simplest and safest; a bounded, announced pause of old pods.
- (c) Keep `INSTEAD OF` triggers anyway and accept that old pods' upserts fail during the window (they would retry
  into the inbox until upgraded). Not recommended.
- Recommendation: (a), with (b) as the fallback if D2 cannot be fenced.

**D2. Fencing old pods' DDL during the window** (rebuild swap, restart schema pass, registry reconcile).
- (a) Make the migration a standby-handshake migration only for the rename step (old pods stand by just long enough
  to rename; after it they keep serving through the pass-through view, but their rebuilds and restarts stay fenced
  until upgraded through the existing eviction fence).
- (b) An event trigger refusing `ALTER TABLE ... RENAME` and `DROP` on a contract view. Needs a superuser to create,
  which managed PostgreSQL often withholds. Not recommended.
- (c) Accept the risk and document "no rebuilds or restarts of old pods during this upgrade". Not recommended.
- Recommendation: (a), which is in practice D1 (b) for the rename and D1 (a) afterward.

**D3. How W!'s EF Core change tracker writes a shared-vector row** while the contract view refuses writes.
- (a) Keep an internal write-through view (today's `__read` mechanism under a new internal name such as
  `<t>__rw`) as the EF mapping target; the contract view and the `__read` alias raise. Smallest change; an internal
  writable name exists that a consumer could still find.
- (b) Map the row to the store and hydrate the vector on read through the existing physical-field materialization
  interceptor. No writable view at all; lens reads of a shared vector cost one lookup per row read.
- (c) A raising trigger that lets writes through when a session setting is on, set by W!'s connections. Adds a
  statement to a hot path and is bypassable.
- Recommendation: (a) for this bundle; (b) as a follow-up.

**D4. Consumers' scaffolded EF Core migrations.**
- (a) Mark perspective rows `ExcludeFromMigrations()` (W! owns that DDL anyway), with a changelog note that a
  consumer's next scaffold drops them from its snapshot (the scaffold must be checked to emit no `DropTable`, and the
  docs say to delete any such operation).
- (b) Leave the mapping visible and document the scaffolded `RenameTable` as one to delete.
- Recommendation: (a), proven by a test that scaffolds from an old-layout snapshot and asserts no table operation on a
  perspective row.

## D2 finding {#d2-finding}

Found while implementing (2026-12-03): the migrator side of the standby handshake (`StandbyHandshake.RequestAsync` and
`AwaitPeersStandingByAsync`) is not wired into any migration path. Nothing in `src/` calls it, so "only the rename step
runs under the standby handshake" has no mechanism to stand on. What fences an earlier release today, as built:

- **Restarts**: an earlier library that starts after migration 897 is in the ledger stands down at Assess (the rollback
  gate), so it runs no schema pass and no registry reconcile.
- **Serving instances**: once this release serves, the cluster-wide stand-down stops every older instance (signal, or
  the 60 second re-assessment). A rebuild it has already claimed still finishes.
- **Rebuild swaps**: implemented here without the handshake. A swap by a release that calls
  `wh_drop_shared_vector_view` (every release since 770) is fenced in SQL: dropping the views of a name that is a read
  contract raises, and the swap rolls back. Its rebuild of the store (found through the registry, which now names the
  store) works and keeps the contract.
- **Gap**: a release from before 770 (no `wh_drop_shared_vector_view` call in its swap) with `KeepPrevious` set, whose
  rebuild was in flight when the contract opened, renames the contract view away (`ALTER TABLE ... RENAME` succeeds on a
  view) and puts its rebuilt table at the read model's name. Silent divergence until noticed.

**Decided by the owner (2026-12-03): option (c).** Implemented in 897's `wh_open_read_contract`: when the table's
blue-green shadow (`<table>_bg`, shortened as the swapper shortens it) exists and an instance of an earlier release
(live, no `read_contract_level` marker) is live, the opening raises before anything is renamed or created; the start
stops and a later start opens the contract once the rebuild has swapped. A shadow with no earlier release live (left by
a crash) holds nothing back.

Options as put to the owner: (a) wire the migrator handshake for the open step (new production capability: a migration declares it needs
the handshake, the initializer requests standby, waits for live older peers, opens, clears); (b) accept the pre-770 gap
and document "upgrade from a release with shared vectors (770+), or finish rebuilds before upgrading"; (c) have the open
step refuse to rename while any rebuild an older library claimed is running (`wh_operations` / rebuild ledger), retrying
on the next start. Recommendation: (c), small and in SQL, closing the gap for every older release.

## Slicing

The rename touches every writer, so it ships as one bundle with the matrix guarding it, in this order:

1. #2774 helpers first, against today's layout (done): the generated `CreateWhizbangReadModelSchemaAsync`,
   `ReadModelSeeder` (in `Whizbang.Data.EFCore.Postgres`, so `Whizbang.Testing` stays free of EF Core and the helper
   ships to consumers today), and `StorageLayoutMatrix` with the four states. The matrix reaches "unconverted" by
   seeding shared, converting back out, and re-sharing, so it never drops shared objects. A matrix test reproduces
   #2773: a raw `embedding IS NOT NULL` query loses rows under MidConversion and Converted.
2. Migration: store rename, registry inversion, pass-through views, window bookkeeping.
3. Writers and DDL to `StoreName` (generators, EF Core mapping, Dapper, swapper, maintenance, statistics).
4. Window close: `LEFT JOIN` views, `__read` alias, raising triggers.
5. Matrix tests flip: the raw contract query passes in every state; the base-column query fails when converted; the
   write-refusal, concurrent old/new writer and vector-plan tests.
6. Docs: read contract, `__read` deprecated, testing raw SQL with the helpers.
