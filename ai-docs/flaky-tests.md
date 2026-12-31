# Flaky Test Patterns and Fixes

> **Purpose**: Guide for identifying and fixing flaky tests in the Whizbang test suite. Read this when tests pass sometimes but fail other times.

## Quick Diagnosis

When a test fails intermittently, check these patterns in order:

1. **Static shared resources** → Add `[NotInParallel]`
2. **Missing event waiters** → Wait for ALL events that affect asserted data
3. **Insufficient timeouts** → Increase waiter/delay timeouts for parallel load
4. **Timing-sensitive operations** → Use deterministic synchronization instead of delays
5. **A fake-clock advance that is lost** → Check the clock double reports a timer only after it registers it (Pattern 10)
6. **The class that runs last times out, or the process is killed (exit 137)** → Find what the process keeps for each
   finished test (Pattern 13)

---

## Pattern 1: Static Shared Resources

### Symptoms
- Test passes in isolation, fails in parallel
- Assertions on exact counts fail (e.g., "expected 1024, got 1019")
- Resource state contaminated by other tests

### Root Cause
Static singletons (pools, caches, registries) are shared across parallel tests.

### Example
```csharp
// PolicyContextPool is static - shared across all tests
public static class PolicyContextPool {
  private static readonly ConcurrentBag<PolicyContext> _pool = [];
  private static int _poolSize;
  private const int MAX_POOL_SIZE = 1024;
}
```

### Fix
```csharp
// Add NotInParallel to isolate tests using shared static resources
[NotInParallel("PolicyContextPool")]
public class PolicyContextPoolTests {
  // Tests now run sequentially, no interference
}

// Also relax exact assertions to tolerate minor drift
await Assert.That(reusedCount).IsGreaterThanOrEqualTo(970)  // Not exactly 1024
  .Because("Pool should reuse approximately 1024 contexts");
```

### Prefer removing the read over serializing it

When the static is a value the code under test *reads* (a process-wide setting), the better fix is to stop
reading it: pass the value explicitly so the test never depends on what another test last wrote. Serialize
only the tests that are about the static itself.

Worked example: every `AddWhizbangSagas` call sets `SagaItemStreams.AppDefaultNamespace`, the process-wide
per-item stream namespace. `SagaItemCompletionReconcilerTests` derived each item's stream id twice through
it, once in the reconciler and once in its stub reader, and failed with "Reconciler queried unknown per-item
stream" whenever a parallel test registered sagas in between. The fix:

- **Readers stop reading it.** The reconciler tests pass an explicit `ISagaItemStreamIdDeriver`; the
  watchdog tests give their service host-registered options with a namespace of their own.
- **The race is reproduced, not hoped away.** `ProcessWideSagaNamespace.RegisterElsewhere()` registers
  sagas in a throwaway container between the two derivations, so a test that still reads the global fails
  every run, and the test asserts that the registration happened.
- **Writers share one key and restore.** Every test that calls `AddWhizbangSagas` or asserts on the global
  runs under `[NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]` and puts the prior value back
  (`using var _ = new ProcessWideSagaNamespace();`).

### Never empty a process-wide registry to reach a branch

A key serializes only the tests that carry that same key: different keys run side by side. So a test that
empties a registry every host reads (and puts it back in a `finally`) breaks whichever test under another key
reads it in between. `WhizbangIdProviderRegistryCoverageTests` emptied the WhizbangId DI callback list to reach
`InvokeDICallbacks`'s "nothing registered" guard; `AddWhizbangIdProviders_WithCustomProvider_UsesCustomProviderAsync`
(key `WhizbangIdProvider`) then built a container with no typed providers and failed with "No service for type
IWhizbangIdProvider`1[RegistryTestId1]". The fix: the method's body takes the registrations as an argument, and
the tests hand it their own list, so nothing shared is ever emptied.

### When to Use `[NotInParallel]`
- Tests that modify static state
- Tests that assert on exact counts from shared resources
- Tests that use shared external resources (ServiceBus topics, database connections)

A keyed test never runs beside an unconstrained one in this repository, as in TUnit before 1.40:
`tests/KeyedNotInParallelRunsApart.cs` restores that in every test project (see
`ai-docs/efcore-test-parallelism.md`, "How TUnit schedules the three kinds").

---

## Pattern 2: Missing Event Waiters

### Symptoms
- Test times out waiting for data
- Assertions fail with wrong values (e.g., "expected 88, got 0")
- Data appears eventually if you add delays

### Root Cause
The test waits for Event A but asserts on data set by Event B.

### Example - WRONG
```csharp
// Only waits for ProductCreatedEvent
using var waiter = fixture.CreatePerspectiveWaiter<ProductCreatedEvent>(
  inventoryPerspectives: 2, bffPerspectives: 2);
await fixture.Dispatcher.SendAsync(command);
await waiter.WaitAsync();

// BUT inventory quantity is set by InventoryRestockedEvent!
var inventoryLevel = await fixture.InventoryLens.GetByProductIdAsync(productId);
await Assert.That(inventoryLevel.Quantity).IsEqualTo(88);  // FAILS - InventoryRestockedEvent not processed yet
```

### Fix - CORRECT
```csharp
// Wait for BOTH events that affect the data being asserted
using var productWaiter = fixture.CreatePerspectiveWaiter<ProductCreatedEvent>(
  inventoryPerspectives: 2, bffPerspectives: 2);
using var restockWaiter = fixture.CreatePerspectiveWaiter<InventoryRestockedEvent>(
  inventoryPerspectives: 1, bffPerspectives: 1);
await fixture.Dispatcher.SendAsync(command);
await productWaiter.WaitAsync();
await restockWaiter.WaitAsync();  // Now inventory quantity is set

var inventoryLevel = await fixture.InventoryLens.GetByProductIdAsync(productId);
await Assert.That(inventoryLevel.Quantity).IsEqualTo(88);  // PASSES
```

### Rule
**Always wait for ALL events that affect the data you're asserting on.**

In the ECommerce sample:
- `ProductCreatedEvent` → Sets product name, description, price
- `InventoryRestockedEvent` → Sets inventory quantity, available

---

## Pattern 3: Insufficient Timeouts

### Symptoms
- Test passes locally, fails in CI
- Test passes alone, fails in full suite
- `TimeoutException` from `PerspectiveCompletionWaiter`

### Root Cause
Under parallel test load, operations take longer:
- ServiceBus emulator message delivery slows down
- Database connections contend
- CPU time is shared across test processes

### Example - WRONG
```csharp
// 150s might not be enough for 72 perspective invocations under load
await productWaiter.WaitAsync(timeoutMilliseconds: 150000);
```

### Fix - CORRECT
```csharp
// Use generous timeouts for bulk operations
// 200s timeout: 72 perspective invocations across 2 hosts via ServiceBus emulator
await productWaiter.WaitAsync(timeoutMilliseconds: 200000);
```

### Timeout Guidelines

| Operation | Recommended Timeout |
|-----------|-------------------|
| Single product (4-6 perspectives) | 45s |
| Multiple products (20+ perspectives) | 150s |
| Bulk operations (50+ perspectives) | 300s |
| Timer-based tests under load | 600ms+ delays |

**Note**: For bulk operations with 72+ perspective invocations across ServiceBus emulator, use 300s (5 minutes) waiter timeout and 360s (6 minutes) test timeout.

---

## Pattern 4: Timing-Sensitive Operations

### Symptoms
- Test uses `Task.Delay` to wait for async operations
- Passes with longer delays, fails with shorter ones
- Fails more often under system load

### Root Cause
Fixed delays don't account for system load variations.

### Example - WRONG
```csharp
// 300ms might not be enough for timer to tick under parallel load
await Task.Delay(300);
var unitId2 = await strategy.QueueMessageAsync(message2);
await Assert.That(unitId2).IsNotEqualTo(unitId1);  // FAILS - timer hasn't ticked yet
```

### Fix - CORRECT
```csharp
// Use generous delays (600ms = 12x the 50ms timer interval)
await Task.Delay(600);
var unitId2 = await strategy.QueueMessageAsync(message2);
await Assert.That(unitId2).IsNotEqualTo(unitId1);  // PASSES
```

### Better Fix - Deterministic Synchronization
```csharp
// Use TaskCompletionSource instead of arbitrary delays
var flushed = new TaskCompletionSource<bool>();
strategy.OnFlushRequested += async (unitId, ct) => {
  flushed.TrySetResult(true);
  await Task.CompletedTask;
};

await strategy.QueueMessageAsync(message1);
await flushed.Task.WaitAsync(TimeSpan.FromSeconds(2));  // Deterministic wait
var unitId2 = await strategy.QueueMessageAsync(message2);
```

---

## Common Fixes Summary

| Problem | Quick Fix |
|---------|-----------|
| Static resource interference | Add `[NotInParallel("ResourceName")]` |
| Wrong data in assertion | Add waiter for the event that sets that data |
| Timeout waiting for perspectives | Increase `timeoutMilliseconds` to 200000 |
| Timer test fails under load | Increase `Task.Delay` to 600ms+ |
| Exact count assertions fail | Use ranges (≥970 instead of ==1024) |

---

## Test Attributes Reference

```csharp
// Prevent parallel execution with other tests in same group
[NotInParallel("ServiceBus")]

// Set test timeout (includes fixture setup time)
[Timeout(240000)]  // 240 seconds

// Category for filtering
[Category("Integration")]
```

---

## Debugging Flaky Tests

1. **Run test in isolation**: `dotnet run -- --treenode-filter "/*/*/*/TestName"`
2. **Check if it's timing-related**: Increase all delays/timeouts by 2x
3. **Check for static state**: Search for `static` in the test and related code
4. **Check event flow**: Ensure all events affecting asserted data are waited for
5. **Add diagnostic logging**: Use `Console.WriteLine` to trace execution order

---

## Pattern 5: Database Connection Pool Exhaustion

### Symptoms
- `TaskCanceledException: A task was canceled` during assertions
- Error appears in stderr as "Unhandled exception"
- Tests pass individually, fail under parallel load
- Transient failures with PostgreSQL tests

### Root Cause
Many parallel tests competing for PostgreSQL connections can exhaust the connection pool, causing cancellation tokens to trigger.

### Fix
Size the parallelism to the container, not the other way round, and never serialize a class because it "uses
PostgreSQL". Each test owns a database, so the container's capacity is what tests share: the EF Core project runs
under one assembly-wide `[ParallelLimiter<EFCorePostgresParallelism>]` sized to `max_connections`, and a guard test
reads the live container's `max_connections` against that limit. A class serializes only on what it really shares,
with a key named for that resource and the reason on the attribute's line. See
[efcore-test-parallelism.md](efcore-test-parallelism.md) (#2069).

---

## Pattern 6: Timing-Sensitive Race Condition Tests

### Symptoms
- Test uses `Task.Delay` with timeouts to wait for background operations
- Test simulates realistic delays (e.g., 100-500ms latency)
- Test passes in isolation, fails under parallel load
- `TaskCanceledException` during assertions

### Root Cause
Tests that simulate realistic timing (delays, latencies, retry intervals) are extremely sensitive to CPU contention. Under parallel test load, background workers don't get enough CPU time to complete their work within expected timeouts.

### Example - Race Condition Test
```csharp
// Test waits 15 seconds for 10 messages × 3 retry attempts
// Works in isolation, but CPU contention causes timeouts under parallel load
await Task.Delay(15000, cancellationToken);
await Assert.That(publishStrategy.PublishedWork).Count().IsEqualTo(10);  // FAILS with TaskCanceledException
```

### Fix
```csharp
// Add NotInParallel to isolate timing-sensitive tests
[NotInParallel("WorkerRaceCondition")]
public class OutboxWorkerRaceConditionTests {
  // Tests now have dedicated CPU time for accurate timing
}
```

### When to Use for Race Condition Tests
- Tests that simulate realistic latencies (50-500ms delays)
- Tests that run background workers with polling intervals
- Tests that wait for multiple retry cycles
- Tests where timing accuracy is critical to assertions

---

## Pattern 7: A Worker Test That Never Ran the Worker

### Symptoms
- Test passes in isolation, fails intermittently on CI (and only on CI)
- Failure appears in **milliseconds**, not at a timeout
- `AssertionException` on a state the worker should have changed, or `IsCompletedSuccessfully` false
- Coverage shows the worker's constructor fully hit but `ExecuteAsync`'s `MoveNext` at 0 lines

### Root Cause
.NET 10 changed `BackgroundService.StartAsync` to
`_executeTask = Task.Run(() => ExecuteAsync(_stoppingCts.Token), _stoppingCts.Token)`.

Two consequences:
- `ExecuteAsync` no longer runs synchronously up to its first `await`. `StartAsync` returning means
  the worker was *scheduled*, nothing more.
- `Task.Run(action, token)` **never invokes the delegate** if the token is already canceled when the
  work item is dequeued. The task settles `Canceled`, which satisfies both `IsCompleted == true`
  and `IsFaulted == false` — so a "did it stop cleanly?" assertion passes having run no code.

The task returned by `StartAsync` is `Task.CompletedTask`, so awaiting **it** as a shutdown barrier
is a no-op and any assertion after it reads state that has not necessarily settled.

### Example - WRONG
```csharp
var workerTask = worker.StartAsync(cts.Token);   // NOT the worker body
cts.Cancel();
try { await workerTask; } catch (OperationCanceledException) { }   // a no-op
await Assert.That(fake.CallCount).IsEqualTo(0);  // true even if the body never ran
```

### Fix - CORRECT
```csharp
await worker.StartAsync(cts.Token);                        // await, so ExecuteTask is populated
await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));    // a signal the BODY emits
await cts.CancelAsync();
await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30))
  .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
await Assert.That(fake.CallCount).IsEqualTo(0)
  .Because("the worker provably reached the gate and still claimed nothing");
```

`SuppressThrowing` is deliberate: a task exiting through a cancellation catch settles
`RanToCompletion` **or** `Canceled` by thread-pool timing, and either is a clean stop.

### Rule
Never treat `StartAsync` returning — or awaiting what it returned — as evidence the worker did
anything. Wait on a signal the worker body itself emits (a `TaskCompletionSource` a fake gate,
logger or collaborator completes when the loop actually reaches it), then assert. If a worker
exposes no such signal, an `internal` test seam on the production type is acceptable; there is
precedent in `PerStreamSerializer.RunIdleSweepNowAsync`.

### Also check the fixtures
This shape hides one level down, in a fixture's own `StopAsync` helper, where a scan over test
method bodies will not see it. One such fixture caused a CI-only failure that reproduced on no
local run.

### Why it matters beyond flakiness
These tests execute the lines, so they **count as covered** while guaranteeing nothing. Making one
wait properly is what exposed a production hang: a worker's readiness signal was never settled on
its schema-gate cancellation path, so any caller awaiting it parked forever. See
`contributors/ai-agent-guide` in the docs site for the full taxonomy (four shapes, 314 sites) and
the verification discipline that goes with it.

---

## Pattern 8: A Database-Clock Window Spread Across Statements

### Symptoms
- A SQL test that seeds a timestamp (`last_work_at = NOW()`, `last_attempt_at = NOW() - 30ms`) and
  then asserts a time-window decision (debounce suppressed, rapid run advanced) fails on loaded CI
- The failure is the "window expired" outcome: the doorbell rang, the run reset to zero

### Root Cause
`NOW()` is the start time of the **current transaction**. A seed written by one autocommit
statement and a decision made by the next are two transactions, so the gap the function reads is
the seeded gap **plus however long the test took between them**. Against the doorbell debounce's
windows (50 ms floor, 200 ms rapid gap since migration 1112, 30 s heartbeat liveness) that is a race the test loses
whenever the runner stalls.

### Fix - CORRECT
Seed and decide in ONE transaction. Every `NOW()` inside it is the same instant, so the gap the
function reads is exactly the one written, whatever the elapsed time:

```csharp
await using var tx = await conn.BeginTransactionAsync();
await _registerInstanceAsync(conn, instance);          // heartbeat = NOW()
await _armWatermarkAsync(conn, instance);              // last_work_at = NOW()
await _stampAsync(conn, batchSize: 10);                // the debounce reads NOW(): zero elapsed
await tx.CommitAsync();
```

Assert stored timestamps by equality with the transaction's own `SELECT NOW()`, never as
"age less than N seconds". Seed heartbeats on the database clock (`NOW() + offset`), never
`DateTimeOffset.UtcNow`. Rows a function must see as committed (the commit-sequence stamper's
fence) are written before the transaction opens. Examples: `NotifyDebounceSqlTests._atOneInstantAsync`,
`NotifyDebounceEscalationSqlTests._ringAfterGapAsync`, `StampPendingCommitSequencesSqlTests._stampAtOneInstantAsync`.

---

## Pattern 9: A Catalog Lookup Answered From a Cache Older Than Another Session's Commit

### Symptoms
- A test where one session waits (on an advisory lock, a signal) while another commits DDL, and the waiter then asks
  whether the new object exists, fails sometimes: the waiter says "missing" and does the work a second time
- It passes almost every run, and passes more often the more DDL the other session committed

### Root Cause
`to_regclass`, `to_regprocedure` and every other name lookup are answered from the session's catalog cache, including
a cached "no such object". A session refreshes that cache when a transaction **starts** and when it **locks a
relation**. A statement inside an open transaction that touches no relation, such as `SELECT to_regclass(...)` after
`pg_advisory_xact_lock`, refreshes nothing, so it keeps the answer the session cached before the other commit. It
passes sometimes only because a commit that fills the shared invalidation queue makes the server signal lagging
sessions to catch up, and whether the waiter is the one signaled is a race. The bootstrap's recheck under the schema
lock had exactly this defect (`SchemaBootstrapPhaseTests.AWaiterWhoseHolderAppliedTheClosureMeanwhile_AppliesNothingAsync`
flaked; see `schema-initialization-connections.md`, Trap 4).

### Fix - CORRECT
Ask the catalog tables, which a statement reads under its own snapshot, and make sure that snapshot is fresh:

```sql
SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_class AS c
                 JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND c.relname = 'wh_bootstrap_closure')
```

and begin the transaction as read committed explicitly, since a repeatable read default takes the snapshot at the
first statement. To reproduce it deterministically, keep the other session's commit small (a table or two) so it
never fills the queue; then the stale answer comes back every time.

---

## Pattern 10: A Fake Clock That Reports a Timer Before It Holds It

### Symptoms
- A test that owns a `FakeTimeProvider` waits for a wait to be "armed", advances the clock, and then runs out its
  `[Timeout]`, ending in `TaskCanceledException` from the test method itself
- Almost every run passes; the one that fails shows the worker parked on a wait the test already advanced past

### Root Cause
A clock double that overrides `CreateTimer` (or wraps `ITimer.Change`) and signals "armed" **before** calling
`base.CreateTimer` / `inner.Change`. The signal releases the test on another thread, and if the test's
`clock.Advance(due)` runs before the base call registers the timer, `FakeTimeProvider` has nothing to fire. The timer
is then registered against the advanced time and is due one more interval later, which no test step ever supplies.
`PerspectiveWorkerInjectedClockTests.BlockingRewindScan_RepollsOnTheInjectedClock_AndReportsTheWaitItMeasuredAsync`
failed this way in a merge-queue run (#2020); the production worker was correct.

### Example - WRONG
```csharp
public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
  _onArmed(dueTime);                                  // the test may advance right here
  return base.CreateTimer(callback, state, dueTime, period);
}
```

### Fix - CORRECT
```csharp
public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
  var timer = base.CreateTimer(callback, state, dueTime, period);
  _onArmed(dueTime);                                  // an advance from here on fires it
  return timer;
}
```

The same order applies to a wrapped `Change`: call `inner.Change` first, then report. The shared
`tests/Whizbang.Core.Component.Tests/Workers/ArmingClock.cs` already does this; prefer it to a private copy.

### The same loss with a correct clock: an advance that meets the loop's re-arm
A worker loop that re-arms its timer at the end of each tick (`PeriodicTimer.Period = ...`, an idle backoff) loses an
advance that lands meanwhile, with no fault in the clock. `Advance` moves the time first and looks for due timers second;
a re-arm between the two is due one period after the **new** time, so nothing fires. A test that is signaled from inside a
tick (a publish, a callback) and advances at once races the end of that same tick, and hangs once in many loaded runs
(#3260, `PacedBackfillEndToEndTests`). Either wait for the re-arm to be reported before advancing (`ArmingClock`), or fire the
loop's timer by hand and wait for its re-arm as the tick's end (that test's `TickedClock`).

### Rule
A clock double reports a wait only once an advance would end it. To prove the order, advance the clock from inside
the report itself (the earliest any test could) and assert the timer fired; with the wrong order that test fails every
run rather than once in a thousand.

---

## Pattern 11: Coverage of an Await's Resume That Depends on Who Wins a Race

### Symptoms
- The library-wide coverage gate fails on a line no pull request in the queue touched, for example
  `(3/4 conditions) if (campaignMode != RetryHeldOnStartupMode.Off) {`
- Every test passes; the same gate passed on an earlier queue run with the same tests
- The Cobertura line has a second `jump` condition the source does not show, at 50%

### Root Cause
An `await` inside a `try` in an async method compiles a hidden state dispatch at the start of the `try`: one
outcome for the first pass, the other for resuming after the awaited task suspended. The collector attributes
that hidden branch to the nearest visible line, often the `if` above the `try`. The resume outcome is taken only
when the awaited call genuinely suspends. If one test alone suspends there, and it signals "started" before it
reaches its wait, the test thread can cancel in that window: the wait then completes canceled synchronously, the
await never suspends, the test still passes, and the outcome goes untaken. `DeadLetterRecoveryWorker`'s startup
campaign lost a merge-queue run this way (PR #2212's queue run): its cancellation test signalled
`PurgeStartedSignal` and then called `Task.Delay(Timeout.Infinite, ct)`, while the worker body ran on the thread
pool through `StartAsync`.

### Fix - CORRECT
Run the worker body on the test thread through a test subclass that calls the protected `ExecuteAsync`, so the
call returns only at the first real suspension, then assert that suspension before acting:

```csharp
var run = worker.RunBodyAsync(cts.Token);                 // returns at the first real suspension
await Assert.That(svc.PurgeStartedSignal.Task.IsCompleted).IsTrue();
await Assert.That(run.IsCompleted).IsFalse();             // the await suspended, so cancel resumes it
await cts.CancelAsync();
await run.WaitAsync(timeout);
```

The same shape hides in a worker loop's `while (!stoppingToken.IsCancellationRequested)`: its false outcome is
taken only when an iteration finishes normally after the stop, while tests usually stop the worker inside a wait and
leave through the cancellation catch. `HeartbeatWorker`'s beat loop lost PR #2209's queue run this way; the fix is a
collaborator that cancels the stop token and then completes normally, so the loop always returns to its condition
canceled.

To find others, compare per-line condition coverage across several queue runs' `coverage-unit` and
`coverage-component` artifacts: on an unchanged line, a count that differs between runs is timing-dependent.

### Rule
When a single test is the only one that makes an await suspend, make the suspension structural (same-thread body,
asserted `IsCompleted == false`) rather than a signal raced against a cancellation on another thread.

---

## Pattern 12: An Allocation Count That Holds the Runtime's Work, Not Only the Call's

### Symptoms
- A test that asserts a call allocates nothing (`GC.GetAllocatedBytesForCurrentThread()` around a warmed loop) fails
  once in many runs with a few hundred bytes to a few KB, under coverage or CPU load, on a branch that does not touch
  the code it measures (#2886: 4.8 to 8.1 KB against a form read; #2955: 1,160 bytes against a stream id check)
- The same test passes every time when its class runs alone
- Or the meter itself fails with "1 method(s) were compiled on this thread while the call was counted" (#2997: a
  dispatcher invoke, `dynamicClass::ResolveService`)

### Root Cause
The thread's allocation count holds every managed allocation on the thread, including the runtime's own: compiling
a method, loading a type it names, filling a lazily built runtime cache. A warm call pays all of that before the
count starts, but only if the counted calls run the very code the warm call ran. With tiered compilation on (the
default) they do not: a method is promoted after some calls, its optimized code is compiled on a background thread and
installed at a moment no test chooses, and the first run of the new code does runtime work on the measuring thread.
Measured on #2886's test: 5 of 18 loaded runs failed with tiering on, 1 of 18 with only on-stack replacement off, 0 of
18 with tiering off. A collection placed inside the counted window adds its own work to the count as well.

Tiering is not the only background code replacement. The dependency injection container's dynamic engine compiles a
service's resolver on a thread-pool thread after the service's first resolutions and installs it whenever that
finishes; the first call that then resolves the service compiles the dynamic method (`dynamicClass::ResolveService`) on
the calling thread. Measured with a JIT event listener on a dispatcher invoke (which resolves its receptor every call):
the compile landed on the 6th, 7th, 8th or 9th invoke from run to run, with and without coverage, and under CI load
after two warm calls, inside the count (#2997). And code another test runs can land on the measuring thread: an
`ActivityListener` or `MeterListener` registered for a source the call writes to runs its callback on that thread.

### Fix - CORRECT
Count with `ThreadAllocationMeter` (`tests/Whizbang.Core.Tests/Helpers`), in a test that runs alone (`[NotInParallel]`
with no key), in a test project that sets `<TieredCompilation>false</TieredCompilation>` and
`<RuntimeHostConfigurationOption Include="Microsoft.Extensions.DependencyInjection.DisableDynamicEngine" Value="true" />`
(the container then resolves by interpretation, as under AOT):

```csharp
var allocated = ThreadAllocationMeter.AllocatedBy(() => validator.ValidateAppend(stream, envelope, ENTRY_POINT), 1_000);
var afterGc = ThreadAllocationMeter.AllocatedAfterCollectionBy(() => _ = TypeNameFormatter.SimpleName(type), 1_000);
await Assert.That(allocated).IsEqualTo(0L);
```

The meter refuses to count unless all three hold. It warms with passes of exactly the counted size until one compiles
nothing on the thread (at most `MAX_WARM_PASSES`, then it fails naming a path that never settles), so a branch first
taken on a later call has run before the count; it fails a count during which a method was compiled on the measuring
thread, and runs a requested collection between the warm passes and the count. Each
failure names itself, so runtime work never reads as an allocation, and a real allocation is counted exactly (one
`new object()` per call over 1,000 calls is 24,000 bytes on 64-bit, every run). When the counted calls did not all
allocate the same, the test's output names the ones that differed and what the process did around each: read that line
before guessing at a cause. For a call whose warm-up is more than
a call of itself, warm it through the same delegate and use `ThreadAllocationMeter.Count`.

To measure what a collection costs a call that allocates for other reasons too (a weakly held type name or namespace
rebuilt after each collection, #2548), use `ThreadAllocationMeter.ExtraAfterCollectionBy`: it counts the call once
inside a no-GC region (`GC.TryStartNoGCRegion`), so no collection from any thread can empty the value before that
count, and once right after a full collection it confirms by its signal (an unreferenced sentinel object is gone). The
difference is the rebuild. A region that a forced collection or an over-budget allocation ended fails as itself; it
is never measured again. This replaced `WeakNameCacheProbe`, which took the median of 25 pairs and remade any pair a
foreign collection reached. Because the measuring test runs alone, no other test's collection can end its region.

### Rule
Never compare an allocation count against a tolerance, take a median, retry it, or warm a fixed number of times and
hope: count with the meter in a test that runs alone, with every background code replacement (tiering, the container's
dynamic engine) off, assert the exact value, and keep collections out of the counted window.

---

## Pattern 13: The Last Tests of a Long Run Pay for What the First Ones Left in Memory

### Symptoms
- A class passes alone, and in a full run times out on a statement that takes milliseconds (`NpgsqlException: Timeout
  during reading attempt`), or the test process ends with exit code 137
- It is always the same class: the one that runs last (keyed tests run after every unconstrained one)
- More memory or fewer parallel tests makes it go away

### Root Cause
The process keeps something for every test it has finished. Nothing fails while it grows; near the machine's memory limit
the kernel starts dropping and re-reading pages, so any statement can stall past its timeout, and then the
out-of-memory killer ends the largest process. The class that is running at that point is the witness, not the cause.
`CleanupIntegrityMatrixTests` failed this way after about 12,000 tests (#3253): the servers' own history (`sar -r`,
`sar -B`) shows used memory climbing through the run, then major faults going from under 1 to 650 a second in the ten
minutes that held the timeout. A heap dump named two holders, neither of them in that class:

- **Npgsql's pools.** `new NpgsqlConnection(connectionString)` makes a data source per connection string, with the
  database's whole type catalog, and keeps it until the process exits; `ClearPool` closes connections and keeps the rest.
  Every test has a database, and so connection strings, of its own.
- **A static cache keyed by an object's hash code.** `JsonContextRegistry` kept the metadata it built for each
  `JsonSerializerOptions` by `options.GetHashCode()`, so no options were ever collected. That was a product defect.

### Fix - CORRECT
Let go of it where the test's own resource ends. `PerTestDatabaseFactory` tells `TestSupport/NpgsqlPools` which database
it is done with, and its pools are disposed (`DroppedDatabasePoolTests`); the metadata lives in a
`ConditionalWeakTable` and goes with its options (`JsonContextRegistryRetentionTests`). Raising the timeout, retrying or
splitting the class only moves the failure to whatever runs last then.

### Finding the holder
1. `dotnet-gcdump collect -p <pid>` during the run, twice: `dotnet-gcdump report` starts with the live heap size. If it
   grows with the number of finished tests, something holds them.
2. `dotnet-dump collect --type Heap`, then `dumpheap -stat -live` for a type whose count tracks the tests that finished
   (data sources, options, contexts, fixtures), and `gcroot <address>` on one of them. The first static on the path is the
   holder. Do this before fixing anything: the first suspect in #3253 (a service provider per test in Entity Framework's
   cache) held one instance.

### Rule
A cache that outlives its key's owner is keyed weakly or emptied when the owner ends. Never key one by a hash code.

---

## Files Modified in Flaky Test Fixes (January 2025)

| File | Fix Applied |
|------|-------------|
| `tests/Whizbang.Policies.Tests/PolicyContextPoolTests.cs` | `[NotInParallel]` + relaxed assertions |
| `samples/ECommerce/tests/ECommerce.Integration.Tests/Workflows/SeedProductsWorkflowTests.cs` | Increased waiter timeouts to 200s |
| `samples/ECommerce/tests/ECommerce.Integration.Tests/Infrastructure/ServiceBusIntegrationFixtureSanityTests.cs` | Added `InventoryRestockedEvent` waiter |
| `tests/Whizbang.Core.Component.Tests/Messaging/IntervalUnitOfWorkStrategyTests.cs` | Increased delay from 300ms to 600ms |
| `tests/Whizbang.Data.EFCore.Postgres.Tests/EFCoreWorkCoordinatorTests.cs` | `[NotInParallel]` for PostgreSQL connection pool (superseded by #2069: parallel under a container-sized limit) |
| `tests/Whizbang.Sagas.Tests/SagaItemCompletionReconcilerTests.cs` | Explicit per-item stream deriver instead of the process-wide namespace; the race reproduced by `ProcessWideSagaNamespace` |
