# The read-only session heal reaches every statement (#3019)

Behind a transaction-mode pooler, another client's session-level `SET default_transaction_read_only = on` makes every
later transaction on that pooled server connection fail with `25006` until the pooler recycles it. The framework heals
it (`src/Whizbang.Data.Postgres/ReadOnlySessionHeal.cs`). This file records why the heal is built the way it is; each
point is a trap a simpler version fell into.

## Every statement is a `WhizbangNpgsqlCommand`

- **The heal lives in the command, so every command must be the framework's.** `WhizbangNpgsqlCommand` is returned by
  `CreateWhizbangCommand()` / `CreateCoordinatorCommand()` / a data source's `CreateWhizbangCommand(sql)`, constructed in
  place of `NpgsqlCommand`, created by `AttributedDbConnection` for Dapper, and created for EF Core by
  `WhizbangCommandCreationInterceptor` (registered in `UseWhizbangFunctions()`).
- **Npgsql's `ExecuteReader`/`ExecuteReaderAsync` are `new` methods, not overrides.** A reader read through a variable
  typed `NpgsqlCommand` calls Npgsql's own method and skips any subclass. `WhizbangNpgsqlCommand` hides them in turn; a
  helper that takes a command and reads it must take `WhizbangNpgsqlCommand` (or `DbCommand`), never `NpgsqlCommand`.
- **Enforced twice.** `BannedSymbols.Npgsql.txt` (wired into the three driver projects) refuses Npgsql's constructor,
  `CreateCommand` on connections and data sources, batches, copies and the hiding reader methods. RS0030 also fires on a
  `<see cref>` to a banned member, so name those in `<c>`. `RawCommandGuardTests` reads the compiled drivers and the
  generated schema extensions (which compile into the consumer, where the list does not apply) call by call.
- **Dapper is the one route the list cannot see**: its methods take any `IDbConnection`. WHIZ614 reports a Dapper call
  whose connection is an `NpgsqlConnection` at the call site; hand Dapper `CoordinatorConnectionScope.Attributed`, a
  `PostgresConnectionFactory` connection or `DapperConnections.OpenForDapperAsync`.
- **The liveness connection stays unattributed** (`WhizbangNpgsqlCommand.Unattributed`): its statements must reach the
  database exactly as written. EF Core's commands are unattributed too, because its own interceptor records them.

## How the retry is shaped

- **Outside a transaction**: one round trip `BEGIN; SET TRANSACTION READ WRITE; <heal>`, then the statement as written
  (a plain clone with its parameters), then `COMMIT` (after a reader, on `ReaderClosed`). The explicit transaction pins
  the server connection across the round trips.
- **Why not a batch with the heal in front**: a batch command cannot hold several statements (Npgsql refuses), and EF
  Core reads each statement's row count by position from `NpgsqlDataReader.Statements`, so any statement placed before
  the caller's shifts the counts (a save reported "affected 0 rows").
- **Inside a transaction** the retry's `BEGIN` meets `25P02` (the caller's transaction failed). The statement cannot run
  again, and a transaction sets itself read-write only before its first statement, so `ROLLBACK; BEGIN; <heal>; COMMIT;
  BEGIN` heals the session while it is still pinned and leaves an empty transaction for the caller to roll back; the
  original `25006` surfaces for the caller's retry (EF Core's generated strategy retries `25006`).
- **EF Core sends a one-row save without a transaction**, so it is healed in place; a save of several rows is a
  transaction and fails once.
- **The heal only resets a default whose `pg_settings.source` is `session`.** Tests that need a data source's own pool
  poisoned use a PG17 login event trigger that calls `set_config(..., false)` for one `application_name`.
- **Nothing on the happy path**: `ReadOnlySessionRouteSqlTests.ASuccessfulStatement_IsSentOnce_AsItselfAsync` counts
  what Npgsql's `ActivitySource` reports sent.
