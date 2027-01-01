# Whizbang SQL migrations — read before editing

**Full authoring guide:** the docs site → Contributors → Data engines →
**"Writing SQL migrations"** (`whizbang-lib.github.io` →
`src/assets/docs/contributors/data-engines/writing-migrations.md`). Companion pages:
"SQL function contracts" (which functions each engine must provide) and
`operations/infrastructure/migrations` (how the applier tracks/re-runs them).

These `.sql` files are the **single source of truth**, embedded and shared verbatim by *both*
runners — Dapper (`PostgresSchemaInitializer`) and EF Core (generated
`EnsureWhizbangDatabaseInitializedAsync`). They run on **every startup** (SHA-256 hash-skip on
unchanged); each runs in a **runner-managed transaction**. **Every change goes in a new migration**,
fixes included: never edit a migration that has shipped, because a database that already ran a file
never runs it again, so an edit reaches new databases only. CI refuses the edit (the
`migrations.edited` review check). To change a function, add the next-numbered file that redefines it
whole (rule 5).

## The rules, in one screen

1. **Idempotent** — `CREATE OR REPLACE FUNCTION`, `CREATE TABLE/INDEX IF NOT EXISTS`,
   `ADD COLUMN IF NOT EXISTS`, `DROP ... IF EXISTS`, `INSERT ... ON CONFLICT`. Never a bare
   `CREATE TABLE`/`CREATE FUNCTION`/`ADD COLUMN`/`CREATE INDEX`.
2. **ORM-agnostic** — plain PostgreSQL + the `__SCHEMA__` placeholder only. No EF/ORM DDL.
3. **Schema-qualify — always, everywhere (the one that bites)** — every framework object is
   `__SCHEMA__.wh_*`. There are **no shared public objects**; a bare reference is always a bug.
   **This includes inside `$$…$$` function bodies**, top-level DDL, index targets and
   `COMMENT ON`. Never rely on a runner to qualify a bare name for you:
   - the **Dapper** runner does exactly one thing, `sql.Replace("__SCHEMA__", schema)` — it never
     auto-qualifies anything, in bodies or at top level;
   - the **EF Core** runner additionally qualifies a *hard-coded list* of legacy table names
     (`MigrationSchemaQualifier`) wherever SQL names an object (top-level code and the inside of
     every `$$` body alike), but **never inside a string literal, quoted identifier or comment**,
     where the same letters are a value. Before that rule it rewrote literals too, so
     `table_name = 'wh_inbox'` became `table_name = '"svc".wh_inbox'`; see rule 14. Every other
     name it leaves alone.

   A bare ref therefore resolves through the connection's `search_path`, which defaults to
   `"$user", public`. At migration time the object is *created* in `public`; at runtime a bare ref
   inside a function body silently *reads* `public`. Both are invisible on a single-schema
   deployment, where `__SCHEMA__` **is** `public` and the two forms are indistinguishable — which
   is why this survives local testing and CI and breaks only for consumers who partition by schema.

   `wh_settings`, `wh_log`, `wh_dead_letters` and `wh_dead_letter_summary` were bare until migration
   105 and were long described here as "shared public objects". They were not a design: they were
   written without the prefix that migration 000 had already established, and the rule was authored
   afterwards to describe the result. Sharing them is not benign — `wh_settings.setting_key` is the
   primary key, so co-located services cannot hold different values for `debug_mode` or any
   retention knob. Locked by `MigrationSchemaQualificationTests` and `Lint-MigrationSql.ps1`.

   Note the two runners also substitute `__SCHEMA__` **differently** — Dapper injects the raw name,
   the EF Core generator injects the quoted form (`"myschema"`). Anything that consumes the
   placeholder as *text* rather than as an identifier must tolerate both (see 105, which resolves
   the schema via `regclass` instead).
4. **Naming** — tables always `wh_`; the 11 contract functions keep their fixed unprefixed names
   (see SQL function contracts); *new* functions get `wh_`; internal helpers get a leading `_`.
5. **Modify a function = `CREATE OR REPLACE` the whole thing**, copied verbatim + the delta
   (Postgres has no partial-alter). Use `SELECT __SCHEMA__.drop_all_overloads('fn')` first if the
   signature changed.
6. **Data (not schema) migrations** gate on a `wh_settings` version marker, not the file hash
   (e.g. `063`).
7. **Runtime safety** — `SECURITY INVOKER` (default), `SET timezone='UTC'` for time-sensitive
   functions, `debug_mode`-guard destructive maintenance, `pg_notify`/advisory locks are the
   established primitives.
8. **Ordering** is **by the number the filename starts with, then by the whole filename**
   (`MigrationFileOrder` at run time, `MigrationResourceOrder` in the EF Core generator). A number past 999
   simply has four digits (`1006_...` runs after `993_...`); keep the 3-digit prefix zero-padded below 1000, keep
   it **unique** (the collisions that shipped before `MigrationNumberUniquenessGuardTests` keep their filename order and are
   listed there; a new one fails that test), and never renumber a shipped file except through `MigrationFileRenames`, which
   carries a database's ledger row over to the new name so the file is not applied again (1176 was renumbered 1177 so).
   It was lexicographic on the whole filename until 4-digit numbers arrived, which put `1006_` between `099_` and
   `100_`; every 3-digit number is zero-padded, so no shipped file moved. Anything that lists migrations in order
   uses the one rule and matches a number as `(\d{3,})_`, never `(\d{3})_` or the first three characters
   (`MigrationOrderSourceGuardTests`).
9. **Header block** (`-- Migration / Date / Description / Dependencies`) + `COMMENT ON`. Exemplar:
   `050_WhDeadLetters.sql`.
10. **Connection `search_path`** is defense-in-depth, not the contract — never rely on it alone
    (pgbouncer/Aspire/pooled EF connections strip it). Rule 3 is what makes the SQL correct.

11. **Same-object chains re-run automatically (redefinition closure)** — several files may
    redefine one object over time (the store procedures, the emit chain). When the ledger re-runs
    ANY file (new or hash-changed), it automatically re-runs every LATER file defining the same
    SQL objects, so the database always ends on each object's last-word definition. Object lists
    are extracted from each file's `CREATE`/`ALTER`/`DROP` statements; files whose definitions
    hide in dynamic SQL (or that define nothing) MUST declare them explicitly with a
    `-- Objects: name1, name2` (or `-- Objects: none`) header — a regression test fails any file
    that neither parses to an object nor declares one. The older convention of manually
    hash-bumping the last-word file still works but is no longer load-bearing; "Re-run note"
    comments are documentation now, not the mechanism.

12. **Shared literals are constants** — a literal more than one migration or function needs (the empty
    stream id, the envelope's JSON field names, the work-category names, the instance application-name
    prefix) is defined once in `Migrations/constants.txt` and written in SQL as its token
    (`__EMPTY_UUID__`, `elem->>__ENVELOPE_FIELD_MESSAGE_ID__`). The value is substituted at apply time on
    the same path as `__SCHEMA__` (the runtime provider, the embedded-migration path a generated DbContext
    executes, and the drift comparison against deployed bodies), so a function copied forward under rule 5
    cannot carry a mistyped copy. Values are SQL fragments, quotes included; add a cast in the SQL where one
    is needed. The lint fails a migration numbered 148 or later that writes one of the values raw or writes a
    token the file does not define; `MigrationConstantsTests` fails the build for any migration.

13. **A function links to its docs and its tests** — SQL is code and follows the same standard as the
    rest of the repository. Every function a migration defines or replaces carries `<docs>` and
    `<tests>` in a comment immediately above it, the same tag names and the same `path:method` form
    the C# types use:

    ```sql
    -- <docs>fundamentals/work-coordinator/store-outbox-messages</docs>
    -- <tests>tests/.../StoreProbeCostScenarioTests.cs:StoreProbe_DrainedStream_AnswersAsync</tests>
    ```

    Multiple `<tests>` lines are fine, as in C#. **Ownership is per FUNCTION, not per migration**: a
    function persists across many migrations under rule 5, so its links belong at whichever definition
    site is newest, and requiring them at every site is what keeps that true without anyone tracking
    it. **Only name a test you have confirmed reaches the function** — a link to a test that does not
    exercise it reads as coverage and is worse than an admitted gap, which is why the lint validates
    the target exists and never forgives a broken link even for a baselined function. When a function
    genuinely has no docs page, say so and list it rather than inventing a path; a missing page is a
    real gap. The lint baselines the 263 definitions that predate the rule in
    `scripts/migration-sql-docs-baseline.txt`, and that list can only shrink.

14. **A catalog lookup names its own schema**: a guard that asks `information_schema` or `pg_*`
    whether a column, table or index already exists must ask about the schema its DDL alters, and so
    must a function that finds tables at run time. Write the schema as
    `replace('__SCHEMA__', '"', '')` (or reach the table through `to_regclass('__SCHEMA__.wh_x')`),
    never as:
    - `current_schema()`: that is the **caller's** `search_path`, and on a pooled runtime connection
      (and the EF Core driver's) it is `public` whatever schema the service owns;
    - `'__SCHEMA__'` compared as text: the EF Core driver substitutes the **quoted** form
      (`'"svc"'`), which no catalog row equals;
    - a lookup by name alone: in a shared database it answers for another service's table.

    Each of these makes a guard read "not there yet" on a named-schema EF Core service. On an empty
    database that is true, so every first run passes; on a re-run (the ledger re-runs a file whose
    hash changed) the guarded DDL fails (`ADD COLUMN` raising 42701) or a repair silently never runs.
    Prefer `ADD COLUMN IF NOT EXISTS` (rule 1) to a catalog guard where one will do.

    Files that shipped before this rule are not edited. Their guards are made correct by the EF Core
    runner, which runs every migration (and the bootstrap regions) with `search_path` set to the
    migrated schema (`MigrationSearchPath`), so `current_schema()` inside a migration is that schema;
    on the Dapper driver it already is, because that driver takes its schema from `current_schema()`. A run-time function is not covered by that, because it runs later
    on a pooled connection, so a function whose latest definition asks the caller's schema is
    redefined whole in a new migration (`213` did this for the seven that did). Locked by
    `MigrationSchemaQualificationTests` (new files: no `current_schema()`, no `'__SCHEMA__'`
    compared as text, every `information_schema`/`pg_indexes` lookup names its schema; every
    function's latest definition names its own schema) and by `NamedSchemaMigrationReplayTests`,
    which re-runs every migration over its own earlier run in a named schema with the default
    `search_path`.

15. **A new column never relies on a default PostgreSQL does not write**: `ADD COLUMN ... DEFAULT <constant>` leaves the
    rows already there without the value and keeps it in the catalog (`pg_attribute.atthasmissing`), and pg_squeeze
    indexed such rows as empty (#3442). Add the column empty, `ALTER COLUMN ... SET DEFAULT` for new rows, fill the older
    rows in small batches (each its own transaction, from a maintenance step when the table can be large), and only then
    `SET NOT NULL`, over a validated `CHECK (... IS NOT NULL)` so the table is not scanned under the exclusive lock. Until
    the older rows are filled, code reads a NULL as the default. Locked by `MigrationAddedColumnGuardTests` for every
    migration after 1836.

**Rules 3, 4, 12 and 13 are enforced** by `scripts/Lint-MigrationSql.ps1` (CI step in the `format`
job). Rule 13's absent-annotation findings are baselined and ratchet down; its broken-link findings
never are.

**Rule 3 is enforced** by `scripts/Lint-MigrationSql.ps1` (CI step in the `format` job) — it fails on
any bare `wh_` ref inside a function body. The historical debt has been **burned down to zero**
(baseline empty); the lint now holds it at zero. `-Fix` auto-qualifies flagged refs; `-UpdateBaseline`
re-baselines after a reviewed change. Remaining known debt: bare **function calls** inside bodies
(e.g. `PERFORM wh_create_schedule(...)` — same class, not yet linted), top-level DDL in `009`/`031`,
function-naming drift (rule 4), duplicate prefixes `040/042/044` (rule 8).
