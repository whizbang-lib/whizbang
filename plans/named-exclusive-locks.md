# Named locks held across a multi-step operation (#1390)

Status: **implementation in progress (2026-12-02), one PR for all of 1.0; see section 17 for progress and section 18 for the worker's decisions.** Earlier status: design, phase 1 (documentation-first). Revision 3 (2026-12-01): per-use contention override (3.1); the tables in 4.6 are created first by the operating-mode PR (whizbang#2713/#2714), whose capability hold is an `operating-mode` holder kind with parked waiters, which also settles D10 as park. Revision 2 (2026-11-20). The owner
asked for the full feature set: five lock kinds, saga locks, Wait mode in 1.0, deadlock detection, and
a defined response to every fault. Awaiting review of the remaining decisions in section 16 before
implementation. Board #1 (1.0 scope, decided 2026-10-20; start confirmed by the owner 2026-11-20).
Migrations from **543** up (542 is held).

The user-facing page will be a docs-site proposal at `proposals/operation-locks`, moving to
`fundamentals/dispatcher/operation-locks` when it ships, written from sections 3 to 13.

## 1. The problem

Some business operations are several messages across several streams (a command, an event, a
family-level record, a set-based update over many read models, a completion signal), and only one of
them, or only a bounded number, may be in flight at a time for a given key. Read-model checks race,
per-stream ordering does not span streams, and a saga starts after its triggering command was
accepted, so it cannot refuse the second one. Applications hand-roll sequence numbers or lock tables,
and each re-solves atomic acquisition, release on completion, waiting, deadlock and recovery when the
holder dies. The library should own all of it.

## 2. What exists today, and what this reuses

Inventory by `git grep` over `src/` for lease, claim, epoch, advisory lock, keepalive, watchdog and the
dispatch seams. Nothing today holds a lock **for an operation** (as opposed to an instance or a
transaction) across messages and services, so this is a new primitive. Every hard part has a
precedent the design copies.

| Existing mechanism | Where | What it gives | Reused how |
|---|---|---|---|
| Duty role assignment (#966) | migration `173_RoleAssignments.sql`, `PgRoleElector` | A row that **is** the holding; a fencing epoch; a lease in **database time**; one-statement vote; `NOTIFY` on release; `wh_assert_role_epoch`; liveness from `wh_service_instances` and `wh_instance_evictions` (`_role_void_reason`) | Holding rows, database-time leases, release `NOTIFY`, the assert contract; the liveness rule is reused unchanged for the session kind (4.5). |
| `DutyGrantKeepalive` (#2127), `PerspectiveRebuildGuard` (#2301) | `Whizbang.Core/Startup`, `Whizbang.Core/Perspectives` | A timer that renews a held lease while a holder does one long piece of work; a rebuild guarded by a duty, not an advisory lock | The session kind's handle renews the same way (4.5). |
| Instance-alive lock | `IInstanceAliveLockSource`, migration 055/204 | Fast death detection of a direct-connected instance | Session holdings are void as soon as their instance is judged dead. |
| Unique emission claims | migration 060, `IClaimedEmissionStore` | One-statement `INSERT ... ON CONFLICT` first-writer-wins; bounded expiry and prune | Statement style for acquire. |
| Multi-stream command runs (#1358) | migration 208, `MultiStreamCommandWorker` | Caller-chosen operation id (`RunId`); work every instance reaches through the database (`NOTIFY` plus poll); the ambient scope captured as a `ScopeDelta` and restored around a later handler call | Operation id; parked-command re-dispatch for Wait (8.3). |
| Saga completion watchdog | `BaseSagaService.TryRecoverViaWatchdogTickAsync`, `StrandedSagaSweepStep` | Progress-aware stall detection; abandonment with an event | Renews and abandons saga-held locks (5). No second stall detector. |
| Saga hooks | `BaseSagaService.TryRunHookAsync`, hook started/completed events | Named steps with a start and a terminal event | The step boundaries for step-range saga locks (5.2). |
| Receptor admission | `Dispatcher.AdmitReceptorAsync`, called from the generated invoker (`Generators/Templates/Snippets/DispatcherSnippets.cs`) on local, cascade and inbox paths, in the receptor's own scope | The one seam that runs before every receptor on every path | Acquire runs right after it (7.1). |
| Message priority | `WorkBucket`, `IPrioritized` | Interactive, Standard, Background, Idle on every envelope | Deadlock victim choice (9.3). |
| Maintenance steps | `IMaintenanceStep` | Bounded periodic work; one failing step never stops the others | Lease reaper, waiter reaper, deadlock scan, purge, gauges. |
| Audit ledger | `SystemEvents/Audit*` | Audited system events | Operator force-release is audited (12). |
| Contract test suites | `Whizbang.Testing/Contracts/*ContractTests` | One behavioral suite against every store | `LockStoreContractTests` (14). |

**Seams that look usable and are not** (recorded so nobody builds on them):

- `IPipelineBehavior<,>` is defined and `CommandAuditPipelineBehavior` is registered, but nothing in the
  dispatch path runs behaviors. Acquire cannot be a pipeline behavior.
- No transaction is shared between a receptor and the outbox write of the events it returns
  (`PublishToOutboxAsync` opens a fresh scope; the only all-or-nothing path is the composite inbox
  path's `DispatchOutboxCollector`). "Acquire commits iff the emission commits" is not free (7.1, D6).
- `CascadeContext.Metadata` is neither copied to child messages nor written to the wire. A grant cannot
  ride the cascade without new plumbing, so endings name their holding by a declared operation id.
- On the inbox path the business receptor runs at `PostInboxInline`; a throw is retried with backoff up
  to `MaxInboxAttempts`.

Rejected as the mechanism: **PostgreSQL advisory locks**, including for the connection-bound kind.
Session locks pin a direct connection per holding (a transaction-pooling front end cannot keep one),
vanish on a restart, and cannot be released or inspected by another instance with any context.
Transaction locks end at commit. The duty work moved off them for these reasons.

## 3. Declaring locks: one definition, typed references

Every lock is **defined once**, as a type, and referenced by that type everywhere. A string name never
appears at a use site, so a typo is a compile error, and kind, ordering, scope and lease are decided in
one place.

```csharp
[LockDefinition("family-activation", Kind = LockKind.Exclusive, Order = 20)]
public sealed partial class FamilyActivationLock;

[LockDefinition("catalog", Kind = LockKind.ReadWrite, Order = 10)]
public sealed partial class CatalogLock;

[LockDefinition("bulk-import-slots", Kind = LockKind.Semaphore, Permits = 4, Order = 30)]
public sealed partial class BulkImportSlots;

[LockDefinition("tenant-rollup", Kind = LockKind.Session, Order = 40, Lease = "00:00:30")]
public sealed partial class TenantRollupLock;
```

- `Name` is the stored identity, explicit so a class rename never orphans holdings (the `[PinnedId]`
  lesson). Unique per compilation unit and across referenced contracts (diagnostic).
- `Kind`: `Exclusive`, `ReadWrite`, `Semaphore` (with `Permits`), `Session`. Reentrancy per operation
  is not a kind; every operation-bound kind is reentrant by operation (4.4).
- `Order`: the global acquisition order (9.1). Required once a definition is used anywhere that can hold
  two locks; diagnostic otherwise.
- `Scope`: `Tenant` (default) or `Global`. `Lease`: default `LockOptions.DefaultLease` (5 minutes; 30
  seconds for `Session`). `OnContention`: `Reject` (default) or `Wait(timeout)` (8). This is the
  lock's default; each use may override it (3.1).
- The generator emits a static `Definition` on the partial class and registers it; nothing is found by
  reflection.

### 3.1 Per-use contention override (owner, 2026-12-01)

The definition's `OnContention` is the default, not the rule. Every use site may choose its own outcome
for the same lock, because two operations sharing a lock often want different behavior: an interactive
command should fail fast and tell the user, while a background saga on the same key should queue behind
it.

```csharp
[LockDefinition("catalog", Kind = LockKind.Exclusive, Order = 10)]        // default: Reject
public sealed partial class CatalogLock;

[Saga("BulkImport")]
[HoldsLock<CatalogLock>(Key = SagaLockKey.EntityId, OnContention = LockContention.Wait, WaitTimeout = "00:10:00")]
public partial class BulkImportSaga;                                         // queues behind the holder

[Saga("CatalogRestructure")]
[HoldsLock<CatalogLock>(Key = SagaLockKey.EntityId)]                         // the default: refused at once
public partial class CatalogRestructureSaga;

[TakesLock<CatalogLock>(Key = nameof(CatalogId), OperationId = nameof(EditId), OnContention = LockContention.Reject)]
public sealed record EditCatalog(...);

await locks.AcquireAsync<CatalogLock>(key, operationId, new LockAcquireOptions {
  OnContention = LockContention.Wait, WaitTimeout = TimeSpan.FromSeconds(30) });
```

- Available on every use: `[TakesLock<T>]`, `[HoldsLock<T>]` (lifetime and step-range), and the explicit
  `ILocks.AcquireAsync` options. The effective policy is the use's override, else the definition's.
- `WaitTimeout` is required with `Wait` unless the definition supplies one; it is bounded by
  `LockOptions.MaxWait` at startup like a definition's timeout (8.3).
- The override changes only what **this requester** does on contention. It never changes kind, mode,
  order, scope or lease, which stay single-sourced on the definition. A Reject requester never jumps a
  queue of waiters: it is refused if anyone holds the key or waits ahead of it (8.1 fairness is unchanged).
- The choice is stored per request (`wh_lock_waiters` only exists for Wait; a Reject request writes no
  waiter), and reported on `LockRequestRefused` and in `ILockAdmin.ExplainAsync` so an operator can see
  why one requester was refused while another waited.
- A multi-lock acquire (several `[TakesLock<T>]` on one command, a saga's lifetime set) takes one policy
  for the whole all-or-nothing call: Wait only when every lock in it resolves to Wait, otherwise Reject.
  Mixing would park a request that holds nothing yet still blocks on part of its set; the generator
  reports a mixed declaration as a warning naming the locks.
- Generator: the attribute property is validated (Wait without a resolvable timeout is an error; Wait on
  an event receptor's lock use is already an error, 6).

## 4. Lock kinds

### 4.1 Exclusive

One holder per key.

```csharp
[TakesLock<FamilyActivationLock>(Key = nameof(FamilyId), OperationId = nameof(ActivationId))]
public sealed record MakeItemActive(Guid ActivationId, Guid ItemId, Guid FamilyId) : ICommand;

[ReleasesLock<FamilyActivationLock>(OperationId = nameof(ActivationId))]
public sealed record ItemActivationCompleted(Guid ActivationId, Guid ItemId) : IEvent;

[ReleasesLock<FamilyActivationLock>(OperationId = nameof(ActivationId))]
public sealed record ItemActivationFailed(Guid ActivationId, Guid ItemId, string Reason) : IEvent;
```

Fencing: one token per holding, from a global sequence, so tokens are monotonic per key across holders.

### 4.2 Read-write (shared and exclusive modes)

Any number of `Shared` holders, or one `Exclusive` holder, per key.

```csharp
[TakesLock<CatalogLock>(Mode = LockMode.Shared, Key = nameof(CatalogId), OperationId = nameof(PricingRunId))]
public sealed record RepriceCatalog(Guid PricingRunId, Guid CatalogId) : ICommand;

[TakesLock<CatalogLock>(Mode = LockMode.Exclusive, Key = nameof(CatalogId), OperationId = nameof(RestructureId))]
public sealed record RestructureCatalog(Guid RestructureId, Guid CatalogId) : ICommand;
```

- Writer preference: once an exclusive request is waiting, new shared requests queue behind it, so a
  stream of readers cannot starve a writer (FIFO, 8.1).
- **No upgrade** from shared to exclusive within one operation: two readers upgrading is the textbook
  deadlock. The generator rejects a static upgrade; the explicit API refuses one at run time (D11).
- Fencing: every holding has its own token. The key also carries a `write_generation`, set to the
  writer's token on each exclusive grant. `wh_assert_lock` accepts a reader's token only while its
  holding exists and the writer's only while it is the current exclusive holding.

### 4.3 Semaphore (N holders)

Up to `Permits` holders per key; each holding takes one permit.

```csharp
[TakesLock<BulkImportSlots>(KeyIsScope = true, OperationId = nameof(ImportId))]
public sealed record StartBulkImport(Guid ImportId) : ICommand;  // at most 4 imports per tenant
```

`KeyIsScope = true` makes the scope itself the key (one semaphore per tenant). Fencing: a token per permit holding. Weighted permits are later (D12).

### 4.4 Reentrant per operation

Every operation-bound kind is reentrant by operation id: a redelivered command, a retry with the same
operation id, or a later step of the same operation acquiring the same key gets the **same** holding
and token back, with its lease extended. There is no re-entry count: an operation holds a key until the
operation ends (one ending releases it), which is the semantics a multi-step operation wants. For the
session kind, re-entry is per handle owner and counted (4.5).

### 4.5 Session (held while a live connection or lease is maintained)

For work owned by a running process rather than by a message flow: a maintenance step, a background
worker, a long batch, an administrative tool. The holding lives exactly as long as the holder keeps it
alive, and drops when it stops.

```csharp
await using var held = await locks.AcquireSessionAsync<TenantRollupLock>(tenantId, ct);
// held.Token: the fencing token. held.Lost: a CancellationToken that fires the moment the holding is lost.
await RollUpAsync(tenantId, held.Lost);
// DisposeAsync releases at once and NOTIFYs waiters.
```

- **Liveness** is the duty rule, reused: a session holding is valid while its lease is unexpired **and**
  its instance is registered in `wh_service_instances` **and** not tombstoned in
  `wh_instance_evictions`. The instance-alive lock makes a dead direct-connected instance's holdings void
  without waiting for the lease.
- **Keepalive**: the handle renews on a timer at a third of the lease (the `DutyGrantKeepalive` pattern),
  on the monotonic clock, and keeps a **local deadline** = last confirmed renewal + lease minus a safety
  margin. When a renewal fails transiently it keeps trying; when the local deadline passes without a
  confirmed renewal, `Lost` fires **before** any other instance can be granted the key (the database
  side waits the full lease), so the holder stops before a successor starts.
- "Connection" means the holder's liveness, not a Postgres session: works behind a transaction pooler.
- Fencing: token per holding, plus `wh_assert_lock` rejecting a token whose holding lapsed even when no
  successor has taken it yet.
- Session locks can only be taken through the explicit API; a `[TakesLock<T>]` naming a session lock is
  a generator error, and `AcquireSessionAsync` with an operation-bound lock is a compile error (generic
  constraint via a generated marker interface).

### 4.6 Storage: one engine, one set of tables

Recommended (D1): **one engine with a kind column**, not a table per kind. All kinds share acquisition,
waiting, fencing, deadlock detection, expiry and operator tooling; only the compatibility rule differs.

```sql
CREATE SEQUENCE __SCHEMA__.wh_lock_tokens;                 -- fencing tokens and request order, never reused

CREATE TABLE __SCHEMA__.wh_locks (                          -- one row per locked key: the serialization point
  lock_name        TEXT     NOT NULL,
  scope_key        TEXT     NOT NULL,                       -- tenant id, or '' for Global
  lock_key         TEXT     NOT NULL,
  kind             SMALLINT NOT NULL,                       -- exclusive | readwrite | semaphore | session
  permits          INT      NOT NULL,                       -- 1, or N for a semaphore
  shared_held      INT      NOT NULL DEFAULT 0,
  exclusive_token  BIGINT,                                  -- the current exclusive holding, if any
  write_generation BIGINT,
  waiters          INT      NOT NULL DEFAULT 0,
  PRIMARY KEY (lock_name, scope_key, lock_key)
);

CREATE TABLE __SCHEMA__.wh_lock_holdings (                  -- one row per holder
  token              BIGINT PRIMARY KEY,                    -- nextval(wh_lock_tokens)
  lock_name, scope_key, lock_key,                           -- FK to wh_locks
  mode               SMALLINT NOT NULL,                     -- shared | exclusive
  holder_kind        SMALLINT NOT NULL,                     -- operation | saga | session
  operation_id       UUID,                                  -- operation and saga holders
  saga_name TEXT, saga_id UUID, saga_step_through TEXT,     -- saga holders (5)
  holder_instance_id UUID,                                  -- session holders; informational for the rest
  priority           SMALLINT NOT NULL,                     -- WorkBucket of the acquiring message
  acquired_at        TIMESTAMPTZ NOT NULL,
  lease              INTERVAL NOT NULL,
  lease_expires_at   TIMESTAMPTZ NOT NULL,
  acquired_by_message_id UUID
);
-- one holding per (operation, key): re-entry finds it
CREATE UNIQUE INDEX ... ON wh_lock_holdings (lock_name, scope_key, lock_key, operation_id) WHERE operation_id IS NOT NULL;
-- release by operation id
CREATE INDEX ... ON wh_lock_holdings (operation_id) WHERE operation_id IS NOT NULL;
-- reaper
CREATE INDEX ... ON wh_lock_holdings (lease_expires_at);

CREATE TABLE __SCHEMA__.wh_lock_waiters (                   -- slice 8
  request_seq      BIGINT PRIMARY KEY,                      -- nextval(wh_lock_tokens): FIFO order
  lock_name, scope_key, lock_key, mode,
  operation_id     UUID,                                    -- or NULL for a session waiter
  waiter_kind      SMALLINT NOT NULL,                       -- local | parked
  waiter_instance_id UUID,                                  -- local waiters: who is blocked
  parked_message   JSONB,                                   -- parked waiters: the command, its envelope and ScopeDelta
  priority         SMALLINT NOT NULL,
  requested_at     TIMESTAMPTZ NOT NULL,
  deadline         TIMESTAMPTZ NOT NULL,
  granted_token    BIGINT,                                  -- set by hand-off (8.2)
  pickup_expires_at TIMESTAMPTZ
);

CREATE TABLE __SCHEMA__.wh_lock_history (                   -- vacancies, for status and audit; bounded retention
  token, lock_name, scope_key, lock_key, operation_id, holder_instance_id,
  acquired_at, vacated_at, reason TEXT, actor TEXT          -- released | expired | compensated | abandoned
);                                                          -- | deadlock_victim | holder_dead | forced | failover_suspect
```

- The `wh_locks` row is locked (`INSERT ... ON CONFLICT DO UPDATE ... RETURNING` or `FOR UPDATE`) by
  every acquire, release and grant for that key, so compatibility checks never race. Different keys
  never contend.
- One kind per name: a `wh_locks` row whose kind or permits disagree with the caller's definition raises
  (a deployment that changed a definition while holdings exist). Startup reports definitions whose
  stored kind differs (D13).
- `wh_locks` rows with no holdings and no waiters, and history rows, are purged by retention (bounded).
  Tokens come from a sequence, so purging never lets a token repeat.

### 4.7 Functions (all one statement from the client; all time is `now()`)

| Function | Does |
|---|---|
| `wh_lock_acquire(requests[], operation_id, holder_kind, instance_id, priority, lease, message_id)` | Acquires one **or several** keys all-or-nothing, in `Order` then key order (9.1). Per key: re-entry, grant when compatible and nobody waits ahead (FIFO), take over expired or void holdings (recording why), else report the blockers. |
| `wh_lock_enqueue(...)` | Records a waiter, runs the deadlock check (9.2), returns its `request_seq` or the cycle. |
| `wh_lock_release_operation(operation_id, reason)` | Releases every holding of an operation (saga step-range releases name the key). Hands off to waiters (8.2), `NOTIFY wh_lock_released`. Not held is a no-op reporting `not_held`. |
| `wh_lock_release_token(token, reason)` | Session release, compensation and forced release. A stale token is a no-op. |
| `wh_lock_renew(tokens[])` | Session keepalive and saga renewal; refuses a lapsed or void holding. |
| `wh_lock_assert(token)` | Raises SQLSTATE `WHL01` when the token is not a current valid holding (application fencing). |
| `wh_lock_reap(batch)` | Expired and void holdings, waiters past deadline, unclaimed hand-offs; returns them for events. `FOR UPDATE SKIP LOCKED`, bounded. |
| `wh_lock_wait_graph()` / `wh_lock_find_cycles(limit)` | Deadlock scan (9.2). |
| `wh_lock_status(...)`, `wh_lock_waiters_status(...)` | Operator views (12). |

Nothing touches `process_work_batch` or the claim paths. A service that defines no lock pays nothing.

## 5. Sagas

### 5.1 Lifetime locks

```csharp
[Saga("BulkImport")]
[HoldsLock<BulkImportSlots>(Key = SagaLockKey.Scope)]                    // a semaphore permit for the saga's life
[HoldsLock<CatalogLock>(Mode = LockMode.Shared, Key = SagaLockKey.EntityId)]
public partial class BulkImportSaga;
```

- `Key` is `SagaLockKey.EntityId` (default), `SagaLockKey.SagaId`, `SagaLockKey.Scope`, or a key the
  initiating receptor supplies (`SagaContext.LockKeys`).
- Acquired by `InitiateSagaAsync`, before the initiated event is emitted, all of the saga's lifetime
  locks in one all-or-nothing call. The operation id is the saga id. Contention follows the saga's
  `OnContention` override when it declares one (3.1), else the definition:
  `Reject` throws `LockContendedException` from `InitiateSagaAsync`, which fails the initiating receptor
  the way any refusal does (7.3); `Wait` parks the initiating command (8.3).
- Released by the saga's terminal events (`ISagaCompletedEvent`, `ISagaRolledBackEvent`,
  `ISagaCompletionAbandonedEvent`), from the framework's own receptors for those events.

### 5.2 Step-range locks

```csharp
[HoldsLock<CatalogLock>(Mode = LockMode.Exclusive, Key = SagaLockKey.EntityId,
                        FromStep = "Restructure", ThroughStep = "Reindex")]
```

Steps are saga hooks. `TryRunHookAsync` acquires before the `FromStep` hook's started event, and the
`ThroughStep` hook's completed event (succeeded or failed) releases. A failed hook in the range releases
at once (the range ended). The generator checks both step names exist among the saga's declared hooks
and that ranges for the same lock do not overlap.

### 5.3 Watchdog

- Each watchdog tick that observes progress renews every holding of the saga (`wh_lock_renew` by saga
  id). A slow saga keeps its locks; a stuck one stops renewing.
- Abandonment releases with reason `abandoned`, and the application gets both
  `SagaCompletionAbandonedEvent` and `LockLost` (11).
- A saga whose lock is lost for any other reason (expiry, deadlock victim, forced release) is told
  through its `OnLockLost` hook (11.1); the default for a saga is to request rollback
  (`RollbackSagaAsync`), so its compensation runs. Configurable per lock: `OnLost = SagaLockLoss.Rollback |
  Continue | Abandon`.

## 6. Who can take locks

| Place | Verdict | Why |
|---|---|---|
| Command receptors, declarative `[TakesLock<T>]` | **Yes, 1.0** | The decision point; the default path. |
| Receptors, explicit `ILocks.AcquireAsync<T>(key, operationId)` | **Yes, 1.0** | Keys known only after loading state. Same engine and release rule; documented as the exception. |
| Sagas, lifetime and step range | **Yes, 1.0** | Section 5. |
| Multi-stream commands | **Yes, 1.0** | `OperationId = nameof(RunId)`; the run-completed event releases. Free once commands are covered. |
| Cross-service operations | **Yes, 1.0, owned by one service** | The service handling the command owns the lock; endings travel as events (7.4). No lock spanning databases. |
| Maintenance steps, background workers, admin tools | **Yes, 1.0, session kind** | Process-owned work; 4.5. Existing per-window claims (`FleetClaim`) stay: a once-per-window claim is already the right shape and is not migrated. |
| HTTP and GraphQL mutations | **Yes, through their commands** | The transports map `LockContendedException` to 409 and a deadlock refusal to 409 with a reason. No separate API. |
| Scheduled messages and schedules | **Yes, through their commands** | Nothing extra. |
| Event receptors (`[TakesLock<T>]` on an event) | **No** | An event already happened and cannot be refused or parked without breaking its stream. Generator error pointing to a command. |
| Perspective apply | **No** | The hottest path; a wait inside apply stalls the worker and can wait on events queued behind it on the same stream. Perspectives stay deterministic replays of events. |
| Perspective rebuilds | **Later** | `PerspectiveRebuildGuard` already serializes rebuilds through a duty. The useful addition is a read-write lock between a rebuild (exclusive) and operations that must not run during one (shared); worth doing once the engine exists, not needed for 1.0. |
| Signal handlers, lifecycle-stage receptors other than the business one | **No** | Infrastructure paths with no operation identity; a hold there has no ending. |

## 7. The pipeline

### 7.1 Acquire

Acquire runs in the generated invoker of a `[TakesLock<T>]` command's receptor, right after
`AdmitReceptorAsync` admits it and before `HandleAsync`, in the receptor's own scope. That one place
covers local dispatch, cascade and the inbox path. A command with several `[TakesLock<T>]` acquires them
in one all-or-nothing call in declared `Order` (9.1). It never runs at the sender's outbox.

**Atomicity: acquire, then compensate** (D6). Acquire commits in its own statement. If `HandleAsync`
throws, or the emission of its returned messages fails before the dispatch returns, the invoker
releases every holding the call granted (by token, reason `compensated`) in a `finally` path. Re-entered
holdings are not compensated (they belong to earlier steps). The residual window, a process dying
between acquire and the outbox commit, is harmless on the inbox path (redelivery re-enters) and on local
dispatch costs one lease, reported as `LockExpired`.

### 7.2 Release

When a `[ReleasesLock<T>]` event is processed in the owning service, at its `PostLifecycle` stage (after
its perspectives there applied, D7), the framework releases the operation's holdings of that lock by the
generated operation-id extractor. Idempotent: a duplicate or late ending holds nothing (`not_held`).

### 7.3 Contention outcomes

- **Local dispatch**: `LockContendedException` (definition, key, the blocking holders' operation ids,
  their lease ends). Deadlock victims get `LockDeadlockException`, a subtype.
- **Inbox delivery**: the command is completed without running and `LockRequestRefused` is published
  (definition, key, refused message id and operation id, reason `contended` | `timeout` | `deadlock` |
  `canceled`, the blockers). Not dead-lettered (not a failure), not retried (not transient). D9.

### 7.4 Cross-service

The service that handles the command owns the lock (its schema holds the rows). The ending event is
published and the owning service releases when it receives it; the generator adds the owning service's
subscription to every ending of a lock it takes. A startup invariant fails a service that takes a lock
whose endings it does not receive.

### 7.5 Fenced steps

A later step of an operation, in the owning service, can declare that it runs only while the operation
still holds the lock:

```csharp
[RequiresLock<FamilyActivationLock>(OperationId = nameof(ActivationId))]
public sealed record WriteFamilyRecord(Guid ActivationId, Guid FamilyId) : ICommand;
```

The invoker checks the holding (re-entry by operation id, which also extends the lease) before the
receptor. A lost holding refuses the step with reason `lost` and raises the operation's `OnLockLost`
(11.1). Applications fence their own writes with `wh_lock_assert(token)` in their transaction; the
token is on `IMessageContext.LockGrants` for the acquiring receptor and for fenced steps.

## 8. Wait mode

### 8.1 Fairness

FIFO by `request_seq` (a database sequence, not timestamps, so order is exact and clock-free). A key is
granted to a new request only when it is compatible **and** no earlier waiter it would conflict with is
queued; shared requests behind a queued exclusive request wait (writer preference). Semaphore waiters are
granted in order as permits free.

### 8.2 Hand-off

Release grants to the head waiters inside the same statement: the waiter row gets `granted_token` and a
short `pickup_expires_at`, the holding is created for it, and `NOTIFY wh_lock_released` wakes it. A local
waiter picks up and proceeds; a parked command is re-dispatched (8.3). An unclaimed hand-off lapses at
`pickup_expires_at`, is reaped as `stuck_waiter`, and the next waiter is granted. A waiter is never left
holding a key it is not using for longer than the pickup window.

### 8.3 Local waits and parked commands

- **Local dispatch**: the caller awaits a grant through the existing notification listener (poll as
  backstop) until the definition's timeout or the caller's `CancellationToken`. Timeout raises
  `LockContendedException` with reason `timeout`; cancellation deletes the waiter row and throws
  `OperationCanceledException`.
- **Inbox delivery, the deferred outcome** (D10). Recommended: **park, do not defer the inbox row.** The
  command, its envelope and its `ScopeDelta` are stored on the waiter row, the inbox message completes,
  and on grant any instance re-dispatches the parked command locally (the multi-stream worker pattern:
  `NOTIFY` plus poll, scope restored around the call). The re-dispatched command re-enters its granted
  holding by operation id and runs. Why not reschedule the inbox row through `scheduled_for`: a deferred
  row stays at the head of its stream and blocks later messages on that stream, and if the holder's
  ending is queued behind it on the same stream, the wait never ends: a deadlock no lock graph can see.
  Parking also avoids touching the inbox hot path and keeps `MaxInboxAttempts` meaning faults only.
  Parked commands are ordered by the lock queue, not by their stream; documented.
- Timeout for a parked command: reaped at its deadline, `LockRequestRefused` with reason `timeout`.
- Cancellation for a parked command: `ILocks.CancelWaitAsync(operationId)` or the operator tool;
  `LockRequestRefused` with reason `canceled`.
- Startup validates that a definition's wait timeout is positive and bounded (`LockOptions.MaxWait`).

## 9. Deadlock and circular wait

### 9.1 Prevention by declared order

- Every definition has an `Order`. A multi-lock acquire (several `[TakesLock<T>]`, a saga's lifetime set,
  an explicit `AcquireAsync` of several) is one all-or-nothing call in `(Order, key)` order: a request
  never holds part of a set while waiting for the rest, so it cannot be in a cycle.
- Cycles remain possible only when an operation holds a lock from an earlier step and a later step waits
  for another. Rule: **a later step may only acquire a lock with a higher `Order` than every lock the
  operation already holds.**
- **Build time** (generator, errors): a saga step range acquiring a lock whose `Order` is not above the
  saga's lifetime locks and earlier ranges; a fenced step (`[RequiresLock]`) plus `[TakesLock]` on the
  same message in the wrong order; two definitions with the same `Order` (ties make the order partial);
  a definition with no `Order` used where two locks can be held.
- **Run time**: the explicit API refuses an out-of-order acquire for an operation that holds a
  higher-ordered lock, with `LockOrderViolationException`, before it can wait. Message flows the build
  cannot see (a step in another service) are caught here.

### 9.2 Detection

Prevention leaves explicit-API misuse caught at run time and anything across services the order rule
cannot see, so detection backs it up.

- **Wait-for graph**: an edge from a waiting operation to each operation holding a conflicting holding
  of its key, or queued ahead of it with a conflicting mode. Built from `wh_lock_waiters` and
  `wh_lock_holdings` only.
- **On enqueue**: `wh_lock_enqueue` takes a schema-scoped transaction advisory lock on the wait graph
  (serializing enqueues only, never grants or releases), then walks the graph from the new waiter with a
  depth-bounded recursive query. A cycle through the new waiter is resolved at once (9.3).
- **Periodic scan**: a maintenance step runs `wh_lock_find_cycles(limit)` each cycle as the backstop
  (cycles formed through a hand-off, a re-entry, or a fenced step), bounded per cycle.

### 9.3 Victim and outcome

- **Victim**, deterministic: the lowest priority bucket (`Idle` before `Background` before `Standard`
  before `Interactive`), then the youngest operation (highest `request_seq` of its oldest holding or
  request). Same inputs, same victim, on every instance and in the scan. A victim that is also the only
  member of its priority is still chosen if youngest; repeated victimization of one operation is counted.
- **What the victim gets**: its pending wait is refused (`LockDeadlockException` locally,
  `LockRequestRefused` reason `deadlock` when parked), **and** every holding of the victim operation that
  is in the cycle is released with reason `deadlock_victim`, because the cycle does not break otherwise.
  Its later writes are fenced off by token, and its `OnLockLost` runs: for a saga the default rolls back
  (compensation); for a plain operation the application decides (retry with a new operation id, or report).
- Events: `LockDeadlockDetected` (the cycle, the victim, why it was chosen). Metric
  `whizbang.locks.deadlocks`.

## 10. Kinds compared

| | Exclusive | Read-write | Semaphore | Reentrant | Session |
|---|---|---|---|---|---|
| Holders per key | 1 | N shared or 1 exclusive | `Permits` | (property of the operation kinds) | 1 (any mode allowed by its definition kind) |
| Holder identity | operation id | operation id | operation id | same operation id re-enters | instance plus handle |
| Declared on | command, saga | command, saga | command, saga | automatic | explicit API only |
| Ends by | `[ReleasesLock]`, saga terminal, compensation, lease | same | same | same | `DisposeAsync`, lapse, instance death |
| Fencing | token per holding | token per holding + `write_generation` | token per permit | same token on re-entry | token; void once the local deadline passes |
| Liveness | lease (instance death does not release) | lease | lease | lease | lease **and** instance alive |

## 11. Faults: response, hooks, signals

### 11.1 Hooks

- `ILockLostHandler<TLock>`: a receptor-style handler the generator wires for each definition that has
  one, invoked with `LockLost` (definition, key, operation id, token, reason, the replacing holder if
  any). For sagas, `OnLost` (5.3). For session holders, `held.Lost` fires in process.
- `ILockEventObserver` for application-wide observation (all lock events), optional.

### 11.2 Fault table

| Fault | Response | Event | Metric | Suggested alert |
|---|---|---|---|---|
| Deadlock | 9.3: victim refused and its cycle holdings released, others proceed | `LockDeadlockDetected`, `LockLost` | `whizbang.locks.deadlocks` | any in 15 minutes |
| Lease expires while the holder still works | Holding reaped (or taken over); the old holder's fenced steps and `wh_lock_assert` writes fail; `OnLockLost` runs; its eventual ending is `not_held` | `LockExpired`, `LockLost` | `whizbang.locks.expired`, `whizbang.locks.fenced_rejections` | expired > 0 |
| Holder process dies (operation kinds) | Nothing: the operation continues on other instances; only an ending or the lease frees it | none | `whizbang.locks.held_age` | held age above 2x lease |
| Holder process dies (session) | Void as soon as the instance is judged dead (eviction, unregistration, alive lock), else at lease end; reaped; waiters granted | `LockLost` reason `holder_dead` | `whizbang.locks.session_lost` | per definition |
| Database failover | On the first statement after a timeline change the store (a) advances `wh_lock_tokens` by a large gap so no token from the lost tail can repeat, (b) marks holdings acquired in the last `FailoverSuspectWindow` as `failover_suspect` and raises `LockLost` for them when the operation's ending never arrives, (c) publishes `LockStoreFailedOver`. With synchronous replication nothing is lost; with asynchronous replication a granted holding can vanish and a second operation can be granted (documented; D14) | `LockStoreFailedOver` | `whizbang.locks.failovers` | any |
| Clock issues | All lease and deadline arithmetic is database `now()`; process clocks never decide. Local wait timeouts and session local deadlines use the monotonic clock. A database clock step at failover changes leases by the step, bounded by NTP; leases are minimums, documented | none | none | none |
| Lost connection (session) | Keepalive retries transient failures; at the local deadline `held.Lost` fires before the database would grant a successor; on reconnect the handle does not silently re-acquire | `LockLost` reason `connection_lost` | `whizbang.locks.session_lost` | per definition |
| Release by a stale token | No-op; counted; Information log with both tokens | none | `whizbang.locks.release` outcome `stale` | none |
| Stuck waiter (waiter gone, deadline passed, hand-off unclaimed) | Reaped; next waiter granted; a parked command past its deadline is refused | `LockRequestRefused` reason `timeout` or `stuck_waiter` | `whizbang.locks.waiters_reaped`, `whizbang.locks.wait_duration` | wait p95 above the timeout half |
| Contention | 7.3 | `LockRequestRefused` (inbox) | `whizbang.locks.acquire` outcome `contended` | rate per definition |
| Definition changed with holdings live | Acquire raises; startup reports | `LockDefinitionMismatch` | none | any |
| Lock store unreachable | Acquire fails as a database fault: the inbox retries per its policy; local dispatch throws; no lock is assumed | none | `whizbang.locks.store_errors` | existing database alerts |

Metric tags are definition name and outcome only, never key or tenant (cardinality).

## 12. Observability and operator tools

- **Events** always published: `LockExpired`, `LockLost`, `LockRequestRefused`, `LockDeadlockDetected`,
  `LockStoreFailedOver`, `LockForceReleased` (audited). Opt-in system events: `LockAcquired`,
  `LockReleased`, `LockWaitStarted` (a busy operation would double its write volume otherwise; D5).
- **Metrics** (`WhizbangMetrics`): acquire, release, wait duration, held duration, held age gauge,
  holdings and waiters per definition (gauges read on the maintenance cycle), expired, deadlocks,
  fenced rejections, failovers, store errors.
- **Tracing**: acquire, wait, compensate and release spans on the dispatch activity.
- **Operator API** `ILockAdmin` (and the matching SQL functions): `ListHoldingsAsync` and
  `ListWaitersAsync` (filter by definition, tenant, key, operation, age), `ExplainAsync(key)` (holders,
  queue, wait-for edges), `ForceReleaseAsync(token or operation id, reason, actor)` and
  `CancelWaitAsync`. Force-release requires a reason and actor, writes `wh_lock_history`, publishes the
  audited `LockForceReleased`, and raises `LockLost` for the holder. Surfaced on the diagnostics endpoint
  read-only; mutation only through the API.
- **Docs**: an alert rules section with the table in 11.2.

## 13. Interaction summary

| Area | Interaction |
|---|---|
| Outbox | Unchanged. Acquire before the receptor; compensation covers a failed emission. |
| Inbox | Acquire at receptor invocation; dedupe means a processed command never re-acquires. Reject and wait both complete the inbox message (refused or parked); no change to inbox SQL. |
| Perspectives | Not involved; release at the ending's `PostLifecycle` in the owning service. |
| Sagas | Section 5. |
| Claims, work leases, partition ownership, duties | Untouched. Session liveness reads the same instance tables as duties. |
| Multi-stream commands | Section 6. |
| Receptor interceptors | Admission first; a denied command never acquires. |
| Priority | The acquiring message's bucket is stored and drives victim choice. |

## 14. Test strategy

Strict red/green per slice; 100% line and branch coverage of new code; no clock reads, no sleeps; every
design choice locked by a test that fails if it flips.

- **Contract suite** `LockStoreContractTests` (in-memory store on `FakeTimeProvider`; Postgres for EF Core
  and Dapper): every kind's compatibility table, re-entry, all-or-nothing multi-acquire, release by
  operation and by token, compensation, takeover, FIFO and writer preference, hand-off and pickup lapse,
  enqueue cycle detection, victim rule, fencing assert per kind, purge never repeating a token.
- **SQL tests** per function; time advanced by shifting stored timestamps back (`_ageAsync`).
- **Generator tests**: each diagnostic fires on its bad input and stays silent on the good one; extractors
  per key type; order checks.
- **Dispatcher unit tests** (`Whizbang.Core.Unit.Dispatcher.Tests`): acquire after admission on each
  invoker path; compensation; refusal on each path; tenant fails closed; fenced steps.
- **Integration**: N concurrent commands across two instances (exactly one exclusive, at most N semaphore,
  shared plus exclusive exclusion); acquiring instance killed, ending on the other releases; expiry with a
  fenced late write rejected; a two-operation cycle detected on enqueue and by the scan with the
  documented victim; parked command granted and run on another instance; stuck hand-off reaped; session
  holder's instance evicted voids at once.
- **Failover**: a timeline change simulated by the store's detection seam (the promotion itself is the
  chaos suite's job), asserting the sequence gap and the suspect marking.
- **Multi-service** (`MultiServiceHarness`): command in A, ending in B, A releases; parked command in A
  granted after B's ending.
- **Sagas**: lifetime and step-range acquire and release; watchdog renew; abandonment; `OnLost` rollback.

## 15. Slices (PR-sized, dependency order, each shippable)

Points are Fibonacci on the `size-story` rubric. Each slice ships behind nothing: it adds a capability
that works on its own, with its docs-site page section in the companion docs PR.

| # | Slice | Depends on | Points | Release |
|---|---|---|---|---|
| 0 | Docs-site proposal page (whole feature) | none | 3 | 1.0 |
| 1 | Definitions and contracts: `[LockDefinition]`, kinds, `ILocks`, `ILockAdmin` shape, exceptions, events, options; in-memory engine for exclusive, read-write, semaphore and re-entry (no waiting); contract suite | 0 | 8 | 1.0 |
| 2 | Migration 543: `wh_locks`, `wh_lock_holdings`, `wh_lock_history`, acquire (incl. all-or-nothing multi), release, assert, status; Postgres stores for EF Core and Dapper; SQL tests | 1 | 8 | 1.0 |
| 3 | Generator: definitions, `[TakesLock<T>]` / `[ReleasesLock<T>]` / `[RequiresLock<T>]`, extractors, diagnostics (key, operation id, endings, sync receptor, event receptor, session misuse, upgrade, order ties, per-use `OnContention` override and its timeout, mixed-policy warning) | 1 | 8 | 1.0 |
| 4 | Dispatcher: acquire in the invoker, compensation, release at `PostLifecycle`, ending subscriptions, fenced steps, Reject on local and inbox (`LockRequestRefused`), tenant fail-closed, startup invariants, transport 409 mapping; integration and multi-service tests | 2, 3 | 13 | 1.0 |
| 5 | Expiry and loss: reaper and purge maintenance step, `LockExpired`, `LockLost`, `ILockLostHandler<T>`, metrics, `ILockAdmin` list/explain/force-release (audited), alert docs | 4 | 8 | 1.0 |
| 6 | Sagas: lifetime and step-range locks, watchdog renew and abandon, `OnLost` rollback | 5 | 8 | 1.0 |
| 7 | Wait (the per-use override of 3.1 included): `wh_lock_waiters` (table already created by the operating-mode PR), FIFO and writer preference, hand-off with pickup lease, local wait with timeout and cancellation, parked commands and their re-dispatch worker, stuck-waiter reaping | 5 | 13 | 1.0 |
| 8 | Deadlock: runtime order check, enqueue cycle check, periodic scan, victim rule, victim outcomes, `LockDeadlockDetected`; build-time order diagnostics for sagas and fenced steps | 6, 7 | 8 | 1.0 |
| 9 | Session kind: migration 545 (session columns and liveness function reusing `_role_void_reason` rules), `AcquireSessionAsync` handle, keepalive, local deadline, `Lost`; maintenance-step usage sample | 5 (and 7 for waiting sessions) | 8 | 1.0 |
| 10 | Failover handling: timeline detection seam, token gap, suspect marking, `LockStoreFailedOver` | 2 | 5 | 1.0 |
| 11 | Perspective-rebuild read-write integration | 9 | 5 | Later |
| 12 | Weighted semaphore permits; per-item saga locks; grant propagation through cascade context (endings without a declared operation id) | 8 | 8 | Later |

1.0 total: about 90 points across 11 PRs (0 to 10). Slices 6, 7, 9 and 10 can run in parallel once 5 has
merged (each takes its own migration number at the time; 543 is the first). Each SQL slice takes the
next free number after 543 when it is written, and renumbers if another bundle merges first.

## 16. Decisions (all settled by the owner, 2026-12-02)

| # | Decision | Owner's ruling |
|---|---|---|
| D1 | Storage shape | One engine with a kind column; already shipped as the tables of migration 871 (whizbang#2734). |
| D2 | Default contention policy | `Reject`, and the default itself is configurable per service (`Whizbang:Locks:DefaultContention`), so a service can force its own default everywhere. Precedence: the use (3.1), then the definition, then the service default, then `Reject`. |
| D3 | Lease renewal | **Passive renewal first, fixed lease as the fallback.** The grant (token and operation id) travels in message metadata through the cascade (D4). Before the reaper expires a holding whose lease has run out, it looks for live work carrying that grant (pending inbox/outbox rows, recent events) and treats the latest one as a renewal. No write per message. If nothing carries it, the fixed lease decides. The lookup's cost must be checked with EXPLAIN ANALYZE on a copied table before it ships (hot-path rule). |
| D4 | How endings name the holding | **Propagate automatically in 1.0**: the grant rides the cascade context and the ending releases what the cascade carries; a declared operation id stays available for an ending outside the cascade. (Was slice 12; now slice 4.) |
| D5 | Events that always publish | Faults always (`LockExpired`, `LockLost`, `LockRequestRefused`, `LockDeadlockDetected`, `LockStoreFailedOver`, `LockForceReleased`); `LockAcquired`, `LockReleased`, `LockWaitStarted` opt-in. |
| D6 | Atomicity | Acquire, then compensate. |
| D7 | Release point | The ending's `PostLifecycle` in the owning service. |
| D9 | Inbox refusal | Complete the command and publish `LockRequestRefused`; not a dead letter, not a retry. |
| D10 | Inbox wait | Park on `wh_lock_waiters` (settled 2026-12-01; the operating mode already parks this way). |
| D11 | Shared-to-exclusive upgrade | Refused, at build time where the generator sees it and at run time otherwise. |
| D12 | Weighted semaphores | **In 1.0**: an acquire may take N permits; the waiter hand-off grants a waiter only when its weight fits (FIFO, no barging past a heavy waiter). |
| D13 | Definition changed while holdings exist | **Apply immediately**: new rules govern new acquires at once; existing holdings keep the rules they were granted under until they end, so for a while more holders than the new permits can coexist. The startup report names the change. |
| D14 | Asynchronous-replica failover | Document that the guarantee is exact only with synchronous replication; mitigate per 11.2 (token gap, suspect marking, `LockStoreFailedOver`). |
| D15 | Deadlock victim | Lowest priority bucket, then youngest operation (9.3). |

Delivery (owner, 2026-12-02): **one PR for all of 1.0** (slices 0-10 plus weighted permits and cascade
propagation), with its docs PR. The tables of migration 871 are reused; new SQL goes in the next free
migration number at the time of writing.

## 17. Progress (implementation, 2026-12-02)

| Slice | State | Where |
|---|---|---|
| 1 Definitions, contracts, in-memory engine, contract suite | Done | `src/Whizbang.Core/Locks/` (`LockDefinitions.cs`, `NamedLockModel.cs`, `INamedLockStore.cs`, `InMemoryNamedLockStore.cs`), `src/Whizbang.Testing/Contracts/LockStoreContractTests.cs` |
| 2 SQL engine and Postgres store | Done | migration **882** `882_NamedLocksAreAcquiredWaitedForAndReaped.sql` (+ down), `PgOperatingStateStore.NamedLocks.cs`; contract suite and `PgNamedLockSqlTests` |
| 3 Generator and diagnostics | Done | `LockDiscoveryGenerator` (definitions, `[TakesLock]`, `[ReleasesLock]`, `[RequiresLock]`, `[HoldsLock]`), WHIZ183 to WHIZ193 |
| 4 Dispatcher integration | Done | receptor gate in `ReceptorInvoker` (inbox and lifecycle paths) and `Dispatcher.AdmitReceptorAsync` + `EnterReceptorLocks` (generated local paths); refusal is a command refusal (D9); compensation (D6); endings at PostLifecycleInline (D7); grant propagation through hop metadata (D4); sync receptors refused |
| 5 Expiry, loss, events, admin, metrics | Done | `LockMaintenanceStep` (reap with passive renewal D3, deadlock scan, purge, failover), events, `LockAdministration` (`ILockAdmin` grown), `LockMetrics` |
| 6 Sagas | Done | `[HoldsLock<T>]` (`SagaLocks.cs`), registered by `LockDiscoveryGenerator` into `SagaLockRegistry` under the saga name; `NamedLocks.Sagas.cs` (acquire as the run with `HolderKind.Saga`, compensate, release, watchdog keep); `BaseSagaService.Locks.cs` (lifetime acquire before the initiation event, give-back on a failed start, step ranges around hooks, release once the ending is decided, watchdog renewal on progress, loss rule); WHIZ192 and WHIZ193 |
| 7 Wait | Done | local waits (`NamedLocks._waitAsync`, woken by `LockReleasedSignal`, polled as backstop), parked inbox commands (`TryParkAsync`, re-dispatched by the operating mode's existing re-dispatcher), FIFO hand-off with pickup window |
| 8 Deadlock | Done (run time) | runtime order rule, enqueue cycle check, periodic scan, victim rule (D15); build-time order checks for fenced steps (WHIZ191) and saga step ranges (WHIZ193) |
| 9 Session kind | Done | `AcquireSessionAsync`, keepalive at a third of the lease, local deadline, `Lost`, instance liveness through `_role_void_reason` |
| 10 Failover | Done | `ILockStoreEpochSource` (Postgres: checkpoint timeline, else server start time), `wh_lock_failover_check`, `LockStoreFailedOver` |
| D12 weighted permits | Done | `LockRequest.Weight`, `[TakesLock(Permits = N)]`, FIFO with no barging |

EXPLAIN ANALYZE of the passive-renewal lookup (`_wh_lock_carried`), 300,000 rows each in wh_inbox, wh_outbox and
wh_event_body (one in fifty carrying a grant), a holding acquired ten minutes earlier, worst case (no row carries it):
inbox 0.14 ms (`idx_inbox_received_at`, 590 rows filtered), outbox 6.5 ms (`idx_outbox_status_created_at` on its second
column, 595 rows filtered), event bodies 0.13 ms (primary key range from the v7 lower bound, 598 rows filtered). Every
probe is bounded by the rows that arrived since the holding was acquired and stops at the first match; it runs only for a
holding whose lease ran out, on the maintainer's cycle or at a takeover, never on the claim or inbox path. No index was
added and no write is added anywhere.

## 18. Worker decisions (2026-12-02)

Choices the plan and D1 to D15 did not settle, made in the plan's spirit:

1. **A multi-lock Wait waits key by key.** It waits on the first blocked key; once granted it retries the whole acquire
   (re-entering what it holds) and waits on the next blocked key. If the call then fails (timeout, cancellation, refusal)
   it gives back every key it waited for. A parked command does the same (one waiter row per parked message, as 871
   requires). A request holding part of its set while waiting is covered by the deadlock checks.
2. **`[TakesLock]` without `OperationId` uses the command's message id** as the operation, so a redelivery re-enters; the
   endings of such an operation release by the grants their cascade carries (D4).
3. **Session re-entry is not counted in process**: a second `AcquireSessionAsync` of a held key contends like any other
   request (share the handle instead). The plan's counted re-entry was dropped as an unneeded second ownership model.
4. **The grant travels in hop metadata** (`whizbang.locks`: `[{t, l, o}]`), stamped by the dispatcher's one hop-metadata
   writer from the running body's grants and the source envelope's, and read back from the latest hop that carries any.
5. **Keys are locked in (name, scope, key) order** by every acquire and release, not in `Order` order, so two statements
   never wait on each other's key rows in opposite orders; `Order` decides only the run-time order rule. The reaper and
   the deadlock victim's releases never wait on a key (SKIP LOCKED); a key they skip is handed off by the next sweep.
6. **A wait removed before its deadline** (an operator's cancel or the scan's victim) is reported to a local waiter as a
   deadlock refusal (`LockDeadlockException`, a `LockContendedException`), since the poll cannot tell the two apart.
7. **A definition's lease is per request**, so a multi-lock acquire can hold its keys with their own leases.
8. **`ILockStore` no longer extends `ILockAdmin`**: the operator's surface is `LockAdministration` over the named-lock
   engine, which routes an operating-mode holding to `OperatingModeLocks.ForceReleaseAsync` (still refusing a capability
   that holds). `ILockStore` keeps its two operator members for the operating mode.
9. **The generator treats an unspecified contention as distinct from Reject** for the mixed-policy warning (WHIZ189),
   because the service default (D2) is unknown at build time.
10. **Sagas (slice 6) are in this PR** (it was first left out, then brought into the 1.0 PR); its own choices are 15 to 20.
11. **The definition-change report (D13) runs on the lock maintenance step's first cycle** in each process (a warning per
    lock whose stored keys carry an older kind or permit count), not as a hosted service of its own, so the engine adds no
    hosted service.
12. **A session holding's liveness is the one liveness rule** (`wh_instance_is_live`) plus the eviction tombstone, not
    `_role_void_reason` as section 4.5 says: the coordination guard marks `_role_void_reason` as 173's retired phase-1
    helper, and a second liveness rule is what #2027 removed.
13. **An inbox Wait command is parked before its PreInbox stage** (`InboxDispatchWorker`, after admission): a free key is
    acquired there and re-entered by the receptor, so the parked path never runs a receptor it would have to undo.

14. **Only a store that keeps the inbox parks** (`INamedLockStore.CanPark`: the Postgres store yes, the in-memory one
    no by default), so a host without a database lets a Wait command wait in its receptor instead of parking it where
    nothing would return it.

15. **A saga's locks are released when its ending is decided**, from `BaseSagaService` itself (completion, cancel,
    abandonment, and the watchdog finishing a decided run), not from receptors on the terminal events as 5.1 says: the
    service already owns every ending, and a release there needs no new receptor. A failed release is logged and does not
    fail the ending; the leases run out and the reaper frees them.
16. **Step names are not checked at build time.** 5.2 says the generator checks both step names exist among the saga's
    hooks, but hooks are strings the run passes to `TryRunHookAsync`; the saga declares none. The build checks what it can
    see: both ends named or neither, one declaration per lock, and order (WHIZ193): a range's lock above every lifetime
    lock and above a range that ends at the hook where it starts.
17. **A failed hook releases every step range** the saga declares (a release of a range not held is a no-op), since which
    ranges are open is not tracked; the hook's failure propagates as before.
18. **The watchdog takes back a lifetime lock it no longer holds when nobody else has it.** "Lost" means another holder
    has it now (or the order rule forbids taking it back while a higher-ordered lock is held). This keeps a lease that ran
    out with no contender from rolling a run back, and lets a run started before its saga declared the lock pick it up.
    Only a tick that saw progress renews.
19. **`OnLost` is `Rollback` (cancel the run, with reason `lost lock <name>`) or `Continue`.** The plan's `Abandon` was
    dropped: abandonment already rolls back, so it would differ from `Rollback` only in the status it records, and an
    abandonment means the run's deadline passed, which it did not. The loss is found by the watchdog (5.3), not through a
    `LockLost` handler, so it needs no per-saga event routing.
20. **A key the initiating receptor supplies** (`SagaContext.LockKeys` in 5.1) was not added: a key known only after
    loading state is taken with `ILocks` and the saga id as the operation, which the watchdog then renews with the rest.

Remaining (not in this PR): slice 11 (perspective rebuild integration, later by the plan).
