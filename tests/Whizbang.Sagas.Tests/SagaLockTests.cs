// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.ValueObjects;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>The run's entity lock in these tests.</summary>
[LockDefinition("saga-test-entity", Order = 110, Scope = LockScope.Global)]
public sealed partial class SagaEntityLock;

/// <summary>A step-range lock in these tests, ordered above the entity lock.</summary>
[LockDefinition("saga-test-step", Order = 120, Scope = LockScope.Global)]
public sealed partial class SagaStepLock;

/// <summary>A second lifetime lock, ordered below the entity lock, whose loss the run tolerates.</summary>
[LockDefinition("saga-test-catalog", Kind = LockKind.ReadWrite, Order = 105, Scope = LockScope.Global)]
public sealed partial class SagaCatalogLock;

/// <summary>A saga whose locks the generator registers, as a consumer's would be.</summary>
[Saga("LockedProbe", GenerateService = false, AbandonAfter = "00:30:00")]
[HoldsLock<SagaEntityLock>]
[HoldsLock<SagaStepLock>(Key = SagaLockKey.SagaId, FromStep = "Restructure", ThroughStep = "Reindex")]
public partial class LockedProbeSaga;

/// <summary>
/// #1390, 5: a saga holds its lifetime locks from before its initiation event until its ending is decided, holds a step
/// range from the hook that starts it through the hook that ends it, keeps its locks while its watchdog sees progress,
/// and answers a lock another holder took by its loss rule.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas/Services/BaseSagaService.Locks.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Locks/NamedLocks.Sagas.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Locks/SagaLocks.cs</code-under-test>
[Category("Unit")]
[Category("Saga")]
public class SagaLockTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
  private static readonly SagaLockUse _entity = new(SagaEntityLock.Definition);
  private static readonly SagaLockUse _step = new(SagaStepLock.Definition, SagaLockKey.SagaId, FromStep: "Restructure", ThroughStep: "Reindex");

  [Test]
  public async Task Generator_RegistersTheSagasHoldsLockDeclarations_UnderItsSagaNameAsync() {
    var uses = SagaLockRegistry.For(LockedProbeSaga.SagaName);

    await Assert.That(uses.Count).IsEqualTo(2);
    await Assert.That(uses[0]).IsEqualTo(_entity);
    await Assert.That(uses[1]).IsEqualTo(_step);
    await Assert.That(SagaLockRegistry.For("no-such-saga")).IsEmpty();
  }

  [Test]
  public async Task Initiate_TakesTheLifetimeLocks_AsTheRun_KeyedByTheEntityAsync() {
    var fx = _fixture([_entity, _step]);
    var ctx = _run();

    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);

    var holdings = await fx.HoldingsOf(ctx.SagaId);
    await Assert.That(holdings.Count).IsEqualTo(1).Because("a step range is taken by its hook, not at initiation");
    await Assert.That(holdings[0].LockName).IsEqualTo("saga-test-entity");
    await Assert.That(holdings[0].LockKey).IsEqualTo(ctx.EntityId.ToString("D"));
    await Assert.That(holdings[0].HolderKind).IsEqualTo(LockHolderKind.Saga);
  }

  [Test]
  public async Task Initiate_EntityHeldByAnotherRun_IsRefused_BeforeAnythingIsPublishedAsync() {
    var fx = _fixture([_entity]);
    var first = _run();
    await fx.Service.InitiateSagaAsync(first, ["a"], null, CancellationToken.None);
    var before = fx.Emitter.Published.Count;

    var second = first with { SagaId = TrackedGuid.New() };
    var refused = await Assert.ThrowsAsync<LockContendedException>(() => fx.Service.InitiateSagaAsync(second, ["a"], null, CancellationToken.None));

    await Assert.That(refused!.Refused.Code).IsEqualTo("lock-contended");
    await Assert.That(fx.Emitter.Published.Count).IsEqualTo(before).Because("the lock is taken before the initiation event");
    await Assert.That(await fx.HoldingsOf(second.SagaId)).IsEmpty();
  }

  [Test]
  public async Task Initiate_ScopeKeyedLock_IsOneKeyForEveryEntityInTheScopeAsync() {
    var perScope = new SagaLockUse(SagaEntityLock.Definition, SagaLockKey.Scope);
    var fx = _fixture([perScope]);
    var first = _run();
    await fx.Service.InitiateSagaAsync(first, ["a"], null, CancellationToken.None);

    await Assert.ThrowsAsync<LockContendedException>(() => fx.Service.InitiateSagaAsync(_run(), ["a"], null, CancellationToken.None));
    await Assert.That((await fx.HoldingsOf(first.SagaId)).Single().LockKey).IsEqualTo("*");
  }

  [Test]
  public async Task HoldsLockAttribute_DefaultsToAnExclusiveLifetimeLockOfOnePermit_KeyedByTheEntityAsync() {
    var attribute = new HoldsLockAttribute<SagaEntityLock>();
    var range = new HoldsLockAttribute<SagaStepLock> {
      Key = SagaLockKey.SagaId,
      Mode = LockMode.Shared,
      Permits = 2,
      FromStep = "A",
      ThroughStep = "B",
      OnContention = LockContention.Wait,
      WaitTimeout = "00:00:05",
      OnLost = SagaLockLoss.Continue,
    };

    await Assert.That(attribute.Key).IsEqualTo(SagaLockKey.EntityId);
    await Assert.That(attribute.Mode).IsEqualTo(LockMode.Exclusive);
    await Assert.That(attribute.Permits).IsEqualTo(1);
    await Assert.That(attribute.FromStep).IsNull();
    await Assert.That(attribute.ThroughStep).IsNull();
    await Assert.That(attribute.OnContention).IsEqualTo(LockContention.Unspecified);
    await Assert.That(attribute.WaitTimeout).IsNull();
    await Assert.That(attribute.OnLost).IsEqualTo(SagaLockLoss.Rollback);
    await Assert.That((range.Key, range.Mode, range.Permits, range.FromStep, range.ThroughStep, range.OnContention, range.WaitTimeout, range.OnLost))
      .IsEqualTo((SagaLockKey.SagaId, LockMode.Shared, 2, "A", "B", LockContention.Wait, "00:00:05", SagaLockLoss.Continue));
  }

  [Test]
  public async Task Initiate_Redelivered_ReentersTheRunsHoldingAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);

    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);

    await Assert.That((await fx.HoldingsOf(ctx.SagaId)).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Initiate_StartFails_GivesBackWhatItTook_AndARedeliveryKeepsWhatTheRunHeldAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    fx.Emitter.FailPublishing = typeof(ProbeSaga.InitiatedEvent);

    await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None));
    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsEmpty();

    fx.Emitter.FailPublishing = null;
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    fx.Emitter.FailPublishing = typeof(ProbeSaga.InitiatedEvent);
    await Assert.ThrowsAsync<InvalidOperationException>(() => fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None));
    await Assert.That((await fx.HoldingsOf(ctx.SagaId)).Count).IsEqualTo(1).Because("a re-entered holding is the run's, not the failed redelivery's");
  }

  [Test]
  public async Task Initiate_SagaWithLocks_AndNoLockEngine_SaysHowToRegisterItAsync() {
    var name = _uniqueName();
    SagaLockRegistry.Register(name, [_entity]);
    var emitter = new ClaimTableEmitter(new ClaimTable(new ManualClock(_start)));
    var service = new ClosingSagaService(name, emitter, null, null, new SagaOptions(), null);

    var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => service.InitiateSagaAsync(_run(), ["a"], null, CancellationToken.None));

    await Assert.That(thrown!.Message).Contains("AddWhizbangSagas");
  }

  [Test]
  public async Task Complete_ReleasesTheRunsLocks_SoTheNextRunOnTheEntityStartsAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsNotEmpty().Because("the run holds its lock until its ending");

    await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsEmpty();
    await fx.Service.InitiateSagaAsync(ctx with { SagaId = TrackedGuid.New() }, ["a"], null, CancellationToken.None);
  }

  [Test]
  public async Task Cancel_ReleasesTheRunsLocksAsync() {
    var fx = _fixture([_entity, _step]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    _ = await fx.Service.TryRunHookAsync(ctx, null, "Restructure", null, static _ => Task.CompletedTask, CancellationToken.None);
    await Assert.That((await fx.HoldingsOf(ctx.SagaId)).Count).IsEqualTo(2);

    _ = await fx.Service.CancelSagaAsync(ctx, "the operator stopped it", CancellationToken.None);

    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsEmpty().Because("an ending releases the step ranges as well as the lifetime locks");
  }

  [Test]
  public async Task Abandon_ReleasesTheRunsLocksAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsNotEmpty().Because("the run holds its lock until its ending");

    var deadline = new SagaAbandonDeadlineEvent {
      SagaName = fx.Service.Name,
      EntityId = ctx.EntityId,
      StreamId = ctx.SagaId,
      AbandonAfter = TimeSpan.FromMinutes(30),
      InitiatedAt = _start,
    };
    var abandoned = await fx.Service.AbandonAtDeadlineAsync(deadline, CancellationToken.None);

    await Assert.That(abandoned).IsTrue();
    await Assert.That(await fx.HoldingsOf(ctx.SagaId)).IsEmpty();
  }

  [Test]
  public async Task Ending_ReleaseFails_IsLogged_AndTheRunStillEndsAsync() {
    var logger = new SagaCancelTests.CapturingLogger();
    var fx = _fixture([_entity], logger);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    fx.Store.FailReleases = true;

    var won = await fx.Service.CompleteSagaAsync(ctx, SagaStatus.Completed, "a", 1, 0, 1, CancellationToken.None);

    await Assert.That(won).IsTrue();
    await Assert.That(logger.Entries.Any(e => e.Message.Contains("Could not release the locks", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task StepRange_IsTakenBeforeItsFirstHook_AndGivenBackWhenItsLastHookCompletesAsync() {
    var fx = _fixture([_entity, _step]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    IReadOnlyList<LockHoldingInfo> during = [];

    _ = await fx.Service.TryRunHookAsync(ctx, null, "Restructure", null, async _ => during = await fx.HoldingsOf(ctx.SagaId), CancellationToken.None);
    var between = await fx.HoldingsOf(ctx.SagaId);
    _ = await fx.Service.TryRunHookAsync(ctx, null, "Reindex", null, static _ => Task.CompletedTask, CancellationToken.None);

    await Assert.That(during.Select(h => h.LockName)).Contains("saga-test-step");
    await Assert.That(during.Single(h => h.LockName == "saga-test-step").LockKey).IsEqualTo(ctx.SagaId.ToString("D"));
    await Assert.That(between.Select(h => h.LockName)).Contains("saga-test-step").Because("the range runs through Reindex");
    var after = await fx.HoldingsOf(ctx.SagaId);
    await Assert.That(after.Select(h => h.LockName).ToList()).IsEquivalentTo(["saga-test-entity"]);
  }

  [Test]
  public async Task StepRange_AHookInItFails_GivesTheRangeBack_AndTheFailurePropagatesAsync() {
    var fx = _fixture([_entity, _step]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    _ = await fx.Service.TryRunHookAsync(ctx, null, "Restructure", null, static _ => Task.CompletedTask, CancellationToken.None);

    await Assert.ThrowsAsync<TimeoutException>(() => fx.Service.TryRunHookAsync(ctx, null, "Middle", null,
      static _ => throw new TimeoutException("the reindex timed out"), CancellationToken.None));

    var after = await fx.HoldingsOf(ctx.SagaId);
    await Assert.That(after.Select(h => h.LockName).ToList()).IsEquivalentTo(["saga-test-entity"]);
  }

  [Test]
  public async Task Watchdog_ProgressRenewsTheRunsLocks_AndNoProgressDoesNotAsync() {
    var items = new SagaCancelTests.ActivityItems(new() { ItemIdentifier = "a", State = SagaItemState.Completed },
      new() { ItemIdentifier = "b", State = SagaItemState.Running });
    var fx = _fixture([_entity], items: items);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a", "b"], null, CancellationToken.None);
    var leased = (await fx.HoldingsOf(ctx.SagaId))[0].LeaseExpiresAt;
    fx.Clock.Advance(TimeSpan.FromSeconds(20));

    _ = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 1), CancellationToken.None);
    var stalled = (await fx.HoldingsOf(ctx.SagaId))[0].LeaseExpiresAt;
    _ = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 0), CancellationToken.None);
    var renewed = (await fx.HoldingsOf(ctx.SagaId))[0].LeaseExpiresAt;

    await Assert.That(stalled).IsEqualTo(leased).Because("a tick that saw no progress does not renew");
    await Assert.That(renewed).IsGreaterThan(leased);
  }

  [Test]
  public async Task Watchdog_LockTakenByAnotherHolder_RollsTheRunBackAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await fx.StealAsync(ctx, _entity);

    _ = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 0), CancellationToken.None);

    var canceled = fx.Emitter.Published.OfType<SagaCanceledEvent>().Single();
    await Assert.That(canceled.Reason).IsEqualTo("lost lock saga-test-entity");
    await Assert.That(fx.Emitter.Published.OfType<SagaRolledBackEvent>().Count()).IsEqualTo(1);
  }

  [Test]
  public async Task Watchdog_LockTakenByAnotherHolder_WithContinue_KeepsTheRunGoingAsync() {
    var catalog = new SagaLockUse(SagaCatalogLock.Definition, Mode: LockMode.Exclusive, OnLost: SagaLockLoss.Continue);
    var fx = _fixture([catalog]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    await fx.StealAsync(ctx, catalog);

    var outcome = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 0), CancellationToken.None);

    await Assert.That(outcome).IsEqualTo(WatchdogTickOutcome.ReArmed);
    await Assert.That(fx.Emitter.Published.OfType<SagaCanceledEvent>()).IsEmpty();
  }

  [Test]
  public async Task Watchdog_LeaseRanOut_WithNoContender_TakesTheLockBackAsync() {
    var fx = _fixture([_entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    fx.Clock.Advance(TimeSpan.FromHours(1));

    _ = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 0), CancellationToken.None);

    var holding = (await fx.HoldingsOf(ctx.SagaId)).Single();
    await Assert.That(holding.LeaseExpiresAt).IsGreaterThan(fx.Clock.GetUtcNow());
    await Assert.That(fx.Emitter.Published.OfType<SagaCanceledEvent>()).IsEmpty();
  }

  [Test]
  public async Task Watchdog_LostLowerLock_WhileHoldingAHigherOne_IsLostToTheOrderRuleAsync() {
    var catalog = new SagaLockUse(SagaCatalogLock.Definition, Mode: LockMode.Exclusive);
    var fx = _fixture([catalog, _entity]);
    var ctx = _run();
    await fx.Service.InitiateSagaAsync(ctx, ["a"], null, CancellationToken.None);
    _ = await fx.Locks.ReleaseSagaLocksAsync(ctx.SagaId, [catalog], LockReasons.FORCED, CancellationToken.None);

    _ = await fx.Service.TryRecoverViaWatchdogTickAsync(_tick(ctx, fx, completed: 0), CancellationToken.None);

    await Assert.That(fx.Emitter.Published.OfType<SagaCanceledEvent>().Single().Reason).IsEqualTo("lost lock saga-test-catalog");
  }

  [Test]
  public async Task SagaLockRegistry_RegistersTheDefinitions_AndRefusesBlankNamesAsync() {
    var name = _uniqueName();
    SagaLockRegistry.Register(name, [_entity]);

    await Assert.That(LockDefinitionRegistry.Find("saga-test-entity")).IsEqualTo(SagaEntityLock.Definition);
    await Assert.That(_entity.IsLifetime).IsTrue();
    await Assert.That(_step.IsLifetime).IsFalse();
    await Assert.ThrowsAsync<ArgumentException>(() => { SagaLockRegistry.Register(" ", []); return Task.CompletedTask; });
    await Assert.ThrowsAsync<ArgumentNullException>(() => { SagaLockRegistry.Register(name, null!); return Task.CompletedTask; });
  }

  [Test]
  public async Task NamedLocks_SagaCalls_CheckTheirArguments_AndAnEmptyListIsNothingAsync() {
    var fx = _fixture([]);

    await Assert.That(await fx.Locks.AcquireSagaLocksAsync("s", TrackedGuid.New(), TrackedGuid.New(), [], CancellationToken.None)).IsEmpty();
    await Assert.That(await fx.Locks.CompensateSagaLocksAsync([], CancellationToken.None)).IsEmpty();
    await Assert.ThrowsAsync<ArgumentException>(() => fx.Locks.AcquireSagaLocksAsync("", Guid.Empty, Guid.Empty, [], CancellationToken.None));
    await Assert.ThrowsAsync<ArgumentNullException>(() => fx.Locks.AcquireSagaLocksAsync("s", Guid.Empty, Guid.Empty, null!, CancellationToken.None));
    await Assert.ThrowsAsync<ArgumentException>(() => fx.Locks.ReleaseSagaLocksAsync(Guid.Empty, null, "", CancellationToken.None));
    await Assert.ThrowsAsync<ArgumentNullException>(() => fx.Locks.CompensateSagaLocksAsync(null!, CancellationToken.None));
    await Assert.ThrowsAsync<ArgumentNullException>(() => fx.Locks.KeepSagaLocksAsync("s", Guid.Empty, Guid.Empty, null!, false, CancellationToken.None));
  }

  [Test]
  // AddWhizbangSagas sets the process-wide per-item stream namespace (first registration wins, #2021), so it runs apart
  // from the tests that reset and assert on it (ProcessWideSagaNamespace).
  [NotInParallel(ProcessWideSagaNamespace.NOT_IN_PARALLEL_KEY)]
  public async Task AddWhizbangSagas_GivesTheSagaOptionsTheLockEngineAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangSagas(static _ => { });
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<SagaOptions>();

    await Assert.That(options.Locks).IsSameReferenceAs(provider.GetRequiredService<NamedLocks>());
  }

  // ── Fixture ─────────────────────────────────────────────────────────────

  private static SagaContext _run() => new(TrackedGuid.New(), TrackedGuid.New());

  private static string _uniqueName() => "Locked-" + ((Guid)TrackedGuid.New()).ToString("N");

  private static SagaCompletionWatchdogTickEvent _tick(SagaContext ctx, Fixture fx, int completed) => new() {
    SagaName = fx.Service.Name,
    EntityId = ctx.EntityId,
    StreamId = ctx.SagaId,
    RescheduleCount = 1,
    LastObservedAt = fx.Clock.GetUtcNow() - TimeSpan.FromSeconds(10),
    LastObservedCompleted = completed,
  };

  private static Fixture _fixture(IReadOnlyList<SagaLockUse> uses, Microsoft.Extensions.Logging.ILogger? logger = null,
      Repositories.ISagaItemRepository? items = null) {
    var name = _uniqueName();
    SagaLockRegistry.Register(name, uses);
    var clock = new ManualClock(_start);
    var store = new FailableStore(new InMemoryNamedLockStore(clock));
    var locks = new NamedLocks(store, new LockOptions(), clock, static () => Guid.Empty, static () => null, new NoLockEvents(),
      NullLogger<NamedLocks>.Instance);
    var emitter = new ClaimTableEmitter(new ClaimTable(clock));
    var options = new SagaOptions { TimeProvider = clock, Locks = locks };
    // A run still in progress, so a watchdog tick goes on past recovery to the run's locks.
    var projection = new Models.BaseSagaModel { TotalItems = 2 };
    return new Fixture(new ClosingSagaService(name, emitter, items, projection, options, logger), emitter, clock, store, locks);
  }

  private sealed record Fixture(ClosingSagaService Service, ClaimTableEmitter Emitter, ManualClock Clock, FailableStore Store, NamedLocks Locks) {
    public Task<IReadOnlyList<LockHoldingInfo>> HoldingsOf(Guid sagaId) =>
      Store.HoldingsAsync(new LockFilter(OperationId: sagaId), CancellationToken.None);

    /// <summary>Force-releases the run's holding of the lock and lets another operation take its key.</summary>
    public async Task StealAsync(SagaContext ctx, SagaLockUse use) {
      _ = await Locks.ReleaseSagaLocksAsync(ctx.SagaId, [use], LockReasons.FORCED, CancellationToken.None);
      _ = await Locks.AcquireSagaLocksAsync("thief", TrackedGuid.New(), ctx.EntityId, [use], CancellationToken.None);
    }
  }

  private sealed class NoLockEvents : ILockEventSink {
    public ValueTask PublishAsync(ILockEvent lockEvent, CancellationToken cancellationToken) => ValueTask.CompletedTask;
  }
}

/// <summary>An in-memory lock store whose releases a test can make fail.</summary>
internal sealed class FailableStore(INamedLockStore inner) : INamedLockStore {
  public bool FailReleases { get; set; }
  public bool CanPark => inner.CanPark;

  public Task<LockAcquireResult> AcquireAsync(LockAcquireCall acquire, CancellationToken cancellationToken) => inner.AcquireAsync(acquire, cancellationToken);
  public Task<IReadOnlyList<LockVacancy>> ReleaseTokensAsync(IReadOnlyList<long> tokens, string reason, string actor, CancellationToken cancellationToken) =>
    inner.ReleaseTokensAsync(tokens, reason, actor, cancellationToken);
  public Task<IReadOnlyList<LockVacancy>> ReleaseOperationAsync(Guid operationId, string? lockName, string reason, string actor, CancellationToken cancellationToken) =>
    FailReleases ? throw new InvalidOperationException("the lock store is unreachable") : inner.ReleaseOperationAsync(operationId, lockName, reason, actor, cancellationToken);
  public Task<IReadOnlyDictionary<long, DateTimeOffset>> RenewAsync(IReadOnlyList<long> tokens, CancellationToken cancellationToken) => inner.RenewAsync(tokens, cancellationToken);
  public Task<int> RenewOperationAsync(Guid operationId, CancellationToken cancellationToken) => inner.RenewOperationAsync(operationId, cancellationToken);
  public Task<bool> IsHeldAsync(long token, CancellationToken cancellationToken) => inner.IsHeldAsync(token, cancellationToken);
  public Task<LockEnqueueResult> EnqueueAsync(LockWaitCall wait, CancellationToken cancellationToken) => inner.EnqueueAsync(wait, cancellationToken);
  public Task<LockEnqueueResult> ParkAsync(Guid messageId, LockWaitCall wait, CancellationToken cancellationToken) => inner.ParkAsync(messageId, wait, cancellationToken);
  public Task<LockPickup> PickupAsync(long requestSeq, CancellationToken cancellationToken) => inner.PickupAsync(requestSeq, cancellationToken);
  public Task<bool> AbandonWaitAsync(long requestSeq, string reason, CancellationToken cancellationToken) => inner.AbandonWaitAsync(requestSeq, reason, cancellationToken);
  public Task<IReadOnlyList<LockRefusedWait>> CancelWaitsAsync(Guid operationId, CancellationToken cancellationToken) => inner.CancelWaitsAsync(operationId, cancellationToken);
  public Task<LockReapResult> ReapAsync(int batch, TimeSpan pickup, CancellationToken cancellationToken) => inner.ReapAsync(batch, pickup, cancellationToken);
  public Task<IReadOnlyList<LockDeadlock>> FindDeadlocksAsync(int limit, CancellationToken cancellationToken) => inner.FindDeadlocksAsync(limit, cancellationToken);
  public Task<IReadOnlyList<LockHoldingInfo>> HoldingsAsync(LockFilter filter, CancellationToken cancellationToken) => inner.HoldingsAsync(filter, cancellationToken);
  public Task<IReadOnlyList<LockWaiterInfo>> WaitersAsync(LockFilter filter, CancellationToken cancellationToken) => inner.WaitersAsync(filter, cancellationToken);
  public Task<int> PurgeAsync(TimeSpan historyRetention, int batch, CancellationToken cancellationToken) => inner.PurgeAsync(historyRetention, batch, cancellationToken);
  public Task<LockFailoverResult> CheckFailoverAsync(string epoch, TimeSpan suspectWindow, long tokenGap, CancellationToken cancellationToken) =>
    inner.CheckFailoverAsync(epoch, suspectWindow, tokenGap, cancellationToken);
  public Task<IReadOnlyList<LockDefinitionDrift>> DefinitionDriftAsync(IReadOnlyList<LockDefinition> definitions, CancellationToken cancellationToken) =>
    inner.DefinitionDriftAsync(definitions, cancellationToken);
}
