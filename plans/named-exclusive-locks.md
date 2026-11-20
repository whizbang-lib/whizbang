# Named exclusive locks held across a multi-step operation (#1390)

Status: **design, phase 1 (documentation-first). No code, no SQL.** Awaiting owner review of the open
decisions in section 13 before any implementation. Board #1 (1.0 scope, decided 2026-10-20).

This file is the build plan. The user-facing page will be a docs-site proposal at
`proposals/exclusive-operations`, moving to `fundamentals/dispatcher/exclusive-operations` when it
ships, written from sections 3 and 5 to 9.

## 1. The problem

Some business operations are several messages across several streams (a command, an event, a
family-level record, a set-based update over many read models, a completion signal), and only one of
them may be in flight at a time for a given key. Read-model checks race (the commands land on
different streams and run in parallel), per-stream ordering does not span streams, and a saga starts
after the triggering command was accepted, so it cannot refuse the second one. Applications hand-roll
sequence numbers or their own lock tables, and each one re-solves atomic acquisition, release on
completion, and recovery when the holder dies. The library should own all three.

## 2. What exists today, and what this reuses

Inventory by `git grep` over `src/` for lease, claim, epoch, advisory lock, watchdog and the dispatch
seams. Nothing today holds exclusivity **for an operation** (as opposed to an instance or a
transaction) across messages and services, so this is a new primitive. Every hard part has a
precedent the design copies.

| Existing mechanism | Where | What it gives | Reused how |
|---|---|---|---|
| Duty role assignment (#966) | migration `173_RoleAssignments.sql`, `PgRoleElector` | A row that **is** the holding; a fencing epoch that only moves forward; a lease in **database time**; a one-statement vote; `NOTIFY` on release; `wh_assert_role_epoch` raising on a stale epoch inside the caller's transaction | Same shape, one row per held key. Differences in 4.2. |
| Unique emission claims | migration 060, `IClaimedEmissionStore`, `PublishOnceAsync` | `INSERT ... ON CONFLICT` first-writer-wins; bounded expiry plus prune | Same atomic-statement style for acquire. |
| Multi-stream command runs (#1358) | migration 208, `IMultiStreamCommand.RunId` | A caller-chosen operation id on the command, recording idempotent on it; a work lease that lapses on crash | The operation id is a declared property of the command, chosen by the caller (3.1). |
| Saga completion watchdog | `BaseSagaService.TryRecoverViaWatchdogTickAsync`, `StrandedSagaSweepStep`, `SagaCompletionAbandonedEvent` | Progress-aware stall detection and abandonment with an event the application reacts to | A saga-bound holding is released by the saga's terminal events and renewed by its progress (5.3). No second stall detector. |
| Receptor admission | `Dispatcher.AdmitReceptorAsync` (`Dispatcher.cs` ~6478), called from the generated invoker (`Generators/Templates/Snippets/DispatcherSnippets.cs` ~50) on local, cascade and inbox paths, in the receptor's own scope | The one seam that runs before every receptor on every path | Acquire runs here, as a framework-owned step beside admission (5.1). |
| Maintenance steps | `IMaintenanceStep` | Bounded periodic work; a failing step never stops the others | The lease reaper and retention purge (5.2, 5.4). |
| Contract test suites | `Whizbang.Testing/Contracts/*ContractTests` | One behavioral suite run against every store | `ExclusiveLockStoreContractTests` (11). |

**Seams that look usable and are not** (found in research, recorded so nobody builds on them):

- `IPipelineBehavior<,>` is defined and `CommandAuditPipelineBehavior` is registered, but nothing in
  the dispatch path resolves or runs behaviors. Acquire cannot be a pipeline behavior.
- There is **no transaction shared** between a receptor and the outbox write of the events it
  returns: `PublishToOutboxAsync` opens a fresh scope and flushes through `IWorkCoordinatorStrategy`.
  The only all-or-nothing path is `DispatchOutboxCollector` folding emissions into one
  `HandlerCommitRequest` on the composite inbox path. So "acquire commits iff the emission commits"
  is not available for free (5.1 and D6).
- `CascadeContext.Metadata` is not copied to child messages and is never written to the wire
  (`_createHopMetadata` writes only the stream id; `ICascadeContextEnricher` exists but nothing
  registers it). A grant cannot ride the cascade without new plumbing (D4).
- On the inbox path the business receptor runs at `PostInboxInline`, after the inbox completion is
  queued; a throw goes to the failure channel and is retried with backoff up to `MaxInboxAttempts`.

Rejected as the mechanism: **PostgreSQL advisory locks.** Session locks pin a direct connection per
holding (a transaction-pooling front end cannot keep one), vanish on a database restart, and cannot
be released by another instance. Transaction locks end at commit, long before the operation does. The
duty-role work moved off them for these reasons.

## 3. The API a consumer writes

### 3.1 Declaring the operation (the least-resistance path)

The operation is declared once on the command that starts it and once on each event that ends it.
The consumer writes no acquire and no release call.

```csharp
[ExclusiveOperation("activate-in-family", Key = nameof(FamilyId), OperationId = nameof(ActivationId))]
public sealed record MakeItemActive(Guid ActivationId, Guid ItemId, Guid FamilyId) : ICommand;

[EndsExclusiveOperation("activate-in-family", OperationId = nameof(ActivationId))]
public sealed record ItemActivationCompleted(Guid ActivationId, Guid ItemId) : IEvent;

[EndsExclusiveOperation("activate-in-family", OperationId = nameof(ActivationId))]
public sealed record ItemActivationFailed(Guid ActivationId, Guid ItemId, string Reason) : IEvent;
```

- `Key` names one property, or several (combined in declaration order), of the command. The
  operation is exclusive per key.
- `OperationId` names a `Guid` property the caller sets once per operation (a UUIDv7 minted with
  `TrackedGuid.New()` or the application's id factory). It is the holder's identity: a redelivered or
  retried command with the same id re-enters its own holding instead of contending with itself, and
  an ending event names the holding it ends by it. Because every operation has a distinct id, a late
  ending event from an operation whose holding already expired and was taken over matches nothing and
  cannot free the newer holding. The issue's example already has such an id (the activation request);
  multi-stream commands use `RunId`, and a saga-backed operation uses its saga id (5.3).
- The source generator reads both attributes at compile time and emits typed key and operation-id
  extractors into the existing message registry: no reflection (AOT).
- Scope is the ambient tenant by default (6). `Scope = ExclusiveScope.Global` is the explicit opt-out.
- `Lease` (default `ExclusiveOperationOptions.DefaultLease`, 5 minutes) bounds how long a holding lasts
  with no ending and no saga progress.
- `OnContention` (default `Reject`, 7).

**Enforcement** (generator diagnostics, errors from the start, next free `WHIZ` ids from the registry
at implementation time):

1. `Key` names no readable property, or a property without a stable string form (accepted: `Guid`,
   W! id value types, `string`, integral types, enums).
2. `OperationId` missing, or not a `Guid` (or W! id) property, on either attribute.
3. An operation name with **no** ending (no `[EndsExclusiveOperation]` and no saga binding) in the
   compilation. An operation nothing ends is a lock only the lease frees, which is never the intent.
4. `[EndsExclusiveOperation]` naming an undeclared operation (typo guard). Cross-service names live in
   the shared contracts assembly that already holds both message types, so the check sees both.
5. The command's receptor is an `ISyncReceptor`: acquire is a database call and cannot run
   synchronously.
6. Startup invariant (pattern of `ai-docs/startup-registration-invariants.md`): a service that
   registers a receptor for an `[ExclusiveOperation]` command but has no lock store fails at startup
   naming the command, rather than running unprotected. A service that owns an operation but does not
   subscribe to one of its ending events (8) fails the same way.

### 3.2 The explicit form, for keys known only after loading state

```csharp
public sealed class ReassignReceptor(IExclusiveOperations exclusive, IFamilyLookup lookup)
    : IReceptor<Reassign, Reassigned> {
  public async ValueTask<Reassigned> HandleAsync(Reassign cmd, CancellationToken ct) {
    var family = await lookup.FamilyOfAsync(cmd.ItemId, ct);
    await exclusive.AcquireAsync("activate-in-family", family.Id, cmd.ActivationId, ct);
    ...
  }
}
```

Same store, same compensation on throw (5.1), same release by `[EndsExclusiveOperation]`. The
declarative form is the documented default; the explicit form is documented as the exception (D1).

### 3.3 What the caller sees on contention

- **Local dispatch** (`SendAsync`, `LocalInvokeAsync`, the HTTP and GraphQL transports above them):
  `ExclusiveOperationInProgressException` with name, key, the holder's operation id, acquired-at and
  lease end. The transports map it to a conflict response.
- **Inbox delivery** (the sender is in another process and cannot catch anything): the command is
  completed without running its receptor and the framework publishes `ExclusiveOperationRefused`
  (name, key, the refused command's message id and operation id, the holder's operation id), which the
  sending side can subscribe to. It is not dead-lettered (it is not a failure) and not retried (a
  contended command is a business outcome, not a transient fault). See D9.

### 3.4 Fencing for the application's own writes

`IMessageContext.ExclusiveGrant` exposes `(name, scope, key, operationId, fencingToken)` to the
acquiring receptor. An application that wants its own writes fenced calls
`wh_assert_exclusive_lock(...)` in its transaction (raises a dedicated SQLSTATE when the token is no
longer current), the same contract as `wh_assert_role_epoch`. The framework does not need the token
for release (the operation id is enough, 3.1); it is offered for application fencing.

## 4. Storage

### 4.1 Table

One table per service schema. Migration **542, pending the parent's confirmation** (536 and 537 to
541 are taken by work in flight; whichever merges second renumbers). With `.down.sql`,
`<docs>`/`<tests>` tags per function, linted with `scripts/Lint-MigrationSql.ps1`. Additive; not in
the bootstrap closure.

```sql
CREATE SEQUENCE __SCHEMA__.wh_exclusive_lock_tokens;   -- fencing tokens, never reused

CREATE TABLE __SCHEMA__.wh_exclusive_locks (
  lock_name                TEXT        NOT NULL,
  scope_key                TEXT        NOT NULL,   -- tenant id, or '' for Global
  lock_key                 TEXT        NOT NULL,   -- canonical string form of the key
  holder_operation_id      UUID,                   -- NULL = vacant
  fencing_token            BIGINT,                 -- nextval on every new holding
  acquired_at              TIMESTAMPTZ,
  lease_expires_at         TIMESTAMPTZ,
  lease                    INTERVAL,
  saga_id                  UUID,                   -- set when a saga adopts the holding (5.3)
  acquired_by_message_id   UUID,                   -- for operators
  acquired_by_instance_id  UUID,                   -- informational; liveness is NOT tied to it
  last_holder_operation_id UUID,
  last_vacated_at          TIMESTAMPTZ,
  last_vacated_reason      TEXT,                   -- released | expired | abandoned | compensated | forced
  PRIMARY KEY (lock_name, scope_key, lock_key)
);
-- release by operation id
CREATE UNIQUE INDEX ... ON wh_exclusive_locks (lock_name, scope_key, holder_operation_id)
  WHERE holder_operation_id IS NOT NULL;
-- the reaper
CREATE INDEX ... ON wh_exclusive_locks (lease_expires_at) WHERE holder_operation_id IS NOT NULL;
```

### 4.2 Why it differs from `wh_role_assignments`

- **The holder is an operation, not an instance.** A role is valid while its instance lives. An
  operation outlives the instance that started it (its next step runs anywhere), so validity is the
  lease alone, never `wh_service_instances` or evictions. Killing the acquiring pod does not free the
  lock; only an ending, the lease, the saga watchdog or an operator does.
- **The fencing token comes from a sequence, not a per-row counter.** Business keys are unbounded, so
  vacant rows are purged (5.4). A per-row epoch would restart after a purge; a sequence never goes
  backwards.
- **No advisory lock in the acquire.** `INSERT ... ON CONFLICT (lock_name, scope_key, lock_key) DO
  UPDATE ... WHERE vacant OR lease expired OR holder = this operation RETURNING ...` is atomic on the
  primary key. The role vote needed an advisory lock because it also read other tables; this does not.
- **One holding per operation per name**, enforced by the partial unique index. An operation that
  needs two keys of the same name is two operations; documented.

### 4.3 Functions

| Function | Does |
|---|---|
| `wh_acquire_exclusive_lock(name, scope, key, operation_id, lease, message_id, instance_id)` | One statement. Grants a vacant or expired row (new token), or re-enters the caller's own holding (same token, lease extended), else returns the current holder. Taking over an expired holding records it in `last_vacated_*` and returns it, so the expiry is reported once. |
| `wh_release_exclusive_lock(name, scope, operation_id, reason)` | Vacates the row this operation holds, if any. Not held is a no-op that reports `not_held`. `NOTIFY wh_exclusive_lock_released` with the key, for waiters (7). |
| `wh_compensate_exclusive_lock(name, scope, key, fencing_token)` | Vacates only when the token matches; used when the acquiring receptor throws (5.1). |
| `wh_attach_exclusive_lock_saga(name, scope, operation_id, saga_id)` / `wh_renew_exclusive_lock_for_saga(saga_id)` | Saga binding and progress renewal (5.3). |
| `wh_assert_exclusive_lock(name, scope, key, fencing_token)` | Raises a dedicated SQLSTATE when the token is not current (3.4). |
| `wh_reap_expired_exclusive_locks(batch)` | Vacates up to `batch` expired holdings, `FOR UPDATE SKIP LOCKED`, returning them. |
| `wh_purge_vacant_exclusive_locks(older_than, batch)` | Retention, bounded. |
| `wh_exclusive_lock_status(...)` | Read-only operator view. |

Every time comparison uses `now()`. Nothing touches `process_work_batch` or the claim paths: a service
that declares no exclusive operation pays nothing.

## 5. Lifecycle

### 5.1 Acquire and release in the pipeline

**Acquire** runs in the generated invoker of an `[ExclusiveOperation]` command's receptor, right
after `AdmitReceptorAsync` admits it and before `HandleAsync`, in the receptor's own scope. That one
place covers local dispatch, cascade and the inbox path on the receiving service. It never runs at the
sender's outbox: the decision point is where the receptor runs. It is emitted by the generator only
for commands that carry the attribute, so there is nothing to register and nothing to forget, and a
command without the attribute pays nothing.

**Atomicity.** The research shows no transaction is shared between the receptor and the write of its
emitted events, so the rule is implemented as **acquire, then compensate**:

- Acquire commits in its own statement. If `HandleAsync` throws, or the emission of its returned
  messages fails before the dispatch returns, the step calls `wh_compensate_exclusive_lock` with the
  grant's token in a `finally` path, so nothing is held for an operation that did not start.
- The remaining window is a process that dies **between** acquire and the outbox commit. On the inbox
  path that is harmless: the inbox lease lapses, the command is redelivered, and the retry re-enters
  its own holding (same operation id). On local dispatch the command itself is lost with the process;
  the holding lingers until its lease ends and is then reported as `ExclusiveLockExpired`. D6 records
  the stronger alternative (folding the acquire into the commit) and why it is not recommended for 1.0.

**Release** runs when an `[EndsExclusiveOperation]` event is processed in the service that owns the
operation, at that event's `PostLifecycle` stage (after its perspectives in that service applied, so
the next operation sees finished read models; D7). The framework reads the operation id with the
generated extractor and calls `wh_release_exclusive_lock`. It is idempotent: a duplicate ending, or a
late ending of an operation whose holding was already taken over, holds nothing and changes nothing
(counted as `not_held`).

### 5.2 Crash, timeout, redelivery

| Situation | What happens |
|---|---|
| Receptor throws | Compensation releases by token. The inbox retries per its policy; each retry acquires again. |
| Process dies after acquire, before the outbox commit | Inbox: redelivery re-enters the holding. Local: the holding expires by lease and is reported. |
| Process dies after the commit | The holding stays. The operation's next messages continue on other instances; the ending releases. Instance death is never a reason to release. |
| The operation never ends (a lost message, a step that fails without emitting the failure event) | The lease expires. The reaper maintenance step vacates expired holdings (bounded batch per cycle) and publishes `ExclusiveLockExpired` (name, scope, key, operation id, held-for). The next acquire would take over an expired holding by itself; the reaper exists so the expiry is reported promptly even when nobody asks for the key. |
| Same command redelivered, or the caller retries with the same operation id | Re-enters: same token, lease extended. |
| A different operation for the same key | Contention policy (7). |
| Ending event after expiry and takeover | Its operation id holds nothing; no-op, counted, logged at Information with both operation ids. |
| Database restart | Holdings are rows; they survive. |

### 5.3 Sagas

When a saga is initiated by the receptor of an exclusive command (`InitiateSagaAsync` while a grant is
in the receptor's scope), the framework attaches the saga id to the holding. From then on:

- The saga's terminal events (`ISagaCompletedEvent`, `ISagaRolledBackEvent`,
  `ISagaCompletionAbandonedEvent`) end the operation; diagnostic 3 accepts a saga binding as the
  ending. The simplest declaration is `OperationId` = the saga id.
- The watchdog renews the lease on each tick that observes progress and releases with reason
  `abandoned` when it abandons the saga. A slow saga keeps its lock; a stuck one loses it on the
  horizon the watchdog already uses (`MaxConsecutiveStalls`), and the application gets both
  `SagaCompletionAbandonedEvent` and `ExclusiveLockExpired`. This is the issue's "recovery reuses the
  saga watchdog", with no second stall detector.

### 5.4 Retention

Vacant rows are purged after `VacantRetention` (default 7 days, matching multi-stream runs) by the
same maintenance step, bounded per cycle. Safe because tokens come from a sequence.

## 6. Scope and tenancy

The scope is the tenant the receptor runs under (`IScopeContextAccessor.Current.Scope.TenantId`), the
source collective scopes key by. An exclusive command processed with **no** tenant fails closed with a
typed error unless the operation is declared `Scope = ExclusiveScope.Global`. Two tenants never contend
by accident, and a missing scope never silently widens to global. The release runs under the ending
event's tenant; an ending event processed under a different tenant holds nothing (and is counted).

## 7. Contention policy

| Policy | Behavior | Ships |
|---|---|---|
| `Reject` (default) | Local: `ExclusiveOperationInProgressException`. Inbox: completed without running, `ExclusiveOperationRefused` published (3.3). | 1.0 |
| `Wait(timeout)` | Local: waits for `NOTIFY wh_exclusive_lock_released` on the key (poll as backstop) up to the timeout, then rejects. Inbox: the row is rescheduled through `scheduled_for` with backoff instead of holding the inbox lease, **not** counted toward `MaxInboxAttempts` (a new "deferred" outcome beside failure), and rejected once the timeout from first receipt passes. | After 1.0 unless the owner wants it in (D2) |
| `Queue` | Not built. Documented alternative: route the operation's commands through one stream, which gives FIFO without a lock. | Docs only (D2) |

## 8. Cross-service operations

The service that handles the `[ExclusiveOperation]` command owns the operation: the lock table is in
its schema. Completion may be observed elsewhere: the `[EndsExclusiveOperation]` event is published,
and the owning service releases when it receives it. The generator adds the owning service's
subscription to each ending event (the same way receptors subscribe), and startup invariant 6 fails a
service that owns an operation but does not receive one of its endings. Because release goes by
operation id carried in the event, nothing needs to cross the wire beyond the event itself.

There is no lock spanning service databases and none is proposed: one owner per operation name,
decided by where the command is handled.

## 9. Observability

- **Metrics** (`WhizbangMetrics`; tags lock name and outcome only, never key or tenant, to bound
  cardinality): `whizbang.exclusive.acquire` (granted, reentered, contended, took_over_expired),
  `whizbang.exclusive.release` (released, not_held, compensated, abandoned), `whizbang.exclusive.expired`,
  `whizbang.exclusive.held_duration` and `whizbang.exclusive.wait_duration` histograms, an observable
  gauge of holdings per name read on the maintenance cycle.
- **Events**: `ExclusiveLockExpired` and `ExclusiveOperationRefused` always (the application must be able
  to react). `ExclusiveLockAcquired` and `ExclusiveLockReleased` as opt-in system events (D5).
- **Logs**: contention at Information with both operation ids; expiry at Warning; not-held release at
  Information.
- **Status**: `wh_exclusive_lock_status()` and a C# reader for the diagnostics endpoint: who holds
  what, since when, lease remaining, last vacancy and why.
- **Tracing**: acquire, compensate and release are spans on the dispatch activity.
- **Operator release**: `IExclusiveOperations.ForceReleaseAsync(name, scope, key, reason)` records
  reason `forced` and publishes `ExclusiveLockReleased` regardless of the opt-in.

## 10. Interaction summary

| Area | Interaction |
|---|---|
| Outbox | Unchanged. Acquire runs before the receptor; compensation covers a failed emission. |
| Inbox | Acquire at receptor invocation on the receiving side; inbox dedupe means a processed command never re-acquires. `Reject` completes the message and publishes a refusal. `Wait` needs a deferred, not-counted retry outcome (7). |
| Perspectives | Not involved in acquire. Release at the ending event's `PostLifecycle` in the owning service. |
| Sagas | 5.3. |
| Multi-instance claims, leases, partition ownership | Untouched. Any instance acquires, any instance releases. |
| Multi-stream commands | `[ExclusiveOperation(..., OperationId = nameof(RunId))]`; the run-completed event ends it. |
| Receptor interceptors | Admission runs first; a denied command never acquires. |

## 11. Test strategy

Strict red/green per slice, 100% line and branch coverage of new code, no clock reads, no sleeps.

- **Contract suite** `ExclusiveLockStoreContractTests` in `Whizbang.Testing/Contracts`, run against the
  in-memory store (`FakeTimeProvider`) and the Postgres stores (EF Core and Dapper): grant, re-entry,
  contention, release by operation id, compensation by token, expired takeover, reaper and purge bounds,
  a purge never letting a token repeat.
- **SQL tests** per function; time advanced by shifting stored timestamps back (the `_ageAsync` pattern
  of `RoleAssignmentSqlTests`).
- **Generator tests**: extractors for each accepted key type; each diagnostic fires on its bad input
  and is silent on the good one.
- **Dispatcher unit tests** (`Whizbang.Core.Unit.Dispatcher.Tests`): acquire after admission and before
  the receptor on local, cascade and inbox invokers; compensation on throw and on failed emission;
  `Reject` on each path; missing tenant fails closed; a denied command never acquires.
- **Integration (Postgres)**: N concurrent commands for one key across two instances, exactly one runs;
  the acquiring instance killed mid-operation and the ending processed on the other releases; lease
  expiry reaped and reported once; a late ending after takeover leaves the new holding intact.
- **Multi-service** (`MultiServiceHarness`): command handled in A, ending emitted in B, A releases.
- **Sagas**: holding renewed by progress ticks, released on completion, released as `abandoned`.
- **Design-choice locks** (a test that fails if the choice flips): Reject is the default; tenant is the
  default scope; instance death does not release; release by operation id never frees another
  operation's holding; the inbox refusal is neither retried nor dead-lettered.

## 12. Slices

1. Docs-site proposal page (docs repo, by the parent session).
2. Core contracts (attributes, `IExclusiveOperations`, `IExclusiveLockStore`, grant, exception,
   refusal and expiry events, options) and the in-memory store with the contract suite.
3. Migration 542 (pending confirmation), Postgres stores for EF Core and Dapper, SQL tests.
4. Generator: extractors, registry entries, diagnostics 1 to 5.
5. Invoker acquire and compensation, release at `PostLifecycle`, ending subscriptions, startup
   invariant 6, inbox refusal; integration and multi-service tests.
6. Reaper and purge maintenance step, expiry event, metrics, status reader, force release.
7. Saga binding.
8. `Wait` (if D2 brings it into 1.0).

Rough size: slices 2 to 7 are about three weeks of focused work; slice 8 about one more.

## 13. Open decisions, with a recommendation each

- **D1. Declarative, explicit, or both?** Recommend **both**: the attributes as the documented default,
  `IExclusiveOperations.AcquireAsync` for keys known only after loading state, one store and one
  release rule behind both.
- **D2. Default on contention, Wait, Queue.** Recommend **Reject** as the default and the only policy in
  1.0; `Wait` after 1.0 (its inbox form needs a new deferred retry outcome); **no Queue**, with "route
  the operation's commands through one stream" documented as the serialize-in-order pattern.
- **D3. Lease renewal.** Recommend a fixed lease per operation, renewed only by the saga watchdog when a
  saga is bound. Rejected: renewal by every message of the operation (a write per step on the hot path,
  and it would need the lock table in every service).
- **D4. How an ending names its holding.** Recommend a **declared operation id property** on the
  command and on every ending event (3.1), enforced by the generator. Rejected for 1.0: carrying the
  grant in the cascade automatically, because cascade metadata today is neither copied to children nor
  written to the wire; building that is a general "operation context" feature worth its own issue.
  Release by key alone is rejected outright (it can free a newer operation's holding).
- **D5. Which events always publish.** Recommend `ExclusiveLockExpired` and `ExclusiveOperationRefused`
  always, `ExclusiveLockAcquired`/`Released` opt-in system events, metrics for everything.
- **D6. Atomicity.** Recommend **acquire then compensate** (5.1). The alternative, folding the acquire
  into the commit through `DispatchOutboxCollector` and `HandlerCommitRequest`, would need the receptor's
  emission to commit in one transaction on every path; today only the composite inbox path does that, so
  it would mean reworking local dispatch persistence. The residual window (local dispatch, process death
  between acquire and commit) costs one lease of unavailability and is reported.
- **D7. Release point.** Recommend the ending event's `PostLifecycle` in the owning service. Not waiting
  for other services' perspectives.
- **D8. Migration number.** 542, pending the parent's confirmation.
- **D9. Refusal on the inbox path.** Recommend completing the command and publishing
  `ExclusiveOperationRefused`; not a dead letter (not a failure), not a retry (not transient). The
  alternative, a new dead-letter reason, puts business outcomes into an operator queue.
- **D10. Scheduling.** The 2026-10-20 decision deferred this design until every other open 1.0 issue
  closed or the owner said to start. This plan was started on the parent session's instruction; the
  owner should confirm that implementation may begin now.
